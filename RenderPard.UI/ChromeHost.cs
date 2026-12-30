using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RenderPard.Core;

namespace RenderPard.UI;

internal static class ChromeHost
{
    internal const string Origin = "chrome-extension://cgoehhillpngbfcgeljbnalfdfejokno/";
    internal static string Version => typeof(ChromeHost).Assembly.GetName().Version!.ToString(3);

    // Report only an endpoint from this process, never credentials, paths or query strings.
    internal static string? ProxyEndpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!value.Contains("://")) value = "http://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Authority : null;
    }

    internal static string? EnvironmentProxy =>
        ProxyEndpoint(Environment.GetEnvironmentVariable("HTTPS_PROXY")) ??
        ProxyEndpoint(Environment.GetEnvironmentVariable("ALL_PROXY"));

    internal static void Register()
    {
        string manifest = Path.Combine(AppContext.BaseDirectory, "ru.anipard.renderpard.json");
        if (!File.Exists(manifest)) throw new FileNotFoundException(manifest);
        foreach (var browser in new[] { @"Google\Chrome", "Chromium" })
        {
            using var key = Registry.CurrentUser.CreateSubKey(
                $@"Software\{browser}\NativeMessagingHosts\ru.anipard.renderpard");
            key.SetValue("", manifest);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token,
        [MarshalAs(UnmanagedType.LPWStr)] out string path);

    private static string Downloads()
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out string folder));
        return Directory.CreateDirectory(Path.Combine(folder, "RenderPard")).FullName;
    }

    internal static bool ValidFileName(string name) =>
        name.Length is > 4 and <= 255 && name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Path.GetFileName(name) == name;

    internal static ProcessStartInfo FolderCommand(string folder, string? name)
    {
        if (name != null && !ValidFileName(name)) throw new InvalidDataException();
        string? path = name == null ? null : Path.Combine(folder, name);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        return new ProcessStartInfo(explorer, File.Exists(path) ? $"/select,\"{path}\"" : $"\"{folder}\"")
            { UseShellExecute = false };
    }

    internal static JsonElement Read(Stream input)
    {
        Span<byte> header = stackalloc byte[4];
        input.ReadExactly(header);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 1 or > 1024) throw new InvalidDataException();
        var bytes = new byte[size];
        input.ReadExactly(bytes);
        return JsonSerializer.Deserialize<JsonElement>(bytes);
    }

    internal static void Write(Stream output, string state, string? file = null, DownloadProgress? update = null)
    {
        var bytes = update == null ? JsonSerializer.SerializeToUtf8Bytes(new { state, file }) :
            JsonSerializer.SerializeToUtf8Bytes(new { state, percent = update.Percent, bytes = update.Bytes,
                total = update.Total, speed = update.Speed });
        WriteFrame(output, bytes);
    }

    private static void WriteFrame(Stream output, byte[] bytes)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        output.Write(header);
        output.Write(bytes);
        output.Flush();
    }

    internal static (YouTubeVideo Video, VideoRange? Range, int Resolution, bool CheckOnly, bool LocalCut) Parse(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !Regex.IsMatch(id.GetString()!, @"\A[A-Za-z0-9_-]{11}\z"))
            throw new InvalidDataException();
        int resolution = 0;
        if (message.TryGetProperty("resolution", out var quality) &&
            (quality.ValueKind != JsonValueKind.Number || !quality.TryGetInt32(out resolution) ||
             !YouTubeDownloader.Resolutions.Contains(resolution))) throw new InvalidDataException();
        var video = new YouTubeVideo(id.GetString()!, null, null);
        // Older versions sent two markers without a mode. Missing markers never imply a full download.
        string? mode = message.TryGetProperty("mode", out var value) ? value.ToString() : "clip";
        bool hasStart = message.TryGetProperty("from", out var a);
        bool hasEnd = message.TryGetProperty("to", out var b);
        if (mode is "full" or "check" && !hasStart && !hasEnd) return (video, null, resolution, mode == "check", false);
        if (mode is not ("clip" or "clipLocal") || !hasStart || !hasEnd ||
            a.ValueKind != JsonValueKind.Number || b.ValueKind != JsonValueKind.Number ||
            !a.TryGetInt32(out int from) || !b.TryGetInt32(out int to) || from < 0 || to <= from)
            throw new InvalidDataException();
        return (video, new VideoRange(TimeSpan.FromMilliseconds(from), TimeSpan.FromMilliseconds(to)), resolution, false, mode == "clipLocal");
    }

    private sealed class ProgressReporter(Stream output, bool detailed) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress update)
        {
            if (detailed) Write(output, update.Stage.ToString(), update: update);
            // Older panels treat any unknown event as a terminal error.
            else if (update.Stage == DownloadStage.Connecting) Write(output, "Video");
            else if (update.Stage is DownloadStage.Downloader or DownloadStage.Runtime or DownloadStage.Checking)
                Write(output, update.Stage.ToString());
        }
    }

    internal static string Failure(string message)
    {
        string text = message.ToLowerInvariant();
        bool proxy = text.Contains("proxy") || text.Contains("tunnel connection failed");
        if (text.Contains("502 bad gateway") || text.Contains("http error 502") ||
            text.Contains("tunnel connection failed: 502")) return proxy ? "proxy502" : "gateway502";
        if (proxy) return "proxy";
        if (text.Contains("http error 429") || text.Contains("too many requests")) return "limited";
        if (text.Contains("sign in") || text.Contains("private video") || text.Contains("http error 403")) return "restricted";
        if (text.Contains("requested format")) return "format";
        if (text.Contains("timed out") || text.Contains("unable to download") ||
            text.Contains("connection") || text.Contains("resolve")) return "network";
        return "failed";
    }

    internal static async Task<int> RunAsync()
    {
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        using var stop = new CancellationTokenSource();
        string error = "invalid";
        bool directClip = false;
        try
        {
            var message = Read(input);
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("mode", out var mode)
                && mode.ToString() == "info")
            {
                WriteFrame(output, JsonSerializer.SerializeToUtf8Bytes(
                    new { state = "info", version = Version, proxy = EnvironmentProxy }));
                return 0;
            }
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("mode", out mode)
                && mode.ToString() == "folder")
            {
                string? name = message.TryGetProperty("file", out var file) ? file.GetString() : null;
                error = "folder";
                using var explorer = Process.Start(FolderCommand(Downloads(), name));
                Write(output, "opened");
                return 0;
            }
            var (video, range, resolution, checkOnly, localCut) = Parse(message);
            directClip = range != null && !localCut;
            bool detailed = message.TryGetProperty("progress", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (!new FFmpegWrapper().IsAvailable)
            {
                Write(output, "ffmpeg");
                return 0;
            }

            // One request per port. A second message (cancel) or EOF stops the active job.
            _ = Task.Run(() =>
            {
                try { input.ReadByte(); }
                catch (IOException) { }
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
            });
            var progress = new ProgressReporter(output, detailed);
            if (checkOnly)
            {
                error = "failed";
                try { await YouTubeDownloader.CheckAsync(video, resolution, progress, stop.Token); }
                catch (TimeoutException) { Write(output, "checkTimeout"); return 0; }
                Write(output, "available");
                return 0;
            }
            error = "folder";
            var folder = Downloads();
            error = "failed";
            var target = await YouTubeDownloader.DownloadAsync(video, range, resolution, folder,
                progress, stop.Token, localCut: localCut);
            Write(output, "saved", Path.GetFileName(target));
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { error = "cancelled"; }
        catch (TimeoutException) { error = directClip ? "clipTimeout" : "timeout"; }
        catch (InvalidOperationException ex) { error = Failure(ex.Message); }
        catch (System.Net.Http.HttpRequestException) { error = "network"; }
        catch (UnauthorizedAccessException) { error = "folder"; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        try { Write(output, error); }
        catch (IOException) { return 1; }
        return 0;
    }
}
