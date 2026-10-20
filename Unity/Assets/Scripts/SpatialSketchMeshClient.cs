using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

// The operation stays on FlaskManager when a tab is hidden.
public sealed class SpatialSketchMeshClient : MonoBehaviour
{
    public FlaskSenderOnly server;
    public FingerTrailTrigger drawing;
    public Transform panel;
    public TMP_Text status;
    public RectTransform progressFill;
    public Image progressImage;
    public TMP_Text progressLabel;
    public TMP_Text textureInteractionLabel;
    public TMP_Text toolsInteractionLabel;
    private bool operationFailed;
    public float threshold = 0.6f, margin = 1.2f;
    public float fidelity = 0.4f;
    public TMP_InputField texturePrompt;
    public RawImage textureImage;
    public Button generateTextureImageButton, applyTextureButton;
    private string currentMeshPath, referenceImagePath;
    private Texture2D referenceImage;
    private GLTFast.GltfImport texturedImporter;
    private System.Threading.CancellationTokenSource importCancellation;
    private string originalMeshPath;
    private string originalServerUrl;
    public static bool IsGenerating { get; private set; }
    public static bool MeshInteractionEnabled { get; private set; }
    public TMP_Text interactionLabel;
    private static QuestGeneratedModelManipulator activeManipulator;
    public static bool IsManipulatingMesh => activeManipulator != null &&
        activeManipulator.isActiveAndEnabled && activeManipulator.IsManipulating;
    private GameObject preview;
    private Mesh mesh;
    private Material material;
    private float started;
    private string phase;
    private UnityWebRequest activeRequest;
    [Serializable] private class RequestBody { public string session_id, obj_text; public float threshold, margin; }
    [Serializable] private class ResponseBody { public string status, model3d_url, model3d_path; }
    [Serializable] private class ImageBody { public string prompt, session_id; public int seed; }
    [Serializable] private class ImageResponse { public string status, image_path, image_url; }
    [Serializable] private class TextureBody { public string model3d_path, image_path; }
    [Serializable] private class SmoothBody { public string model3d_path; public float fidelity; }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSession() { IsGenerating = false; activeManipulator = null; MeshInteractionEnabled = false; }
    public void Generate()
    {
        if (IsGenerating) return;
        try
        {
            if (server == null || drawing == null) throw new InvalidOperationException("Server o disegno non disponibile.");
            if (server.IsProcessing) throw new InvalidOperationException("Attendi la generazione immagine in corso.");
            if (!Regex.IsMatch(server.sessionId ?? "", "^[A-Za-z0-9_-]{1,80}$")) throw new ArgumentException("Session ID non valido.");
            string obj = SpatialSketchObj.Export(drawing.GetSpatialStrokes());
            var body = new RequestBody { session_id = server.sessionId, obj_text = obj, threshold = threshold, margin = margin };
            string directory = Path.Combine(Application.persistentDataPath, "SketchCaptures");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "sketch_3d.obj"), obj);
            started = Time.unscaledTime; phase = "Generazione mesh"; IsGenerating = true;
            SetMeshInteraction(false);
            StartCoroutine(RunSafely(GenerateRoutine(body)));
        }
        catch (Exception error) { SetStatus(error.Message); }
    }
    public void ApplySmoothing()
    {
        if (IsGenerating) return;
        if (preview == null || string.IsNullOrWhiteSpace(originalMeshPath))
        { SetStatus("Genera prima una mesh con /sketch-3d-to-mesh."); return; }
        if (float.IsNaN(fidelity) || float.IsInfinity(fidelity) || fidelity < 0 || fidelity > 1)
        { SetStatus("Fidelity deve essere tra 0 e 1."); return; }
        if (server != null && server.IsProcessing) { SetStatus("Attendi la generazione immagine."); return; }
        started = Time.unscaledTime; phase = "Smoothing mesh"; IsGenerating = true;
        var body = new SmoothBody { model3d_path = originalMeshPath, fidelity = fidelity };
        StartCoroutine(RunSafely(SmoothRoutine(body, originalServerUrl)));
    }
    private IEnumerator RunSafely(IEnumerator operation)
    {
        operationFailed = false;
        if (progressImage != null) progressImage.color = new Color(0.1f, 0.55f, 0.95f, 1f);
        var stack = new System.Collections.Generic.Stack<IEnumerator>();
        stack.Push(operation);
        try
        {
            while (stack.Count > 0)
            {
                object next = null; bool moved = false; Exception error = null;
                try { moved = stack.Peek().MoveNext(); if (moved) next = stack.Peek().Current; }
                catch (Exception exc) { error = exc; }
                if (error != null)
                {
                    operationFailed = true;
                    Debug.LogException(error, this);
                    SetStatus("Errore: " + error.Message);
                    yield break;
                }
                if (!moved) { (stack.Pop() as IDisposable)?.Dispose(); continue; }
                if (next is IEnumerator nested) stack.Push(nested); else yield return next;
            }
        }
        finally
        {
            while (stack.Count > 0) (stack.Pop() as IDisposable)?.Dispose();
            activeRequest = null; IsGenerating = false;
            SetPreviewVisibility(GenerationHistoryUI.IsSpatialMeshMode);
            if (progressFill != null) {
                progressFill.anchorMin = Vector2.zero;
                progressFill.anchorMax = new Vector2(operationFailed ? 0 : 1, 1);
            }
            if (progressImage != null) progressImage.color = operationFailed ? Color.yellow : Color.green;
            if (progressLabel != null) progressLabel.text = operationFailed ? "Operazione terminata: controlla il messaggio di stato." : "Completato";
        }
    }
    private IEnumerator GenerateRoutine(RequestBody body)
    {
        string baseUrl = server.serverUrl.TrimEnd('/') + "/";
        ResponseBody result;
        using (var request = new UnityWebRequest(baseUrl + "sketch-3d-to-mesh", "POST"))
        {
            activeRequest = request;
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonUtility.ToJson(body)));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json"); request.timeout = 300;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) throw new InvalidOperationException("HTTP " + request.responseCode + ": " + request.downloadHandler.text);
            result = JsonUtility.FromJson<ResponseBody>(request.downloadHandler.text);
            if (result == null || result.status != "ok" || string.IsNullOrWhiteSpace(result.model3d_url)) throw new InvalidOperationException("Risposta mesh non valida.");
        }
        phase = "Download mesh";
        using (var request = UnityWebRequest.Get(new Uri(new Uri(baseUrl), result.model3d_url).AbsoluteUri))
        {
            activeRequest = request; request.timeout = 120;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) throw new InvalidOperationException("Download OBJ: " + request.error);
            string obj = request.downloadHandler.text;
            Mesh imported = SpatialSketchObj.Import(obj);
            ClearPreview(); mesh = imported;
            string directory = Path.Combine(Application.persistentDataPath, "NeuralSketchResults");
            Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, "mesh.obj"), obj);
            preview = new GameObject("SpatialSketchMesh", typeof(MeshFilter), typeof(MeshRenderer));
            preview.GetComponent<MeshFilter>().sharedMesh = mesh;
            Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            if (shader == null) throw new InvalidOperationException("Materiale della mesh non disponibile.");
            material = new Material(shader); material.color = new Color(0.3f, 0.75f, 0.9f);
            preview.GetComponent<MeshRenderer>().sharedMaterial = material;
            float size = Mathf.Max(mesh.bounds.size.x, Mathf.Max(mesh.bounds.size.y, mesh.bounds.size.z));
            float scale = 0.4f / Mathf.Max(size, 0.0001f);
            preview.transform.localScale = Vector3.one * scale;
            Vector3 center = panel != null ? panel.position + panel.right * 0.5f : Camera.main.transform.position + Camera.main.transform.forward * 0.8f;
            preview.transform.position = center - mesh.bounds.center * scale;
            activeManipulator = preview.AddComponent<QuestGeneratedModelManipulator>();
            var rig = FindFirstObjectByType<OVRCameraRig>();
            if (rig != null)
                activeManipulator.Configure(rig.leftControllerAnchor != null ? rig.leftControllerAnchor : rig.leftHandAnchor,
                    rig.rightControllerAnchor != null ? rig.rightControllerAnchor : rig.rightHandAnchor);
            activeManipulator.SetModelBounds(preview.GetComponent<MeshRenderer>().bounds);
            SetMeshInteraction(false);
            originalMeshPath = result.model3d_path;
            currentMeshPath = result.model3d_path;
            originalServerUrl = baseUrl;
            SetStatus("Mesh pronta. Puoi disegnare e cancellare. Premi Manipola mesh per afferrarla.");
        }
    }
    private IEnumerator SmoothRoutine(SmoothBody body, string baseUrl)
    {
        ResponseBody result;
        using (var request = new UnityWebRequest(baseUrl + "smooth-sketch-mesh", "POST"))
        {
            activeRequest = request;
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonUtility.ToJson(body)));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json"); request.timeout = 300;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidOperationException("Smoothing HTTP " + request.responseCode + ": " + request.downloadHandler.text);
            result = JsonUtility.FromJson<ResponseBody>(request.downloadHandler.text);
            if (result == null || result.status != "ok" || string.IsNullOrWhiteSpace(result.model3d_url))
                throw new InvalidOperationException("Risposta smoothing non valida.");
        }
        phase = "Download mesh";
        using (var request = UnityWebRequest.Get(new Uri(new Uri(baseUrl), result.model3d_url).AbsoluteUri))
        {
            activeRequest = request; request.timeout = 120;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) throw new InvalidOperationException("Download smoothing: " + request.error);
            string obj = request.downloadHandler.text;
            // Write and validate before replacing the current model: errors leave it available.
            string directory = Path.Combine(Application.persistentDataPath, "NeuralSketchResults");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "mesh_smooth.obj"), obj);
            Mesh imported = SpatialSketchObj.Import(obj);
            // Smoothing returns an OBJ; replace any textured GLB only after validation.
            if (mesh == null) {
                Vector3 pos = preview.transform.position;
                Quaternion rot = preview.transform.rotation;
                Vector3 scale = preview.transform.localScale;
                Destroy(preview); texturedImporter?.Dispose(); texturedImporter = null;
                preview = new GameObject("SpatialSketchMesh", typeof(MeshFilter), typeof(MeshRenderer));
                preview.transform.SetPositionAndRotation(pos, rot); preview.transform.localScale = scale;
                Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                material = new Material(shader); material.color = new Color(0.3f, 0.75f, 0.9f);
                preview.GetComponent<MeshRenderer>().sharedMaterial = material;
                ConfigureManipulator(preview);
            }
            currentMeshPath = result.model3d_path;
            Mesh previous = mesh;
            mesh = imported;
            preview.GetComponent<MeshFilter>().sharedMesh = mesh;
            if (activeManipulator != null)
            {
                activeManipulator.SetModelBounds(preview.GetComponent<MeshRenderer>().bounds);
                activeManipulator.SetInteractable(MeshInteractionEnabled && GenerationHistoryUI.IsSpatialMeshMode);
            }
            if (previous != null) Destroy(previous);
            // Keep the ORIGINAL sketch_recon.obj path for every smoothing request.
            SetStatus("Smoothing applicato. Puoi cambiare Fidelity e applicarlo di nuovo.");
        }
    }
    public void GenerateTextureImage()
    {
        if (IsGenerating) return;
        if (preview == null || string.IsNullOrWhiteSpace(currentMeshPath)) { SetStatus("Genera prima una mesh."); return; }
        if (server != null && server.IsProcessing) { SetStatus("Attendi la generazione immagine."); return; }
        string prompt = texturePrompt != null ? texturePrompt.text.Trim() : "";
        if (prompt.Length == 0) { SetStatus("Scrivi il prompt per l'immagine di riferimento."); return; }
        started = Time.unscaledTime; phase = "Generazione riferimento"; IsGenerating = true;
        StartCoroutine(RunSafely(GenerateReferenceRoutine(prompt)));
    }
    private IEnumerator GenerateReferenceRoutine(string prompt)
    {
        ImageResponse result;
        using (var request = Post(originalServerUrl + "generate-image",
            new ImageBody { prompt = prompt, session_id = server.sessionId, seed = UnityEngine.Random.Range(0, int.MaxValue) }))
        {
            activeRequest = request; yield return request.SendWebRequest(); CheckRequest(request);
            result = JsonUtility.FromJson<ImageResponse>(request.downloadHandler.text);
            if (result == null || result.status != "ok" || string.IsNullOrWhiteSpace(result.image_path) || string.IsNullOrWhiteSpace(result.image_url))
                throw new InvalidOperationException("Risposta immagine non valida.");
        }
        phase = "Download riferimento";
        using (var request = UnityWebRequestTexture.GetTexture(new Uri(new Uri(originalServerUrl), result.image_url).AbsoluteUri))
        {
            activeRequest = request; request.timeout = 120;
            yield return request.SendWebRequest(); CheckRequest(request);
            Texture2D downloaded = DownloadHandlerTexture.GetContent(request);
            if (referenceImage != null) Destroy(referenceImage);
            referenceImage = downloaded; referenceImagePath = result.image_path;
            if (textureImage != null) {
                textureImage.texture = referenceImage; textureImage.color = Color.white;
                float ratio = (float)referenceImage.width / referenceImage.height;
                textureImage.rectTransform.sizeDelta = ratio >= 1 ? new Vector2(220, 220 / ratio) : new Vector2(220 * ratio, 220);
            }
        }
        SetStatus("Controlla l'immagine. Puoi rigenerarla oppure premere Applica texture.");
    }
    public void ApplyTexture()
    {
        if (IsGenerating) return;
        if (preview == null || string.IsNullOrWhiteSpace(currentMeshPath) || string.IsNullOrWhiteSpace(referenceImagePath))
        { SetStatus("Genera una mesh e un'immagine di riferimento prima di applicare la texture."); return; }
        if (server != null && server.IsProcessing) { SetStatus("Attendi la generazione immagine."); return; }
        started = Time.unscaledTime; phase = "Applicazione texture"; IsGenerating = true;
        StartCoroutine(RunSafely(TextureRoutine(new TextureBody { model3d_path = currentMeshPath, image_path = referenceImagePath })));
    }
    private UnityWebRequest Post(string url, object body)
    {
        var request = new UnityWebRequest(url, "POST");
        request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonUtility.ToJson(body)));
        request.downloadHandler = new DownloadHandlerBuffer();
        request.SetRequestHeader("Content-Type", "application/json"); request.timeout = 900;
        return request;
    }
    private static void CheckRequest(UnityWebRequest request)
    {
        if (request.result != UnityWebRequest.Result.Success)
            throw new InvalidOperationException(request.url + " — HTTP " + request.responseCode +
                ": " + request.error + "\n" + request.downloadHandler.text);
    }
    private IEnumerator TextureRoutine(TextureBody body)
    {
        ResponseBody result;
        using (var request = Post(originalServerUrl + "texture-sketch-mesh", body))
        {
            activeRequest = request;
            Debug.Log("[SpatialSketchMesh] Invio POST " + request.url, this);
            yield return request.SendWebRequest();
            Debug.Log("[SpatialSketchMesh] Risposta texture: HTTP " + request.responseCode +
                " (" + request.result + ")", this);
            CheckRequest(request);
            result = JsonUtility.FromJson<ResponseBody>(request.downloadHandler.text);
            if (result == null || result.status != "ok" || string.IsNullOrWhiteSpace(result.model3d_url))
                throw new InvalidOperationException("Risposta texture non valida.");
        }
        phase = "Download mesh texturizzata";
        string downloadUrl = new Uri(new Uri(originalServerUrl), result.model3d_url).AbsoluteUri;
        string directory = Path.Combine(Application.persistentDataPath, "NeuralSketchResults");
        Directory.CreateDirectory(directory);
        string glbPath = Path.Combine(directory, "texture_" + Guid.NewGuid().ToString("N") + ".glb");
        using (var request = UnityWebRequest.Get(downloadUrl))
        {
            request.downloadHandler = new DownloadHandlerFile(glbPath) { removeFileOnAbort = true };
            activeRequest = request; request.timeout = 120;
            yield return request.SendWebRequest();
            activeRequest = null;
            if (request.result != UnityWebRequest.Result.Success)
            {
                if (File.Exists(glbPath)) File.Delete(glbPath);
                throw new InvalidOperationException("Download texture: " + request.error);
            }
        }
        phase = "Caricamento mesh texturizzata";
        var candidate = new GameObject("SpatialSketchTexturedMesh");
        candidate.SetActive(false);
        var importer = new GLTFast.GltfImport();
        importCancellation = new System.Threading.CancellationTokenSource();
        bool adopted = false;
        try
        {
            var load = importer.Load(new Uri(glbPath).AbsoluteUri,
                cancellationToken: importCancellation.Token);
            while (!load.IsCompleted) yield return null;
            if (!load.GetAwaiter().GetResult()) throw new InvalidOperationException("Import texture fallito: il backend deve restituire GLB/glTF con materiali.");
            var instantiate = importer.InstantiateMainSceneAsync(candidate.transform, cancellationToken: importCancellation.Token);
            while (!instantiate.IsCompleted) yield return null;
            if (!instantiate.GetAwaiter().GetResult()) throw new InvalidOperationException("Impossibile creare la mesh texturizzata.");
            var renderers = candidate.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0) throw new InvalidOperationException("Il modello texturizzato non contiene superfici.");
            // Preserve the displayed placement, orientation and size, even if backend normalizes geometry.
            candidate.transform.rotation = preview.transform.rotation;
            candidate.transform.localScale = preview.transform.localScale;
            Bounds before = PreviewBounds(preview);
            candidate.SetActive(true);
            Bounds after = PreviewBounds(candidate);
            float oldSize = Mathf.Max(before.size.x, Mathf.Max(before.size.y, before.size.z));
            float newSize = Mathf.Max(after.size.x, Mathf.Max(after.size.y, after.size.z));
            candidate.transform.localScale *= oldSize / Mathf.Max(newSize, 0.0001f);
            candidate.transform.position += before.center - PreviewBounds(candidate).center;
            ConfigureManipulator(candidate);
            var previousPreview = preview; var previousMesh = mesh; var previousMaterial = material;
            var previousImporter = texturedImporter;
            preview = candidate; mesh = null; material = null; texturedImporter = importer; adopted = true;
            if (previousPreview != null) Destroy(previousPreview);
            if (previousMesh != null) Destroy(previousMesh);
            if (previousMaterial != null) Destroy(previousMaterial);
            previousImporter?.Dispose();
            // Keep the untextured geometry path for repeat texture requests and smoothing.
            SetStatus("Mesh texturizzata pronta. Premi Manipola mesh per afferrarla.");
        }
        finally
        {
            importCancellation?.Dispose(); importCancellation = null;
            if (!adopted) { Destroy(candidate); importer.Dispose(); }
            if (File.Exists(glbPath)) File.Delete(glbPath);
        }
    }
    private static Bounds PreviewBounds(GameObject model)
    {
        var renderers = model.GetComponentsInChildren<Renderer>(true);
        Bounds bounds = renderers[0].bounds;
        for (int i = 1; i < renderers.Length; i++) bounds.Encapsulate(renderers[i].bounds);
        return bounds;
    }
    private void ConfigureManipulator(GameObject model)
    {
        activeManipulator = model.AddComponent<QuestGeneratedModelManipulator>();
        var rig = FindFirstObjectByType<OVRCameraRig>();
        if (rig != null) activeManipulator.Configure(
            rig.leftControllerAnchor != null ? rig.leftControllerAnchor : rig.leftHandAnchor,
            rig.rightControllerAnchor != null ? rig.rightControllerAnchor : rig.rightHandAnchor);
        activeManipulator.SetModelBounds(PreviewBounds(model));
        activeManipulator.SetInteractable(MeshInteractionEnabled && GenerationHistoryUI.IsSpatialMeshMode);
    }
    private void Update()
    {
        bool idle = !IsGenerating && (server == null || !server.IsProcessing);
        bool hasMesh = preview != null && !string.IsNullOrWhiteSpace(currentMeshPath);
        if (generateTextureImageButton != null) generateTextureImageButton.interactable = idle && hasMesh;
        if (applyTextureButton != null) applyTextureButton.interactable = idle && hasMesh && !string.IsNullOrWhiteSpace(referenceImagePath);
        if (!IsGenerating) return;
        SetStatus(phase + " · " + Mathf.FloorToInt(Time.unscaledTime - started) + " s");
        if (progressFill == null) return;
        float elapsed = Time.unscaledTime - started;
        bool downloading = phase.StartsWith("Download", StringComparison.Ordinal);
        float downloaded = downloading && activeRequest != null && activeRequest.downloadedBytes > 0 && activeRequest.downloadProgress > 0
            ? activeRequest.downloadProgress : -1f;
        if (downloaded >= 0) {
            progressFill.anchorMin = Vector2.zero;
            progressFill.anchorMax = new Vector2(Mathf.Clamp01(downloaded), 1);
            if (progressLabel != null) progressLabel.text = $"Download: {downloaded * 100:0}% | {elapsed:0} s";
        } else {
            float x = Mathf.PingPong(elapsed * 0.5f, 0.75f);
            progressFill.anchorMin = new Vector2(x, 0);
            progressFill.anchorMax = new Vector2(x + 0.25f, 1);
            if (progressLabel != null) progressLabel.text = $"{(downloading ? "Download in corso" : "Elaborazione in corso")} | {elapsed:0} s";
        }
    }
    private void SetStatus(string value) { if (status != null) status.text = value; }
    public void ToggleMeshInteraction()
    {
        if (preview == null || !preview.activeSelf) { SetStatus("Genera e mostra prima una mesh."); return; }
        SetMeshInteraction(!MeshInteractionEnabled);
        SetStatus(MeshInteractionEnabled ? "Grip: sposta la mesh. Due grip: cambia dimensione. Premi Torna al disegno per cancellare lo sketch."
            : "Disegno attivo: il grip cancella lo sketch senza afferrare la mesh.");
    }
    public void SetMeshInteraction(bool enabled)
    {
        MeshInteractionEnabled = enabled && GenerationHistoryUI.IsSpatialMeshMode && preview != null && preview.activeSelf;
        if (activeManipulator != null) activeManipulator.SetInteractable(MeshInteractionEnabled);
        if (interactionLabel != null) interactionLabel.text = MeshInteractionEnabled ? "Torna al disegno" : "Manipola mesh";
        if (textureInteractionLabel != null) textureInteractionLabel.text = MeshInteractionEnabled ? "Disattiva manipolazione" : "Manipola mesh";
        if (toolsInteractionLabel != null) toolsInteractionLabel.text = MeshInteractionEnabled ? "Torna al disegno" : "Manipola mesh";
    }
    public void SetPreviewVisibility(bool visible)
    {
        if (!visible) SetMeshInteraction(false);
        if (preview != null) preview.SetActive(visible);
    }
    public void ClearPreview()
    {
        SetMeshInteraction(false);
        if (activeManipulator != null && preview != null && activeManipulator.gameObject == preview)
        { activeManipulator.SetInteractable(false); activeManipulator = null; }
        if (preview != null) Destroy(preview); if (mesh != null) Destroy(mesh); if (material != null) Destroy(material);
        preview = null; mesh = null; material = null;
        texturedImporter?.Dispose(); texturedImporter = null;
        if (referenceImage != null) Destroy(referenceImage);
        referenceImage = null; referenceImagePath = null; currentMeshPath = null;
        if (textureImage != null) { textureImage.texture = null; textureImage.color = Color.clear; }
        originalMeshPath = null; originalServerUrl = null;
    }
    private void OnDestroy() { importCancellation?.Cancel(); if (activeRequest != null) activeRequest.Abort(); IsGenerating = false; ClearPreview(); }
}
