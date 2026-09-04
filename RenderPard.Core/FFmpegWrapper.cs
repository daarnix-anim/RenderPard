using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public class FFmpegWrapper
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    
    public static string ResolveFfmpegPath()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string direct = Path.Combine(baseDir, "ffmpeg.exe");
        if (File.Exists(direct)) return direct;

        string subDir = Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(subDir)) return subDir;

        string localApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenderPard", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(localApp)) return localApp;

        if (File.Exists(@"C:\Program Files\FFmpeg\ffmpeg.exe")) return @"C:\Program Files\FFmpeg\ffmpeg.exe";

        return "ffmpeg.exe";
    }

    public static string ResolveFfprobePath()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string direct = Path.Combine(baseDir, "ffprobe.exe");
        if (File.Exists(direct)) return direct;

        string subDir = Path.Combine(baseDir, "ffmpeg", "ffprobe.exe");
        if (File.Exists(subDir)) return subDir;

        string localApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenderPard", "ffmpeg", "ffprobe.exe");
        if (File.Exists(localApp)) return localApp;

        if (File.Exists(@"C:\Program Files\FFmpeg\ffprobe.exe")) return @"C:\Program Files\FFmpeg\ffprobe.exe";

        return "ffprobe.exe";
    }

    public FFmpegWrapper(string? ffmpegPath = null, string? ffprobePath = null)
    {
        _ffmpegPath = !string.IsNullOrEmpty(ffmpegPath) ? ffmpegPath : ResolveFfmpegPath();
        _ffprobePath = !string.IsNullOrEmpty(ffprobePath) ? ffprobePath : ResolveFfprobePath();
    }

    public async Task<string?> GenerateFastPreviewRemuxAsync(string sourceFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sourceFilePath) || !File.Exists(sourceFilePath)) return null;

        string tempPath = Path.Combine(Path.GetTempPath(), $"renderpard_preview_{Guid.NewGuid():N}.mp4");
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = _ffmpegPath;
            process.StartInfo.Arguments = $"-y -i \"{sourceFilePath}\" -c copy -movflags +faststart \"{tempPath}\"";
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.Start();

            await process.WaitForExitAsync(ct);
            if (File.Exists(tempPath) && new FileInfo(tempPath).Length > 1000)
            {
                return tempPath;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Fast preview remux failed: {ex.Message}");
        }

        // If stream-copy failed (e.g. non-H264/AAC in WebM or MKV), generate fast low-res 720p H.264 preview
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = _ffmpegPath;
            process.StartInfo.Arguments = $"-y -i \"{sourceFilePath}\" -vf \"scale='min(1280,iw)':-2,format=yuv420p\" -c:v libx264 -preset ultrafast -crf 28 -an -movflags +faststart \"{tempPath}\"";
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.Start();

            await process.WaitForExitAsync(ct);
            if (File.Exists(tempPath) && new FileInfo(tempPath).Length > 1000)
            {
                return tempPath;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Ultrafast proxy preview failed: {ex.Message}");
        }

        if (File.Exists(tempPath))
        {
            try { File.Delete(tempPath); } catch { }
        }
        return null;
    }

    public class GpuCapabilities
    {
        public bool HasNvenc { get; set; }
        public bool HasQsv { get; set; }
        public bool HasAmf { get; set; }
    }

    public async Task<GpuCapabilities> DetectGpuCapabilitiesAsync()
    {
        var caps = new GpuCapabilities();
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = _ffmpegPath;
            process.StartInfo.Arguments = "-encoders";
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.CreateNoWindow = true;

            process.Start();
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            caps.HasNvenc = output.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase) || output.Contains("hevc_nvenc", StringComparison.OrdinalIgnoreCase);
            caps.HasQsv = output.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase) || output.Contains("hevc_qsv", StringComparison.OrdinalIgnoreCase);
            caps.HasAmf = output.Contains("h264_amf", StringComparison.OrdinalIgnoreCase) || output.Contains("hevc_amf", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to detect GPU encoders: {ex.Message}");
        }
        return caps;
    }

    public async Task<bool> IsNvencAvailableAsync()
    {
        var caps = await DetectGpuCapabilitiesAsync();
        return caps.HasNvenc;
    }

    public async Task ProbeTaskAsync(TranscodeTask task)
    {
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = _ffprobePath;
            process.StartInfo.Arguments = $"-v quiet -print_format json -show_format -show_streams \"{task.SourceFilePath}\"";
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.CreateNoWindow = true;

            process.Start();
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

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
                if (codecType == "video")
                {
                    if (stream.TryGetProperty("codec_name", out var codecNameProp))
                    {
                        task.SourceVideoCodec = codecNameProp.GetString() ?? "";
                    }
                    if (task.SourceVideoBitrateKbps == 0 && stream.TryGetProperty("bit_rate", out var streamBitRateProp))
                    {
                        if (int.TryParse(streamBitRateProp.GetString(), out int br))
                        {
                            task.SourceVideoBitrateKbps = br / 1000;
                        }
                    }
                    task.VideoWidth = stream.GetProperty("width").GetInt32();
                    task.VideoHeight = stream.GetProperty("height").GetInt32();
                    
                    if (stream.TryGetProperty("avg_frame_rate", out var fpsProp))
                    {
                        var fpsParts = fpsProp.GetString()?.Split('/');
                        if (fpsParts.Length == 2 && double.TryParse(fpsParts[0], out double num) && double.TryParse(fpsParts[1], out double den) && den != 0)
                        {
                            task.Fps = num / den;
                        }
                    }

                    if (stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rotateProp))
                    {
                        if (int.TryParse(rotateProp.GetString(), out int rotation))
                        {
                            task.Rotation = rotation;
                        }
                    }
                }
                else if (codecType == "audio")
                {
                    task.HasAudio = true;
                    if (stream.TryGetProperty("codec_name", out var codecNameProp))
                    {
                        task.SourceAudioCodec = codecNameProp.GetString() ?? "";
                    }
                }
            }
        }
        catch (Exception ex)
        {
            task.ErrorMessage = $"Failed to probe: {ex.Message}";
            task.Status = TranscodeTaskStatus.Failed;
        }
    }

    public string BuildFfmpegArguments(TranscodeTask task)
    {
        var sb = new StringBuilder();
        sb.Append("-y "); // overwrite
        sb.Append("-progress pipe:2 "); // Progress formatting
        
        // Override logic if MatchSourceProperties is true
        if (task.Preset.MatchSourceProperties && !task.Preset.IsImagePreset)
        {
            if (task.SourceVideoBitrateKbps > 0)
                task.Preset.TargetVideoBitrateKbps = task.SourceVideoBitrateKbps;
            
            string sc = task.SourceContainer.ToLower();
            if (sc.Contains("mp4")) task.Preset.Container = ContainerFormat.Mp4;
            else if (sc.Contains("mov")) task.Preset.Container = ContainerFormat.Mp4;
            else if (sc.Contains("webm")) task.Preset.Container = ContainerFormat.WebM;
            else if (sc.Contains("gif")) task.Preset.Container = ContainerFormat.Gif;
            
            string svc = task.SourceVideoCodec.ToLower();
            if (svc == "h264") task.Preset.VideoCodec = VideoCodec.H264_Nvenc;
            else if (svc == "hevc") task.Preset.VideoCodec = VideoCodec.H265_Nvenc;
            else if (svc == "av1") task.Preset.VideoCodec = VideoCodec.Av1_Nvenc;
            else if (svc == "vp8") task.Preset.VideoCodec = VideoCodec.Vp8;
            else if (svc == "vp9") task.Preset.VideoCodec = VideoCodec.Vp9;
            else if (svc == "gif") task.Preset.VideoCodec = VideoCodec.Gif;
            
            if (task.HasAudio)
            {
                task.Preset.AudioMode = AudioMode.Copy;
            }
        }

        if (task.IsMultiSegmentMerge && task.Segments != null && task.Segments.Count > 1)
        {
            var filterSb = new StringBuilder();
            int segCount = task.Segments.Count;
            bool hasAudio = task.HasAudio && task.Preset.AudioMode != AudioMode.None;

            for (int i = 0; i < segCount; i++)
            {
                var seg = task.Segments[i];
                string startStr = seg.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                string endStr = seg.EndSeconds.ToString("0.###", CultureInfo.InvariantCulture);

                string vPrep = "";
                if (seg.IsCropped && seg.CropWidth > 0 && seg.CropHeight > 0)
                {
                    int w = Math.Max(2, seg.CropWidth & ~1);
                    int h = Math.Max(2, seg.CropHeight & ~1);
                    int x = Math.Max(0, seg.CropX & ~1);
                    int y = Math.Max(0, seg.CropY & ~1);
                    vPrep = $"crop={w}:{h}:{x}:{y},";
                }
                else if (task.IsCropped && task.CropWidth > 0 && task.CropHeight > 0)
                {
                    int w = Math.Max(2, task.CropWidth & ~1);
                    int h = Math.Max(2, task.CropHeight & ~1);
                    int x = Math.Max(0, task.CropX & ~1);
                    int y = Math.Max(0, task.CropY & ~1);
                    vPrep = $"crop={task.CropWidth}:{task.CropHeight}:{task.CropX}:{task.CropY},";
                }

                filterSb.Append($"[0:v]{vPrep}trim=start={startStr}:end={endStr},setpts=PTS-STARTPTS[v{i}];");
                if (hasAudio)
                {
                    filterSb.Append($"[0:a]atrim=start={startStr}:end={endStr},asetpts=PTS-STARTPTS[a{i}];");
                }
            }

            for (int i = 0; i < segCount; i++)
            {
                filterSb.Append($"[v{i}]");
                if (hasAudio)
                {
                    filterSb.Append($"[a{i}]");
                }
            }

            if (hasAudio)
            {
                filterSb.Append($"concat=n={segCount}:v=1:a=1[concatv][outa];");
            }
            else
            {
                filterSb.Append($"concat=n={segCount}:v=1:a=0[concatv];");
            }

            // Pixel format for maximum player compatibility
            if (task.Preset.Container == ContainerFormat.WebM)
            {
                filterSb.Append("[concatv]format=yuva420p|yuv420p[outv]");
            }
            else if (task.Preset.Container == ContainerFormat.MXF || task.Preset.VideoCodec == VideoCodec.XdcamHd422)
            {
                filterSb.Append("[concatv]format=yuv422p[outv]");
            }
            else
            {
                filterSb.Append("[concatv]format=yuv420p[outv]");
            }

            sb.Append($"-i \"{task.SourceFilePath}\" ");
            sb.Append($"-filter_complex \"{filterSb}\" ");
            sb.Append("-map \"[outv]\" ");
            if (hasAudio)
            {
                sb.Append("-map \"[outa]\" ");
                AppendAudioOptions(sb);
            }
            else
            {
                sb.Append("-an ");
            }

            if (task.Preset.MaxDurationSeconds > 0)
            {
                sb.Append($"-t {task.Preset.MaxDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} ");
            }

            AppendVideoOptions(sb);
            AppendContainerOption(sb);

            string targetExt = Path.GetExtension(task.TargetFilePath).ToLower();
            if (targetExt is ".mp4" or ".mov" || task.Preset.Container == ContainerFormat.Mp4)
            {
                sb.Append("-movflags +faststart ");
            }

            sb.Append($"\"{task.TargetFilePath}.part\"");
            return sb.ToString();
        }

        if (!task.IsMultiSegmentMerge)
        {
            if (task.IsTrimmed)
            {
                double start = task.TrimStartSeconds ?? 0;
                if (start > 0)
                {
                    sb.Append($"-ss {start.ToString("0.###", CultureInfo.InvariantCulture)} ");
                }

                if (task.Preset.MaxDurationSeconds > 0)
                {
                    double rawEnd = task.TrimEndSeconds ?? (task.DurationSeconds > 0 ? task.DurationSeconds : start + 10000);
                    double effectiveDuration = rawEnd - start;
                    if (effectiveDuration > task.Preset.MaxDurationSeconds)
                    {
                        double cappedEnd = start + task.Preset.MaxDurationSeconds;
                        sb.Append($"-to {cappedEnd.ToString("0.###", CultureInfo.InvariantCulture)} ");
                    }
                    else if (task.TrimEndSeconds.HasValue && task.TrimEndSeconds.Value > start)
                    {
                        sb.Append($"-to {task.TrimEndSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)} ");
                    }
                }
                else if (task.TrimEndSeconds.HasValue && task.TrimEndSeconds.Value > (task.TrimStartSeconds ?? 0))
                {
                    sb.Append($"-to {task.TrimEndSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)} ");
                }
            }
            else if (task.Preset.MaxDurationSeconds > 0)
            {
                sb.Append($"-t {task.Preset.MaxDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} ");
            }
        }

        sb.Append($"-i \"{task.SourceFilePath}\" ");

        if (task.IsLosslessCopy)
        {
            sb.Append("-c copy ");
            string targetExt = Path.GetExtension(task.TargetFilePath).ToLower();
            if (targetExt is ".mp4" or ".mov" || task.Preset.Container == ContainerFormat.Mp4)
            {
                sb.Append("-movflags +faststart ");
            }
            sb.Append($"\"{task.TargetFilePath}.part\"");
            return sb.ToString();
        }

        void AppendVideoOptions(StringBuilder b)
        {
            if (task.Preset.Container == ContainerFormat.Gif)
            {
                b.Append("-c:v gif ");
                return;
            }
            if (task.Preset.IsImagePreset)
            {
                if (task.Preset.Container == ContainerFormat.Webp)
                    b.Append($"-c:v libwebp -qscale:v {task.Preset.ImageQuality} ");
                else if (task.Preset.Container == ContainerFormat.Jpeg)
                {
                    int qscale = 31 - ((task.Preset.ImageQuality * 29) / 100);
                    b.Append($"-c:v mjpeg -q:v {Math.Max(2, qscale)} ");
                }
                else if (task.Preset.Container == ContainerFormat.Png)
                    b.Append("-c:v png ");
                return;
            }

            if (task.Preset.VideoCodec == VideoCodec.XdcamHd422)
            {
                b.Append("-c:v mpeg2video -pix_fmt yuv422p -r 25 -s 1920x1080 -b:v 50000k -maxrate 50000k -minrate 50000k -bufsize 17000k -flags +ildct+ilme -top 1 -dc 10 -intra_vlc 1 -qmax 3 -lmin \"1*QP2LAMBDA\" -vtag xd5c -color_primaries 1 -color_trc 1 -colorspace 1 ");
            }
            else if (task.Preset.VideoCodec == VideoCodec.H264_Nvenc)
                b.Append("-c:v h264_nvenc -preset p4 -rc vbr ");
            else if (task.Preset.VideoCodec == VideoCodec.H265_Nvenc)
                b.Append("-c:v hevc_nvenc -preset p4 -rc vbr ");
            else if (task.Preset.VideoCodec == VideoCodec.Av1_Nvenc)
                b.Append("-c:v av1_nvenc -preset p4 ");
            else if (task.Preset.VideoCodec == VideoCodec.H264_Qsv)
                b.Append("-c:v h264_qsv -preset medium ");
            else if (task.Preset.VideoCodec == VideoCodec.Hevc_Qsv)
                b.Append("-c:v hevc_qsv -preset medium ");
            else if (task.Preset.VideoCodec == VideoCodec.Av1_Qsv)
                b.Append("-c:v av1_qsv -preset medium ");
            else if (task.Preset.VideoCodec == VideoCodec.H264_Amf)
                b.Append("-c:v h264_amf -quality speed ");
            else if (task.Preset.VideoCodec == VideoCodec.Hevc_Amf)
                b.Append("-c:v hevc_amf -quality speed ");
            else if (task.Preset.VideoCodec == VideoCodec.Av1_Amf)
                b.Append("-c:v av1_amf -quality speed ");
            else if (task.Preset.VideoCodec == VideoCodec.Av1)
                b.Append("-c:v libsvtav1 -preset 6 -crf 30 ");
            else if (task.Preset.VideoCodec == VideoCodec.H264)
                b.Append("-c:v libx264 -preset medium ");
            else if (task.Preset.VideoCodec == VideoCodec.H265)
                b.Append("-c:v libx265 -preset medium ");
            else if (task.Preset.VideoCodec == VideoCodec.Vp8)
                b.Append("-c:v libvpx -crf 10 -auto-alt-ref 0 ");
            else if (task.Preset.VideoCodec == VideoCodec.Vp9)
                b.Append("-c:v libvpx-vp9 -crf 30 -auto-alt-ref 0 ");
            else if (task.Preset.VideoCodec == VideoCodec.Gif)
                b.Append("-c:v gif ");

            if (task.Preset.VideoCodec != VideoCodec.Gif && task.Preset.VideoCodec != VideoCodec.XdcamHd422)
            {
                int targetBitrate = task.Preset.TargetVideoBitrateKbps;
                if (task.Preset.UseWebPreLogic)
                    targetBitrate = WebPreCalculator.CalculateVideoBitrateKbps(task, task.Preset);

                if (task.Preset.VideoCodec is VideoCodec.H264_Nvenc or VideoCodec.H265_Nvenc or VideoCodec.Av1_Nvenc
                    or VideoCodec.H264_Qsv or VideoCodec.Hevc_Qsv or VideoCodec.Av1_Qsv
                    or VideoCodec.H264_Amf or VideoCodec.Hevc_Amf or VideoCodec.Av1_Amf
                    or VideoCodec.H264 or VideoCodec.H265 or VideoCodec.Av1)
                {
                    int maxRate = (int)(targetBitrate * 1.2);
                    int bufSize = targetBitrate * 2;
                    b.Append($"-b:v {targetBitrate}k -maxrate {maxRate}k -bufsize {bufSize}k ");
                }
                else if (task.Preset.VideoCodec == VideoCodec.Vp8 || task.Preset.VideoCodec == VideoCodec.Vp9)
                {
                    if (targetBitrate > 0)
                    {
                        int maxRate = (int)(targetBitrate * 1.25);
                        int bufSize = targetBitrate * 2;
                        b.Append($"-b:v {targetBitrate}k -maxrate {maxRate}k -bufsize {bufSize}k ");
                    }
                    else
                    {
                        b.Append("-b:v 0 ");
                    }
                }
            }
        }

        void AppendAudioOptions(StringBuilder b)
        {
            if (task.Preset.IsImagePreset || task.Preset.Container == ContainerFormat.Gif)
            {
                b.Append("-an ");
                return;
            }

            if (task.Preset.IsAudioPreset)
            {
                if (task.Preset.Container == ContainerFormat.Mp3 || task.Preset.AudioCodec == AudioCodec.Mp3)
                {
                    b.Append("-c:a libmp3lame ");
                    int bitrate = task.Preset.AudioBitrateKbps > 0 ? task.Preset.AudioBitrateKbps : 192;
                    b.Append($"-b:a {bitrate}k ");
                }
                else if (task.Preset.Container == ContainerFormat.Wav || task.Preset.AudioCodec == AudioCodec.Pcm16)
                {
                    b.Append("-c:a pcm_s16le ");
                }
                else if (task.Preset.AudioCodec == AudioCodec.Pcm24)
                {
                    b.Append("-c:a pcm_s24le ");
                }
                else if (task.Preset.Container == ContainerFormat.Flac || task.Preset.AudioCodec == AudioCodec.Flac)
                {
                    b.Append("-c:a flac ");
                }
                else if (task.Preset.Container == ContainerFormat.Ogg || task.Preset.AudioCodec == AudioCodec.Opus)
                {
                    b.Append("-c:a libopus ");
                    int bitrate = task.Preset.AudioBitrateKbps > 0 ? task.Preset.AudioBitrateKbps : 128;
                    b.Append($"-b:a {bitrate}k ");
                }
                else if (task.Preset.Container == ContainerFormat.Aac || task.Preset.AudioCodec == AudioCodec.Aac)
                {
                    b.Append("-c:a aac ");
                    int bitrate = task.Preset.AudioBitrateKbps > 0 ? task.Preset.AudioBitrateKbps : 192;
                    b.Append($"-b:a {bitrate}k ");
                }
                else
                {
                    b.Append("-c:a libmp3lame -b:a 192k ");
                }

                if (task.Preset.AudioSampleRate == AudioSampleRate.Hz48000)
                    b.Append("-ar 48000 ");
                else if (task.Preset.AudioSampleRate == AudioSampleRate.Hz44100)
                    b.Append("-ar 44100 ");

                if (task.Preset.AudioChannels == AudioChannels.Stereo)
                    b.Append("-ac 2 ");
                else if (task.Preset.AudioChannels == AudioChannels.Mono)
                    b.Append("-ac 1 ");

                if (task.Preset.NormalizeAudio)
                {
                    if (task.Preset.NormalizationTarget == AudioNormalizationTarget.Web)
                        b.Append("-af \"loudnorm=I=-14:LRA=11:TP=-1.0\" ");
                    else
                        b.Append("-af \"loudnorm=I=-23:LRA=18:TP=-1.0\" ");
                }
                return;
            }

            if (task.Preset.Container == ContainerFormat.MXF || task.Preset.VideoCodec == VideoCodec.XdcamHd422)
            {
                b.Append("-c:a pcm_s24le -ar 48000 ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.None)
            {
                b.Append("-an ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.Copy)
            {
                b.Append("-c:a copy ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.Encode)
            {
                if (task.Preset.AudioCodec == AudioCodec.Aac)
                    b.Append("-c:a aac ");
                else if (task.Preset.AudioCodec == AudioCodec.Mp3)
                    b.Append("-c:a libmp3lame ");
                else if (task.Preset.AudioCodec == AudioCodec.Opus)
                    b.Append("-c:a libopus ");
                else if (task.Preset.AudioCodec == AudioCodec.Pcm16)
                    b.Append("-c:a pcm_s16le ");
                else if (task.Preset.AudioCodec == AudioCodec.Pcm24)
                    b.Append("-c:a pcm_s24le ");
                else if (task.Preset.AudioCodec == AudioCodec.Flac)
                    b.Append("-c:a flac ");
                else
                    b.Append("-c:a aac ");

                if (task.Preset.AudioCodec != AudioCodec.Pcm24 && task.Preset.AudioCodec != AudioCodec.Pcm16 && task.Preset.AudioCodec != AudioCodec.Flac)
                {
                    int bitrate = task.Preset.AudioBitrateKbps > 0 ? task.Preset.AudioBitrateKbps : 192;
                    b.Append($"-b:a {bitrate}k ");
                }

                if (task.Preset.AudioSampleRate == AudioSampleRate.Hz48000)
                    b.Append("-ar 48000 ");
                else if (task.Preset.AudioSampleRate == AudioSampleRate.Hz44100)
                    b.Append("-ar 44100 ");

                if (task.Preset.AudioChannels == AudioChannels.Stereo)
                    b.Append("-ac 2 ");
                else if (task.Preset.AudioChannels == AudioChannels.Mono)
                    b.Append("-ac 1 ");

                if (task.Preset.NormalizeAudio)
                {
                    if (task.Preset.NormalizationTarget == AudioNormalizationTarget.Web)
                        b.Append("-af \"loudnorm=I=-14:LRA=11:TP=-1.0\" ");
                    else
                        b.Append("-af \"loudnorm=I=-23:LRA=18:TP=-1.0\" ");
                }
            }
        }

        void AppendContainerOption(StringBuilder b)
        {
            if (task.Preset.Container == ContainerFormat.WebM)
                b.Append("-f webm ");
            else if (task.Preset.Container == ContainerFormat.Gif)
                b.Append("-f gif ");
            else if (task.Preset.IsImagePreset)
                b.Append("-f image2 ");
            else if (task.Preset.Container == ContainerFormat.MXF)
                b.Append("-f mxf ");
            else if (task.Preset.Container == ContainerFormat.Mp3)
                b.Append("-f mp3 ");
            else if (task.Preset.Container == ContainerFormat.Wav)
                b.Append("-f wav ");
            else if (task.Preset.Container == ContainerFormat.Ogg)
                b.Append("-f ogg ");
            else if (task.Preset.Container == ContainerFormat.Flac)
                b.Append("-f flac ");
            else if (task.Preset.Container == ContainerFormat.Aac)
                b.Append("-f adts ");
            else
                b.Append("-f mp4 ");
        }

        if (task.Preset.IsAudioPreset)
        {
            sb.Append("-vn ");
            AppendAudioOptions(sb);
            AppendContainerOption(sb);
            sb.Append($"\"{task.TargetFilePath}.part\"");
            return sb.ToString();
        }

        string filterGraph = BuildFilterGraph(task);

        if (task.Preset.Container == ContainerFormat.Gif)
        {
            string complexFilter = string.IsNullOrEmpty(filterGraph)
                ? $"[0:v]fps={task.Preset.GifFps},split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse"
                : $"[0:v]{filterGraph},fps={task.Preset.GifFps},split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse";
            
            sb.Append($"-filter_complex \"{complexFilter}\" ");
            sb.Append("-an "); // GIF has no audio
            AppendVideoOptions(sb);
            AppendContainerOption(sb);
            sb.Append($"\"{task.TargetFilePath}.part\"");
        }
        else if (task.Preset.IsImagePreset)
        {
            sb.Append("-frames:v 1 ");
            AppendVideoOptions(sb);

            if (!string.IsNullOrEmpty(filterGraph))
                sb.Append($"-vf \"{filterGraph}\" ");

            sb.Append("-an ");
            AppendContainerOption(sb);
            sb.Append($"\"{task.TargetFilePath}.part\"");
        }
        else if (task.Preset.ExtractAlphaMask)
        {
            // Logical width/height after rotation
            bool isPortraitRotated = task.Rotation == 90 || task.Rotation == -90 || task.Rotation == 270;
            int logicalWidth = isPortraitRotated ? task.VideoHeight : task.VideoWidth;
            int logicalHeight = isPortraitRotated ? task.VideoWidth : task.VideoHeight;

            AspectRatioCategory aspectRatio = AspectRatioCategory.Landscape;
            if (logicalHeight > logicalWidth) aspectRatio = AspectRatioCategory.Portrait;
            else if (logicalHeight == logicalWidth) aspectRatio = AspectRatioCategory.Square;

            var geoFilters = BuildGeometryFilters(task, aspectRatio, logicalWidth, logicalHeight);
            var overlayFilters = BuildOverlayFilters(task, aspectRatio);

            string outPixFmt = (task.Preset.Container == ContainerFormat.MXF || task.Preset.VideoCodec == VideoCodec.XdcamHd422) 
                ? "format=yuv422p" 
                : "format=yuv420p";

            var mainFilters = new System.Collections.Generic.List<string>(geoFilters);
            mainFilters.AddRange(overlayFilters);
            mainFilters.Add(outPixFmt);

            var maskFilters = new System.Collections.Generic.List<string>();
            maskFilters.Add("format=yuva420p");
            maskFilters.Add("alphaextract");
            maskFilters.AddRange(geoFilters);
            maskFilters.Add(outPixFmt);

            string mainChain = string.Join(",", mainFilters);
            string maskChain = string.Join(",", maskFilters);

            string complexFilter = $"[0:v]split=2[in_main][in_alpha];[in_main]{mainChain}[out1];[in_alpha]{maskChain}[out2]";
            
            sb.Append($"-filter_complex \"{complexFilter}\" ");
            
            // 1st Output: Main Video
            sb.Append("-map \"[out1]\" ");
            if (task.HasAudio && task.Preset.AudioMode != AudioMode.None)
            {
                sb.Append("-map 0:a? ");
                AppendAudioOptions(sb);
            }
            else
            {
                sb.Append("-an ");
            }
            AppendVideoOptions(sb);
            AppendContainerOption(sb);
            sb.Append($"\"{task.TargetFilePath}.part\" ");
            
            // 2nd Output: Alpha Mask
            sb.Append("-map \"[out2]\" -an ");
            AppendVideoOptions(sb);
            AppendContainerOption(sb);
            
            string ext = System.IO.Path.GetExtension(task.TargetFilePath);
            string maskTargetPart = task.TargetFilePath.Substring(0, task.TargetFilePath.Length - ext.Length) + "_mask" + ext + ".part";
            sb.Append($"\"{maskTargetPart}\"");
        }
        else
        {
            AppendVideoOptions(sb);

            if (!string.IsNullOrEmpty(filterGraph))
                sb.Append($"-vf \"{filterGraph}\" ");

            if (!task.HasAudio || task.Preset.AudioMode == AudioMode.None)
                sb.Append("-an ");
            else
                AppendAudioOptions(sb);

            AppendContainerOption(sb);
            sb.Append($"\"{task.TargetFilePath}.part\"");
        }

        return sb.ToString();
    }

    private System.Collections.Generic.List<string> BuildGeometryFilters(TranscodeTask task, AspectRatioCategory aspectRatio, int logicalWidth, int logicalHeight)
    {
        var filters = new System.Collections.Generic.List<string>();

        // 0. Crop filter (Applied first before scaling)
        if (task.IsCropped && task.CropWidth > 0 && task.CropHeight > 0)
        {
            int w = Math.Max(2, task.CropWidth & ~1); // ensure even dimensions for YUV420p
            int h = Math.Max(2, task.CropHeight & ~1);
            int x = Math.Max(0, task.CropX & ~1);
            int y = Math.Max(0, task.CropY & ~1);
            filters.Add($"crop={w}:{h}:{x}:{y}");
        }

        // 1. Scale
        if (logicalWidth > 0 && logicalHeight > 0 && !task.Preset.KeepOriginalResolution)
        {
            if (task.Preset.IsImagePreset)
            {
                if (task.Preset.ImageResizeMode == ResizeMode.MaxLongSide && task.Preset.ImageResizeValue > 0)
                {
                    if (aspectRatio == AspectRatioCategory.Landscape && logicalWidth > task.Preset.ImageResizeValue)
                        filters.Add($"scale='min({task.Preset.ImageResizeValue},iw)':-2");
                    else if (aspectRatio == AspectRatioCategory.Portrait && logicalHeight > task.Preset.ImageResizeValue)
                        filters.Add($"scale=-2:'min({task.Preset.ImageResizeValue},ih)'");
                    else if (aspectRatio == AspectRatioCategory.Square && logicalWidth > task.Preset.ImageResizeValue)
                        filters.Add($"scale='min({task.Preset.ImageResizeValue},iw)':-2");
                }
                else if (task.Preset.ImageResizeMode == ResizeMode.ExactWidth && task.Preset.ImageResizeValue > 0)
                {
                    filters.Add($"scale={task.Preset.ImageResizeValue}:-2");
                }
                else if (task.Preset.ImageResizeMode == ResizeMode.ExactHeight && task.Preset.ImageResizeValue > 0)
                {
                    filters.Add($"scale=-2:{task.Preset.ImageResizeValue}");
                }
                else if (task.Preset.ImageResizeMode == ResizeMode.Percentage && task.Preset.ImageResizeValue > 0)
                {
                    filters.Add($"scale=iw*{task.Preset.ImageResizeValue}/100:-2");
                }
            }
            else
            {
                if (task.Preset.ForceExactLongSide && task.Preset.MaxLongSideSize > 0)
                {
                    if (aspectRatio == AspectRatioCategory.Landscape)
                    {
                        filters.Add($"scale={task.Preset.MaxLongSideSize}:-2");
                    }
                    else if (aspectRatio == AspectRatioCategory.Portrait)
                    {
                        filters.Add($"scale=-2:{task.Preset.MaxLongSideSize}");
                    }
                    else if (aspectRatio == AspectRatioCategory.Square)
                    {
                        filters.Add($"scale={task.Preset.MaxLongSideSize}:{task.Preset.MaxLongSideSize}");
                    }
                }
                else
                {
                    if (aspectRatio == AspectRatioCategory.Landscape && logicalWidth > task.Preset.MaxLongSideSize)
                    {
                        filters.Add($"scale='min({task.Preset.MaxLongSideSize},iw)':-2");
                    }
                    else if (aspectRatio == AspectRatioCategory.Portrait && logicalHeight > task.Preset.MaxLongSideSize)
                    {
                        filters.Add($"scale=-2:'min({task.Preset.MaxLongSideSize},ih)'");
                    }
                    else if (aspectRatio == AspectRatioCategory.Square && logicalWidth > task.Preset.MaxLongSideSize)
                    {
                        filters.Add($"scale='min({task.Preset.MaxLongSideSize},iw)':-2");
                    }
                }
            }
        }

        // 1.1 Video FPS Limiting (e.g. 30 fps for Telegram Stickers)
        if (!task.Preset.IsImagePreset && task.Preset.Container != ContainerFormat.Gif && task.Preset.MaxFps > 0)
        {
            if (task.Fps > task.Preset.MaxFps || task.Fps <= 0)
            {
                filters.Add($"fps={task.Preset.MaxFps}");
            }
        }

        return filters;
    }

    private System.Collections.Generic.List<string> BuildOverlayFilters(TranscodeTask task, AspectRatioCategory aspectRatio)
    {
        var filters = new System.Collections.Generic.List<string>();

        // Local helper for positions
        (string x, string y) GetPosition(Position9 pos, int offset)
        {
            return pos switch
            {
                Position9.TopLeft => ($"{offset}", $"{offset}"),
                Position9.TopCenter => ("(w-tw)/2", $"{offset}"),
                Position9.TopRight => ($"w-tw-{offset}", $"{offset}"),
                Position9.MiddleLeft => ($"{offset}", "(h-th)/2"),
                Position9.Center => ("(w-tw)/2", "(h-th)/2"),
                Position9.MiddleRight => ($"w-tw-{offset}", "(h-th)/2"),
                Position9.BottomLeft => ($"{offset}", $"h-th-{offset}"),
                Position9.BottomCenter => ("(w-tw)/2", $"h-th-{offset}"),
                Position9.BottomRight => ($"w-tw-{offset}", $"h-th-{offset}"),
                _ => ("(w-tw)/2", $"h-th-{offset}")
            };
        }

        // 2. Watermark
        if (task.Preset.HasWatermark && task.Preset.Watermark != null && !string.IsNullOrEmpty(task.Preset.Watermark.Text))
        {
            var w = task.Preset.Watermark;
            string colorWithAlpha = w.Color.Replace("#", "0x") + ((int)(w.Opacity * 255)).ToString("X2");
            var (x, y) = GetPosition(w.Position, 20); // 20px offset
            
            // Note: In MVP, using standard Arial to avoid font file paths complexity, but should properly escape text
            string safeText = w.Text.Replace(":", "\\:").Replace("'", "\\'");
            filters.Add($"drawtext=fontfile='C\\:/Windows/Fonts/arial.ttf':text='{safeText}':fontsize={w.FontSize}:fontcolor={colorWithAlpha}:x={x}:y={y}");
        }

        // 3. Timecode
        if (task.Preset.HasTimecode && task.Preset.TimecodeStyles != null && task.Preset.TimecodeStyles.Count > 0)
        {
            // Find style for this aspect ratio
            var style = task.Preset.TimecodeStyles.Find(s => s.AspectRatioRange == aspectRatio) 
                        ?? task.Preset.TimecodeStyles[0];
            
            string colorWithAlpha = style.Color.Replace("#", "0x") + ((int)(style.Opacity * 255)).ToString("X2");
            var (x, y) = GetPosition(style.Position, 40); // 40px offset
            
            string fpsString = Math.Max(25, task.Fps).ToString(CultureInfo.InvariantCulture);
            filters.Add($"drawtext=fontfile='C\\:/Windows/Fonts/consola.ttf':timecode='00\\:00\\:00\\:00':rate={fpsString}:fontsize={style.FontSize}:fontcolor={colorWithAlpha}:x={x}:y={y}:box=1:boxcolor=0x00000044:boxborderw=5");
        }

        return filters;
    }

    private string BuildFilterGraph(TranscodeTask task)
    {
        // Logical width/height after rotation
        bool isPortraitRotated = task.Rotation == 90 || task.Rotation == -90 || task.Rotation == 270;
        int logicalWidth = isPortraitRotated ? task.VideoHeight : task.VideoWidth;
        int logicalHeight = isPortraitRotated ? task.VideoWidth : task.VideoHeight;

        AspectRatioCategory aspectRatio = AspectRatioCategory.Landscape;
        if (logicalHeight > logicalWidth) aspectRatio = AspectRatioCategory.Portrait;
        else if (logicalHeight == logicalWidth) aspectRatio = AspectRatioCategory.Square;

        var filters = BuildGeometryFilters(task, aspectRatio, logicalWidth, logicalHeight);
        filters.AddRange(BuildOverlayFilters(task, aspectRatio));

        // 4. Format (Pixel Format)
        if (!task.Preset.ExtractAlphaMask)
        {
            if (task.Preset.IsImagePreset)
            {
                // no format forcing for images to allow natural formats (RGB, RGBA)
            }
            else if (task.Preset.Container == ContainerFormat.WebM)
            {
                // Preserve alpha if present for WebM (VP8/VP9)
                filters.Add("format=yuva420p|yuv420p");
            }
            else if (task.Preset.Container == ContainerFormat.MXF || task.Preset.VideoCodec == VideoCodec.XdcamHd422)
            {
                filters.Add("format=yuv422p");
            }
            else
            {
                // Force standard yuv420p for MP4 (H264/H265) to maximize compatibility and prevent crashes with unsupported formats like yuva444p10le
                filters.Add("format=yuv420p");
            }
        }

        return string.Join(",", filters);
    }

    public async Task RunEncodeAsync(TranscodeTask task, CancellationToken cancellationToken)
    {
        if (task.Status == TranscodeTaskStatus.Cancelled || cancellationToken.IsCancellationRequested)
            return;

        task.Status = TranscodeTaskStatus.Encoding;
        
        string args = BuildFfmpegArguments(task);

        using var process = new Process();
        process.StartInfo.FileName = _ffmpegPath;
        process.StartInfo.Arguments = args;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardError = true; // FFmpeg outputs progress to stderr even with -progress pipe:2 usually if not redirected specifically, but -progress pipe:2 writes to stderr.
        process.StartInfo.CreateNoWindow = true;

        var errorLog = new System.Collections.Generic.Queue<string>(5);
        process.ErrorDataReceived += (sender, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                // Parse out_time_ms from ffmpeg progress
                if (e.Data.StartsWith("out_time_ms="))
                {
                    if (long.TryParse(e.Data.Substring(12), out long microseconds))
                    {
                        double seconds = microseconds / 1000000.0;
                        double targetDuration = task.EffectiveDurationSeconds > 0 ? task.EffectiveDurationSeconds : task.DurationSeconds;
                        if (targetDuration > 0)
                        {
                            task.Progress = Math.Min(1.0, seconds / targetDuration);
                        }
                    }
                }
                else if (!e.Data.StartsWith("frame=") && !e.Data.StartsWith("bitrate=") && !e.Data.StartsWith("total_size=") && !e.Data.StartsWith("out_time=") && !e.Data.StartsWith("dup_frames=") && !e.Data.StartsWith("drop_frames=") && !e.Data.StartsWith("speed=") && !e.Data.StartsWith("progress="))
                {
                    // Keep the last 5 relevant error lines
                    if (errorLog.Count >= 5) errorLog.Dequeue();
                    errorLog.Enqueue(e.Data);
                }
            }
        };

        try
        {
            process.Start();
            process.BeginErrorReadLine();
            
            // Await with cancellation
            await process.WaitForExitAsync(cancellationToken);

            if (process.ExitCode == 0)
            {
                // Rename part file to final
                if (File.Exists(task.TargetFilePath + ".part"))
                {
                    File.Move(task.TargetFilePath + ".part", task.TargetFilePath, true);
                }

                if (task.Preset.ExtractAlphaMask)
                {
                    string ext = Path.GetExtension(task.TargetFilePath);
                    string maskTarget = task.TargetFilePath.Substring(0, task.TargetFilePath.Length - ext.Length) + "_mask" + ext;
                    if (File.Exists(maskTarget + ".part"))
                    {
                        File.Move(maskTarget + ".part", maskTarget, true);
                    }
                }
                
                task.Status = TranscodeTaskStatus.Completed;
                task.Progress = 1.0;
            }
            else
            {
                task.Status = TranscodeTaskStatus.Failed;
                string lastError = errorLog.Count > 0 ? string.Join(" | ", errorLog) : $"code {process.ExitCode}";
                task.ErrorMessage = $"FFmpeg exited with {lastError}";
            }
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
            task.Status = TranscodeTaskStatus.Cancelled;
        }
        catch (Exception ex)
        {
            task.Status = TranscodeTaskStatus.Failed;
            task.ErrorMessage = ex.Message;
        }
    }
}
