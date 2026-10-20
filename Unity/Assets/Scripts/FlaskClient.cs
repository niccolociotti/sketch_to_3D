using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

public class FlaskSenderOnly : MonoBehaviour
{
    public bool IsProcessing => isProcessing;
    [Header("Generazione sketch")]
    public string sessionId = "test";
    public string sketchEndpoint = "/sketch-to-2d";
    public int sketchTimeout = 300;

    [Header("SDXL / ControlNet")]
    [Range(0f, 1f)] public float strength = 0.8f;
    [Range(0f, 1f)] public float startPercent = 0f;
    [Range(0f, 1f)] public float endPercent = 0.9f;
    [Range(1f, 30f)] public float cfg = 7f;
    [Range(1, 100)] public int steps = 20;
    [Tooltip("0 = casuale. Valori validi: 0 .. 4294967295.")]
    public long seed = 0;

    public void SetStrength(float value) => strength = Mathf.Clamp01(value);
    public void SetStartPercent(float value) => startPercent = Mathf.Clamp01(value);
    public void SetEndPercent(float value) => endPercent = Mathf.Clamp01(value);
    public void SetCFG(float value) => cfg = Mathf.Clamp(value, 1f, 30f);
    public void SetSteps(float value) => steps = Mathf.Clamp(Mathf.RoundToInt(value), 1, 100);

    [Serializable]
    private class SketchRequest
    {
        public string session_id;
        public string prompt;
        public string sketch_base64;
        public bool return_base64 = true;
        public float strength;
        public float start_percent;
        public float end_percent;
        public float cfg;
        public int steps;
        public long seed;
    }

    [Serializable]
    private class SketchResponse
    {
        public string status;
        public string image_path;
        public string image_base64;
        public string image_url;
        public string prompt_usato;
    }

    // Advance the iterator here so decoding / disk errors also release the busy state.
    private IEnumerator UploadSketch(string path)
    {
        isProcessing = true;
        IEnumerator operation = SketchRoutine(path);
        try
        {
            GenerationStarted?.Invoke();
            while (true)
            {
                object next = null;
                bool moved = false;
                Exception failure = null;
                try
                {
                    moved = operation.MoveNext();
                    if (moved) next = operation.Current;
                }
                catch (Exception error) { failure = error; }
                if (failure != null)
                {
                    Debug.LogError("[Tirocinio] " + failure.Message);
                    GenerationFailed?.Invoke(failure.Message);
                    yield break;
                }
                if (!moved) yield break;
                yield return next;
            }
        }
        finally
        {
            isProcessing = false;
            (operation as IDisposable)?.Dispose();
        }
    }

    private IEnumerator SketchRoutine(string path)
    {
        string prompt = string.IsNullOrWhiteSpace(aiPrompt) ? "single object" : aiPrompt.Trim();
        string requestSession = sessionId;
        string requestServer = serverUrl.TrimEnd('/');
        var settings = new SketchRequest
        {
            session_id = requestSession,
            prompt = prompt,
            sketch_base64 = Convert.ToBase64String(File.ReadAllBytes(path)),
            strength = strength, start_percent = startPercent, end_percent = endPercent,
            cfg = cfg, steps = steps, seed = seed
        };
        if (!(settings.strength >= 0 && settings.strength <= 1 &&
              settings.start_percent >= 0 && settings.start_percent < settings.end_percent && settings.end_percent <= 1 &&
              settings.cfg >= 1 && settings.cfg <= 30 && settings.steps >= 1 && settings.steps <= 100 &&
              settings.seed >= 0 && settings.seed < 4294967296L))
            throw new InvalidOperationException("Parametri SDXL non validi: Strength 0-1, 0 <= Start < End <= 1, CFG 1-30, Steps 1-100, Seed 0-4294967295.");
        string json = JsonUtility.ToJson(settings);
        SketchResponse response;
        using (var request = new UnityWebRequest(requestServer + "/" + sketchEndpoint.TrimStart('/'), "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = Mathf.Max(1, sketchTimeout);
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidOperationException("Sketch HTTP " + request.responseCode + ": " + request.error + "\n" + request.downloadHandler.text);
            response = JsonUtility.FromJson<SketchResponse>(request.downloadHandler.text);
            if (response == null || response.status != "ok" || string.IsNullOrWhiteSpace(response.image_path))
                throw new InvalidOperationException("Risposta sketch non valida: " + request.downloadHandler.text);
        }

        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(response.image_base64))
            bytes = Convert.FromBase64String(RemoveDataUrlPrefix(response.image_base64));
        else if (!string.IsNullOrWhiteSpace(response.image_url))
        {
            string url = new Uri(new Uri(requestServer + "/"), response.image_url).AbsoluteUri;
            using (var download = UnityWebRequest.Get(url))
            {
                download.timeout = Mathf.Max(1, sketchTimeout);
                yield return download.SendWebRequest();
                if (download.result != UnityWebRequest.Result.Success)
                    throw new InvalidOperationException("Download immagine: " + download.error);
                bytes = download.downloadHandler.data;
            }
        }
        else throw new InvalidOperationException("Il server non ha restituito image_base64 o image_url.");

        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        bool published = false;
        try
        {
            if (!texture.LoadImage(bytes)) throw new InvalidOperationException("Immagine restituita non leggibile.");
            string folder = Path.Combine(Application.persistentDataPath, "TirocinioResults");
            Directory.CreateDirectory(folder);
            string output = Path.Combine(folder, "AI_RESULT_" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(output, bytes);
            var result = new GeneratedImageResult
            {
                texture = texture, imageBytes = bytes, imagePath = output,
                sourceSketchPath = path, prompt = prompt,
                promptUsato = string.IsNullOrWhiteSpace(response.prompt_usato) ? prompt : response.prompt_usato,
                strength = settings.strength, startPercent = settings.start_percent, endPercent = settings.end_percent,
                cfg = settings.cfg, steps = settings.steps, seed = settings.seed,
                serverImagePath = response.image_path, serverSessionId = requestSession,
                serverBaseUrl = requestServer,
                generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            published = true;
            GenerationCompleted?.Invoke(result);
        }
        finally { if (!published) Destroy(texture); }
    }

    [Header("Network Configuration")]
    public string serverUrl = "http://192.168.80.138:8081";

    [Header("Generazione AI")]
    [TextArea(2, 4)]
    public string aiPrompt = "A modern wooden chair";

    [Header("Runtime UI")]
    public bool autoCreateGenerationUI = true;

    public event Action GenerationStarted;
    public event Action<GeneratedImageResult> GenerationCompleted;
    public event Action<string> GenerationFailed;

    private bool isProcessing = false;
    private static string sessionPrompt;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSessionPrompt() { sessionPrompt = null; }
    private void Awake()
    {
        if (sessionPrompt != null) aiPrompt = sessionPrompt;
    }
    private void Update()
    {
        sessionPrompt = aiPrompt ?? "";
    }
    private void OnDisable()
    {
        sessionPrompt = aiPrompt ?? "";
    }
    private void Start()
    {
        if (autoCreateGenerationUI && GetComponent<GenerationHistoryUI>() == null)
        {
            gameObject.AddComponent<GenerationHistoryUI>();
        }
    }

    // =========================
    // PROMPT VOICE
    // =========================

    public void SetPromptFromDictation(string transcribedText)
    {
        if (GenerationHistoryUI.IsImageEditing) return;
        aiPrompt = transcribedText;
    }

    public void AppendToPromptFromDictation(string transcribedText)
    {
        if (GenerationHistoryUI.IsImageEditing) return;
        if (!string.IsNullOrEmpty(aiPrompt) && !aiPrompt.EndsWith(" "))
            aiPrompt += " ";

        aiPrompt += transcribedText;
    }

    public void ClearPrompt()
    {
        aiPrompt = "";
    }

    // =========================
    // SEND TO SERVER
    // =========================

    public void InviaAFlask(string percorsoImmagineSalvata)
    {
        if (isProcessing) return;
        if (!File.Exists(percorsoImmagineSalvata))
        {
            Debug.LogError("File non trovato: " + percorsoImmagineSalvata);
            return;
        }

        StartCoroutine(UploadSketch(percorsoImmagineSalvata));
    }

    private string RemoveDataUrlPrefix(string base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return "";
        }

        int commaIndex = base64.IndexOf(',');
        return commaIndex >= 0 ? base64.Substring(commaIndex + 1) : base64;
    }
}

[Serializable]
public class GeneratedImageResult
{
    public GeneratedImageResult CopyWithoutTexture()
    {
        var copy = (GeneratedImageResult)MemberwiseClone();
        copy.texture = null;
        return copy;
    }
    public bool isEdited;
    public float strength;
    public float startPercent;
    public float endPercent;
    public float cfg;
    public int steps;
    public long seed;
    // Remote backend path, distinct from the PNG saved locally for history.
    public string serverImagePath;
    public string serverSessionId;
    public string serverBaseUrl;
    public Texture2D texture;
    public byte[] imageBytes;
    public string imagePath;
    public string sourceSketchPath;
    public string prompt;
    public string promptUsato;
    public string generatedAt;
}
