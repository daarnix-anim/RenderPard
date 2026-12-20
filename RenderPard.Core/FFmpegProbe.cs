using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public partial class FFmpegWrapper
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _encoders = new();

    public static string DownloadFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenderPard", "ffmpeg");

    private static string Resolve(string exe)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] locations = [baseDir, Path.Combine(baseDir, "ffmpeg"), DownloadFolder,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FFmpeg")];
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var entry in locations.Concat(paths))
        {
            string dir = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            string file = Path.Combine(dir, exe);
            if (File.Exists(file)) return file;
        }
        return exe;
    }

    public static string ResolveFfmpegPath() => Resolve("ffmpeg.exe");
    public static string ResolveFfprobePath() => Resolve("ffprobe.exe");
    public bool IsAvailable => File.Exists(_ffmpegPath) && File.Exists(_ffprobePath);

    public FFmpegWrapper(string? ffmpegPath = null, string? ffprobePath = null)
    {
        _ffmpegPath = string.IsNullOrEmpty(ffmpegPath) ? ResolveFfmpegPath() : ffmpegPath;
        _ffprobePath = string.IsNullOrEmpty(ffprobePath) ? ResolveFfprobePath() : ffprobePath;
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async Task<string?> GenerateFastPreviewRemuxAsync(string sourceFilePath, CancellationToken ct = default)
    {
        if (!File.Exists(sourceFilePath)) return null;
        string tempPath = Path.Combine(Path.GetTempPath(), $"renderpard_preview_{Guid.NewGuid():N}.mp4");
        string[] modes = ["-c copy", "-vf \"scale='min(1280,iw)':-2,format=yuv420p\" -c:v libx264 -preset ultrafast -crf 28 -c:a aac"];
        foreach (string mode in modes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string args = $"-nostdin -y -i \"{sourceFilePath}\" {mode} -movflags +faststart \"{tempPath}\"";
                if (await ExecuteAsync(args, [], ct) == null && new FileInfo(tempPath).Length > 0) return tempPath;
            }
            catch (OperationCanceledException) { OutputPaths.TryDelete(tempPath); throw; }
            catch (Exception ex) { Debug.WriteLine(ex); }
            OutputPaths.TryDelete(tempPath);
        }
        return null;
    }

    private async Task<bool> TestEncoderAsync(string codec)
    {
        // Listing encoders only tells us how FFmpeg was compiled. Test the actual driver.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await ExecuteAsync($"-nostdin -v error -f lavfi -i color=s=320x240 -frames:v 1 -c:v {codec} -f null -",
                [], timeout.Token) == null;
        }
        catch (OperationCanceledException) { return false; }
    }

    private async Task CheckEncoderAsync(TranscodeTask task, CancellationToken ct)
    {
        if (!task.Preset.IsVideoPreset || task.IsLosslessCopy) return;
        var (encoder, cpu) = task.Preset.VideoCodec switch
        {
            VideoCodec.H264_Nvenc => ("h264_nvenc", VideoCodec.H264),
            VideoCodec.H265_Nvenc => ("hevc_nvenc", VideoCodec.H265),
            VideoCodec.Av1_Nvenc => ("av1_nvenc", VideoCodec.Av1),
            VideoCodec.H264_Qsv => ("h264_qsv", VideoCodec.H264),
            VideoCodec.Hevc_Qsv => ("hevc_qsv", VideoCodec.H265),
            VideoCodec.Av1_Qsv => ("av1_qsv", VideoCodec.Av1),
            VideoCodec.H264_Amf => ("h264_amf", VideoCodec.H264),
            VideoCodec.Hevc_Amf => ("hevc_amf", VideoCodec.H265),
            VideoCodec.Av1_Amf => ("av1_amf", VideoCodec.Av1),
            _ => ("", task.Preset.VideoCodec)
        };
        if (encoder.Length == 0) return;
        var test = _encoders.GetOrAdd(encoder, key => new Lazy<Task<bool>>(() => TestEncoderAsync(key)));
        if (!await test.Value.WaitAsync(ct)) task.Preset.VideoCodec = cpu;
    }

    private static bool IsCover(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var flags) &&
        flags.TryGetProperty("attached_pic", out var attached) && attached.GetInt32() != 0;

    private static void MatchSource(TranscodeTask task)
    {
        var preset = task.Preset;
        if (!preset.MatchSourceProperties || !preset.IsVideoPreset || task.IsLosslessCopy) return;
        if (task.SourceVideoBitrateKbps > 0) preset.TargetVideoBitrateKbps = task.SourceVideoBitrateKbps;
        preset.VideoCodec = task.SourceVideoCodec switch
        {
            "h264" => VideoCodec.H264_Nvenc,
            "hevc" => VideoCodec.H265_Nvenc,
            "av1" => VideoCodec.Av1_Nvenc,
            "vp8" => VideoCodec.Vp8,
            "vp9" => VideoCodec.Vp9,
            "gif" => VideoCodec.Gif,
            _ => preset.VideoCodec
        };
        // ffprobe reports "matroska,webm" even for Matroska H.264. Choose a compatible output.
        var (container, extension) = preset.VideoCodec switch
        {
            VideoCodec.Vp8 or VideoCodec.Vp9 => (ContainerFormat.WebM, ".webm"),
            VideoCodec.Gif => (ContainerFormat.Gif, ".gif"),
            VideoCodec.XdcamHd422 => (ContainerFormat.MXF, ".mxf"),
            _ => (ContainerFormat.Mp4, ".mp4")
        };
        preset.Container = container;
        if (!string.IsNullOrEmpty(task.TargetFilePath) &&
            !string.Equals(Path.GetExtension(task.TargetFilePath), extension, StringComparison.OrdinalIgnoreCase))
        {
            task.AllowOverwrite = false;
            task.TargetFilePath = Path.ChangeExtension(task.TargetFilePath, extension);
        }
        if (task.HasAudio && preset.AudioMode != AudioMode.None) preset.AudioMode = AudioMode.Copy;
    }

    public async Task ProbeTaskAsync(TranscodeTask task, CancellationToken ct = default)
    {
        try
        {
            if (task.Edit is { } sequence)
            {
                sequence.Validate();
                foreach (var clip in sequence.Clips)
                    if (!File.Exists(clip.Source.Path)) throw new FileNotFoundException($"Не найден файл {clip.Source.Name}");
                task.DurationSeconds = sequence.Duration;
                return;
            }
            task.Preset = task.Preset.Snapshot();
            task.VideoWidth = task.VideoHeight = task.Rotation = task.AudioBitrateKbps = task.SourceVideoBitrateKbps = 0;
            task.Fps = task.DurationSeconds = 0;
            task.HasAudio = task.HasAlphaTag = false;
            task.SourceVideoCodec = task.SourceAudioCodec = task.SourceContainer = "";
            using var process = new Process();
            process.StartInfo.FileName = _ffprobePath;
            process.StartInfo.Arguments = $"-v quiet -print_format json -show_format -show_streams \"{task.SourceFilePath}\"";
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.CreateNoWindow = true;

            process.Start();
            using var registration = ct.Register(() => Stop(process));
            string output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidDataException("FFprobe не смог прочитать файл.");

            using var doc = JsonDocument.Parse(output);
            var format = doc.RootElement.GetProperty("format");

            if (format.TryGetProperty("duration", out var durationProp))
            {
                if (double.TryParse(durationProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double dur))
                {
                    task.DurationSeconds = dur;
                }
            }

            if (format.TryGetProperty("format_name", out var formatNameProp))
            {
                task.SourceContainer = formatNameProp.GetString() ?? "";
            }

            if (format.TryGetProperty("bit_rate", out var bitRateProp))
            {
                if (int.TryParse(bitRateProp.GetString(), out int br))
                {
                    task.SourceVideoBitrateKbps = br / 1000;
                }
            }

            var streams = doc.RootElement.GetProperty("streams");
            foreach (var stream in streams.EnumerateArray())
            {
                string? codecType = stream.GetProperty("codec_type").GetString();
                if (codecType == "video" && task.VideoWidth == 0 && !IsCover(stream))
                {
                    if (stream.TryGetProperty("codec_name", out var codecNameProp))
                    {
                        task.SourceVideoCodec = codecNameProp.GetString() ?? "";
                    }
                    if (stream.TryGetProperty("bit_rate", out var streamBitRateProp))
                    {
                        if (int.TryParse(streamBitRateProp.GetString(), out int br))
                        {
                            task.SourceVideoBitrateKbps = br / 1000;
                        }
                    }
                    if (stream.TryGetProperty("pix_fmt", out var pixels))
                    {
                        var fmt = pixels.GetString() ?? "";
                        task.HasAlphaTag = fmt.StartsWith("yuva") || fmt.StartsWith("gbrap") ||
                            fmt.StartsWith("rgba") || fmt.StartsWith("bgra") || fmt is "argb" or "abgr" or "ya8" or "pal8";
                    }
                    task.VideoWidth = stream.GetProperty("width").GetInt32();
                    task.VideoHeight = stream.GetProperty("height").GetInt32();

                    if (stream.TryGetProperty("avg_frame_rate", out var fpsProp))
                    {
                        var fpsParts = fpsProp.GetString()?.Split('/');
                        if (fpsParts?.Length == 2 && double.TryParse(fpsParts[0], out double num) && double.TryParse(fpsParts[1], out double den) && den != 0)
                        {
                            task.Fps = num / den;
                        }
                    }

                    if (stream.TryGetProperty("tags", out var tags))
                    {
                        if (tags.TryGetProperty("rotate", out var angle) && int.TryParse(angle.ToString(), out int rotation))
                            task.Rotation = rotation;
                        task.HasAlphaTag |= tags.EnumerateObject().Any(tag =>
                            tag.Name.Equals("alpha_mode", StringComparison.OrdinalIgnoreCase) && tag.Value.ToString() == "1");
                    }
                    if (stream.TryGetProperty("side_data_list", out var data))
                        foreach (var side in data.EnumerateArray())
                            if (side.TryGetProperty("rotation", out var angle) && angle.TryGetInt32(out int rotation))
                                task.Rotation = rotation;
                }
                else if (codecType == "audio" && !task.HasAudio)
                {
                    if (stream.TryGetProperty("bit_rate", out var bitRate) && int.TryParse(bitRate.ToString(), out int value))
                        task.AudioBitrateKbps = value / 1000;
                    task.HasAudio = true;
                    if (stream.TryGetProperty("codec_name", out var codecNameProp))
                    {
                        task.SourceAudioCodec = codecNameProp.GetString() ?? "";
                    }
                }
            }
            MatchSource(task);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            task.ErrorMessage = $"Failed to probe: {ex.Message}";
            task.Status = TranscodeTaskStatus.Failed;
        }
    }

}
