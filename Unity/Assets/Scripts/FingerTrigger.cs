using UnityEngine;
using System.Collections.Generic;

public class FingerTrailTrigger : MonoBehaviour
{
    [Header("I Contenitori")]
    [Tooltip("Trascina qui l'oggetto vuoto posizionato sulla punta del controller DESTRO (RightHandAnchor)")]
    public Transform rightHandTip;
    [Tooltip("Trascina qui l'oggetto vuoto posizionato sulla punta del controller SINISTRO (LeftHandAnchor)")]
    public Transform leftHandTip;
    [Tooltip("L'anchor attualmente in uso. Verra' gestito in automatico se usi l'UI.")]
    public Transform liveControllerTip;
    public GameObject simulatedOVRBody;

    [Header("Configurazione Input")]
    [Tooltip("RTouch = Mano Destra, LTouch = Mano Sinistra")]
    public OVRInput.Controller controller = OVRInput.Controller.RTouch;

    [Header("Impostazioni Cambio Mano")]
    [Tooltip("Pulsante fisico opzionale per invertire la mano (es. Y o B)")]
    public OVRInput.RawButton switchHandButton = OVRInput.RawButton.Y;
    private bool isCurrentlyRightHanded = true; // Tiene traccia della mano attuale
    public bool IsCurrentlyRightHanded => isCurrentlyRightHanded;

    [Header("Ricerca Joint (Solo per Simulata)")]
    public string simulatedBoneName = "RightHandIndexTip";

    [Header("Impostazioni Linea")]
    [Tooltip("Distanza minima tra due punti (metri). 0.01 = 1cm.")]
    public float minVertexDistance = 0.01f;
    public Material lineMaterial;
    public float lineWidth = 0.01f;
    public Color lineColor = Color.white;

    [Header("Impostazioni Gomma")]
    [Tooltip("PrimaryHandTrigger = Grilletto del medio")]
    public OVRInput.Button eraserButton = OVRInput.Button.PrimaryHandTrigger;
    public float eraserRadius = 0.05f;

    [Header("Impostazioni Modalità Retta")]
    [Tooltip("Usa RawButton.X per controller sinistro, RawButton.A per controller destro")]
    public OVRInput.RawButton toggleModeButton = OVRInput.RawButton.X;

    public enum DrawingTool { Libero, Retta, Quadrato, Rettangolo, Cerchio, Ellisse }
    public DrawingTool ActiveTool { get; private set; }
    public bool SnapEnabled { get; set; } = true;
    private Vector3 freehandStartOffset, previousRawPoint;
    private float freehandTravel;
    public float snapDistance = 0.025f;
    private bool isStraightLineMode => ActiveTool == DrawingTool.Retta;
    private Vector3 shapeOrigin, shapeRight, shapeUp;
    private GameObject snapMarker;
    private Material snapMaterial;
    private bool waitForTriggerRelease;

    public void SetTool(DrawingTool tool)
    {
        if (ActiveTool == tool) return;
        FinishStroke();
        ActiveTool = tool;
        waitForTriggerRelease = true;
    }
    public bool IsStraightLineMode => isStraightLineMode;

    public void SetStraightLineMode(bool enabled)
    {
        SetTool(enabled ? DrawingTool.Retta : DrawingTool.Libero);
    }
    private Transform cachedSimulatedBone;
    private List<Vector3> points = new List<Vector3>();
    private LineRenderer currentLine;
    private List<LineRenderer> allLines = new List<LineRenderer>();
    private bool wasDrawing = false;

    void Start()
    {
        if (lineMaterial == null)
        {
            Debug.LogWarning("[FingerTrailTool] Attenzione: Assegna un Materiale al campo Line Material nell'Inspector!");
        }

        // Imposta la mano destra come default all'avvio se liveControllerTip non è stato assegnato manualmente
        if (liveControllerTip == null && rightHandTip != null)
        {
            isCurrentlyRightHanded = true;
            SetHandedness(isCurrentlyRightHanded);
        }
    }

    void LateUpdate()
    {
        if (GenerationHistoryUI.IsSelectingMode || SpatialSketchMeshClient.MeshInteractionEnabled || SpatialSketchMeshClient.IsGenerating || GenerationHistoryUI.BothGripsPressed || GenerationHistoryUI.IsPlanarSketching || GenerationHistoryUI.IsImageEditing || RuntimePromptKeyboard.IsOpen)
        {
            FinishStroke();
            ShowSnapMarker(false, Vector3.zero);
            waitForTriggerRelease = true;
            return;
        }
        Vector3 currentPos = transform.position;
        bool hasValidData = false;

        // --- 1. LOGICA DI POSIZIONAMENTO ---
        if (liveControllerTip != null && liveControllerTip.gameObject.activeInHierarchy)
        {
            currentPos = liveControllerTip.position;
            if (currentPos != Vector3.zero) hasValidData = true;
        }
        else if (simulatedOVRBody != null && simulatedOVRBody.activeInHierarchy)
        {
            if (cachedSimulatedBone == null)
                cachedSimulatedBone = TrovaOsso(simulatedOVRBody.transform, simulatedBoneName);

            if (cachedSimulatedBone != null)
            {
                currentPos = cachedSimulatedBone.position;
                if (currentPos != Vector3.zero) hasValidData = true;
            }
        }
        transform.position = currentPos;

        // --- 2. CONTROLLO INPUT E TOGGLE ---

        // Controllo cambio mano al RILASCIO del pulsante fisico sul controller (opzionale)
        if (OVRInput.GetUp(switchHandButton))
        {
            ToggleHandedness();
        }

        // Controllo per la modalità retta/curva
        if (OVRInput.GetDown(toggleModeButton))
        {
            SetStraightLineMode(!isStraightLineMode);
        }

        float triggerPressure = OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, controller);
        bool isErasing = OVRInput.Get(eraserButton, controller);
        bool isDrawing = triggerPressure > 0.1f && !isErasing;
        if (waitForTriggerRelease)
        {
            if (triggerPressure > 0.1f) return;
            waitForTriggerRelease = false;
        }
        bool assisted = GenerationHistoryUI.IsSpatialMeshMode;
        Vector3 target = currentPos;
        bool snapped = assisted && SnapEnabled && TrySnap(currentPos, out target);
        // The freehand stroke only snaps at its ends; its interior remains freely drawn.
        if (!snapped) target = currentPos;
        ShowSnapMarker(snapped && hasValidData && !isErasing, target);

        if (hasValidData)
        {
            if (isErasing)
            {
                FinishStroke();
                EraseLines(currentPos);
            }
            else
            {
                if (isDrawing && !wasDrawing)
                {
                    shapeOrigin = target;
                    freehandStartOffset = target - currentPos;
                    previousRawPoint = currentPos;
                    freehandTravel = 0f;
                    Transform orientation = liveControllerTip != null ? liveControllerTip : transform;
                    shapeRight = orientation.right;
                    shapeUp = orientation.up;
                    StartNewLine(target);
                }
                else if (isDrawing && wasDrawing)
                {
                    if (ActiveTool == DrawingTool.Libero) {
                        freehandTravel += Vector3.Distance(previousRawPoint, currentPos);
                        previousRawPoint = currentPos;
                        float fade = 1f - Mathf.SmoothStep(0, 1, freehandTravel / Mathf.Max(snapDistance * 2f, 0.001f));
                        UpdateLine(currentPos + freehandStartOffset * fade);
                    } else UpdateLine(target);
                }
                else if (!isDrawing && wasDrawing)
                {
                    if (ActiveTool == DrawingTool.Libero && currentLine != null)
                    {
                        if (snapped) BlendFreehandEnd(target);
                        else if (assisted && SnapEnabled && points.Count > 3 &&
                            Vector3.Distance(currentPos, points[0]) <= snapDistance)
                        {
                            BlendFreehandEnd(points[0]);
                        }
                    }
                    else UpdateLine(target);
                    FinishStroke();
                }
            }
        }

        if (!isErasing)
        {
            wasDrawing = isDrawing;
        }
    }

    private void StartNewLine(Vector3 startPoint)
    {
        GameObject newLineObj = new GameObject("TrattoDisegno");
        currentLine = newLineObj.AddComponent<LineRenderer>();
        currentLine.useWorldSpace = true;
        currentLine.positionCount = 0;
        currentLine.material = lineMaterial;
        currentLine.startWidth = lineWidth;
        currentLine.endWidth = lineWidth;
        currentLine.startColor = lineColor;
        currentLine.endColor = lineColor;
        currentLine.numCapVertices = 5;
        currentLine.numCornerVertices = 5;

        points.Clear();
        allLines.Add(currentLine);
        UpdateLine(startPoint);
    }

    private void UpdateLine(Vector3 newPoint)
    {
        if (currentLine == null) return;

        if (ActiveTool >= DrawingTool.Quadrato && GenerationHistoryUI.IsSpatialMeshMode)
        {
            Vector3 delta = newPoint - shapeOrigin;
            float x = Vector3.Dot(delta, shapeRight), y = Vector3.Dot(delta, shapeUp);
            if (ActiveTool == DrawingTool.Quadrato) {
                float side = Mathf.Max(Mathf.Abs(x), Mathf.Abs(y));
                x = (x < 0 ? -1 : 1) * side; y = (y < 0 ? -1 : 1) * side;
            }
            points.Clear();
            if (ActiveTool == DrawingTool.Quadrato || ActiveTool == DrawingTool.Rettangolo) {
                points.Add(shapeOrigin);
                points.Add(shapeOrigin + shapeRight * x);
                points.Add(shapeOrigin + shapeRight * x + shapeUp * y);
                points.Add(shapeOrigin + shapeUp * y);
                points.Add(shapeOrigin);
            } else {
                // Origin is the centre; the drag specifies radius or the two semi-axes.
                float rx = ActiveTool == DrawingTool.Cerchio ? Mathf.Sqrt(x * x + y * y) : Mathf.Abs(x);
                float ry = ActiveTool == DrawingTool.Cerchio ? rx : Mathf.Abs(y);
                int segments = Mathf.Clamp(Mathf.CeilToInt(2 * Mathf.PI * Mathf.Max(rx, ry) /
                    Mathf.Max(minVertexDistance, 0.002f)), 32, 256);
                for (int i = 0; i < segments; i++) {
                    float angle = 2 * Mathf.PI * i / segments;
                    points.Add(shapeOrigin + shapeRight * (Mathf.Cos(angle) * rx) + shapeUp * (Mathf.Sin(angle) * ry));
                }
                points.Add(points[0]);
            }
            currentLine.positionCount = points.Count;
            currentLine.SetPositions(points.ToArray());
            return;
        }

        if (isStraightLineMode)
        {
            // Modalità retta: crea solo il secondo punto e aggiorna continuamente la sua posizione
            if (points.Count < 2)
            {
                points.Add(newPoint);
                currentLine.positionCount = points.Count;
            }
            else
            {
                points[points.Count - 1] = newPoint; // Muove l'ultimo punto
            }
            currentLine.SetPosition(points.Count - 1, newPoint);
        }
        else
        {
            // Modalità curva: aggiunge un nuovo punto quando superi la distanza minima
            float spacing = SnapEnabled && GenerationHistoryUI.IsSpatialMeshMode ? Mathf.Min(minVertexDistance, 0.0025f) : minVertexDistance;
            if (points.Count == 0 || Vector3.Distance(points[points.Count - 1], newPoint) > spacing)
            {
                points.Add(newPoint);
                currentLine.positionCount = points.Count;
                currentLine.SetPosition(points.Count - 1, newPoint);
            }
        }
    }

    private void EraseLines(Vector3 eraserPos)
    {
        for (int i = allLines.Count - 1; i >= 0; i--)
        {
            LineRenderer lineToCheck = allLines[i];
            if (lineToCheck == null)
            {
                allLines.RemoveAt(i);
                continue;
            }

            Vector3[] linePoints = new Vector3[lineToCheck.positionCount];
            lineToCheck.GetPositions(linePoints);
            bool lineErased = false;

            for (int j = 0; j < linePoints.Length; j++)
            {
                Vector3 pt = linePoints[j];
                if (j > 0) {
                    Vector3 segment = linePoints[j] - linePoints[j - 1];
                    float t = segment.sqrMagnitude > 1e-12f
                        ? Mathf.Clamp01(Vector3.Dot(eraserPos - linePoints[j - 1], segment) / segment.sqrMagnitude) : 0;
                    pt = linePoints[j - 1] + segment * t;
                }
                if (Vector3.Distance(pt, eraserPos) <= eraserRadius)
                {
                    Destroy(lineToCheck.gameObject);
                    allLines.RemoveAt(i);
                    lineErased = true;
                    break;
                }
            }

            if (lineErased && lineToCheck == currentLine)
            {
                currentLine = null;
                points.Clear();
            }
        }
    }

    private void BlendFreehandEnd(Vector3 target)
    {
        if (points.Count < 2) return;
        int last = points.Count - 1;
        Vector3 correction = target - points[last];
        float blendLength = Mathf.Max(snapDistance * 2f, correction.magnitude * 2f);
        int first = last;
        float length = 0f;
        while (first > 0 && length < blendLength) {
            length += Vector3.Distance(points[first], points[first - 1]);
            first--;
        }
        if (length < 0.00001f) return;
        float distance = 0f;
        Vector3 previous = points[first];
        // Keep the start fixed, distributing the snap over the existing curve instead
        // of appending a straight connector at release.
        for (int i = first + 1; i <= last; i++) {
            Vector3 original = points[i];
            distance += Vector3.Distance(previous, original);
            previous = original;
            points[i] += correction * Mathf.SmoothStep(0, 1, distance / length);
        }
        points[last] = target;
        currentLine.SetPositions(points.ToArray());
    }

    private void FinishStroke()
    {
        if (currentLine != null) {
            bool distinct = false;
            for (int i = 1; i < currentLine.positionCount; i++)
                if ((currentLine.GetPosition(i) - currentLine.GetPosition(0)).sqrMagnitude > 0.000001f) { distinct = true; break; }
            if (!distinct) {
                allLines.Remove(currentLine);
                Destroy(currentLine.gameObject);
            }
        }
        wasDrawing = false;
        currentLine = null;
        points.Clear();
    }

    private bool TrySnap(Vector3 position, out Vector3 result)
    {
        result = position;
        float best = snapDistance * snapDistance;
        bool found = false;
        // Exact endpoints (and rectangle corners) take precedence over a nearby projection.
        foreach (LineRenderer line in allLines) {
            if (line == null || line == currentLine || line.positionCount < 2) continue;
            for (int i = 0; i < line.positionCount; i++) {
                if (i != 0 && i != line.positionCount - 1 && line.positionCount > 5) continue;
                Vector3 vertex = line.GetPosition(i);
                float distance = (position - vertex).sqrMagnitude;
                if (distance <= best) { best = distance; result = vertex; found = true; }
            }
        }
        if (found) return true;
        foreach (LineRenderer line in allLines) {
            if (line == null || line == currentLine || line.positionCount < 2) continue;
            for (int i = 0; i < line.positionCount - 1; i++) {
                Vector3 a = line.GetPosition(i), b = line.GetPosition(i + 1);
                Vector3 ab = b - a;
                float t = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector3.Dot(position - a, ab) / ab.sqrMagnitude) : 0;
                Vector3 candidate = a + ab * t;
                float distance = (position - candidate).sqrMagnitude;
                if (distance <= best) { best = distance; result = candidate; found = true; }
            }
        }
        return found;
    }

    private void ShowSnapMarker(bool visible, Vector3 position)
    {
        if (visible && snapMarker == null) {
            snapMarker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            snapMarker.name = "SnapIndicator";
            Destroy(snapMarker.GetComponent<Collider>());
            snapMarker.transform.localScale = Vector3.one * 0.015f;
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            if (shader != null) {
                snapMaterial = new Material(shader);
                snapMaterial.color = Color.green;
                snapMarker.GetComponent<Renderer>().sharedMaterial = snapMaterial;
            }
        }
        if (snapMarker != null) { snapMarker.SetActive(visible); snapMarker.transform.position = position; }
    }

    private void OnDisable() { FinishStroke(); ShowSnapMarker(false, Vector3.zero); }
    private void OnDestroy() {
        ClearDrawing();
        if (snapMarker != null) Destroy(snapMarker);
        if (snapMaterial != null) Destroy(snapMaterial);
    }

    private Transform TrovaOsso(Transform genitore, string nomeDaCercare)
    {
        Transform[] tuttiIFigli = genitore.GetComponentsInChildren<Transform>(true);
        foreach (Transform t in tuttiIFigli)
        {
            if (t.name.Contains(nomeDaCercare)) return t;
        }
        return null;
    }

    public List<Vector3[]> GetSpatialStrokes()
    {
        var strokes = new List<Vector3[]>();
        foreach (var line in allLines)
        {
            if (line == null || line.positionCount < 2) continue;
            var vertices = new Vector3[line.positionCount];
            line.GetPositions(vertices);
            if (!line.useWorldSpace)
                for (int i = 0; i < vertices.Length; i++) vertices[i] = line.transform.TransformPoint(vertices[i]);
            strokes.Add(vertices);
        }
        return strokes;
    }

    public void ClearDrawing()
    {
        foreach (LineRenderer l in allLines)
        {
            if (l != null) Destroy(l.gameObject);
        }
        allLines.Clear();
        points.Clear();
        currentLine = null;
        wasDrawing = false;
        waitForTriggerRelease = true;
        ShowSnapMarker(false, Vector3.zero);
    }

    /// <summary>
    /// Metodo da richiamare tramite UI (Unity Event del Poke Button) per invertire la mano.
    /// </summary>
    public void ToggleHandedness()
    {
        isCurrentlyRightHanded = !isCurrentlyRightHanded; // Inverte lo stato
        SetHandedness(isCurrentlyRightHanded); // Applica la modifica
    }

    /// <summary>
    /// Imposta direttamente la mano specifica.
    /// </summary>
    /// <param name="isRightHanded">Passare 'true' per destrorsi, 'false' per mancini.</param>
    public void SetHandedness(bool isRightHanded)
    {
        if (isRightHanded)
        {
            // Configurazione Destrorsa
            liveControllerTip = rightHandTip;
            controller = OVRInput.Controller.RTouch;
            simulatedBoneName = "RightHandIndexTip";
            toggleModeButton = OVRInput.RawButton.X; // Pulsante X del controller sinistro
        }
        else
        {
            // Configurazione Mancina
            liveControllerTip = leftHandTip;
            controller = OVRInput.Controller.LTouch;
            simulatedBoneName = "LeftHandIndexTip";
            toggleModeButton = OVRInput.RawButton.A; // Pulsante A del controller destro
        }

        isCurrentlyRightHanded = isRightHanded; // Sincronizza la variabile interna

        // Azzera la cache dell'osso per costringere lo script a cercare il nuovo dito (destro o sinistro)
        cachedSimulatedBone = null;

        Debug.Log("[FingerTrailTool] Mano aggiornata. Destrorso: " + isRightHanded);
    }
}
