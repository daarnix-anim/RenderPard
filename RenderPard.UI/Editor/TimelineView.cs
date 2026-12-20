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
    internal bool StretchEdge { get; set; }
    internal Lane[] Rows = [Lane.Cutaway, Lane.Video, Lane.Music, Lane.Voice];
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
    internal Lane? LaneAt(double y) => y >= Ruler && y < Ruler + Row * 4 ? Rows[(int)((y - Ruler) / Row)] : null;
    private EditClip? _drag;
    private Point _origin;
    private int _edge;
    private bool _fade, _audio, _single, _reset;
    private double _initial;
    private bool? _drop;
    internal bool? NewLaneAt(double y) => y >= -10 && y < Ruler ? true :
        y >= Ruler + 4*Row - 5 && y <= Ruler + 4*Row + 35 ? false : null;

    internal void DropHint(bool? video)
    {
        if (_drop == video) return;
        _drop = video;
        InvalidateVisual();
    }

    private bool Handle(EditClip c, Point p, out bool audio)
    {
        double dy = p.Y - Ruler - Array.IndexOf(Rows,c.Lane)*Row;
        audio = !Sequence.IsVideo(c.Lane) || dy > Row/2;
        if (audio && (c.VideoOnly || !c.Source.HasAudio)) return false;
        return (dy <= 14 || dy >= Row-14 && audio && Sequence.IsVideo(c.Lane)) &&
            Math.Min(p.X-X(c.Start),X(c.End)-p.X) <= Math.Min(14,c.Length*Scale/2);
    }

    private double FadeValue(EditClip c)
    {
        bool left = _edge < 0;
        var other = Sequence.Neighbour(c,left);
        if (!_single && other != null)
        {
            var right = left ? c : other;
            return (_audio ? right.Crossfade : right.Dissolve)/2;
        }
        return _audio ? left ? c.AudioIn : c.AudioOut : left ? c.FadeIn : c.FadeOut;
    }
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
            int row = Array.IndexOf(Rows, clip.Lane);
            if (row < 0) continue;
            lane = lane < 4 ? lane : view.IsVideo(clip.Lane) ? 1 : 2;
            double top = Ruler + row * Row + 3;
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
            if (!clip.VideoOnly && Peaks.TryGetValue(clip.Source.Path, out var samples))
            {
                var waveform = new StreamGeometry();
                using (var ctx = waveform.Open())
                {
                    for (double px = x; px < Math.Min(right - 5, w); px += 2)
                    {
                        double source = clip.In + (px - left) * clip.Rate / Scale;
                        int index = Math.Clamp((int)(source / clip.Source.Duration * samples.Length), 0, samples.Length - 1);
                        double size = Math.Max(.5, Math.Sqrt(samples[index]) * 10);
                        ctx.BeginFigure(new Point(px, top + 28 - size), false, false);
                        ctx.LineTo(new Point(px, top + 28 + size), true, false);
                    }
                }
                dc.DrawGeometry(null, new Pen(Accent[lane], 1), waveform);
            }
            else Label($"{clip.Length:0.##} s", x, top + 21, right - x, Accent[lane], 10);
            if (view.Muted[(int)clip.Lane]) dc.DrawRectangle(Shade, null, rect);
            bool video = view.IsVideo(clip.Lane);
            bool sound = clip.Source.HasAudio && !clip.VideoOnly;
            void DrawFade(double start, double endFade, double join, bool audio)
            {
                var color = audio ? Brushes.Aquamarine : Highlight;
                var pen = new Pen(color,1.5);
                double baseline = top + (video && sound ? audio ? 38 : 17 : 38);
                double high = top + (video && sound && audio ? 23 : 3);
                if (start > 0) dc.DrawLine(pen,new Point(left,baseline),new Point(Math.Min(right,left+start*Scale),high));
                if (endFade > 0) dc.DrawLine(pen,new Point(Math.Max(left,right-endFade*Scale),high),new Point(right,baseline));
                if (join > 0)
                {
                    double width = join * Scale / 2;
                    dc.DrawRectangle(Shade,null,new Rect(left,high,width,baseline-high));
                    dc.DrawLine(pen,new Point(left,(baseline+high)/2),new Point(left+width,high));
                    dc.DrawLine(pen,new Point(left,(baseline+high)/2),new Point(left+width,baseline));
                }
                if (right-left < 8) return;
                double r = Math.Min(4,(right-left)/6);
                double y = top + (video && audio ? 35 : 6);
                foreach (double xHandle in new[] {left+2+r,right-2-r})
                    dc.DrawEllipse(color,new Pen(Background,1),new Point(xHandle,y),r,r);
            }
            if (video) DrawFade(clip.FadeIn,clip.FadeOut,clip.Dissolve,false);
            if (sound) DrawFade(clip.AudioIn,clip.AudioOut,clip.Crossfade,true);
            if (selected)
            {
                dc.DrawRoundedRectangle(null, new Pen(Highlight, 2.5), rect, 4, 4);
                foreach (double grip in new[] { left + 2, right - 5 })
                    dc.DrawRoundedRectangle(Highlight, null, new Rect(grip, top + 10, 3, 21), 1, 1);
            }
            dc.Pop();
        }
        foreach (var clip in view.Clips)
        {
            int row = Array.IndexOf(Rows,clip.Lane);
            if (row < 0 || clip.Crossfade + clip.Dissolve <= 0) continue;
            bool both = view.IsVideo(clip.Lane) && clip.Source.HasAudio && !clip.VideoOnly;
            double top = Ruler + row*Row + 3;
            void Join(double duration, bool audio)
            {
                if (duration <= 0) return;
                double width = duration*Scale/2, x = X(clip.Start);
                double low = top + (both && !audio ? 17 : 38), high = top + (both && audio ? 23 : 3);
                var pen = new Pen(audio ? Brushes.Aquamarine : Highlight,1.5);
                dc.DrawRectangle(Shade,null,new Rect(x-width,high,width,low-high));
                dc.DrawLine(pen,new Point(x-width,high),new Point(x,(high+low)/2));
                dc.DrawLine(pen,new Point(x-width,low),new Point(x,(high+low)/2));
            }
            Join(clip.Dissolve,false);
            Join(clip.Crossfade,true);
        }
        if (_drop is bool addVideo)
        {
            double top = addVideo ? 0 : h-22;
            dc.DrawRectangle(addVideo ? Ink[0] : Ink[2],null,new Rect(0,top,w,22));
            Label(addVideo ? "＋ Новая видеодорожка" : "＋ Новая аудиодорожка",10,top+3,w-20,Brushes.White);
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
        _reset = e.ClickCount == 2;
        _fade = _drag != null && Handle(_drag,_origin,out _audio);
        if (_fade)
        {
            _edge = _origin.X < X(_drag!.Start + _drag.Length/2) ? -1 : 1;
            var adjacent = Sequence.Neighbour(_drag,_edge<0);
            _single = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || adjacent == null ||
                _audio && (!adjacent.Source.HasAudio || adjacent.VideoOnly);
            _initial = FadeValue(_drag);
        }
        _moving = false;
        CaptureMouse();
        if (_drag != null) SelectClip?.Invoke(_drag.Id);
        else Seek?.Invoke(Time(_origin.X));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (!Dragging)
        {
            var hit = Hit(p);
            if (hit != null && Handle(hit,p,out bool sound))
            {
                Cursor = Cursors.SizeWE;
                Message?.Invoke((sound ? "Звук" : "Видео") + "  ·  Потяните внутрь клипа. На стыке — смешивание, Shift — затухание, двойной щелчок — сброс.");
                return;
            }
            Cursor = hit == null ? Cursors.Cross : Edge(hit, p) != 0 ? Cursors.SizeWE : Cursors.Hand;
            return;
        }
        if (_drag == null) { Seek?.Invoke(Time(p.X)); return; }
        double pixels = p.X - _origin.X;
        if (!_moving && (p - _origin).Length < 3) return;
        _moving = true;
        var c = _drag;
        double delta = Math.Round(pixels / Scale * Sequence.Fps) / Sequence.Fps;
        double min = Math.Min(c.Length, Math.Max(EditSequence.MinClip, 1 / Sequence.Fps));
        try
        {
            if (_fade)
            {
                double d = Math.Max(0,_initial + (_edge < 0 ? delta : -delta));
                _pending = Sequence.DragFade(c,_edge<0,_audio,d*(_single ? 1 : 2),_single);
                var changed = _pending.Find(c.Id)!;
                double duration = _single ? (_audio ? _edge<0 ? changed.AudioIn : changed.AudioOut : _edge<0 ? changed.FadeIn : changed.FadeOut)
                    : (_audio ? (_edge<0 ? changed : _pending.Neighbour(changed,false)!).Crossfade
                              : (_edge<0 ? changed : _pending.Neighbour(changed,false)!).Dissolve);
                string title = _single ? "Затухание" : _audio ? "Кроссфейд" : "Наплыв";
                Message?.Invoke($"{title}   ·   {duration:0.###} с");
                TrimPreview?.Invoke(_pending, _edge < 0 ? c.Start+(_single ? duration/2 : 0) : c.End-(_single ? duration/2 : 0));
                InvalidateVisual();
                return;
            }
            bool? create = _edge == 0 ? NewLaneAt(p.Y) : null;
            DropHint(create == Sequence.IsVideo(c.Lane) ? create : null);
            if (_drop is bool video)
            {
                _pending = Sequence.AddTrack(video).Update(c with { Lane=(Lane)Sequence.Levels.Count, Start=Math.Max(0,c.Start+delta) });
            }
            else if (_edge != 0 && StretchEdge)
            {
                double length = Math.Clamp(c.Length + (_edge < 0 ? -delta : delta),
                    Math.Max(min, (c.Out - c.In) / 8), (c.Out - c.In) * 8);
                double start = _edge < 0 && !Sequence.Ripple ? c.End - length : c.Start;
                _pending = Sequence.Update(c with { Start = start, Rate = (c.Out - c.In) / length });
            }
            else if (_edge < 0)
            {
                delta = Math.Clamp(delta, Sequence.Ripple ? -c.In / c.Rate : -Math.Min(c.In / c.Rate, c.Start), c.Length - min);
                _pending = Sequence.Update(c with { In = Math.Max(0,c.In + delta * c.Rate), Start = Sequence.Ripple ? c.Start : c.Start + delta });
            }
            else if (_edge > 0)
                _pending = Sequence.Update(c with { Out = Math.Clamp(c.Out + delta * c.Rate, Math.Min(c.In + min * c.Rate, c.Source.Duration), c.Source.Duration) });
            else if (Sequence.Ripple && c.Lane == Lane.Video && LaneAt(p.Y) == Lane.Video)
            {
                int index = Sequence.Track(c.Lane).Count(other => other.Id != c.Id && Time(p.X) >= other.Start + other.Length / 2);
                _pending = Sequence.Reorder(c.Id, index);
            }
            else
            {
                var lane = LaneAt(p.Y) ?? c.Lane;
                if (Sequence.IsVideo(lane) != Sequence.IsVideo(c.Lane)) lane = c.Lane;
                double position = Math.Max(0, c.Start + delta);
                foreach (var other in Sequence.Track(lane).Where(other => other.Id != c.Id))
                {
                    if (Math.Abs(position - other.End) * Scale < 6) position = other.End;
                    if (Math.Abs(position + c.Length - other.Start) * Scale < 6) position = other.Start - c.Length;
                }
                _pending = Sequence.Update(c with { Lane = lane, Start = Math.Max(0, position) });
            }
            var preview = _pending.Find(c.Id)!;
            if (_edge != 0 && c.Source.HasVideo && Sequence.IsVideo(c.Lane))
                TrimPreview?.Invoke(_pending, _edge < 0 ? preview.Start : Math.Max(preview.Start, preview.End - 1 / Sequence.Fps));
            Message?.Invoke($"{preview.Source.Name}   ·   {preview.Start:0.###} — {preview.End:0.###} s   /   {preview.Length:0.###} s");
        }
        catch (InvalidDataException ex) { _pending = null; TrimPreview?.Invoke(null, 0); Message?.Invoke(ex.Message); }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var result = _pending;
        bool click = _drag != null && !_moving && !_fade;
        if (_fade && !_moving && _reset && _drag != null)
            result = Sequence.DragFade(_drag,_edge<0,_audio,0,_single);
        ReleaseMouseCapture();
        if (click) Seek?.Invoke(Time(_origin.X));
        if (result != null) Edited?.Invoke(result);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_edge != 0) TrimPreview?.Invoke(null, 0);
        DropHint(null);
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
