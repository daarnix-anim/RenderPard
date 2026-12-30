using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public static class YouTubeDownloader
{
    public static IReadOnlyList<int> Resolutions { get; } = [0, 2160, 1440, 1080, 720, 480, 360];

    internal static string Formats(int resolution)
    {
        if (!Resolutions.Contains(resolution)) throw new ArgumentOutOfRangeException(nameof(resolution));
        // For portrait streams the short side is width. Do not select a smaller portrait
        // stream just because its height also happens to be below the landscape cap.
        string[] filters = resolution == 0 ? [""] :
            [$"[height<={resolution}][aspect_ratio>=1]", $"[width<={resolution}]"];
        return string.Join("/", filters.Select(f => $"bv*[ext=mp4]{f}+ba[ext=m4a]")
            .Concat(filters.Select(f => $"b[ext=mp4]{f}")));
    }

    internal static ProcessStartInfo Command(string downloader, string runtime, string directory,
        YouTubeVideo video, VideoRange? range, int resolution = 0, bool checkOnly = false)
    {
        var info = new ProcessStartInfo(downloader)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            // ChromeHost is already reading cancellation messages from the browser pipe.
            RedirectStandardInput = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        void Add(params string[] args)
        {
            foreach (var arg in args) info.ArgumentList.Add(arg);
        }
        Add("--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-remote-components",
            "--no-js-runtimes", "--js-runtimes", "deno:" + runtime, "--encoding", "utf-8",
            "--quiet", "--progress", "--newline", "--progress-delta", "0.5",
            "--progress-template", "download:RP|%(progress.status)s|%(info.vcodec)s|%(info.acodec)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.speed)s",
            "--socket-timeout", "12", "--retries", "2", "--extractor-retries", "1", "--fragment-retries", "2",
            "--ffmpeg-location", FFmpegWrapper.ResolveFfmpegPath(),
            "--match-filter", "!is_live", "--format-sort-force", "-S", "res", "-f", Formats(resolution));
        if (checkOnly)
            Add("--simulate", "--print", "video:RP_TITLE|%(title)j");
        else
            Add("--print", "before_dl:RP_TITLE|%(title)j", "--print", "post_process:RP_MERGE|%(id)s", "--no-simulate",
                "--merge-output-format", "mp4", "-o", "video.%(ext)s");
        if (!checkOnly && range != null)
        {
            if (range.Start < TimeSpan.Zero || range.Duration <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(range));
            // Seek the remote streams before decoding. Re-encode the cut to avoid leading keyframe padding.
            Add("--download-sections", FormattableString.Invariant(
                    $"*{range.Start.TotalSeconds:0.###}-{range.End.TotalSeconds:0.###}"),
                // yt-dlp's socket timeout does not apply to FFmpeg's remote inputs (microseconds).
                "--force-keyframes-at-cuts", "--downloader-args", "ffmpeg_i:-rw_timeout 12000000",
                "--downloader-args",
                "ffmpeg_o:-c:v libx264 -preset veryfast -crf 18 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -progress pipe:2");
        }
        Add("--", "https://www.youtube.com/watch?v=" + video.Id);
        return info;
    }

    private static async Task<(string Downloader, string Runtime)> PrepareAsync(
        IProgress<DownloadProgress> progress, CancellationToken token)
    {
        progress.Report(new(DownloadStage.Downloader));
        var downloader = await YouTubeTools.DownloaderAsync(token);
        progress.Report(new(DownloadStage.Runtime));
        var runtime = await YouTubeTools.RuntimeAsync(token);
        progress.Report(new(DownloadStage.Connecting));
        return (downloader, runtime);
    }

    public static async Task CheckAsync(YouTubeVideo video, int resolution, IProgress<DownloadProgress> progress,
        CancellationToken token)
    {
        var (downloader, runtime) = await PrepareAsync(progress, token);
        var command = Command(downloader, runtime, AppContext.BaseDirectory, video, null, resolution, checkOnly: true);
        string title = await RunAsync(command, null, progress, TimeSpan.FromSeconds(45), token);
        if (string.IsNullOrEmpty(title)) throw new InvalidOperationException("No matching video");
    }

    public static async Task<string> DownloadAsync(YouTubeVideo video, VideoRange? range, int resolution,
        string folder, IProgress<DownloadProgress> progress, CancellationToken token, string? customName = null,
        bool localCut = false)
    {
        if (localCut && (range == null || range.Start < TimeSpan.Zero || range.Duration <= TimeSpan.Zero))
            throw new ArgumentException(nameof(range));
        var (downloader, runtime) = await PrepareAsync(progress, token);
        var directory = Directory.CreateDirectory(Path.Combine(folder,
            ".renderpard-" + Guid.NewGuid().ToString("N")));
        try
        {
            var remoteRange = localCut ? null : range;
            string title = await RunAsync(Command(downloader, runtime, directory.FullName, video, remoteRange, resolution),
                remoteRange, progress, TimeSpan.FromSeconds(90), token);
            var file = Path.Combine(directory.FullName, "video.mp4");
            if (localCut)
            {
                File.Move(file, Path.Combine(directory.FullName, "source.mp4"));
                await CutLocalAsync(directory.FullName, range!, progress, token);
            }
            progress.Report(new(DownloadStage.Checking));
            var probe = new TranscodeTask { SourceFilePath = file };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try { await new FFmpegWrapper().ProbeTaskAsync(probe, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(); }
            token.ThrowIfCancellationRequested();
            if (probe.Status == TranscodeTaskStatus.Failed || probe.VideoWidth == 0 || probe.DurationSeconds <= 0 ||
                (range != null && Math.Abs(probe.DurationSeconds - range.Duration.TotalSeconds) > 0.15))
                throw new InvalidDataException();
            int actual = Math.Min(probe.VideoWidth, probe.VideoHeight);
            if (actual <= 0 || (resolution != 0 && actual > resolution)) throw new InvalidDataException();
            if (customName != null)
            {
                if (Path.GetFileName(customName) != customName ||
                    !customName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(nameof(customName));
                string path = Path.Combine(folder, customName);
                File.Move(file, path);
                return path;
            }
            return SaveAutomatic(file, folder, title, video.Id, range, actual);
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task CutLocalAsync(string directory, VideoRange range,
        IProgress<DownloadProgress> progress, CancellationToken token)
    {
        var info = new ProcessStartInfo(FFmpegWrapper.ResolveFfmpegPath())
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] {
            "-nostdin", "-v", "error", "-ss", VideoRange.Display(range.Start), "-i", "source.mp4",
            "-t", VideoRange.Display(range.Duration), "-map", "0:v:0", "-map", "0:a:0?",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-progress", "pipe:2", "video.mp4" })
            info.ArgumentList.Add(arg);
        progress.Report(new(DownloadStage.Clip, 0));
        await RunAsync(info, range, progress, TimeSpan.FromSeconds(90), token);
    }

    internal static string SaveAutomatic(string source, string folder, string title, string id, VideoRange? range, int actual)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string clean = new(title.Select(c => invalid.Contains(c) || c is >= '\u202A' and <= '\u202E'
            ? ' ' : c).ToArray());
        clean = Regex.Replace(clean, @"\s+", " ").Trim(' ', '.');
        if (clean.Length > 100) clean = clean[..100].TrimEnd();
        if (clean.Length > 0 && char.IsHighSurrogate(clean[^1])) clean = clean[..^1];
        if (clean.Length == 0) clean = "YouTube " + id;
        if (Regex.IsMatch(clean, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]) *(?:\.|$)", RegexOptions.IgnoreCase))
            clean = "_" + clean;
        static string Stamp(TimeSpan t) => VideoRange.Display(t).Replace(':', '-').TrimEnd('0').TrimEnd('.');
        string section = range == null ? "" : $" [{Stamp(range.Start)} — {Stamp(range.End)}]";
        string stem = $"{clean}{section} [{actual}p]";
        for (int n = 1; ; n++)
        {
            string target = Path.Combine(folder, stem + (n == 1 ? "" : $" ({n})") + ".mp4");
            try { File.Move(source, target); return target; }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
    }

    internal static async Task<string> RunAsync(ProcessStartInfo info, VideoRange? range,
        IProgress<DownloadProgress> progress, TimeSpan idleLimit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        using var idle = new CancellationTokenSource(idleLimit);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
        using var registration = stop.Token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        bool checkOnly = info.ArgumentList.Contains("--simulate");
        string title = "", error = "";
        DownloadProgress? last = null;
        var gate = new object();
        // yt-dlp and FFmpeg can use different streams. Serialize updates to the native messaging pipe.
        void Report(DownloadProgress update)
        {
            lock (gate)
            {
                if (update.Stage == DownloadStage.Waiting && last != null) return;
                if (last?.Stage == update.Stage && last.Bytes == update.Bytes && last.Percent == update.Percent) return;
                last = update;
                idle.CancelAfter(range != null && update.Stage == DownloadStage.Waiting &&
                    idleLimit > TimeSpan.FromSeconds(25) ? TimeSpan.FromSeconds(25) : idleLimit);
                progress.Report(update);
            }
        }
        async Task ReadLines(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("RP_TITLE|", StringComparison.Ordinal))
                {
                    title = line["RP_TITLE|".Length..];
                    if (!checkOnly) Report(new(DownloadStage.Waiting));
                }
                else if (line.StartsWith("ERROR:", StringComparison.Ordinal)) error = line;
                else if (DownloadProgress.Parse(line, range) is { } update) Report(update);
            }
        }
        var done = Task.WhenAll(ReadLines(process.StandardOutput), ReadLines(process.StandardError), process.WaitForExitAsync());
        // A long merge may be silent. Count actual growth of the output, not periodic log messages.
        long previous = 0;
        while (await Task.WhenAny(done, Task.Delay(3000)) != done)
        {
            if (stop.IsCancellationRequested) break;
            if (checkOnly) continue;
            try
            {
                long size = new DirectoryInfo(info.WorkingDirectory).EnumerateFiles("video*").Sum(f => f.Length);
                if (size > previous) idle.CancelAfter(idleLimit);
                previous = size;
            }
            catch (IOException) { } // FFmpeg can rename a file between enumeration and stat.
        }
        await done;
        token.ThrowIfCancellationRequested();
        if (idle.IsCancellationRequested) throw new TimeoutException();
        // Windows FFmpeg returns AVERROR(ETIMEDOUT) as an unsigned process exit code.
        if (range != null && error.EndsWith("ffmpeg exited with code 4294967158", StringComparison.Ordinal))
            throw new TimeoutException();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return title.StartsWith('"') ? JsonSerializer.Deserialize<string>(title) ?? "" : "";
    }
}
