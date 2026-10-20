using System;

// CPU mask shared by SAM2, brush and eraser. Coordinates use Unity's bottom-left origin.
public sealed class SelectionMaskBuffer
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int SelectedCount { get; private set; }
    public byte[] Pixels { get; private set; }

    public SelectionMaskBuffer(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException("width");
        Width = width; Height = height; Pixels = new byte[checked(width * height)];
    }

    public void Union(byte[] selection)
    {
        if (selection == null || selection.Length != Pixels.Length) throw new ArgumentException("Mask size mismatch");
        for (int i = 0; i < Pixels.Length; i++)
            if (selection[i] != 0 && Pixels[i] == 0) { Pixels[i] = 255; SelectedCount++; }
    }

    public void Stroke(int x0, int y0, int x1, int y1, int radius, bool erase)
    {
        radius = Math.Max(1, Math.Min(radius, Math.Max(Width, Height)));
        int distance = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        int steps = (int)Math.Ceiling((double)distance / Math.Max(1, radius / 3));
        for (int step = 0; step <= steps; step++)
        {
            double t = steps == 0 ? 0 : (double)step / steps;
            int cx = (int)Math.Round(x0 + (x1 - x0) * t);
            int cy = (int)Math.Round(y0 + (y1 - y0) * t);
            for (int y = Math.Max(0, cy - radius); y <= Math.Min(Height - 1, cy + radius); y++)
            for (int x = Math.Max(0, cx - radius); x <= Math.Min(Width - 1, cx + radius); x++)
            {
                int dx = x - cx, dy = y - cy;
                if (dx * dx + dy * dy > radius * radius) continue;
                int index = y * Width + x;
                byte value = erase ? (byte)0 : (byte)255;
                if (Pixels[index] == value) continue;
                Pixels[index] = value;
                SelectedCount += erase ? -1 : 1;
            }
        }
    }
}
