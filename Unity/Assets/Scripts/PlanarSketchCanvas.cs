using System;
using System.Collections.Generic;
using UnityEngine;
using Oculus.Interaction;
using Oculus.Interaction.Input;
using UnityEngine.UI;

// A real raster drawing surface: only its texture is sent to the server.
public sealed class PlanarSketchCanvas : MonoBehaviour
{
    private const int Resolution = 1024;
    private static byte[] sessionDraft;
    private readonly List<byte[]> undo = new List<byte[]>();
    private SelectionMaskBuffer ink;
    private Texture2D texture;
    private RawImage surface;
    private bool drawing;
    private RayInteractor[] controllerRays;
    private RayInteractor strokeRay;
    private readonly Dictionary<RayInteractor, PlanarSketchCursor> cursors = new Dictionary<RayInteractor, PlanarSketchCursor>();
    private Vector2Int previous;
    public int radius = 5;
    public bool Erasing { get; private set; }
    public bool HasInk => ink != null && ink.SelectedCount > 0;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSession() { sessionDraft = null; }

    private void Awake()
    {
        surface = GetComponent<RawImage>();
        ink = new SelectionMaskBuffer(Resolution, Resolution);
        if (sessionDraft != null) ink.Union(sessionDraft);
        texture = new Texture2D(Resolution, Resolution, TextureFormat.RGBA32, false);
        texture.wrapMode = TextureWrapMode.Clamp;
        surface.texture = texture;
        surface.color = Color.white;
        RefreshRegion(0, 0, Resolution - 1, Resolution - 1);
    }

    private void Start() { controllerRays = FindObjectsOfType<RayInteractor>(true); }
    public void SetEraser(bool enabled) { EndStroke(); Erasing = enabled; }
    private void RememberUndo()
    {
        if (undo.Count == 10) undo.RemoveAt(0);
        undo.Add((byte[])ink.Pixels.Clone());
    }
    public void Undo()
    {
        EndStroke();
        if (undo.Count == 0) return;
        ink = new SelectionMaskBuffer(Resolution, Resolution);
        ink.Union(undo[undo.Count - 1]);
        undo.RemoveAt(undo.Count - 1);
        RefreshRegion(0, 0, Resolution - 1, Resolution - 1);
        SaveDraft();
    }
    public void Clear()
    {
        EndStroke();
        if (!HasInk) return;
        RememberUndo();
        ink = new SelectionMaskBuffer(Resolution, Resolution);
        RefreshRegion(0, 0, Resolution - 1, Resolution - 1);
        SaveDraft();
    }
    public byte[] ExportPng() { EndStroke(); return texture.EncodeToPNG(); }
    private void SaveDraft() { sessionDraft = (byte[])ink.Pixels.Clone(); }
    public void EndStroke()
    {
        if (drawing) SaveDraft();
        drawing = false;
        strokeRay = null;
    }
    private bool InputAllowed => !GenerationHistoryUI.BothGripsPressed && !RuntimePromptKeyboard.IsOpen;
    private void LateUpdate()
    {
        UpdateCursors();
        if (!InputAllowed) { EndStroke(); return; }
        if (controllerRays == null) return;
        foreach (RayInteractor ray in controllerRays)
        {
            if (drawing && ray != strokeRay) continue;
            if (!TriggerPressed(ray)) continue;
            if (!TryPixel(ray, out Vector2Int pixel))
            {
                previous = new Vector2Int(-1, -1);
                if (drawing) return;
                continue;
            }
            if (!drawing)
            {
                RememberUndo();
                drawing = true;
                strokeRay = ray;
                previous = pixel;
            }
            Paint(pixel);
            return;
        }
        EndStroke();
    }
    private bool TriggerPressed(RayInteractor ray)
    {
        if (!TryController(ray, out ControllerRef controller)) return false;
        bool left = controller.Handedness == Handedness.Left;
        return OVRInput.Get(left ? OVRInput.RawAxis1D.LIndexTrigger : OVRInput.RawAxis1D.RIndexTrigger) > 0.15f;
    }
    private bool TryController(RayInteractor ray, out ControllerRef controller)
    {
        controller = null;
        if (ray == null || !ray.isActiveAndEnabled) return false;
        controller = ray.GetComponentInParent<ControllerRef>();
        return controller != null && controller.IsConnected && controller.IsPoseValid;
    }
    private void UpdateCursors()
    {
        if (!InputAllowed || controllerRays == null)
        {
            foreach (var cursor in cursors.Values) cursor.gameObject.SetActive(false);
            return;
        }
        foreach (var ray in controllerRays)
        {
            if ((drawing && ray != strokeRay) || !TryController(ray, out _) || !TryPixel(ray, out Vector2Int pixel))
            {
                if (ray != null && cursors.TryGetValue(ray, out var hidden)) hidden.gameObject.SetActive(false);
                continue;
            }
            if (!cursors.TryGetValue(ray, out PlanarSketchCursor cursor))
            {
                var obj = new GameObject("SketchAim", typeof(RectTransform), typeof(CanvasRenderer));
                obj.transform.SetParent(surface.transform, false);
                cursor = obj.AddComponent<PlanarSketchCursor>();
                cursor.raycastTarget = false;
                cursor.rectTransform.anchorMin = cursor.rectTransform.anchorMax = Vector2.zero;
                cursors.Add(ray, cursor);
            }
            Rect rect = surface.rectTransform.rect;
            cursor.rectTransform.anchoredPosition = new Vector2(
                (pixel.x + 0.5f) * rect.width / Resolution,
                (pixel.y + 0.5f) * rect.height / Resolution);
            float brushRadius = (Erasing ? radius * 3 : radius) * rect.width / Resolution;
            cursor.SetBrushRadius(brushRadius);
            cursor.rectTransform.sizeDelta = Vector2.one * (brushRadius * 2 + 4);
            cursor.transform.SetAsLastSibling();
            cursor.color = Erasing ? new Color(1f, 0.45f, 0.08f) : new Color(0f, 0.8f, 1f);
            cursor.gameObject.SetActive(true);
        }
    }
    private bool TryPixel(RayInteractor ray, out Vector2Int pixel)
    {
        pixel = default;
        var plane = new Plane(surface.rectTransform.forward, surface.rectTransform.position);
        var pointerRay = new Ray(ray.Origin, ray.Forward);
        if (!plane.Raycast(pointerRay, out float distance) || distance > ray.MaxRayLength) return false;
        Vector2 local = surface.rectTransform.InverseTransformPoint(pointerRay.GetPoint(distance));
        Rect rect = surface.rectTransform.rect;
        if (!rect.Contains(local)) return false;
        pixel = new Vector2Int(
            Mathf.Clamp(Mathf.FloorToInt((local.x - rect.xMin) / rect.width * Resolution), 0, Resolution - 1),
            Mathf.Clamp(Mathf.FloorToInt((local.y - rect.yMin) / rect.height * Resolution), 0, Resolution - 1));
        return true;
    }
    private void Paint(Vector2Int pixel)
    {
        Vector2Int start = previous.x < 0 ? pixel : previous;
        int size = Erasing ? radius * 3 : radius;
        ink.Stroke(start.x, start.y, pixel.x, pixel.y, size, Erasing);
        RefreshRegion(Math.Min(start.x, pixel.x) - size, Math.Min(start.y, pixel.y) - size,
            Math.Max(start.x, pixel.x) + size, Math.Max(start.y, pixel.y) + size);
        previous = pixel;
    }
    private void RefreshRegion(int left, int bottom, int right, int top)
    {
        left = Mathf.Max(0, left); bottom = Mathf.Max(0, bottom);
        right = Mathf.Min(Resolution - 1, right); top = Mathf.Min(Resolution - 1, top);
        int width = right - left + 1, height = top - bottom + 1;
        var colors = new Color32[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            byte value = (byte)(255 - ink.Pixels[(bottom + y) * Resolution + left + x]);
            colors[y * width + x] = new Color32(value, value, value, 255);
        }
        texture.SetPixels32(left, bottom, width, height, colors);
        texture.Apply(false);
    }
    private void OnDisable()
    {
        EndStroke();
        foreach (var cursor in cursors.Values) cursor.gameObject.SetActive(false);
    }
    private void OnDestroy() { if (texture != null) Destroy(texture); }
}

// UI-only geometry: the aim marker never becomes part of the exported PNG.
public sealed class PlanarSketchCursor : MaskableGraphic
{
    private float brushRadius;
    public void SetBrushRadius(float value)
    {
        if (Mathf.Approximately(brushRadius, value)) return;
        brushRadius = value;
        SetVerticesDirty();
    }
    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        // The outer edge matches the brush footprint; outlines extend inward.
        float thickness = Mathf.Min(1.4f, brushRadius);
        Ring(mesh, brushRadius - thickness * 0.5f, thickness, Color.black);
        float inset = thickness * 0.25f;
        Ring(mesh, brushRadius - thickness * 0.5f, thickness - inset * 2, color);
    }
    private static void Ring(VertexHelper mesh, float radius, float thickness, Color tint)
    {
        const int segments = 48;
        int start = mesh.currentVertCount;
        for (int i = 0; i <= segments; i++)
        {
            float angle = i * Mathf.PI * 2 / segments;
            Vector3 direction = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
            mesh.AddVert(direction * (radius + thickness * 0.5f), tint, Vector2.zero);
            mesh.AddVert(direction * Mathf.Max(0, radius - thickness * 0.5f), tint, Vector2.zero);
            if (i == segments) continue;
            int n = start + i * 2;
            mesh.AddTriangle(n, n + 1, n + 2);
            mesh.AddTriangle(n + 1, n + 3, n + 2);
        }
    }
}
