using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Networking;
using UnityEngine.UI;

// Hosted by FlaskManager so requests survive hiding the editing page.
public class GeneratedImageEditor : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler, IInitializePotentialDragHandler
{
    public enum SelectionTool { Sam2, Brush, Eraser }
    public SelectionTool Tool { get; private set; }
    public int brushRadius = 24;
    private SelectionMaskBuffer selection;
    private Color32[] maskPixels;
    private Color32[] tintPixels;
    private readonly Queue<Vector2> pendingPoints = new Queue<Vector2>();
    private bool segmenting;
    private bool drawing;
    private int drawingPointer;
    private Vector2Int previousPixel;

    public void SetTool(SelectionTool tool)
    {
        if (busy && !segmenting) { Status?.Invoke("Attendi l'editing oppure premi Azzera per annullare l'attesa."); return; }
        CancelOperation();
        Tool = tool;
        Status?.Invoke(tool == SelectionTool.Sam2 ? "SAM2: tocca piu' parti per aggiungerle alla selezione."
            : tool == SelectionTool.Brush ? "Pennello: tieni premuto e trascina sulla parte da selezionare."
            : "Gomma: tieni premuto e trascina per togliere parti dalla selezione.");
    }
    public RawImage image;
    public RawImage overlay;
    public TMP_InputField promptInput;
    public Button applyButton;
    public Button resetButton;
    public Action<string> Status;
    public Action<GeneratedImageResult> Completed;
    private GeneratedImageResult source;
    private Texture2D mask;
    private Texture2D tint;
    private bool busy;
    public bool IsBusy => busy;
    public bool CanPaintWithController => !busy && source?.texture != null &&
        !string.IsNullOrWhiteSpace(source.serverImagePath) && Tool != SelectionTool.Sam2;
    public void PaintControllerStroke(Vector2Int start, Vector2Int end)
    {
        if (CanPaintWithController) Paint(start, end);
    }
    public void EndStroke() { drawing = false; }
    private bool hasSelection;
    private int revision;
    private readonly Stack<IEnumerator> operations = new Stack<IEnumerator>();

    public void SetSource(GeneratedImageResult result)
    {
        if (source == result) return;
        // Editing already captured its source, prompt and PNG: keep receiving its result.
        if (!busy || segmenting) CancelOperation();
        drawing = false;
        source = result;
        ClearTextures();
        image.texture = result?.texture;
        image.color = result == null ? Color.clear : Color.white;
        // Fit inside the fixed frame, without distorting the image or its mask.
        if (result?.texture != null)
        {
            float scale = Mathf.Min(340f / result.texture.width, 320f / result.texture.height);
            image.rectTransform.sizeDelta = new Vector2(result.texture.width, result.texture.height) * scale;
        }
        RefreshButtons();
    }

    public void OnPointerDown(PointerEventData data)
    {
        if (Tool != SelectionTool.Sam2 || GenerationHistoryUI.BothGripsPressed || RuntimePromptKeyboard.IsOpen) return;
        if (data.button != PointerEventData.InputButton.Left || source?.texture == null) return;
        if (busy && !segmenting) return;
        if (string.IsNullOrWhiteSpace(source.serverImagePath)) { Status?.Invoke("Immagine senza percorso sul server."); return; }
        if (!TryGetPoint(data, out Vector2 point)) return;
        if (Tool == SelectionTool.Sam2)
        {
            if (busy) pendingPoints.Enqueue(point);
            else { segmenting = true; Begin(Segment(point)); }
            return;
        }
    }

    private bool TryGetPoint(PointerEventData data, out Vector2 point)
    {
        point = default;
        Vector2 local;
        var hit = data.pointerCurrentRaycast;
        // Meta moves its event camera while raycasting. The world hit remains
        // tied to the image, unlike screen coordinates from that temporary camera.
        if (hit.isValid && hit.gameObject == image.gameObject &&
            hit.module != null && hit.module.eventCamera != null)
            local = image.rectTransform.InverseTransformPoint(hit.worldPosition);
        else if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(image.rectTransform,
                data.position, data.pressEventCamera, out local)) return false;
        Rect rect = image.rectTransform.rect;
        if (!rect.Contains(local)) return false;
        point = ToServerPixel(rect, local, source.texture.width, source.texture.height);
        return true;
    }

    public void OnInitializePotentialDrag(PointerEventData data) => data.useDragThreshold = false;
    public void OnDrag(PointerEventData data)
    {
        // Brush input is sampled from the controller trigger, never UI touch events.
    }
    public void OnPointerUp(PointerEventData data) { if (data.pointerId == drawingPointer) drawing = false; }
    private Vector2Int ToMaskPixel(Vector2 point) => new Vector2Int((int)point.x, source.texture.height - 1 - (int)point.y);
    private void Paint(Vector2Int start, Vector2Int end)
    {
        EnsureMask();
        selection.Stroke(start.x, start.y, end.x, end.y, brushRadius, Tool == SelectionTool.Eraser);
        RenderSelection();
    }

    private void EnsureMask()
    {
        if (selection != null) return;
        int width = source.texture.width, height = source.texture.height;
        selection = new SelectionMaskBuffer(width, height);
        maskPixels = new Color32[width * height]; tintPixels = new Color32[width * height];
        mask = new Texture2D(width, height, TextureFormat.RGBA32, false);
        tint = new Texture2D(width, height, TextureFormat.RGBA32, false);
    }

    private void RenderSelection()
    {
        for (int i = 0; i < selection.Pixels.Length; i++)
        {
            byte value = selection.Pixels[i];
            maskPixels[i] = new Color32(value, value, value, 255);
            tintPixels[i] = value == 0 ? new Color32(0,0,0,0) : new Color32(255,70,70,115);
        }
        mask.SetPixels32(maskPixels); mask.Apply(false);
        tint.SetPixels32(tintPixels); tint.Apply(false);
        overlay.texture = tint; overlay.color = Color.white;
        hasSelection = selection.SelectedCount > 0;
        RefreshButtons();
    }

    public static Vector2 ToServerPixel(Rect rect, Vector2 local, int width, int height)
    {
        // Unity textures start at bottom-left; SAM2 coordinates start at top-left.
        float u = Mathf.InverseLerp(rect.xMin, rect.xMax, local.x);
        float v = Mathf.InverseLerp(rect.yMin, rect.yMax, local.y);
        return new Vector2(Mathf.RoundToInt(u * (width - 1)), Mathf.RoundToInt((1f - v) * (height - 1)));
    }

    public void ResetSelection()
    {
        CancelOperation();
        ClearTextures();
        RefreshButtons();
        Status?.Invoke("Selezione cancellata. Tocca una parte dell'immagine.");
    }

    public void ApplyEdit()
    {
        if (busy || pendingPoints.Count > 0 || source == null || !hasSelection) return;
        string prompt = promptInput.text.Trim();
        if (string.IsNullOrEmpty(prompt)) { Status?.Invoke("Scrivi o detta prima la modifica desiderata."); return; }
        Begin(Edit(prompt));
    }

    private void Begin(IEnumerator operation)
    {
        busy = true;
        RefreshButtons();
        operations.Push(operation);
        StartCoroutine(RunOperations(revision));
    }

    // Flatten nested iterators so JSON, texture and network failures all unlock the UI.
    private IEnumerator RunOperations(int startedRevision)
    {
        while (operations.Count > 0 && startedRevision == revision)
        {
            object next = null;
            bool moved = false;
            Exception failure = null;
            try
            {
                IEnumerator current = operations.Peek();
                moved = current.MoveNext();
                if (startedRevision != revision) yield break;
                if (moved) next = current.Current;
                else { operations.Pop(); (current as IDisposable)?.Dispose(); }
            }
            catch (Exception error) { failure = error; }
            if (failure != null)
            {
                DisposeOperations();
                Status?.Invoke("Errore: " + failure.Message);
                Debug.LogException(failure);
                break;
            }
            if (next is IEnumerator nested) operations.Push(nested);
            else if (moved) yield return next;
        }
        if (startedRevision == revision) { busy = false; segmenting = false; RefreshButtons(); }
    }

    private IEnumerator Segment(Vector2 point)
    {
        var requestedSource = source;
        Status?.Invoke("SAM2: selezione in corso...");
        SAM2SegmentationClient.SegmentResult result = null;
        yield return SAM2SegmentationClient.SegmentImage(Endpoint("/segment-image"), source.serverSessionId,
            source.serverImagePath, point, value => result = value);
        if (source != requestedSource) yield break;
        if (result == null || !result.success) throw new InvalidOperationException(result?.error ?? "SAM2 non ha risposto.");
        var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        try
        {
            if (!decoded.LoadImage(result.maskPng)) throw new InvalidOperationException("Maschera non leggibile.");
            if (decoded.width != source.texture.width || decoded.height != source.texture.height)
                throw new InvalidOperationException("Le dimensioni della maschera non corrispondono all'immagine.");
            Color32[] pixels = decoded.GetPixels32();
            byte[] addition = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                bool selected = pixels[i].r > 127 || pixels[i].g > 127 || pixels[i].b > 127;
                addition[i] = selected ? (byte)255 : (byte)0;
            }
            EnsureMask();
            selection.Union(addition);
            RenderSelection();
            Status?.Invoke("Selezione aggiornata. Puoi aggiungere altre parti o rifinirla col pennello.");
        }
        finally { Destroy(decoded); }
    }

    private IEnumerator Edit(string prompt)
    {
        GeneratedImageResult original = source;
        Status?.Invoke("Modifica dell'immagine in corso...");
        ImageInpaintingClient.EditResult result = null;
        yield return ImageInpaintingClient.EditImage(Endpoint("/edit-image-flux"), original.serverSessionId,
            prompt, original.serverImagePath, mask.EncodeToPNG(), value => result = value);
        if (result == null || !result.success) throw new InvalidOperationException(result?.error ?? "Editing senza risposta.");
        if (string.IsNullOrWhiteSpace(result.imageUrl)) throw new InvalidOperationException("Il server non ha restituito edited_image_url.");
        string url = new Uri(new Uri(original.serverBaseUrl.TrimEnd('/') + "/"), result.imageUrl).AbsoluteUri;
        byte[] bytes;
        using (var download = UnityWebRequest.Get(url))
        {
            download.timeout = 300;
            yield return download.SendWebRequest();
            if (download.result != UnityWebRequest.Result.Success) throw new InvalidOperationException("Download risultato: " + download.error);
            bytes = download.downloadHandler.data;
        }
        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        bool published = false;
        try
        {
            if (!texture.LoadImage(bytes)) throw new InvalidOperationException("Immagine modificata non leggibile.");
            string folder = Path.Combine(Application.persistentDataPath, "TirocinioResults");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "EDIT_" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(path, bytes);
            var edited = new GeneratedImageResult
            {
                texture = texture, imageBytes = bytes, imagePath = path,
                serverImagePath = result.imagePath, serverBaseUrl = original.serverBaseUrl,
                serverSessionId = original.serverSessionId, sourceSketchPath = original.sourceSketchPath,
                prompt = prompt, promptUsato = prompt,
                isEdited = true,
                generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            published = true;
            // Dispatch after the coroutine unwinds: changing pages disables this component.
            pendingResult = edited;
        }
        finally { if (!published) Destroy(texture); }
    }

    private GeneratedImageResult pendingResult;
    private void Update()
    {
        if (!busy && pendingPoints.Count > 0)
        {
            segmenting = true;
            Begin(Segment(pendingPoints.Dequeue()));
            return;
        }
        if (pendingResult == null || busy) return;
        var result = pendingResult; pendingResult = null;
        Completed?.Invoke(result);
    }

    private string Endpoint(string endpoint) => source.serverBaseUrl.TrimEnd('/') + endpoint;
    private void RefreshButtons()
    {
        if (applyButton != null) applyButton.interactable = !busy && pendingPoints.Count == 0 && hasSelection && source != null;
        if (resetButton != null) resetButton.interactable = busy || hasSelection;
    }
    private void ClearTextures()
    {
        if (overlay != null) { overlay.texture = null; overlay.color = Color.clear; }
        if (mask != null) Destroy(mask);
        if (tint != null) Destroy(tint);
        mask = tint = null; hasSelection = false;
        selection = null; maskPixels = tintPixels = null;
    }
    private void DisposeOperations()
    {
        while (operations.Count > 0) (operations.Pop() as IDisposable)?.Dispose();
    }
    private void CancelOperation()
    {
        revision++;
        drawing = false; segmenting = false; pendingPoints.Clear();
        StopAllCoroutines();
        DisposeOperations();
        busy = false;
        if (pendingResult != null) { Destroy(pendingResult.texture); pendingResult = null; }
        RefreshButtons();
    }
    private void OnDisable() => CancelOperation();
    private void OnDestroy() { CancelOperation(); ClearTextures(); }
}
