using System.Globalization;
using System.Text;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public partial class FFmpegWrapper
{
    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Input(TranscodeTask task)
    {
        var input = new StringBuilder("-nostdin -hide_banner -loglevel error -nostats -progress pipe:2 -n ");
        if (!task.IsMultiSegmentMerge)
        {
            double start = task.TrimStartSeconds ?? 0;
            if (start > 0) input.Append($"-ss {Number(start)} ");
            if (task.TrimEndSeconds.HasValue || task.Preset.MaxDurationSeconds > 0)
            {
                double duration = task.TrimEndSeconds is double end ? end - start : task.Preset.MaxDurationSeconds;
                if (duration <= 0) throw new InvalidDataException("Конец отрывка должен быть позже начала.");
                if (task.Preset.MaxDurationSeconds > 0) duration = Math.Min(duration, task.Preset.MaxDurationSeconds);
                input.Append($"-t {Number(duration)} ");
            }
        }
        if (!task.IsLosslessCopy && task.HasAlphaTag && task.SourceVideoCodec is "vp8" or "vp9")
            input.Append(task.SourceVideoCodec == "vp9" ? "-c:v libvpx-vp9 " : "-c:v libvpx ");
        input.Append($"-i \"{task.SourceFilePath}\" ");
        return input.ToString();
    }

    private static (int width, int height) FrameSize(TranscodeTask task, TrimSegment? segment = null)
    {
        if (segment is { IsCropped: true, CropWidth: > 0, CropHeight: > 0 })
            return (Even(segment.CropWidth), Even(segment.CropHeight));
        if (segment == null && task.IsCropped && task.CropWidth > 0 && task.CropHeight > 0)
            return (Even(task.CropWidth), Even(task.CropHeight));
        return (task.DisplayWidth, task.DisplayHeight);
    }

    private static int Even(int n) => Math.Max(2, n & ~1);

    private static string Crop(int width, int height, int left, int top) =>
        $"crop={Even(width)}:{Even(height)}:{Math.Max(0, left & ~1)}:{Math.Max(0, top & ~1)}";

    private static void AppendSegments(StringBuilder graph, TranscodeTask task, bool video, bool audio)
    {
        var segments = task.Segments!;
        var (w, h) = FrameSize(task, segments[0]);
        bool resize = video && segments.Any(s => FrameSize(task, s) != (w, h));
        var inputs = new StringBuilder();
        for (int i = 0; i < segments.Count; ++i)
        {
            var seg = segments[i];
            if (seg.EndSeconds <= seg.StartSeconds) throw new InvalidDataException("Пустой фрагмент.");
            string bounds = $"start={Number(seg.StartSeconds)}:end={Number(seg.EndSeconds)}";
            if (video)
            {
                graph.Append($"[0:V:0]trim={bounds},setpts=PTS-STARTPTS");
                if (seg.IsCropped && seg.CropWidth > 0 && seg.CropHeight > 0)
                    graph.Append(',').Append(Crop(seg.CropWidth, seg.CropHeight, seg.CropX, seg.CropY));
                if (resize)
                {
                    // Match the first shot without stretching other crops.
                    if (task.WritesMask || task.Preset.Container == ContainerFormat.WebM) graph.Append(",format=yuva420p");
                    graph.Append($",scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black@0,setsar=1");
                }
                graph.Append($"[v{i}];");
                inputs.Append($"[v{i}]");
            }
            if (audio)
            {
                graph.Append($"[0:a:0]atrim={bounds},asetpts=PTS-STARTPTS[a{i}];");
                inputs.Append($"[a{i}]");
            }
        }
        graph.Append(inputs).Append($"concat=n={segments.Count}:v={(video ? 1 : 0)}:a={(audio ? 1 : 0)}");
        if (video) graph.Append("[joined]");
        if (audio)
        {
            if (task.Preset.NormalizeAudio && task.Preset.AudioMode == AudioMode.Encode)
            {
                graph.Append("[unmixed];[unmixed]").Append(task.Preset.NormalizationTarget == AudioNormalizationTarget.Web
                    ? "loudnorm=I=-14:LRA=11:TP=-1.0" : "loudnorm=I=-23:LRA=18:TP=-1.0");
            }
            graph.Append("[sound]");
        }
    }

    public string BuildFfmpegArguments(TranscodeTask task) =>
        Input(task) + BuildOutput(task, OutputPaths.Temporary(task.TargetFilePath),
            task.WritesMask ? OutputPaths.Temporary(task.MaskPath) : null, 0);

    private string BuildOutput(TranscodeTask task, string target, string? mask, int attempt)
    {
        var sb = new StringBuilder();
        var preset = task.Preset;
        bool merge = task.IsMultiSegmentMerge;
        bool video = !preset.IsAudioPreset;
        bool audio = task.HasAudio && (preset.IsAudioPreset ||
            (preset.IsVideoPreset && preset.Container != ContainerFormat.Gif && preset.AudioMode != AudioMode.None));
        bool mp4 = Path.GetExtension(task.TargetFilePath).ToLowerInvariant() is ".mp4" or ".mov" or ".m4a";

        if (task.IsLosslessCopy)
        {
            if (merge || task.IsCropped) throw new InvalidOperationException("Склейка и кадрирование требуют перекодирования.");
            return "-c copy " + (mp4 ? "-movflags +faststart " : "") + $"\"{target}\"";
        }
        if (!video && !audio) throw new InvalidDataException("В файле нет звуковой дорожки.");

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

            // concat uses a microsecond time base. Supply the intended frame rate for bitrate control.
            if (merge && !preset.IsMXF && task.Fps > 0)
            {
                double rate = preset.MaxFps > 0 ? Math.Min(task.Fps, preset.MaxFps) : task.Fps;
                b.Append($"-r {Number(rate)} ");
            }

            if (task.Preset.VideoCodec == VideoCodec.XdcamHd422)
            {
                b.Append("-c:v mpeg2video -pix_fmt yuv422p -r 25 -b:v 50000k -maxrate 50000k -minrate 50000k -bufsize 17000k -flags +ildct+ilme -top 1 -dc 10 -intra_vlc 1 -qmax 3 -lmin \"1*QP2LAMBDA\" -vtag xd5c -color_primaries 1 -color_trc 1 -colorspace 1 ");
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
            {
                b.Append($"-c:v libvpx-vp9 -crf {30 + attempt * 12} -auto-alt-ref 0 ");
                if (preset.FastVp9 || attempt > 0)
                    b.Append("-deadline good -cpu-used 4 -row-mt 1 -tile-columns 1 -threads 8 ");
            }
            else if (task.Preset.VideoCodec == VideoCodec.Gif)
                b.Append("-c:v gif ");

            if (task.Preset.VideoCodec != VideoCodec.Gif && task.Preset.VideoCodec != VideoCodec.XdcamHd422)
            {
                int targetBitrate = task.Preset.TargetVideoBitrateKbps >> attempt;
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

                if (task.Preset.NormalizeAudio && !merge)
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
                b.Append("-c:a pcm_s24le -ar 48000 -ac 2 ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.None)
            {
                b.Append("-an ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.Copy)
            {
                bool web = preset.Container == ContainerFormat.WebM;
                bool copy = !merge && (web ? task.SourceAudioCodec is "opus" or "vorbis" :
                    task.SourceAudioCodec is "aac" or "mp3" or "alac" or "ac3" or "eac3");
                b.Append(copy ? "-c:a copy " : web ? "-c:a libopus -b:a 128k " : "-c:a aac -b:a 192k ");
                return;
            }

            if (task.Preset.AudioMode == AudioMode.Encode)
            {
                if (preset.Container == ContainerFormat.WebM)
                    b.Append("-c:a libopus ");
                else if (task.Preset.AudioCodec == AudioCodec.Aac)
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

                if (task.Preset.NormalizeAudio && !merge)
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
                b.Append("-f ipod ");
            else
                b.Append("-f mp4 ");
        }

        var graph = new StringBuilder();
        if (merge) AppendSegments(graph, task, video, audio);
        if (video)
        {
            var (width, height) = FrameSize(task, merge ? task.Segments![0] : null);
            var aspect = width == height ? AspectRatioCategory.Square :
                width > height ? AspectRatioCategory.Landscape : AspectRatioCategory.Portrait;
            var geometry = BuildGeometryFilters(task, aspect, width, height);
            var main = new List<string>(geometry);
            main.AddRange(BuildOverlayFilters(task, aspect));
            string pixelFormat = preset.IsMXF ? "format=yuv422p" :
                preset.Container == ContainerFormat.WebM ? "format=yuva420p|yuv420p" : "format=yuv420p";

            if (merge) graph.Append(';');
            string source = merge ? "[joined]" : "[0:V:0]";
            if (mask != null)
            {
                graph.Append(source).Append("split=2[base][alpha];[alpha]format=yuva420p,alphaextract,");
                foreach (var filter in geometry) graph.Append(filter).Append(',');
                graph.Append(pixelFormat).Append("[mask];");
                source = "[base]";
            }
            if (preset.Container == ContainerFormat.Gif)
            {
                main.Add($"fps={preset.GifFps}");
                graph.Append(source).AppendJoin(',', main).Append(",split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse[outv]");
            }
            else
            {
                if (!preset.IsImagePreset) main.Add(pixelFormat);
                if (merge || mask != null)
                {
                    if (main.Count == 0) main.Add("null");
                    graph.Append(source).AppendJoin(',', main).Append("[outv]");
                }
                else if (main.Count != 0) sb.Append("-vf \"").AppendJoin(',', main).Append("\" ");
            }
        }
        if (graph.Length > 0) sb.Append($"-filter_complex \"{graph}\" ");
        if (video)
        {
            sb.Append(graph.Length > 0 ? "-map \"[outv]\" " : "-map 0:V:0 ");
            if (preset.IsImagePreset) sb.Append("-frames:v 1 -update 1 ");
            AppendVideoOptions(sb);
        }
        else sb.Append("-vn ");
        if (audio)
        {
            sb.Append(merge ? "-map \"[sound]\" " : "-map 0:a:0 ");
            AppendAudioOptions(sb);
        }
        else sb.Append("-an ");
        void FinishOutput(string path)
        {
            if (merge && preset.MaxDurationSeconds > 0) sb.Append($"-t {Number(preset.MaxDurationSeconds)} ");
            AppendContainerOption(sb);
            if (merge && mp4) sb.Append("-movflags +faststart ");
            sb.Append($"\"{path}\"");
        }
        FinishOutput(target);
        if (mask != null)
        {
            sb.Append(" -map \"[mask]\" -an ");
            AppendVideoOptions(sb);
            FinishOutput(mask);
        }
        return sb.ToString();
    }

    private System.Collections.Generic.List<string> BuildGeometryFilters(TranscodeTask task, AspectRatioCategory aspectRatio, int logicalWidth, int logicalHeight)
    {
        var filters = new System.Collections.Generic.List<string>();

        if (!task.IsMultiSegmentMerge && task.IsCropped && task.CropWidth > 0 && task.CropHeight > 0)
            filters.Add(Crop(task.CropWidth, task.CropHeight, task.CropX, task.CropY));

        if (task.Preset.IsMXF)
        {
            if (logicalWidth != 1920 || logicalHeight != 1080)
                filters.Add("scale=1920:1080:force_original_aspect_ratio=decrease:force_divisible_by=2,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,setsar=1");
        }
        else if (logicalWidth > 0 && logicalHeight > 0 && !task.Preset.KeepOriginalResolution)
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
            else if (task.Preset.MaxLongSideSize > 0 &&
                     (task.Preset.ForceExactLongSide || Math.Max(logicalWidth, logicalHeight) > task.Preset.MaxLongSideSize))
            {
                int side = Even(task.Preset.MaxLongSideSize);
                filters.Add(logicalHeight > logicalWidth ? $"scale=-2:{side}" : $"scale={side}:-2");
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

}
