using System.Windows;
using System.Windows.Media;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

// One WPF decoder per active track, plus a paused standby player for the next shot.
// The clock belongs to the project. Seeking never starts an export or a new FFmpeg process.
public sealed class PreviewMonitor : FrameworkElement
{
    private sealed class Slot(EditClip clip, string path)
    {
        public readonly MediaPlayer Player = new() { ScrubbingEnabled = true, Volume = 0 };
        public readonly string Path = path;
        public EditClip Clip = clip;
        public long LastSeek;
        public bool Ready;
        public bool Running;
        public bool Closed;
        public void Close()
        {
            Closed = true;
            Player.Close();
        }
    }

    private readonly Slot?[] _playing = new Slot?[4];
    private readonly Slot?[] _next = new Slot?[4];
    private EditClip[][] _tracks = [[], [], [], []];
    private EditSequence _sequence = new();
    private double _time;
    private bool _running;
    private Slot? _visible;
    internal PreviewCache? Cache { get; set; }
    internal event Action<string>? Message;

    internal void SetSequence(EditSequence sequence)
    {
        bool rebuild = _sequence.Clips != sequence.Clips;
        _sequence = sequence;
        if (!rebuild) return;
        _tracks = Enum.GetValues<Lane>().Select(l => sequence.Track(l).ToArray()).ToArray();
        InvalidateVisual();
    }

    private Slot Open(EditClip clip, string path)
    {
        var slot = new Slot(clip, path);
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
        if (!slot.Ready) return;
        var player = slot.Player;
        double target = slot.Clip.SourceTime(_time);
        double gain = _sequence.Gain(slot.Clip);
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
        var visible = _playing[(int)Lane.Cutaway] ?? _playing[(int)Lane.Video];
        if (_visible != visible)
        {
            _visible = visible;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
        if (_visible is not { Ready: true } slot) return;
        var source = slot.Clip.Source;
        double scale = Math.Min(ActualWidth / source.Width, ActualHeight / source.Height);
        double width = source.Width * scale, height = source.Height * scale;
        dc.DrawVideo(slot.Player, new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height));
    }

    internal void Close()
    {
        foreach (var slot in _playing.Concat(_next)) slot?.Close();
        Array.Clear(_playing);
        Array.Clear(_next);
        _visible = null;
        Cache = null;
    }
}
