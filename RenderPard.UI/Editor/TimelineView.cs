using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

// One clipped drawing surface for all tracks. The playhead is a separate visual in the window.
public sealed class TimelineView : FrameworkElement
{
    internal const int Ruler = 26, Row = 48;
    internal static readonly Lane[] Rows = [Lane.Cutaway, Lane.Video, Lane.Music, Lane.Voice];
    private static readonly Brush[] Ink = [Paint("#38688F"), Paint("#565090"), Paint("#19695F"), Paint("#92475C")];
    private static readonly Brush[] Accent = [Paint("#8ECAFF"), Paint("#BAB2FF"), Paint("#77E3C9"), Paint("#FFB1BE")];
    private static readonly Brush Background = Paint("#111317"), Alternating = Paint("#171A20"), Grid = Paint("#292D35"),
        Highlight = Paint("#FFB54A"), Subtle = Paint("#A4AAB6"), Shade = Paint("#8206090B");
    private static readonly Typeface Face = new("Segoe UI");
    private static Brush Paint(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    internal EditSequence Sequence { get; set; } = new();
    internal Guid Selected { get; set; }
    internal double Offset { get; set; }
    internal double Scale { get; set; } = 50;
    internal Dictionary<string, float[]> Peaks { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, ImageSource> Stills { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal event Action<double>? Seek;
    internal event Action<EditSequence?, double>? TrimPreview;
    internal event Action<Guid>? SelectClip;
    internal event Action<EditSequence>? Edited;
    internal event Action<double, double>? Zoom;
    internal event Action<string>? Message;
    internal bool Dragging => IsMouseCaptured;
    internal double X(double time) => (time - Offset) * Scale;
    internal double Time(double x) => Math.Max(0, Offset + x / Scale);
    internal static Lane? LaneAt(double y) => y >= Ruler && y < Ruler + Row * 4 ? Rows[(int)((y - Ruler) / Row)] : null;
    private EditClip? _drag;
    private Point _origin;
    private int _edge;
    private bool _moving;
    private EditSequence? _pending;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 1 || h < 1) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string text, double x, double y, double width, Brush brush, int size = 11)
        {
            if (width <= 5) return;
            var t = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, dpi)
                { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(t, new Point(x, y));
        }
        dc.DrawRectangle(Background, null, new Rect(0, 0, w, h));
        for (int i = 0; i < 4; i++)
            dc.DrawRectangle(Alternating, null, new Rect(0, Ruler + i * Row, w, Row - 1));
        double[] ticks = [.05, .1, .2, .5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 3600, 7200, 14400, 86400];
        double tick = ticks.FirstOrDefault(t => t * Scale >= 76, 86400);
        for (double t = Math.Floor(Offset / tick) * tick; t < Time(w); t += tick)
        {
            double x = X(t);
            dc.DrawRectangle(Grid, null, new Rect(x, 6, 1, h - 6));
            for (int j = 1; j < 5; j++) dc.DrawRectangle(Grid, null, new Rect(x + j * tick * Scale / 5, Ruler - 7, 1, 6));
            var ts = TimeSpan.FromSeconds(t);
            Label($"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}" + (tick < 1 ? $".{ts.Milliseconds / 10:00}" : ""),
                x + 5, 4, 88, Subtle, 10);
        }

        var view = _pending ?? Sequence;
        foreach (var clip in view.Clips)
        {
            double left = X(clip.Start), right = X(clip.End);
            if (right < 0 || left >= w) continue;
            int lane = (int)clip.Lane;
            double top = Ruler + Array.IndexOf(Rows, clip.Lane) * Row + 3;
            bool selected = clip.Id == Selected;
            var rect = new Rect(left + 1, top, Math.Max(2, right - left - 2), Row - 7);
            dc.DrawRoundedRectangle(Ink[lane], null, rect, 4, 4);
            dc.PushClip(new RectangleGeometry(rect));
            double x = Math.Max(0, left) + 8;
            if (clip.Lane is Lane.Video or Lane.Cutaway && Stills.TryGetValue(clip.Source.Path, out var still) && right - x > 90)
            {
                dc.DrawImage(still, new Rect(x, top + 5, 54, 31));
                x += 62;
            }
            Label(clip.Source.Name, x, top + 3, Math.Min(w, right) - x - 6, Brushes.White);
            if (Peaks.TryGetValue(clip.Source.Path, out var samples))
            {
                var waveform = new StreamGeometry();
                using (var ctx = waveform.Open())
                {
                    for (double px = x; px < Math.Min(right - 5, w); px += 2)
                    {
                        double source = clip.In + (px - left) / Scale;
                        int index = Math.Clamp((int)(source / clip.Source.Duration * samples.Length), 0, samples.Length - 1);
                        double size = Math.Max(.5, Math.Sqrt(samples[index]) * 10);
                        ctx.BeginFigure(new Point(px, top + 28 - size), false, false);
                        ctx.LineTo(new Point(px, top + 28 + size), true, false);
                    }
                }
                dc.DrawGeometry(null, new Pen(Accent[lane], 1), waveform);
            }
            else Label($"{clip.Length:0.##} s", x, top + 21, right - x, Accent[lane], 10);
            if (view.Muted[lane] && lane >= 2) dc.DrawRectangle(Shade, null, rect);
            if (selected)
            {
                dc.DrawRoundedRectangle(null, new Pen(Highlight, 2.5), rect, 4, 4);
                foreach (double grip in new[] { left + 2, right - 5 })
                    dc.DrawRoundedRectangle(Highlight, null, new Rect(grip, top + 10, 3, 21), 1, 1);
            }
            dc.Pop();
        }
        double end = X(view.Duration);
        if (view.Duration > 0 && end < w)
        {
            dc.DrawRectangle(Shade, null, new Rect(Math.Max(0, end), Ruler, w - Math.Max(0, end), h - Ruler));
            dc.DrawRectangle(Subtle, null, new Rect(end, Ruler - 6, 1, h - Ruler + 6));
        }
    }

    private EditClip? Hit(Point point) => Sequence.Clips.FirstOrDefault(c =>
        c.Lane == LaneAt(point.Y) && c.Start <= Time(point.X) && Time(point.X) < c.End);

    private int Edge(EditClip clip, Point p)
    {
        double grip = Math.Min(8, clip.Length * Scale / 3);
        return p.X - X(clip.Start) < grip ? -1 : X(clip.End) - p.X < grip ? 1 : 0;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        _origin = e.GetPosition(this);
        _drag = Hit(_origin);
        _edge = _drag == null ? 0 : Edge(_drag, _origin);
        _moving = false;
        CaptureMouse();
        if (_drag != null) SelectClip?.Invoke(_drag.Id);
        Seek?.Invoke(Time(_origin.X));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (!Dragging)
        {
            var hit = Hit(p);
            Cursor = hit == null ? Cursors.Cross : Edge(hit, p) != 0 ? Cursors.SizeWE : Cursors.Hand;
            return;
        }
        if (_drag == null) { Seek?.Invoke(Time(p.X)); return; }
        double pixels = p.X - _origin.X;
        if (!_moving && Math.Abs(pixels) < 3) return;
        _moving = true;
        var c = _drag;
        double delta = Math.Round(pixels / Scale * Sequence.Fps) / Sequence.Fps;
        double min = Math.Min(c.Length, Math.Max(EditSequence.MinClip, 1 / Sequence.Fps));
        try
        {
            if (_edge < 0)
            {
                delta = Math.Clamp(delta, c.Lane == Lane.Video ? -c.In : -Math.Min(c.In, c.Start), c.Length - min);
                _pending = Sequence.Update(c with { In = c.In + delta, Start = c.Lane == Lane.Video ? c.Start : c.Start + delta });
            }
            else if (_edge > 0)
                _pending = Sequence.Update(c with { Out = Math.Clamp(c.Out + delta, Math.Min(c.In + min, c.Source.Duration), c.Source.Duration) });
            else if (c.Lane == Lane.Video)
            {
                int index = Sequence.Track(c.Lane).Count(other => other.Id != c.Id && Time(p.X) >= other.Start + other.Length / 2);
                _pending = Sequence.Reorder(c.Id, index);
            }
            else
            {
                double position = Math.Max(0, c.Start + delta);
                foreach (var other in Sequence.Track(c.Lane).Where(other => other.Id != c.Id))
                {
                    if (Math.Abs(position - other.End) * Scale < 6) position = other.End;
                    if (Math.Abs(position + c.Length - other.Start) * Scale < 6) position = other.Start - c.Length;
                }
                _pending = Sequence.Update(c with { Start = Math.Max(0, position) });
            }
            var preview = _pending.Find(c.Id)!;
            if (_edge != 0 && c.Source.HasVideo && c.Lane is Lane.Video or Lane.Cutaway)
                TrimPreview?.Invoke(_pending, _edge < 0 ? preview.Start : Math.Max(preview.Start, preview.End - 1 / Sequence.Fps));
            Message?.Invoke($"{preview.Source.Name}   ·   {preview.Start:0.###} — {preview.End:0.###} s   /   {preview.Length:0.###} s");
        }
        catch (InvalidDataException ex) { _pending = null; TrimPreview?.Invoke(null, 0); Message?.Invoke(ex.Message); }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var result = _pending;
        ReleaseMouseCapture();
        if (result != null) Edited?.Invoke(result);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_edge != 0) TrimPreview?.Invoke(null, 0);
        _pending = null;
        _drag = null;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Dragging) return;
        Zoom?.Invoke(e.Delta > 0 ? 1.35 : 1 / 1.35, e.GetPosition(this).X);
        e.Handled = true;
    }
}
