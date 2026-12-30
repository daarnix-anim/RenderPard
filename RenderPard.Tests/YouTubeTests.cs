using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RenderPard.Core;
using RenderPard.UI;

internal static partial class Program
{
    private sealed class TransferObserver : IProgress<DownloadProgress>
    {
        public readonly TaskCompletionSource<DownloadProgress> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(DownloadProgress progress) => First.TrySetResult(progress);
    }

    private static async Task TestYouTubeProgressAsync()
    {
        var command = YouTubeDownloader.Command(FFmpegWrapper.ResolveFfmpegPath(), "", Root,
            new YouTubeVideo("abcde_12-34", null, null), null);
        command.ArgumentList.Clear();
        command.Arguments = "-hide_banner -loglevel error -re -f lavfi -i color=size=32x32:duration=5 -progress pipe:2 -f null -";
        var observer = new TransferObserver();
        using var stop = new CancellationTokenSource();
        var live = YouTubeDownloader.RunAsync(command, VideoRange.Parse("0", "5"), observer, TimeSpan.FromSeconds(10), stop.Token);
        var first = await observer.First.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Check(first is { Stage: DownloadStage.Clip, Percent: > 0 and < 100 } && !live.IsCompleted,
            "receive real FFmpeg progress before exit");
        stop.Cancel();
        try { await live; throw new Exception("cancel ignored"); }
        catch (OperationCanceledException) { Check(true, "download cancellation stops the process"); }
        command.Arguments = "-hide_banner -loglevel error -re -f lavfi -i color=size=32x32:duration=5 -f null -";
        try
        {
            await YouTubeDownloader.RunAsync(command, null, observer, TimeSpan.FromMilliseconds(500), CancellationToken.None);
            throw new Exception("silent process never timed out");
        }
        catch (TimeoutException) { Check(true, "stop a silent download after inactivity"); }
        await Make("-f lavfi -i testsrc2=s=180x320:r=30:d=4 -f lavfi -i sine=d=4 -c:v libx264 -preset ultrafast -c:a aac source.mp4");
        var cut = VideoRange.Parse("1.125", "3.25")!;
        await YouTubeDownloader.CutLocalAsync(Root, cut, new TransferObserver(), CancellationToken.None);
        var cutFile = await Prepare("unused.mp4", source: "video.mp4");
        Check(cutFile.VideoWidth == 180 && Math.Abs(cutFile.DurationSeconds - 2.125) < .05 &&
            (await Info("video.mp4")).Contains("aac"), "local fallback preserves vertical picture, audio and In/Out");
        Check(ChromeHost.Failure("ERROR: Unable to connect to proxy") == "proxy" &&
            ChromeHost.Failure("ERROR: Requested format is not available") == "format",
            "browser distinguishes connectivity and format errors");
        Check(ChromeHost.Failure("ERROR: Unable to connect to proxy: Tunnel connection failed: 502 Bad Gateway") == "proxy502" &&
            ChromeHost.Failure("ERROR: HTTP Error 502: Bad Gateway") == "gateway502" &&
            ChromeHost.Failure("ERROR: [youtube] abc429defgh: Unable to download API page") == "network",
            "distinguish tunnel failures, upstream errors and digits inside video IDs");
    }

    private static void TestYouTube()
    {
        const string id = "abcde_12-34";
        const string link = "https://www.youtube.com/shorts/" + id + "?si=example&start=3.25&end=7.75";
        var video = YouTubeVideo.Parse(link);
        Check(video is { Id: id } && video.Start?.TotalMilliseconds == 3250 && video.End?.TotalMilliseconds == 7750,
            "Shorts link with markers");
        Check(YouTubeVideo.Parse("youtu.be/" + id + "?t=1m5s")?.Start?.TotalSeconds == 65 &&
              YouTubeVideo.Parse("https://m.youtube.com/watch?list=X&v=" + id + "#t=125")?.Start?.TotalSeconds == 125,
            "shared link and watch timestamp");
        Check(new[] { "https://youtube.com.invalid/shorts/" + id, "https://youtube.com@evil.org/watch?v=" + id,
            "youtube.com/playlist?list=" + id, "file:///watch?v=" + id, "youtu.be/--exec", "youtu.be/" + id + "/extra" }
            .All(x => YouTubeVideo.Parse(x) == null), "reject foreign URLs, playlists and malformed IDs");
        var range = VideoRange.Parse("1:02,125", "00:01:05.5");
        Check(range != null && VideoRange.Display(range.Duration) == "00:00:03.375" &&
              VideoRange.Parse("3", "7.5")?.Duration.TotalSeconds == 4.5, "clip time syntax and length");
        Check(new[] { "-5", "00:60", "1:60:00", "1.0001", "NaN", "", "2", "3" }
            .All(x => VideoRange.Parse("3", x) == null), "reject empty, malformed and reversed ranges");
        var command = YouTubeDownloader.Command("yt-dlp.exe", "deno.exe", Root, video!, range);
        var args = command.ArgumentList;
        Check(command.RedirectStandardInput, "yt-dlp never inherits the browser's blocking input channel");
        Check(args.Contains("ffmpeg_i:-rw_timeout 12000000"), "bound remote FFmpeg reads independently of yt-dlp");
        Check(ChromeHost.ValidFileName("Клип [01 — 02] (2).mp4") &&
            !new[] { "../bad.mp4", @"..\bad.mp4", @"C:\bad.mp4", "bad:stream.mp4", "bad.exe", "\".mp4" }
                .Any(ChromeHost.ValidFileName), "Explorer accepts only a single MP4 filename");
        Check(args.Contains("--progress-template") && args.Contains("--newline") &&
            !args.Contains("--no-progress"), "emit live progress while the process runs");
        var transfer = DownloadProgress.Parse("RP|downloading|h264|none|1048576|4194304|524288", null);
        Check(transfer is { Stage: DownloadStage.Video, Percent: 25, Bytes: 1048576, Speed: 524288 },
            "video progress carries real bytes, percentage and speed");
        Check(DownloadProgress.Parse("RP|downloading|none|aac|1000|NA|NA", null) is
            { Stage: DownloadStage.Audio, Percent: null, Speed: null }, "unknown audio length stays indeterminate");
        Check(DownloadProgress.Parse("out_time_us=1250000", VideoRange.Parse("10", "15")) is
            { Stage: DownloadStage.Clip, Percent: 25 }, "clip progress uses FFmpeg time relative to the selected duration");
        Check(DownloadProgress.Parse("RP|downloading|h264|none|NA|0|NA", null) == null &&
            DownloadProgress.Parse("RP|finished|h264|aac|1234|1234|NA", range) == null, "never invent transfer progress");
        Check(args[args.IndexOf("--download-sections") + 1] == "*62.125-65.5" &&
            args.Contains("--force-keyframes-at-cuts") && args.Contains("--no-playlist") &&
            args[^1] == "https://www.youtube.com/watch?v=" + id, "request one range and discard unrelated URL parameters");
        Check(!YouTubeDownloader.Command("yt-dlp.exe", "deno.exe", Root, video!, null)
            .ArgumentList.Contains("--download-sections"), "explicit whole video mode");

        using var pipe = new MemoryStream();
        ChromeHost.Write(pipe, "saved", "клип.mp4");
        pipe.Position = 0;
        var reply = ChromeHost.Read(pipe);
        Check(reply.GetProperty("state").GetString() == "saved" && reply.GetProperty("file").GetString() == "клип.mp4" &&
            pipe.Position == pipe.Length, "native messaging binary framing and UTF-8 filenames");
        var clip = ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, from = 3250, to = 7750 }));
        var probe = ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "check", resolution = 720 }));
        var checkArgs = YouTubeDownloader.Command("yt-dlp.exe", "deno.exe", Root, probe.Video, null,
            probe.Resolution, probe.CheckOnly).ArgumentList;
        Check(checkArgs.Contains("--simulate") && !checkArgs.Contains("--no-simulate") &&
            !checkArgs.Contains("-o") && checkArgs[^1].EndsWith(id), "format check cannot write video files");
        Check(ChromeHost.ProxyEndpoint("http://demo:password@localhost:1234/private?key=1") == "localhost:1234",
            "proxy diagnostics omit user info, paths and queries");
        Check(clip.Video.Id == id && clip.Range?.Start == video!.Start && clip.Range?.End == video!.End,
            "Chrome markers in milliseconds");
        var full = ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "full", resolution = 1080 }));
        Check(full.Range == null && full.Resolution == 1080, "full video and resolution without markers");
        var partial = ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "clip", from = 3250, to = 7750, resolution = 720 }));
        var local = ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "clipLocal", from = 3250, to = 7750, resolution = 720 }));
        Check(local.LocalCut && local.Range == partial.Range && !partial.LocalCut &&
            !full.LocalCut && !probe.LocalCut, "only an explicit local cut may download a full source for a clip");
        Check(partial.Range == clip.Range && partial.Resolution == 720 &&
            YouTubeDownloader.Formats(720).Contains("[width<=720]") &&
            YouTubeDownloader.Formats(720).Contains("[height<=720]"), "short-side limit on landscape and vertical clips");
        string Save(string title, VideoRange? section, int resolution)
        {
            string source = PathFor("temporary.mp4");
            File.WriteAllText(source, "test");
            return Path.GetFileName(YouTubeDownloader.SaveAutomatic(source, Root, title, id, section, resolution));
        }
        Check(Save("Пример: ролик?", null, 1080) == "Пример ролик [1080p].mp4" &&
            Save("Пример: ролик?", null, 1080) == "Пример ролик [1080p] (2).mp4",
            "automatic title, actual quality and collision handling");
        const string saved = "Пример ролик [1080p] (2).mp4";
        Check(ChromeHost.FolderCommand(Root, saved).Arguments == "/select,\"" + PathFor(saved) + "\"" &&
            ChromeHost.FolderCommand(Root, "deleted.mp4").Arguments == "\"" + Root + "\"" &&
            ChromeHost.FolderCommand(Root, null).Arguments == "\"" + Root + "\"",
            "select saved file in Explorer or open the folder if the file moved");
        Check(Save("..//Пример", partial.Range, 720) == "Пример [00-00-03.25 — 00-00-07.75] [720p].mp4" &&
            Save("NUL.txt", null, 360).StartsWith("_NUL") && Save("?", null, 480).Contains(id),
            "safe clip names and fallback for empty titles");
        bool Reject(Action operation)
        {
            try { operation(); return false; }
            catch (InvalidDataException) { return true; }
        }
        Check(Reject(() => ChromeHost.Read(new MemoryStream([0xff, 0xff, 0xff, 0x7f]))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "full", resolution = -1 }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "full", from = 0, to = 1 }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, mode = "clip" }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id = "../file.exe", from = 0, to = 1 }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, from = 50, to = 40 }))) &&
            Reject(() => ChromeHost.Parse(JsonSerializer.SerializeToElement(new { id, from = 0 }))),
            "reject oversized Chrome messages, paths and invalid boundaries");

        var app = Application.Current;
        var mode = app.ShutdownMode;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ResourceDictionary Load(string name) => new()
        {
            Source = new Uri("/RenderPard.UI;component/Themes/" + name + ".xaml", UriKind.Relative)
        };
        var dictionaries = app.Resources.MergedDictionaries;
        var theme = Load("AnipardTheme");
        dictionaries.Add(theme);
        foreach (string language in new[] { "ru-RU", "en-US" })
        {
            var labels = Load("Lang." + language);
            dictionaries.Add(labels);
            var window = new YouTubeWindow();
            var help = new YouTubeHelpWindow();
            Check(help.Title.Contains("YouTube") && labels.Contains("YtHelpClipBody") && labels.Contains("YtIdle"),
                "on-demand help and idle warning " + language);
            help.Close();
            Check(window.FindName("VersionText") is TextBlock badge &&
                badge.Text.Contains(typeof(YouTubeWindow).Assembly.GetName().Version!.ToString(3)),
                "YouTube window shows the actual assembly version " + language);
            var modePicker = (ComboBox)window.FindName("Mode");
            var quality = (ComboBox)window.FindName("Quality");
            Check(modePicker.SelectedIndex == 0 && quality.SelectedIndex == 0 && quality.Items.Count == 7,
                "whole video and best quality by default " + language);
            ((TextBox)window.FindName("Link")).Text = link;
            Check(modePicker.SelectedIndex == 1 && ((TextBlock)window.FindName("LengthText")).Text == "00:00:04.500" &&
                Enum.GetNames<DownloadStage>().All(stage => labels.Contains("Yt" + stage)),
                "download window and automatic marker import " + language);
            window.Close();
            dictionaries.Remove(labels);
        }
        dictionaries.Remove(theme);
        app.ShutdownMode = mode;
    }
}
