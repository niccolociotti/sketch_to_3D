using UnityEngine;
using UnityEngine.EventSystems;

// Only pointer handling belongs to the hideable image; requests live on FlaskManager.
public sealed class ImageEditorPointerRelay : MonoBehaviour, IPointerDownHandler, IBeginDragHandler, IDragHandler, IEndDragHandler, IPointerUpHandler, IInitializePotentialDragHandler
{
    public GeneratedImageEditor editor;
    public void OnPointerDown(PointerEventData data) { if (editor != null) editor.OnPointerDown(data); }
    public void OnDrag(PointerEventData data) { if (editor != null) editor.OnDrag(data); }
    public void OnBeginDrag(PointerEventData data) { if (editor != null) editor.OnDrag(data); }
    public void OnEndDrag(PointerEventData data) { if (editor != null) editor.OnPointerUp(data); }
    public void OnPointerUp(PointerEventData data) { if (editor != null) editor.OnPointerUp(data); }
    public void OnInitializePotentialDrag(PointerEventData data) { if (editor != null) editor.OnInitializePotentialDrag(data); }
    private void OnDisable() { if (editor != null) editor.EndStroke(); }
}
