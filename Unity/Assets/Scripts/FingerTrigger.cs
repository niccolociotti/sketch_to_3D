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
    public float snapDistance = 0.015f;
    private bool isStraightLineMode => ActiveTool == DrawingTool.Retta;
    private Vector3 shapeOrigin, shapeRight, shapeUp;
    private Vector3 shapeSizingRight, shapeSizingUp;
    private Quaternion shapeControllerStart;
    private Quaternion shapeRotationFrame;
    private Transform shapeController;
    private GameObject snapMarker;
    private Material snapMaterial;
    private bool waitForTriggerRelease;
    private LineRenderer snappedLine, highlightedLine;
    private Color highlightedStartColor, highlightedEndColor;
    private bool eraseWasHeld;
    public bool AlignmentGuidesEnabled { get; private set; }
    public enum GuidePlane { XY, XZ, YZ }
    public GuidePlane AlignmentPlane { get; private set; }
    private GameObject guidesRoot;
    private TMPro.TextMeshPro guideLabel;
    private Material guideMaterial;
    private Material planeMaterial;
    private LineRenderer figureGuide;
    private Quaternion figureAlignmentTarget;
    private bool figureAligned;
    private readonly LineRenderer[] coordinateSources = new LineRenderer[3];
    private readonly Vector3[] coordinateReferences = new Vector3[3];
    private readonly bool[] coordinateAligned = new bool[3];
    private LineRenderer[,] coordinateDashes;
    private Material coordinateMaterial;
    private const float CoordinateTolerance = 0.015f;
    private GameObject axisGuideRoot;
    private string referenceRelation = "";
    private const float AlignmentAngle = 5f;
    private const float CurvedShapeAlignmentAngle = 8f;
    private const float CurvedShapeReleaseAngle = 12f;
    private sealed class FigureData {
        public LineRenderer line;
        public DrawingTool tool;
        public Vector3 origin, centre, right, up;
        public float width, height;
    }
    private readonly Dictionary<LineRenderer, FigureData> figures = new Dictionary<LineRenderer, FigureData>();
    private FigureData figureReference;
    private float figureWidth, figureHeight;
    private bool equalWidth, equalHeight, centreAligned;
    private GameObject figureReferenceVisuals;
    private LineRenderer referenceCentreCross, referenceNormalGuide, matchingSizeOutline;
    private Material referenceFigureMaterial;

    private FigureData FindFigureReference(Vector3 pointer)
    {
        FigureData bestFigure = null;
        float best = 0.08f;
        foreach (var entry in figures) {
            FigureData figure = entry.Value;
            if (figure.line == null || figure.tool != ActiveTool) continue;
            Vector3 anchor = ActiveTool == DrawingTool.Cerchio || ActiveTool == DrawingTool.Ellisse ? figure.centre : figure.origin;
            Vector3 normal = Vector3.Cross(figure.right, figure.up).normalized;
            Vector3 delta = pointer - anchor;
            if (delta.magnitude > 1.5f) continue;
            float distance = Vector3.ProjectOnPlane(delta, normal).magnitude;
            // Also allow a nearby contour to identify a parallel, laterally shifted copy.
            for (int i = 1; i < figure.line.positionCount; i++) {
                Vector3 a = figure.line.GetPosition(i - 1), segment = figure.line.GetPosition(i) - a;
                float t = segment.sqrMagnitude > 1e-10f ? Mathf.Clamp01(Vector3.Dot(pointer - a, segment) / segment.sqrMagnitude) : 0;
                distance = Mathf.Min(distance, Vector3.Distance(pointer, a + segment * t));
            }
            if (distance >= best) continue;
            best = distance; bestFigure = figure;
        }
        return bestFigure;
    }

    private float MatchFigureSize(float value, float reference, ref bool matched)
    {
        float tolerance = Mathf.Max(0.01f, reference * 0.04f);
        matched = Mathf.Abs(value - reference) <= tolerance * (matched ? 1.5f : 1f);
        return matched ? reference : value;
    }

    private void UpdateFigureReferenceVisuals(Vector3 pointer, bool creating)
    {
        if (!AlignmentGuidesEnabled || !GenerationHistoryUI.IsSpatialMeshMode || ActiveTool < DrawingTool.Quadrato || figureReference == null || figureReference.line == null) return;
        if (figureReferenceVisuals == null) {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            if (shader == null) return;
            referenceFigureMaterial = new Material(shader);
            referenceFigureMaterial.color = new Color(0.2f, 0.85f, 1f);
            figureReferenceVisuals = new GameObject("FigureMatchingGuides");
            LineRenderer MakeLine(string name) {
                var line = new GameObject(name).AddComponent<LineRenderer>();
                line.transform.SetParent(figureReferenceVisuals.transform, false);
                line.sharedMaterial = referenceFigureMaterial;
                line.useWorldSpace = true;
                line.startWidth = line.endWidth = 0.0015f;
                return line;
            }
            referenceCentreCross = MakeLine("ReferenceCentre");
            referenceNormalGuide = MakeLine("CentreAlignment");
            matchingSizeOutline = MakeLine("MatchingDimensions");
        }
        figureReferenceVisuals.SetActive(true);
        FigureData f = figureReference;
        Vector3 normal = Vector3.Cross(f.right, f.up).normalized;
        Vector3 c = f.centre;
        referenceCentreCross.positionCount = 5;
        referenceCentreCross.SetPositions(new[] { c - f.right * 0.012f, c + f.right * 0.012f, c, c - f.up * 0.012f, c + f.up * 0.012f });
        referenceNormalGuide.positionCount = 2;
        float distance = Vector3.Dot(pointer - c, normal);
        referenceNormalGuide.SetPosition(0, c + normal * Mathf.Min(-0.1f, distance - 0.1f));
        referenceNormalGuide.SetPosition(1, c + normal * Mathf.Max(0.15f, distance + 0.1f));
        referenceFigureMaterial.color = creating && equalWidth && equalHeight && figureAligned ? Color.green : new Color(0.2f, 0.85f, 1f);
        matchingSizeOutline.gameObject.SetActive(creating);
        if (!creating) return;
        bool curved = ActiveTool == DrawingTool.Cerchio || ActiveTool == DrawingTool.Ellisse;
        Vector3 centre = curved ? shapeOrigin : shapeOrigin + shapeRight * figureWidth * 0.5f + shapeUp * figureHeight * 0.5f;
        if (curved) {
            matchingSizeOutline.positionCount = 65;
            for (int i = 0; i <= 64; i++) {
                float angle = 2f * Mathf.PI * i / 64;
                matchingSizeOutline.SetPosition(i, centre + shapeRight * (Mathf.Cos(angle) * f.width * 0.5f) + shapeUp * (Mathf.Sin(angle) * f.height * 0.5f));
            }
        } else {
            matchingSizeOutline.positionCount = 5;
            Vector3 r = shapeRight * f.width * 0.5f, u = shapeUp * f.height * 0.5f;
            matchingSizeOutline.SetPositions(new[] { centre-r-u, centre+r-u, centre+r+u, centre-r+u, centre-r-u });
        }
    }

    public void SetAlignmentGuides(bool enabled)
    {
        FinishStroke();
        AlignmentGuidesEnabled = enabled;
        waitForTriggerRelease = true;
    }
    public void CycleAlignmentPlane()
    {
        FinishStroke();
        AlignmentPlane = (GuidePlane)(((int)AlignmentPlane + 1) % 3);
        waitForTriggerRelease = true;
    }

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
        if (figureReferenceVisuals != null) figureReferenceVisuals.SetActive(false);
        // The visible SDK sphere and the drawing must share exactly the same tracked pose.
        Transform drawingPointer = QuestCanvasRay.TryGetControllerPointer(isCurrentlyRightHanded, out Transform pointer)
            ? pointer : liveControllerTip;
        if (drawingPointer != null && drawingPointer.gameObject.activeInHierarchy)
            transform.position = drawingPointer.position;
        if (QuestCanvasRay.IsPointingAtUI || GenerationHistoryUI.IsSelectingMode || SpatialSketchMeshClient.MeshInteractionEnabled || SpatialSketchMeshClient.IsGenerating || GenerationHistoryUI.BothGripsPressed || GenerationHistoryUI.IsPlanarSketching || GenerationHistoryUI.IsImageEditing || RuntimePromptKeyboard.IsOpen)
        {
            FinishStroke();
            HighlightSnapLine(null);
            eraseWasHeld = OVRInput.Get(eraserButton, controller);
            ShowSnapMarker(false, Vector3.zero);
            waitForTriggerRelease = true;
            return;
        }
        Vector3 currentPos = transform.position;
        bool hasValidData = false;

        // --- 1. LOGICA DI POSIZIONAMENTO ---
        if (drawingPointer != null && drawingPointer.gameObject.activeInHierarchy)
        {
            currentPos = drawingPointer.position;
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
        bool assisted = !GenerationHistoryUI.IsPlanarSketching && !GenerationHistoryUI.IsImageEditing;
        bool figureGuides = AlignmentGuidesEnabled && GenerationHistoryUI.IsSpatialMeshMode && ActiveTool >= DrawingTool.Quadrato;
        if (!wasDrawing) figureReference = figureGuides ? FindFigureReference(currentPos) : null;
        Vector3 target = currentPos;
        snappedLine = null;
        bool snapped = assisted && SnapEnabled && TrySnap(currentPos, out target);
        // The freehand stroke only snaps at its ends; its interior remains freely drawn.
        if (!snapped) target = currentPos;
        centreAligned = false;
        if (figureGuides && !wasDrawing && !isErasing && figureReference != null) {
            Vector3 anchor = ActiveTool == DrawingTool.Cerchio || ActiveTool == DrawingTool.Ellisse ? figureReference.centre : figureReference.origin;
            Vector3 normal = Vector3.Cross(figureReference.right, figureReference.up).normalized;
            Vector3 projected = anchor + normal * Vector3.Dot(currentPos - anchor, normal);
            if (Vector3.Distance(projected, currentPos) <= snapDistance) {
                target = projected; centreAligned = true; snapped = true;
            }
        }
        ShowSnapMarker(snapped && hasValidData && !isErasing, target);
        HighlightSnapLine(snapped && !isDrawing ? snappedLine : null);

        if (hasValidData)
        {
            if (isErasing)
            {
                FinishStroke();
                if (assisted && SnapEnabled) {
                    // One press deletes exactly the snapped element, not every nearby stroke.
                    if (!eraseWasHeld && snappedLine != null) {
                        LineRenderer erase = snappedLine;
                        HighlightSnapLine(null);
                        allLines.Remove(erase);
                        figures.Remove(erase);
                        Destroy(erase.gameObject);
                        snappedLine = null;
                    }
                } else EraseLines(currentPos);
            }
            else
            {
                if (isDrawing && !wasDrawing)
                {
                    shapeOrigin = target;
                    freehandStartOffset = target - currentPos;
                    previousRawPoint = currentPos;
                    freehandTravel = 0f;
                    Transform orientation = drawingPointer != null ? drawingPointer : transform;
                    shapeRight = orientation.right;
                    shapeUp = orientation.up;
                    if (AlignmentGuidesEnabled && GenerationHistoryUI.IsSpatialMeshMode && ActiveTool >= DrawingTool.Quadrato) {
                        shapeRight = AlignmentPlane == GuidePlane.YZ ? Vector3.forward : Vector3.right;
                        shapeUp = AlignmentPlane == GuidePlane.XZ ? Vector3.forward : Vector3.up;
                    }
                    if (figureGuides && figureReference != null) { shapeRight = figureReference.right; shapeUp = figureReference.up; }
                    equalWidth = equalHeight = false;
                    shapeSizingRight = shapeRight;
                    shapeSizingUp = shapeUp;
                    shapeController = orientation;
                    shapeControllerStart = orientation.rotation;
                    shapeRotationFrame = Quaternion.LookRotation(Vector3.Cross(shapeRight, shapeUp), shapeUp);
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

        eraseWasHeld = isErasing;
        if (!isErasing)
        {
            wasDrawing = isDrawing;
        }
        UpdateAlignmentVisuals();
        if (!isErasing) UpdateFigureReferenceVisuals(currentPos, wasDrawing && currentLine != null);
    }

    private void StartNewLine(Vector3 startPoint)
    {
        figureAligned = false;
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
        for (int axis = 0; axis < 3; axis++) coordinateAligned[axis] = false;
        if (AlignmentGuidesEnabled && GenerationHistoryUI.IsSpatialMeshMode && ActiveTool == DrawingTool.Retta) {
            Vector3 delta = newPoint - shapeOrigin;
            referenceRelation = "";
            int constrainedAxis = -1;
            if (delta.sqrMagnitude > 0.000001f) {
                Vector3 axis = NearestGuideAxis(delta);
                // Direct point/contour snap takes priority over the global direction guide.
                if (snappedLine == null && Vector3.Angle(delta, axis) <= AlignmentAngle) {
                    newPoint = shapeOrigin + axis * Vector3.Dot(delta, axis);
                    constrainedAxis = Mathf.Abs(axis.x) > 0.5f ? 0 : Mathf.Abs(axis.y) > 0.5f ? 1 : 2;
                    referenceRelation = "Asse " + "XYZ"[constrainedAxis];
                }
            }
            if (snappedLine == null && delta.magnitude > CoordinateTolerance * 2f)
                newPoint = AlignEndpointCoordinates(newPoint, constrainedAxis);
        }

        if (ActiveTool >= DrawingTool.Quadrato && GenerationHistoryUI.IsSpatialMeshMode)
        {
            Vector3 delta = newPoint - shapeOrigin;
            float x = Vector3.Dot(delta, shapeSizingRight), y = Vector3.Dot(delta, shapeSizingUp);
            if (shapeController != null) {
                Quaternion rotation = shapeController.rotation * Quaternion.Inverse(shapeControllerStart);
                Quaternion frame = rotation * shapeRotationFrame;
                bool curvedShape = ActiveTool == DrawingTool.Cerchio || ActiveTool == DrawingTool.Ellisse;
                bool previouslyAligned = figureAligned;
                bool keepAlignment = curvedShape && AlignmentGuidesEnabled && figureAligned &&
                    ShapeAlignmentError(frame, figureAlignmentTarget) <= CurvedShapeReleaseAngle;
                figureAligned = false;
                if (AlignmentGuidesEnabled) {
                    if (keepAlignment) figureAligned = true;
                    else {
                        figureAlignmentTarget = figureReference != null && figureReference.line != null
                            ? Quaternion.LookRotation(Vector3.Cross(figureReference.right, figureReference.up), figureReference.up)
                            : NearestAlignedFrame(frame);
                        figureAligned = ShapeAlignmentError(frame, figureAlignmentTarget) <=
                            (curvedShape ? CurvedShapeAlignmentAngle : AlignmentAngle);
                    }
                    if (figureAligned && curvedShape && !previouslyAligned) {
                        // Rebase wrist rotation at the successful alignment. Size still uses
                        // the original sizing plane, so recentering does not resize the shape.
                        shapeRotationFrame = figureAlignmentTarget;
                        shapeControllerStart = shapeController.rotation;
                    }
                    if (figureAligned) frame = figureAlignmentTarget;
                }
                shapeRight = frame * Vector3.right;
                shapeUp = frame * Vector3.up;

            }
            if (ActiveTool == DrawingTool.Quadrato) {
                float side = Mathf.Max(Mathf.Abs(x), Mathf.Abs(y));
                x = (x < 0 ? -1 : 1) * side; y = (y < 0 ? -1 : 1) * side;
            }
            if (AlignmentGuidesEnabled && figureReference != null && figureReference.line != null && ActiveTool <= DrawingTool.Rettangolo) {
                x = Mathf.Sign(x == 0 ? 1 : x) * MatchFigureSize(Mathf.Abs(x), figureReference.width, ref equalWidth);
                y = Mathf.Sign(y == 0 ? 1 : y) * MatchFigureSize(Mathf.Abs(y), figureReference.height, ref equalHeight);
            }
            figureWidth = x; figureHeight = y;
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
                if (AlignmentGuidesEnabled && figureReference != null && figureReference.line != null) {
                    rx = MatchFigureSize(rx, figureReference.width * 0.5f, ref equalWidth);
                    if (ActiveTool == DrawingTool.Cerchio) { ry = rx; equalHeight = equalWidth; }
                    else ry = MatchFigureSize(ry, figureReference.height * 0.5f, ref equalHeight);
                }
                figureWidth = rx * 2f; figureHeight = ry * 2f;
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
            float spacing = SnapEnabled ? Mathf.Min(minVertexDistance, 0.0025f) : minVertexDistance;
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
                    figures.Remove(lineToCheck);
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
        referenceRelation = "";
        for (int axis = 0; axis < 3; axis++) {
            coordinateSources[axis] = null;
            coordinateAligned[axis] = false;
        }
        if (guidesRoot != null) guidesRoot.SetActive(false);
        if (guideLabel != null) guideLabel.gameObject.SetActive(false);
        if (currentLine != null) {
            bool distinct = false;
            for (int i = 1; i < currentLine.positionCount; i++)
                if ((currentLine.GetPosition(i) - currentLine.GetPosition(0)).sqrMagnitude > 0.000001f) { distinct = true; break; }
            if (!distinct) {
                allLines.Remove(currentLine);
                Destroy(currentLine.gameObject);
            } else if (ActiveTool >= DrawingTool.Quadrato && GenerationHistoryUI.IsSpatialMeshMode &&
                Mathf.Abs(figureWidth) > 0.001f && Mathf.Abs(figureHeight) > 0.001f) {
                bool curved = ActiveTool == DrawingTool.Cerchio || ActiveTool == DrawingTool.Ellisse;
                figures[currentLine] = new FigureData {
                    line = currentLine, tool = ActiveTool, origin = shapeOrigin,
                    centre = curved ? shapeOrigin : shapeOrigin + shapeRight * figureWidth * 0.5f + shapeUp * figureHeight * 0.5f,
                    right = shapeRight, up = shapeUp, width = Mathf.Abs(figureWidth), height = Mathf.Abs(figureHeight)
                };
            }
        }
        wasDrawing = false;
        currentLine = null;
        points.Clear();
    }

    private Vector3 AlignEndpointCoordinates(Vector3 endpoint, int constrainedAxis)
    {
        Vector3 start = shapeOrigin;
        for (int axis = 0; axis < 3; axis++) {
            if (constrainedAxis >= 0 && constrainedAxis != axis) { coordinateSources[axis] = null; continue; }
            // A wider release threshold avoids flickering while holding an alignment.
            if (coordinateSources[axis] != null &&
                Mathf.Abs(endpoint[axis] - coordinateReferences[axis][axis]) <= CoordinateTolerance * 1.5f) {
                endpoint[axis] = coordinateReferences[axis][axis];
                coordinateAligned[axis] = true;
                continue;
            }
            coordinateSources[axis] = null;
            float best = CoordinateTolerance;
            float bestReferenceDistance = float.PositiveInfinity;
            Vector3 raw = endpoint;
            foreach (LineRenderer line in allLines) {
                if (line == null || line == currentLine || line.positionCount < 2) continue;
                for (int i = 0; i < line.positionCount; i++) {
                    // Use corners and endpoints, not every sample of a freehand curve.
                    if (line.positionCount > 5 && i != 0 && i != line.positionCount - 1) continue;
                    Vector3 worldReference = line.GetPosition(i);
                    Vector3 reference = worldReference;
                    if (Mathf.Abs(reference[axis] - start[axis]) <= CoordinateTolerance * 2f) continue;
                    float error = Mathf.Abs(raw[axis] - reference[axis]);
                    float referenceDistance = (raw - reference).sqrMagnitude;
                    if (error > best || (Mathf.Abs(error - best) < 0.00001f && referenceDistance >= bestReferenceDistance)) continue;
                    best = error; bestReferenceDistance = referenceDistance;
                    coordinateSources[axis] = line;
                    coordinateReferences[axis] = worldReference;
                }
            }
            if (coordinateSources[axis] != null) {
                endpoint[axis] = coordinateReferences[axis][axis];
                coordinateAligned[axis] = true;
            }
        }
        return endpoint;
    }

    private static Vector3 NearestGuideAxis(Vector3 delta)
    {
        Vector3 absolute = new Vector3(Mathf.Abs(delta.x), Mathf.Abs(delta.y), Mathf.Abs(delta.z));
        if (absolute.x >= absolute.y && absolute.x >= absolute.z) return delta.x < 0 ? Vector3.left : Vector3.right;
        if (absolute.y >= absolute.z) return delta.y < 0 ? Vector3.down : Vector3.up;
        return delta.z < 0 ? Vector3.back : Vector3.forward;
    }

    private float ShapeAlignmentError(Quaternion frame, Quaternion target)
    {
        // A circle has no preferred rotation inside its plane.
        return ActiveTool == DrawingTool.Cerchio
            ? Vector3.Angle(frame * Vector3.forward, target * Vector3.forward)
            : Quaternion.Angle(frame, target);
    }

    private static Quaternion NearestAlignedFrame(Quaternion frame)
    {
        Vector3[] axes = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        Quaternion nearest = Quaternion.identity;
        float best = float.PositiveInfinity;
        foreach (Vector3 right in axes) foreach (Vector3 up in axes) {
            if (Mathf.Abs(Vector3.Dot(right, up)) > 0.01f) continue;
            Quaternion candidate = Quaternion.LookRotation(Vector3.Cross(right, up), up);
            float angle = Quaternion.Angle(frame, candidate);
            if (angle < best) { best = angle; nearest = candidate; }
        }
        return nearest;
    }

    private void UpdateAlignmentVisuals()
    {
        bool creating = wasDrawing && currentLine != null;
        bool visible = AlignmentGuidesEnabled && GenerationHistoryUI.IsSpatialMeshMode &&
            ActiveTool != DrawingTool.Libero && (creating || ActiveTool >= DrawingTool.Quadrato);
        if (!visible) {
            if (guidesRoot != null) guidesRoot.SetActive(false);
            if (guideLabel != null) guideLabel.gameObject.SetActive(false);
            return;
        }
        if (guidesRoot == null) {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            if (shader == null) return;
            guidesRoot = new GameObject("DrawingAlignmentGuides");
            axisGuideRoot = new GameObject("ReferenceDirections");
            axisGuideRoot.transform.SetParent(guidesRoot.transform, false);
            guideMaterial = new Material(shader);
            guideMaterial.color = Color.white;
            Vector3[] axes = { Vector3.right, Vector3.up, Vector3.forward };
            Color[] colors = { new Color(1f, 0.4f, 0.4f), new Color(0.4f, 1f, 0.4f), new Color(0.4f, 0.7f, 1f) };
            for (int a = 0; a < 3; a++) for (int i = -10; i < 10; i++) {
                var dash = new GameObject("GuideDash").AddComponent<LineRenderer>();
                dash.transform.SetParent(axisGuideRoot.transform, false);
                dash.useWorldSpace = false;
                dash.sharedMaterial = guideMaterial;
                dash.positionCount = 2;
                dash.startWidth = dash.endWidth = 0.0012f;
                dash.startColor = dash.endColor = colors[a];
                dash.SetPosition(0, axes[a] * (i * 0.04f));
                dash.SetPosition(1, axes[a] * (i * 0.04f + 0.022f));
            }
            guideLabel = new GameObject("DrawingAngleLabel").AddComponent<TMPro.TextMeshPro>();
            guideLabel.fontSize = 1.4f;
            guideLabel.transform.localScale = Vector3.one * 0.05f;
            guideLabel.rectTransform.sizeDelta = new Vector2(3.8f, 0.4f);
            guideLabel.textWrappingMode = TMPro.TextWrappingModes.NoWrap;
            guideLabel.alignment = TMPro.TextAlignmentOptions.Center;
            guideLabel.color = Color.white;
            planeMaterial = new Material(shader);
            planeMaterial.color = new Color(0.3f, 0.8f, 1f);
            figureGuide = new GameObject("AlignedFigureOutline").AddComponent<LineRenderer>();
            figureGuide.transform.SetParent(guidesRoot.transform, false);
            figureGuide.sharedMaterial = planeMaterial;
            figureGuide.useWorldSpace = true;
            figureGuide.startWidth = figureGuide.endWidth = 0.0015f;
            coordinateMaterial = new Material(shader);
            coordinateMaterial.color = new Color(0.3f, 1f, 0.6f);
            coordinateDashes = new LineRenderer[3, 24];
            for (int axis = 0; axis < 3; axis++) for (int i = 0; i < 24; i++) {
                var dash = new GameObject("CoordinateAlignmentDash").AddComponent<LineRenderer>();
                dash.transform.SetParent(guidesRoot.transform, false);
                dash.sharedMaterial = coordinateMaterial;
                dash.useWorldSpace = true;
                dash.positionCount = 2;
                dash.startWidth = dash.endWidth = 0.0012f;
                dash.enabled = false;
                coordinateDashes[axis, i] = dash;
            }
        }
        guidesRoot.SetActive(true);
        guidesRoot.transform.position = creating ? shapeOrigin : transform.position;
        axisGuideRoot.SetActive(true);
        axisGuideRoot.transform.rotation = Quaternion.identity;
        bool isFigure = ActiveTool >= DrawingTool.Quadrato;
        figureGuide.gameObject.SetActive(isFigure && creating);
        if (isFigure) {
            Vector3 right = AlignmentPlane == GuidePlane.YZ ? Vector3.forward : Vector3.right;
            Vector3 up = AlignmentPlane == GuidePlane.XZ ? Vector3.forward : Vector3.up;
            // The reference stays aligned to the world rather than following wrist tilt.
            Quaternion reference = creating ? figureAlignmentTarget : Quaternion.LookRotation(Vector3.Cross(right, up), up);
            planeMaterial.color = creating && figureAligned ? Color.green : new Color(0.3f, 0.8f, 1f);
            if (creating) {
                figureGuide.positionCount = points.Count;
                for (int i = 0; i < points.Count; i++) {
                    Vector3 offset = points[i] - shapeOrigin;
                    float x = Vector3.Dot(offset, shapeRight), y = Vector3.Dot(offset, shapeUp);
                    figureGuide.SetPosition(i, shapeOrigin + reference * new Vector3(x, y, 0));
                }
            }
        }
        guideLabel.gameObject.SetActive(creating);
        for (int axis = 0; axis < 3; axis++) for (int i = 0; i < 24; i++) coordinateDashes[axis, i].enabled = false;
        if (!creating) return;
        Vector3 end = currentLine.GetPosition(currentLine.positionCount - 1);
        if (ActiveTool == DrawingTool.Retta) {
            string alignedCoordinates = "";
            for (int axis = 0; axis < 3; axis++) {
                if (!coordinateAligned[axis]) continue;
                alignedCoordinates += (axis + 1).ToString();
                Vector3 reference = coordinateReferences[axis];
                float length = Vector3.Distance(reference, end);
                int count = Mathf.Clamp(Mathf.CeilToInt(length / 0.04f), 1, 24);
                for (int i = 0; i < count; i++) {
                    var dash = coordinateDashes[axis, i];
                    dash.enabled = true;
                    dash.SetPosition(0, Vector3.Lerp(reference, end, (float)i / count));
                    dash.SetPosition(1, Vector3.Lerp(reference, end, (i + 0.55f) / count));
                }
            }
            Vector3 delta = end - shapeOrigin;
            float angle = Mathf.Atan2(Mathf.Abs(delta.y), new Vector2(delta.x, delta.z).magnitude) * Mathf.Rad2Deg;
            guideLabel.text = $"{angle:0.0}\u00B0  |  {delta.magnitude * 100f:0.0} cm";
            if (referenceRelation.Length > 0) guideLabel.text = referenceRelation + "  |  " + guideLabel.text;
            if (alignedCoordinates.Length > 0) guideLabel.text += "  |  allineato";
        } else {
            Vector3 angles = Quaternion.LookRotation(Vector3.Cross(shapeRight, shapeUp), shapeUp).eulerAngles;
            guideLabel.text = $"X: {Mathf.DeltaAngle(0, angles.x):0}\u00B0  Y: {Mathf.DeltaAngle(0, angles.y):0}\u00B0  Z: {Mathf.DeltaAngle(0, angles.z):0}\u00B0";
            if (figureReference != null && equalWidth && equalHeight) guideLabel.text += " | stessa misura";
        }
        Bounds drawingBounds = new Bounds(currentLine.GetPosition(0), Vector3.zero);
        for (int i = 1; i < currentLine.positionCount; i++) drawingBounds.Encapsulate(currentLine.GetPosition(i));
        guideLabel.transform.position = new Vector3(drawingBounds.center.x, drawingBounds.max.y + 0.025f, drawingBounds.center.z);
        Camera viewer = Camera.main;
        if (viewer != null) guideLabel.transform.rotation = viewer.transform.rotation;
    }

    private bool TrySnap(Vector3 position, out Vector3 result)
    {
        snappedLine = null;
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
                if (distance <= best) { best = distance; result = vertex; found = true; snappedLine = line; }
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
                if (distance <= best) { best = distance; result = candidate; found = true; snappedLine = line; }
            }
        }
        return found;
    }

    private void HighlightSnapLine(LineRenderer line)
    {
        if (highlightedLine == line) return;
        if (highlightedLine != null) {
            highlightedLine.startColor = highlightedStartColor;
            highlightedLine.endColor = highlightedEndColor;
        }
        highlightedLine = line;
        if (line == null) return;
        highlightedStartColor = line.startColor;
        highlightedEndColor = line.endColor;
        line.startColor = line.endColor = Color.yellow;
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

    private void OnDisable() { FinishStroke(); HighlightSnapLine(null); ShowSnapMarker(false, Vector3.zero); }
    private void OnDestroy() {
        ClearDrawing();
        if (guidesRoot != null) Destroy(guidesRoot);
        if (guideLabel != null) Destroy(guideLabel.gameObject);
        if (guideMaterial != null) Destroy(guideMaterial);
        if (planeMaterial != null) Destroy(planeMaterial);
        if (coordinateMaterial != null) Destroy(coordinateMaterial);
        if (figureReferenceVisuals != null) Destroy(figureReferenceVisuals);
        if (referenceFigureMaterial != null) Destroy(referenceFigureMaterial);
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
        FinishStroke();
        HighlightSnapLine(null);
        snappedLine = null;
        foreach (LineRenderer l in allLines)
        {
            if (l != null) Destroy(l.gameObject);
        }
        allLines.Clear();
        figures.Clear(); figureReference = null;
        if (figureReferenceVisuals != null) figureReferenceVisuals.SetActive(false);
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
