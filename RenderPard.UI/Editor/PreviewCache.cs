using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RenderPard.Core;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

// One background analysis worker and one proxy encoder. Never run either per slider tick.
internal sealed class PreviewCache : IDisposable
{
    private readonly TimelineView _timeline;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _analysis = new(1);
    private readonly SemaphoreSlim _transcode = new(1);
    private readonly HashSet<string> _scanned = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _proxies = new(StringComparer.OrdinalIgnoreCase);
    private readonly FFmpegWrapper _engine = new();
    internal event Action<string>? Message;
    internal event Action<string>? ProxyReady;
    internal PreviewCache(TimelineView timeline) => _timeline = timeline;
    internal string Resolve(string source) => _proxies.GetValueOrDefault(source, source);

    internal async Task ProxyAsync(MediaSource media)
    {
        if (!_requested.Add(media.Path)) return;
        var ct = _stop.Token;
        string path = Path.Combine(Path.GetTempPath(), $"rp_preview_{Guid.NewGuid():N}" + (media.HasVideo ? ".mp4" : ".m4a"));
        try
        {
            Message?.Invoke($"Прокси  ·  {media.Name} …");
            await _transcode.WaitAsync(ct);
            try { await Task.Run(() => _engine.CreateProxyAsync(media, path, ct), ct); }
            finally { _transcode.Release(); }
            ct.ThrowIfCancellationRequested();
            _proxies[media.Path] = path;
            ProxyReady?.Invoke(media.Path);
            Message?.Invoke($"Прокси готов  ·  {media.Name}");
        }
        catch (OperationCanceledException) { OutputPaths.TryDelete(path); }
        catch (Exception ex)
        {
            _requested.Remove(media.Path);
            OutputPaths.TryDelete(path);
            Message?.Invoke(ex.Message);
        }
    }

    internal async Task AnalyzeAsync(MediaSource media)
    {
        if (!_scanned.Add(media.Path)) return;
        var ct = _stop.Token;
        try
        {
            if (media.HasVideo)
            {
                var image = await Analyze(() => Thumbnail(media, ct), ct);
                if (image != null) _timeline.Stills[media.Path] = image;
                _timeline.InvalidateVisual();
            }
            if (media.HasAudio)
            {
                var levels = await Analyze(() => Waveform(media, ct), ct);
                _timeline.Peaks[media.Path] = levels;
                _timeline.InvalidateVisual();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    private async Task<T> Analyze<T>(Func<T> run, CancellationToken ct)
    {
        await _analysis.WaitAsync(ct);
        try { return await Task.Run(run, ct); }
        finally { _analysis.Release(); }
    }

    private static void ReadPipe(string args, Action<Stream> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(new ProcessStartInfo(FFmpegWrapper.ResolveFfmpegPath(), "-nostdin -loglevel quiet -threads 2 " + args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        })!;
        using var registration = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        });
        consume(p.StandardOutput.BaseStream);
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
    }

    private static ImageSource? Thumbnail(MediaSource media, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        ReadPipe($"-i \"{media.Path}\" -map 0:V:0 -vf scale=160:90:force_original_aspect_ratio=decrease,pad=160:90:(ow-iw)/2:(oh-ih)/2 -frames:v 1 -c:v mjpeg -f image2pipe pipe:1",
            s => s.CopyTo(bytes), ct);
        if (bytes.Length == 0) return null;
        bytes.Position = 0;
        var image = BitmapDecoder.Create(bytes, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        image.Freeze();
        return image;
    }

    private static float[] Waveform(MediaSource media, CancellationToken ct)
    {
        var peaks = new float[(int)Math.Clamp(media.Duration * 50, 128, 12000)];
        long position = 0;
        ReadPipe($"-i \"{media.Path}\" -vn -map 0:a:0 -ac 1 -ar 4000 -f s16le pipe:1", s =>
        {
            byte[] buffer = new byte[16384];
            int n;
            while ((n = s.ReadAtLeast(buffer, buffer.Length, false)) > 0)
            {
                for (int i = 0; i + 1 < n; i += 2)
                {
                    int bin = (int)Math.Min(peaks.Length - 1, position++ * peaks.Length / (4000 * media.Duration));
                    peaks[bin] = Math.Max(peaks[bin], Math.Abs(BitConverter.ToInt16(buffer, i) / 32768f));
                }
            }
        }, ct);
        return peaks;
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var path in _proxies.Values) OutputPaths.TryDelete(path);
    }
}
