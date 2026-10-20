using System;

public static class PromptTextEditing
{
    public static string Insert(string text, string value, int anchor, int focus, int limit, out int caret)
    {
        text = text ?? "";
        int start = Math.Max(0, Math.Min(text.Length, Math.Min(anchor, focus)));
        int end = Math.Max(start, Math.Min(text.Length, Math.Max(anchor, focus)));
        value = value ?? "";
        if (limit > 0)
        {
            int available = Math.Max(0, limit - (text.Length - (end - start)));
            if (value.Length > available) value = value.Substring(0, available);
        }
        caret = start + value.Length;
        return text.Substring(0, start) + value + text.Substring(end);
    }

    public static string Backspace(string text, int anchor, int focus, out int caret)
    {
        text = text ?? "";
        anchor = Math.Max(0, Math.Min(text.Length, anchor));
        focus = Math.Max(0, Math.Min(text.Length, focus));
        if (anchor == focus && anchor > 0)
        {
            anchor--;
            if (anchor > 0 && char.IsLowSurrogate(text[anchor]) && char.IsHighSurrogate(text[anchor - 1])) anchor--;
        }
        return Insert(text, "", anchor, focus, 0, out caret);
    }
}
