using System.Collections.Generic;
using System.IO;
using UnityEngine;

// Retain image bytes and server metadata, never scene-owned textures.
public static class GenerationHistorySession
{
    private static readonly List<GeneratedImageResult> saved = new List<GeneratedImageResult>();
    private static string scene;
    private static int selectedIndex;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Reset() { saved.Clear(); scene = null; selectedIndex = 0; }

    public static void Save(string sceneName, List<GeneratedImageResult> history, GeneratedImageResult selected)
    {
        saved.Clear();
        scene = sceneName;
        selectedIndex = Mathf.Max(0, history.IndexOf(selected));
        foreach (var item in history)
        {
            var copy = item.CopyWithoutTexture();
            if ((copy.imageBytes == null || copy.imageBytes.Length == 0) && File.Exists(copy.imagePath))
                copy.imageBytes = File.ReadAllBytes(copy.imagePath);
            saved.Add(copy);
        }
    }

    public static GeneratedImageResult Restore(string sceneName, List<GeneratedImageResult> history)
    {
        if (scene != sceneName || saved.Count == 0) return null;
        GeneratedImageResult selected = null;
        for (int i = 0; i < saved.Count; i++)
        {
            var item = saved[i].CopyWithoutTexture();
            if (item.imageBytes == null || item.imageBytes.Length == 0) continue;
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!texture.LoadImage(item.imageBytes)) { Object.Destroy(texture); continue; }
            item.texture = texture;
            history.Add(item);
            if (i == selectedIndex) selected = item;
        }
        Reset();
        return selected ?? (history.Count > 0 ? history[0] : null);
    }
}
