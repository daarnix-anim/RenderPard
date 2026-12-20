using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RenderPard.Core;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

// Demand-driven decoding. One frame in flight, one pending target. Keep the pipe for sequential reads.
internal sealed class AlphaPreview(MediaSource source, Action redraw, Action<Exception> error) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Process? _process;
    private double _target = -1, _last = -1;
    private bool _reading, _failed;
    private byte[]? _bytes;
    internal BitmapSource? Frame { get; private set; }

    internal async void Seek(double time)
    {
        if (_failed || _stop.IsCancellationRequested) return;
        double fps = Math.Clamp(source.Fps,1,30);
        _target = source.Still ? 0 : Math.Floor(time*fps)/fps;
        if (_reading || _target == _last) return;
        _reading = true;
        try
        {
            double ratio = Math.Min(1, 800d / Math.Max(source.Width,source.Height));
            int w = Math.Max(1,(int)(source.Width*ratio)), h = Math.Max(1,(int)(source.Height*ratio));
            _bytes ??= new byte[w*h*4];
            while (_last != _target && !_stop.IsCancellationRequested)
            {
                double target = _target;
                int count = (int)Math.Round((target - _last)*fps);
                if (_process == null || count < 1 || count > 6)
                {
                    StopPipe();
                    string decoder = Path.GetExtension(source.Path).Equals(".webm",StringComparison.OrdinalIgnoreCase) ? "-c:v libvpx-vp9 " : "";
                    string seek = target > 0 ? "-ss " + target.ToString(CultureInfo.InvariantCulture) + " " : "";
                    string filter = source.Still ? "" : "fps=" + fps.ToString(CultureInfo.InvariantCulture) + ",";
                    var args = $"-nostdin -loglevel error -threads 2 {seek}{decoder}-i \"{source.Path}\" -map 0:V:0 -an -vf {filter}scale={w}:{h} -pix_fmt bgra -f rawvideo pipe:1";
                    _process = Process.Start(new ProcessStartInfo(FFmpegWrapper.ResolveFfmpegPath(),args)
                        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                    count = 1;
                }
                var pipe = _process.StandardOutput.BaseStream;
                var ct = _stop.Token;
                await Task.Run(async () => {
                    for (int i=0; i<count; i++) await pipe.ReadExactlyAsync(_bytes,ct);
                },ct);
                if (ct.IsCancellationRequested) return;
                _last = target;
                Frame = BitmapSource.Create(w,h,96,96,PixelFormats.Bgra32,null,_bytes,w*4);
                redraw();
                if (source.Still) StopPipe();
            }
        }
        catch (EndOfStreamException) { StopPipe(); }
        catch (Exception ex) { StopPipe(); _failed = true; if (!_stop.IsCancellationRequested) error(ex); }
        finally { _reading = false; }
    }

    private void StopPipe()
    {
        if (_process == null) return;
        try { if (!_process.HasExited) _process.Kill(); }
        catch (System.ComponentModel.Win32Exception) { }
        _process.Dispose();
        _process = null;
    }
    public void Dispose() { _stop.Cancel(); StopPipe(); }
}
