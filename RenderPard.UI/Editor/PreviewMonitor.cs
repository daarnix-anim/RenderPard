using System.Windows;
using System.Windows.Media;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

// One WPF decoder per active track, plus a paused standby player for the next shot.
// Transparent footage uses a separate BGRA stream because MediaPlayer discards alpha.
public sealed class PreviewMonitor : FrameworkElement
{
    private sealed class Slot(EditClip clip, string path)
    {
        public readonly MediaPlayer Player = new() { ScrubbingEnabled = true, Volume = 0 };
        public readonly string Path = path;
        public EditClip Clip = clip;
        public AlphaPreview? Alpha;
        public long LastSeek;
        public bool Ready;
        public bool Running;
        public bool Closed;
        public void Close()
        {
            Closed = true;
            Alpha?.Dispose();
            Player.Close();
        }
    }

    private Slot?[] _playing = new Slot?[4];
    private Slot?[] _next = new Slot?[4];
    private EditClip[][] _tracks = [[], [], [], []];
    private EditSequence _sequence = new();
    private double _time;
    private bool _running;
    internal PreviewCache? Cache { get; set; }
    internal event Action<string>? Message;

    internal void SetSequence(EditSequence sequence)
    {
        sequence = sequence.PlaybackPlan();
        bool rebuild = _sequence.Clips != sequence.Clips;
        _sequence = sequence;
        if (!rebuild && sequence.Levels.Count == _tracks.Length) return;
        int count = sequence.Levels.Count;
        for (int i = count; i < _playing.Length; i++) { _playing[i]?.Close(); _next[i]?.Close(); }
        Array.Resize(ref _playing,count);
        Array.Resize(ref _next,count);
        _tracks = sequence.Lanes.Select(l => sequence.Track(l).ToArray()).ToArray();
        InvalidateVisual();
    }

    private Slot Open(EditClip clip, string path)
    {
        var slot = new Slot(clip, path);
        if (clip.Source.Alpha && _sequence.IsVideo(clip.Lane))
        {
            slot.Alpha = new AlphaPreview(clip.Source,InvalidateVisual,ex => Message?.Invoke(ex.Message));
            slot.Alpha.Seek(clip.In);
            if (!clip.Source.HasAudio) return slot;
        }
        var player = slot.Player;
        player.MediaOpened += (_, _) =>
        {
            if (slot.Closed) return;
            slot.Ready = true;
            player.Pause();
            player.Position = TimeSpan.FromSeconds(slot.Clip.In);
            if (_playing[(int)slot.Clip.Lane] == slot)
            {
                Align(slot, true);
                InvalidateVisual();
            }
        };
        player.MediaFailed += (_, _) =>
        {
            if (slot.Closed || Cache == null) return;
            if (slot.Path == clip.Source.Path) _ = Cache.ProxyAsync(clip.Source);
            else Message?.Invoke($"Ошибка предпросмотра · {clip.Source.Name}");
        };
        player.Open(new Uri(path, UriKind.Absolute));
        return slot;
    }

    private void Align(Slot slot, bool seek)
    {
        slot.Alpha?.Seek(slot.Clip.SourceTime(_time));
        if (!slot.Ready) return;
        var player = slot.Player;
        double target = slot.Clip.SourceTime(_time);
        double gain = _sequence.Gain(slot.Clip) * slot.Clip.Envelope(_time-slot.Clip.Start,true);
        if (player.SpeedRatio != slot.Clip.Rate) player.SpeedRatio = slot.Clip.Rate;
        if (player.Volume != gain) player.Volume = gain;
        // Give long-GOP decoders time to settle before correcting clock drift.
        long now = Environment.TickCount64;
        if (seek || slot.Running != _running ||
            (_running && now - slot.LastSeek > 750 && Math.Abs(player.Position.TotalSeconds - target) > .18))
        {
            player.Position = TimeSpan.FromSeconds(target);
            slot.LastSeek = now;
        }
        if (slot.Running == _running) return;
        if (_running) player.Play(); else player.Pause();
        slot.Running = _running;
    }

    internal void Sync(double time, bool running, bool seek = false)
    {
        _time = time;
        _running = running;
        for (int i = 0; i < _tracks.Length; ++i)
        {
            var clips = _tracks[i];
            int lo = 0, hi = clips.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (clips[mid].End <= time) lo = mid + 1; else hi = mid;
            }
            EditClip? clip = lo < clips.Length && clips[lo].Start <= time ? clips[lo++] : null;
            Slot? active = _playing[i];
            string? path = clip == null ? null : Cache?.Resolve(clip.Source.Path) ?? clip.Source.Path;
            bool changed = active?.Clip.Id != clip?.Id || active?.Path != path;
            if (changed || clip is { OpacityRamp: > 0 } or { FadeIn: > 0 } or { FadeOut: > 0 }) InvalidateVisual();
            if (changed)
            {
                if (active != null && active.Path == path && _next[i]?.Clip.Id != clip?.Id)
                    active.Clip = clip!;
                else
                {
                    active?.Close();
                    if (clip == null) active = null;
                    else if (_next[i] is { } next && next.Clip.Id == clip.Id && next.Path == path)
                    {
                        active = next;
                        _next[i] = null;
                    }
                    else active = Open(clip, path!);
                    _playing[i] = active;
                }
            }
            if (active != null)
            {
                active.Clip = clip!;
                Align(active, seek || changed);
            }

            var upcoming = lo < clips.Length && clips[lo].Start - time < 1.5 ? clips[lo] : null;
            if (_next[i] != null && _next[i]!.Clip != upcoming)
            {
                _next[i]!.Close();
                _next[i] = null;
            }
            if (running && upcoming != null && _next[i] == null)
                _next[i] = Open(upcoming, Cache?.Resolve(upcoming.Source.Path) ?? upcoming.Source.Path);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
        foreach (var slot in _playing.Where(s => s != null).OrderBy(s => s!.Clip.Layer ?? (int)s.Clip.Lane).ThenBy(s => s!.Clip.Start))
        {
            if (slot == null || !_sequence.IsVideo(slot.Clip.Lane)) continue;
            var clip = slot.Clip;
            var source = clip.Source;
            double scale = clip.Scale * Math.Min(ActualWidth / source.Width, ActualHeight / source.Height);
            double width = source.Width * scale, height = source.Height * scale;
            if (clip.Frame.Fill) { width = clip.Scale * ActualWidth; height = clip.Scale * ActualHeight; }
            var rect = new Rect((ActualWidth - width) * clip.X, (ActualHeight - height) * clip.Y, width, height);
            if (clip.OpacityRamp > 0) dc.PushOpacity(Math.Clamp((_time-clip.Start)/clip.OpacityRamp,0,1));
            var picture = rect;
            if (clip.Frame.Fill)
            {
                var area = clip.Frame.Area(source,_sequence.Width,_sequence.Height);
                dc.PushClip(new RectangleGeometry(rect));
                picture = new Rect(rect.X - area.Left * width / area.Width, rect.Y - area.Top * height / area.Height,
                    source.Width * width / area.Width, source.Height * height / area.Height);
            }
            if (slot.Alpha != null) dc.DrawImage(slot.Alpha.Frame,picture);
            else if (slot.Ready) dc.DrawVideo(slot.Player,picture);
            if (clip.Frame.Fill) dc.Pop();
            double opacity = 1 - clip.Envelope(_time - clip.Start,false);
            if (opacity > 0)
                dc.DrawRectangle(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + clip.Color)) { Opacity = opacity },null,rect);
            if (clip.OpacityRamp > 0) dc.Pop();
        }
    }

    internal void Close()
    {
        foreach (var slot in _playing.Concat(_next)) slot?.Close();
        Array.Clear(_playing);
        Array.Clear(_next);
        Cache = null;
    }
}
