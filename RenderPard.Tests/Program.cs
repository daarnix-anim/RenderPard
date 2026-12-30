using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using RenderPard.Core;
using RenderPard.Core.Models;
using RenderPard.UI;
using RenderPard.UI.ViewModels;

// Run on Windows with .NET 10 Desktop, FFmpeg and ffprobe. No installed settings are changed.
internal static partial class Program
{
    private static readonly FFmpegWrapper Engine = new();
    private static readonly string Root = Directory.CreateTempSubdirectory("RenderPard-tests-").FullName;
    private static string PathFor(string file) => Path.Combine(Root, file);
    private static int _passed;

    [STAThread]
    public static int Main()
    {
        _ = new Application();
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var test = RunAsync();
        _ = test.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background));
        Dispatcher.Run();
        try
        {
            test.GetAwaiter().GetResult();
            Console.WriteLine($"Passed {_passed} checks");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(Root, true); }
    }

    private static void Check(bool success, string name)
    {
        if (!success) throw new InvalidOperationException(name);
        Console.WriteLine("OK " + name);
        _passed++;
    }

    private static async Task<string> RunTool(string program, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args)
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        })!;
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException(await errors);
        return (await output).Trim();
    }

    private static Task<string> Make(string args) =>
        RunTool(FFmpegWrapper.ResolveFfmpegPath(), "-v error -nostdin " + args);

    private static Task<string> Info(string file) => RunTool(FFmpegWrapper.ResolveFfprobePath(),
        $"-v error -of compact -show_entries stream=codec_name,width,height,pix_fmt:format=format_name:stream_tags=alpha_mode \"{file}\"");

    private static async Task<TranscodeTask> Prepare(string file, Preset? preset = null, string source = "input.mp4")
    {
        var job = new TranscodeTask
        {
            Preset = preset ?? new Preset { VideoCodec = VideoCodec.H264 },
            SourceFilePath = PathFor(source), TargetFilePath = PathFor(file)
        };
        await Engine.ProbeTaskAsync(job);
        if (job.Status == TranscodeTaskStatus.Failed) throw new Exception(job.ErrorMessage);
        return job;
    }

    private static async Task<string> Encode(TranscodeTask job)
    {
        await Engine.RunEncodeAsync(job, CancellationToken.None);
        if (job.Status != TranscodeTaskStatus.Completed) throw new Exception($"{job.TargetFilePath} {job.ErrorMessage}");
        return await Info(job.TargetFilePath);
    }

    private static List<TrimSegment> Segments() =>
        [new() { StartSeconds = 0, EndSeconds = .4 }, new() { StartSeconds = .6, EndSeconds = 1 }];

    private static async Task RunAsync()
    {
        Check(Engine.IsAvailable, "FFmpeg and FFprobe available");
        TestYouTube();
        await TestYouTubeProgressAsync();
        await Make("-f lavfi -i testsrc2=s=640x360:r=30:d=2 -f lavfi -i sine=d=2 -c:v libx264 -preset ultrafast -c:a aac input.mp4");
        await Make("-display_rotation 90 -i input.mp4 -c copy rotated.mp4");
        await Make("-f lavfi -i color=red@0:s=640x360:r=30:d=1,format=argb,drawbox=x=40:y=40:w=100:h=100:color=blue@1:t=fill:replace=1 -c:v qtrle alpha.mov");

        var lossless = await Prepare("без потерь.mp4");
        lossless.IsLosslessCopy = true;
        lossless.TrimEndSeconds = 1;
        Check((await Encode(lossless)).Contains("codec_name=h264"), "stream copy with temporary extension");
        var join = await Prepare("join.mp4");
        join.Segments = Segments();
        join.Preset.MaxLongSideSize = 320;
        join.Preset.HasWatermark = true;
        join.Preset.Watermark.Text = "Demo";
        var joined = await Encode(join);
        Check(joined.Contains("width=320|height=180") && joined.Contains("codec_name=aac") &&
            Engine.BuildFfmpegArguments(join).Contains("drawtext"), "join + copy audio fallback + resize + watermark");
        var mixed = await Prepare("different.mp4");
        mixed.Segments = Segments();
        mixed.Segments[0].IsCropped = true;
        mixed.Segments[0].CropWidth = 160;
        mixed.Segments[0].CropHeight = 240;
        Check((await Encode(mixed)).Contains("width=160|height=240"), "different crops in one timeline");

        var mask = await Prepare("joined-alpha.mp4", new Preset { VideoCodec = VideoCodec.H264, ExtractAlphaMask = true }, "alpha.mov");
        mask.Segments = Segments();
        await Encode(mask);
        await Make("-i joined-alpha_mask.mp4 -frames:v 1 -pix_fmt gray -f rawvideo mask.raw");
        var data = File.ReadAllBytes(PathFor("mask.raw"));
        Check(data[0] < 30 && data[80 * 640 + 80] > 220, "joined alpha mask contains black and white");
        var another = await Prepare("joined-alpha.mp4", mask.Preset);
        new OutputPaths().Reserve(another);
        Check(another.TargetFilePath != mask.TargetFilePath, "existing file reserved");
        var duplicate = await Prepare("another.mp4", mask.Preset);
        File.WriteAllText(duplicate.MaskPath, "existing");
        await Engine.RunEncodeAsync(duplicate, default);
        Check(duplicate.Status == TranscodeTaskStatus.Failed && File.ReadAllText(duplicate.MaskPath) == "existing" &&
            !File.Exists(duplicate.TargetFilePath), "existing mask protected");

        var vertical = await Prepare("vertical.mp4", new Preset { MaxLongSideSize = 320 }, "rotated.mp4");
        Check(vertical.IsPortraitRotated && (await Encode(vertical)).Contains("width=180|height=320"), "display matrix");
        var crop = await Prepare("crop.mp4");
        crop.IsCropped = true;
        crop.CropWidth = 180;
        crop.CropHeight = 320;
        crop.Preset.MaxLongSideSize = 160;
        Check((await Encode(crop)).Contains("width=90|height=160"), "portrait crop after landscape input");
        var aac = await Prepare("audio.m4a", new Preset { Container = ContainerFormat.Aac });
        var audio = await Encode(aac);
        Check(audio.Contains("m4a") && !audio.Contains("codec_name=h264"), "M4A audio only");
        var audioJoin = await Prepare("audio-join.m4a", aac.Preset);
        audioJoin.Segments = Segments();
        Check((await Encode(audioJoin)).Contains("codec_name=aac"), "join audio only");

        var defaults = new PresetManager().GetDefaultPresets();
        var web = defaults.First(p => p.Name == "Web_pre");
        var excerpt = new TranscodeTask { DurationSeconds = 1800, TrimStartSeconds = 5, TrimEndSeconds = 10, Preset = web };
        Check(WebPreCalculator.CalculateVideoBitrateKbps(excerpt, web) == 2000, "Web_pre uses trimmed duration");
        var tv = await Prepare("tv.mxf", defaults.First(p => p.IsMXF));
        tv.TrimEndSeconds = .5;
        Check((await Encode(tv)).Contains("width=1920|height=1080|pix_fmt=yuv422p") &&
            !Engine.BuildFfmpegArguments(tv).Contains("scale=1080:"), "MXF geometry");
        var tg = await Prepare("sticker.webm", defaults.First(p => p.Name == "TGstick"), "alpha.mov");
        tg.Preset.FastVp9 = true;
        var sticker = await Encode(tg);
        Check(sticker.Contains("width=512") && sticker.Contains("alpha_mode=1", StringComparison.OrdinalIgnoreCase) &&
            new FileInfo(tg.TargetFilePath).Length <= 256 * 1024, "VP9 fast preset + alpha + size");
        var tooLarge = await Prepare("too-large.webm", tg.Preset);
        tooLarge.Preset.MaxOutputKiB = 1;
        await Engine.RunEncodeAsync(tooLarge, default);
        Check(tooLarge.Status == TranscodeTaskStatus.Failed && !File.Exists(tooLarge.TargetFilePath), "size limit enforced after retries");
        var image = await Prepare("still.png", new Preset { Container = ContainerFormat.Png });
        Check((await Encode(image)).Contains("codec_name=png"), "still image");
        var gif = await Prepare("test.gif", defaults.First(p => p.Container == ContainerFormat.Gif));
        gif.TrimEndSeconds = .3;
        Check((await Encode(gif)).Contains("codec_name=gif"), "GIF");

        var preset = new Preset { MatchSourceProperties = true, VideoCodec = VideoCodec.H265 };
        var match = await Prepare("source.mp4", preset, "sticker.webm");
        Check(match.TargetFilePath.EndsWith(".webm") && preset.VideoCodec == VideoCodec.H265 &&
            match.Preset.VideoCodec == VideoCodec.Vp9, "match source is isolated");
        var first = await Prepare("large.mp4");
        var second = await Prepare("small.mp4");
        second.Preset.MaxLongSideSize = 320;
        Check(FFmpegWrapper.CanShareInput(first, second), "compatible pair");
        await Engine.RunBatchAsync([first, second], default);
        Check((await Info("large.mp4")).Contains("width=640") && (await Info("small.mp4")).Contains("width=320"),
            "two outputs");
        var cancel = await Prepare("cancel.mp4");
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(10);
        await Engine.RunEncodeAsync(cancel, cts.Token);
        Check(cancel.Status == TranscodeTaskStatus.Cancelled && !File.Exists(cancel.TargetFilePath) &&
            !Directory.EnumerateFiles(Root, "*.part.*").Any(), "cancel cleans temporary files");

        await TestSequence();
        await TestQueue();
        TestPdf();
    }

    private static async Task TestQueue()
    {
        App.Settings.OpenFolderOnCompletion = false;
        App.Settings.CreateSubfolderForFiles = true;
        var queue = new QueueViewModel();
        try
        {
            var preset = new Preset { Name = "Test", VideoCodec = VideoCodec.H264 };
            await queue.EnqueueFileAsync(PathFor("input.mp4"), preset);
            await queue.EnqueueFileAsync(PathFor("input.mp4"), preset);
            Check(queue.Tasks.Count == 2 && queue.Tasks[0].TargetFilePath != queue.Tasks[1].TargetFilePath,
                "reserve queued outputs");
            queue.IsQueueActive = true;
            await Task.Yield();
            queue.CancelAllCommand.Execute(null);
            await WaitForQueue(queue);
            Check(queue.Tasks.All(j => j.Status == TranscodeTaskStatus.Cancelled), "cancel all");
            queue.ClearAllCommand.Execute(null);
            App.Settings.ParallelExports = true;
            await queue.EnqueueFileAsync(PathFor("input.mp4"), preset);
            await queue.EnqueueFileAsync(PathFor("rotated.mp4"), preset);
            queue.IsQueueActive = true;
            await WaitForQueue(queue);
            Check(queue.Tasks.All(j => j.Status == TranscodeTaskStatus.Completed), "restart after cancel + parallel exports");
        }
        finally { queue.Shutdown(); }
    }

    private static async Task WaitForQueue(QueueViewModel queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (queue.Tasks.Any(j => j.Status is TranscodeTaskStatus.Probing or TranscodeTaskStatus.Pending or TranscodeTaskStatus.Encoding))
            await Task.Delay(20, timeout.Token);
    }

    private static void TestPdf()
    {
        // A 1-inch page filled with red, no external fixtures.
        var doc = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        const string stream = "1 0 0 rg 0 0 72 72 re f\n";
        foreach (var obj in new[] {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 72 72] /Resources << >> /Contents 4 0 R >>",
            $"<< /Length {stream.Length} >>\nstream\n{stream}endstream" })
        {
            offsets.Add(doc.Length);
            doc.Append($"{offsets.Count} 0 obj\n{obj}\nendobj\n");
        }
        int start = doc.Length;
        doc.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int offset in offsets) doc.Append($"{offset:D10} 00000 n \n");
        doc.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n");
        File.WriteAllText(PathFor("sample.pdf"), doc.ToString());
        var pages = PdfExtractor.ExtractPages(PathFor("sample.pdf"));
        try
        {
            using var image = new System.Drawing.Bitmap(pages.Single());
            var pixel = image.GetPixel(150, 150);
            Check(image.Width == 300 && pixel.R > 240 && pixel.B < 10, "PDFium 300 dpi and color");
            string png = RawImageExtractor.ExtractToTempPng(pages[0]);
            try { Check(File.Exists(png), "Magick.NET native library"); }
            finally { File.Delete(png); }
        }
        finally { foreach (var path in pages) File.Delete(path); }
    }
}
