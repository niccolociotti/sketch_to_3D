using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Input;
using UnityEngine;
using UnityEngine.UI;

// Lives on the image, so hiding a tab stops input without stopping server requests.
public sealed class MaskBrushController : MonoBehaviour
{
    public GeneratedImageEditor editor;
    private RayInteractor[] rays;
    private RayInteractor owner;
    private Vector2Int previous;
    private Texture previousTexture;
    private GeneratedImageEditor.SelectionTool previousTool;
    private readonly Dictionary<RayInteractor, PlanarSketchCursor> cursors = new Dictionary<RayInteractor, PlanarSketchCursor>();
    private void Start() { rays = FindObjectsOfType<RayInteractor>(true); }
    private void StopStroke() { owner = null; previous = new Vector2Int(-1, -1); }
    private void LateUpdate()
    {
        if (editor == null || !editor.CanPaintWithController || RuntimePromptKeyboard.IsOpen || GenerationHistoryUI.BothGripsPressed)
        {
            StopStroke(); HideCursors(); return;
        }
        if (previousTexture != editor.image.texture || previousTool != editor.Tool)
        {
            StopStroke(); previousTexture = editor.image.texture; previousTool = editor.Tool;
        }
        if (rays == null) return;
        bool painted = false;
        foreach (var ray in rays)
        {
            bool valid = ray != null && ray.isActiveAndEnabled;
            var controller = valid ? ray.GetComponentInParent<ControllerRef>() : null;
            valid = controller != null && controller.IsConnected && controller.IsPoseValid;
            Vector2Int pixel = default;
            bool hits = valid && TryPixel(ray, out pixel);
            if (hits && (owner == null || owner == ray)) ShowCursor(ray, pixel);
            else if (ray != null && cursors.TryGetValue(ray, out var hidden)) hidden.gameObject.SetActive(false);
            if (!valid) { if (owner == ray) StopStroke(); continue; }
            if ((owner != null && owner != ray) || painted) continue;
            bool left = controller.Handedness == Handedness.Left;
            bool pressed = OVRInput.Get(left ? OVRInput.RawAxis1D.LIndexTrigger : OVRInput.RawAxis1D.RIndexTrigger) > 0.15f;
            if (!pressed) { if (owner == ray) StopStroke(); continue; }
            if (!hits) { if (owner == ray) previous = new Vector2Int(-1, -1); continue; }
            if (owner == null) { owner = ray; previous = pixel; }
            editor.PaintControllerStroke(previous.x < 0 ? pixel : previous, pixel);
            previous = pixel;
            painted = true;
        }
    }
    private bool TryPixel(RayInteractor ray, out Vector2Int pixel)
    {
        pixel = default;
        var rectTransform = editor.image.rectTransform;
        var plane = new Plane(rectTransform.forward, rectTransform.position);
        var pointer = new Ray(ray.Origin, ray.Forward);
        if (!plane.Raycast(pointer, out float distance) || distance > ray.MaxRayLength) return false;
        Vector2 local = rectTransform.InverseTransformPoint(pointer.GetPoint(distance));
        Rect rect = rectTransform.rect;
        if (!rect.Contains(local)) return false;
        Texture texture = editor.image.texture;
        pixel = new Vector2Int(
            Mathf.Clamp(Mathf.FloorToInt((local.x - rect.xMin) / rect.width * texture.width), 0, texture.width - 1),
            Mathf.Clamp(Mathf.FloorToInt((local.y - rect.yMin) / rect.height * texture.height), 0, texture.height - 1));
        return true;
    }
    private void ShowCursor(RayInteractor ray, Vector2Int pixel)
    {
        if (!cursors.TryGetValue(ray, out var cursor))
        {
            var obj = new GameObject("MaskAim", typeof(RectTransform), typeof(CanvasRenderer));
            obj.transform.SetParent(transform, false);
            cursor = obj.AddComponent<PlanarSketchCursor>();
            cursor.raycastTarget = false;
            cursor.rectTransform.anchorMin = cursor.rectTransform.anchorMax = Vector2.zero;
            cursors.Add(ray, cursor);
        }
        Rect rect = editor.image.rectTransform.rect;
        Texture texture = editor.image.texture;
        cursor.rectTransform.anchoredPosition = new Vector2((pixel.x + 0.5f) * rect.width / texture.width,
            (pixel.y + 0.5f) * rect.height / texture.height);
        float radius = editor.brushRadius * rect.width / texture.width;
        cursor.SetBrushRadius(radius);
        cursor.rectTransform.sizeDelta = Vector2.one * (radius * 2 + 4);
        cursor.color = editor.Tool == GeneratedImageEditor.SelectionTool.Eraser ? new Color(1, 0.45f, 0.08f) : new Color(0, 0.8f, 1);
        cursor.transform.SetAsLastSibling();
        cursor.gameObject.SetActive(true);
    }
    private void HideCursors() { foreach (var cursor in cursors.Values) cursor.gameObject.SetActive(false); }
    private void OnDisable() { StopStroke(); HideCursors(); }
}
