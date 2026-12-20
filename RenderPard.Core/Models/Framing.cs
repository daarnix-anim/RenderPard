namespace RenderPard.Core.Models;

// Source pixels after rotation. Pan values are fractions of the usable travel.
public readonly record struct CropArea(int Left, int Top, int Width, int Height);
public sealed record Framing(bool Fill = false, double Zoom = 1, double X = .5, double Y = .5)
{
    public bool Valid => double.IsFinite(Zoom + X + Y) && Zoom is >= 1 and <= 10 &&
                         X is >= 0 and <= 1 && Y is >= 0 and <= 1;

    public CropArea Area(MediaSource source, int width, int height)
    {
        if (!Fill) return new(0,0,source.Width,source.Height);
        double factor = Math.Min((double)source.Width / width, (double)source.Height / height) / Zoom;
        int w = Math.Min(source.Width, Math.Max(2,(int)Math.Round(width * factor)));
        int h = Math.Min(source.Height, Math.Max(2,(int)Math.Round(height * factor)));
        return new((int)Math.Round((source.Width-w)*X), (int)Math.Round((source.Height-h)*Y), w, h);
    }
}
