using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// Canvas buttons use the same Meta PointableCanvasModule as the rest of the panel.
public class RuntimePromptKeyboard : MonoBehaviour
{
    public static bool IsOpen { get; private set; }
    private GameObject panel;
    private TMP_InputField target;
    private TextMeshProUGUI preview;
    private int anchor;
    private int focus;
    private bool shift;
    private bool writing;
    private readonly List<KeyValuePair<TextMeshProUGUI, string>> characterLabels = new List<KeyValuePair<TextMeshProUGUI, string>>();

    public void Bind(TMP_InputField field)
    {
        field.onSelect.AddListener(_ => Open(field));
        var trigger = field.gameObject.AddComponent<EventTrigger>();
        var click = new EventTrigger.Entry { eventID = EventTriggerType.PointerClick };
        click.callback.AddListener(_ => Open(field));
        trigger.triggers.Add(click);
    }

    private void Open(TMP_InputField field)
    {
        if (panel == null) Build();
        if (target != null) target.onValueChanged.RemoveListener(RefreshText);
        target = field;
        anchor = field.selectionStringAnchorPosition;
        focus = field.selectionStringFocusPosition;
        target.onValueChanged.AddListener(RefreshText);
        panel.SetActive(true);
        panel.transform.SetAsLastSibling();
        IsOpen = true;
        RefreshText(field.text);
    }

    public void Close()
    {
        if (target != null) target.onValueChanged.RemoveListener(RefreshText);
        target = null;
        if (panel != null) panel.SetActive(false);
        IsOpen = false;
    }

    private void RefreshText(string value)
    {
        preview.text = string.IsNullOrEmpty(value) ? "Scrivi il prompt..." : value;
        if (!writing && target != null)
        {
            anchor = target.selectionStringAnchorPosition;
            focus = target.selectionStringFocusPosition;
        }
    }

    private void Insert(string value)
    {
        if (target == null) { Close(); return; }
        string text = PromptTextEditing.Insert(target.text, value, anchor, focus, target.characterLimit, out int caret);
        Write(text, caret);
    }

    private void Delete()
    {
        if (target == null) return;
        string text = PromptTextEditing.Backspace(target.text, anchor, focus, out int caret);
        Write(text, caret);
    }

    private void Write(string text, int caret)
    {
        writing = true;
        target.text = text;
        anchor = focus = caret;
        target.selectionStringFocusPosition = target.selectionStringAnchorPosition = caret;
        writing = false;
        preview.text = text;
    }

    private void Move(int delta)
    {
        if (target == null) return;
        anchor = focus = Mathf.Clamp(focus + delta, 0, target.text.Length);
        target.selectionStringFocusPosition = target.selectionStringAnchorPosition = focus;
    }

    private void LateUpdate()
    {
        if (target != null && target.isFocused && !writing)
        {
            anchor = target.selectionStringAnchorPosition;
            focus = target.selectionStringFocusPosition;
        }
    }

    private void Build()
    {
        panel = Rect("PromptKeyboard", transform, new Vector2(370, 300));
        var rect = (RectTransform)panel.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = Vector2.zero;
        // Keep every row near the canvas centre. Taller pages (Mesh 3D) extend
        // beyond the Meta interaction surface, so their bottom is not clickable.
        panel.AddComponent<LayoutElement>().ignoreLayout = true;
        var background = panel.AddComponent<Image>();
        background.color = new Color(0.06f, 0.08f, 0.12f, 1f);
        var layout = panel.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(8, 8, 8, 8);
        layout.spacing = 4;
        layout.childControlWidth = true; layout.childControlHeight = false;
        layout.childForceExpandWidth = true; layout.childForceExpandHeight = false;
        preview = Label(Rect("CurrentPrompt", panel.transform, new Vector2(0, 44)), "", 14);
        preview.textWrappingMode = TextWrappingModes.Normal;
        preview.overflowMode = TextOverflowModes.Ellipsis;
        foreach (string row in new[] { "1234567890", "qwertyuiop", "asdfghjkl", "zxcvbnm,." })
        {
            Transform parent = Row();
            foreach (char character in row)
            {
                string key = character.ToString();
                TextMeshProUGUI label = Key(parent, key, () => Insert(shift ? key.ToUpperInvariant() : key));
                characterLabels.Add(new KeyValuePair<TextMeshProUGUI, string>(label, key));
            }
        }
        Transform accents = Row();
        foreach (string key in new[] { "à", "è", "é", "ì", "ò", "ù", "'", "-", "?" })
            Key(accents, key, () => Insert(key));
        Transform controls = Row();
        Key(controls, "Maiusc", () =>
        {
            shift = !shift;
            foreach (var pair in characterLabels) pair.Key.text = shift ? pair.Value.ToUpperInvariant() : pair.Value;
        });
        Key(controls, "Spazio", () => Insert(" "));
        Key(controls, "Canc", Delete);
        Key(controls, "<", () => Move(-1));
        Key(controls, ">", () => Move(1));
        Key(controls, "Fine", Close);
    }

    private Transform Row()
    {
        GameObject row = Rect("Keys", panel.transform, new Vector2(0, 36));
        var layout = row.AddComponent<HorizontalLayoutGroup>();
        layout.spacing = 3;
        layout.childControlWidth = layout.childControlHeight = true;
        layout.childForceExpandWidth = layout.childForceExpandHeight = true;
        return row.transform;
    }
    private TextMeshProUGUI Key(Transform parent, string caption, UnityEngine.Events.UnityAction action)
    {
        GameObject key = Rect("Key_" + caption, parent, Vector2.zero);
        var image = key.AddComponent<Image>(); image.color = new Color(0.2f, 0.25f, 0.33f, 1f);
        var button = key.AddComponent<Button>(); button.targetGraphic = image;
        button.navigation = new Navigation { mode = Navigation.Mode.None };
        button.onClick.AddListener(action);
        GameObject labelObject = Rect("Label", key.transform, Vector2.zero);
        var rect = (RectTransform)labelObject.transform;
        rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        return Label(labelObject, caption, 13);
    }
    private static TextMeshProUGUI Label(GameObject obj, string text, int size)
    {
        var label = obj.AddComponent<TextMeshProUGUI>();
        label.text = text; label.fontSize = size; label.color = Color.white;
        label.alignment = TextAlignmentOptions.Center;
        label.raycastTarget = false;
        return label;
    }
    private static GameObject Rect(string name, Transform parent, Vector2 size)
    {
        var obj = new GameObject(name, typeof(RectTransform));
        obj.transform.SetParent(parent, false);
        ((RectTransform)obj.transform).sizeDelta = size;
        return obj;
    }
    private void OnDisable() => Close();
    private void OnDestroy() => Close();
}
