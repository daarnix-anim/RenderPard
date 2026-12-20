using System.Text;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public partial class FFmpegWrapper
{
    // One seek per used clip. Video and original audio share the demuxer. No intermediate renders.
    private async Task<string?> RenderSequenceAsync(EditSequence sequence, string target, TranscodeTask job, int attempt, CancellationToken ct)
    {
        sequence.Validate();
        double duration = sequence.Duration;
        sequence = sequence.PlaybackPlan();
        if (duration <= 0) throw new InvalidDataException("Пустая видеодорожка.");
        bool sticker = job.Preset.Container == ContainerFormat.WebM;
        bool withAudio = !sticker && job.Preset.AudioMode != AudioMode.None;
        var inputs = new StringBuilder("-nostdin -hide_banner -loglevel error -nostats -progress pipe:2 -n ");
        var graph = new List<string>();
        var clips = sequence.Clips.Where(c => c.Start < duration &&
            (sequence.IsVideo(c.Lane) || withAudio && sequence.Gain(c) > 0)).ToArray();
        var index = new Dictionary<Guid, int>();
        foreach (var clip in clips)
        {
            ct.ThrowIfCancellationRequested();
            index.Add(clip.Id, index.Count);
            if (clip.Source.Still) inputs.Append($"-loop 1 -framerate {Number(sequence.Fps)} ");
            else if (clip.Source.Alpha && Path.GetExtension(clip.Source.Path).Equals(".webm", StringComparison.OrdinalIgnoreCase))
                inputs.Append("-c:v libvpx-vp9 ");
            if (!clip.Source.Still && clip.In > 0) inputs.Append($"-ss {Number(clip.In)} ");
            // Let the filters round the end to the nearest output frame/sample.
            inputs.Append($"-t {Number(Math.Min(clip.Length, duration - clip.Start) * clip.Rate + .1)} ");
            if (clips.Length > 4) inputs.Append("-threads 2 ");
            if (!sequence.IsVideo(clip.Lane)) inputs.Append("-vn ");
            if (!withAudio || !clip.Source.HasAudio || sequence.Gain(clip) == 0) inputs.Append("-an ");
            inputs.Append($"-i \"{clip.Source.Path}\" ");
        }

        string fps = Number(sequence.Fps);
        long Frame(double time) => (long)Math.Round(time * sequence.Fps, MidpointRounding.AwayFromZero);
        long Sample(double time) => (long)Math.Round(time * 48000, MidpointRounding.AwayFromZero);
        // Compose in track order. The canvas supplies black frames for gaps in any lane.
        int layers = 0;
        var primary = sequence.Track(Lane.Video).ToArray();
        // Keep contiguous opaque edits on the concat path. Only overlays need alpha blending.
        bool simple = !sticker && !clips.Any(c => c.OpacityRamp > 0) && primary.Length > 0 && Frame(primary[^1].End) == Frame(duration) &&
            primary.Select((c,i) => !c.Source.Alpha && c.Scale == 1 && c.X == .5 && c.Y == .5 &&
                Frame(c.Start) == (i == 0 ? 0 : Frame(primary[i-1].End))).All(x => x);
        var join = new StringBuilder();
        string background = sticker ? "black@0" : "black";
        string canvasFormat = sticker ? "format=yuva420p," : "";
        if (!simple) graph.Add($"color={background}:s={sequence.Width}x{sequence.Height}:r={fps},{canvasFormat}trim=end_frame={Math.Max(1,Frame(duration))},setpts=N[base0]");
        foreach (var c in clips.Where(c => sequence.IsVideo(c.Lane)).OrderBy(c => c.Layer ?? (int)c.Lane).ThenBy(c => c.Start))
        {
            long start = Frame(c.Start);
            long end = Frame(Math.Min(duration, c.End));
            if (sticker && end <= start && start == 0) end = 1;
            if (end <= start) throw new InvalidDataException($"Слишком короткий кадр в клипе {c.Source.Name}.");
            int i = index[c.Id];
            int w = Math.Max(2, (int)Math.Round(sequence.Width * c.Scale) & ~1);
            int h = Math.Max(2, (int)Math.Round(sequence.Height * c.Scale) & ~1);
            var area = c.Frame.Area(c.Source,sequence.Width,sequence.Height);
            string geometry = c.Frame.Fill
                ? $"crop={area.Width}:{area.Height}:{area.Left}:{area.Top}:exact=1,scale={w}:{h}"
                : $"scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2";
            string fades = "";
            if (c.FadeIn > 0) fades += $",fade=in:st=0:d={Number(Math.Min(c.FadeIn,c.Length))}:color=0x{c.Color}";
            if (c.FadeOut > 0) fades += $",fade=out:st={Number(Math.Max(0,c.Length-c.FadeOut))}:d={Number(Math.Min(c.FadeOut,c.Length))}:color=0x{c.Color}";
            if (c.OpacityRamp > 0)
                fades += $",fade=in:alpha=1:start_frame=0:nb_frames={Math.Max(1,Frame(c.Start+c.OpacityRamp)-start)}";
            bool concat = simple && c.Lane == Lane.Video;
            string format = concat ? $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,format=yuv420p" : "format=yuva420p";
            graph.Add($"[{i}:V:0]setpts=(PTS-STARTPTS)/{Number(c.Rate)},fps={fps}," +
                 $"{geometry},setsar=1,{format}," +
                $"tpad=stop_mode=clone:stop_duration=1,trim=end_frame={end-start},setpts=N{fades},setpts=N+{(concat ? 0 : start)}[v{i}]");
            if (concat)
            {
                join.Append($"[v{i}]");
                if (c.Id == primary[^1].Id) graph.Add($"{join}concat=n={primary.Length}:v=1:a=0,settb=expr=1/{fps},setpts=N[base0]");
                continue;
            }
            graph.Add($"[base{layers}][v{i}]overlay=x=(W-w)*{Number(c.X)}:y=(H-h)*{Number(c.Y)}:" +
                $"eof_action=pass:repeatlast=0:{(sticker ? "format=auto:" : "")}enable='between(n,{start},{end-1})'[base{layers+1}]");
            layers++;
        }

        if (withAudio)
        {
            // Concatenate samples and real gaps per lane. Large offsets do not allocate one long delay buffer per clip.
            long total = Sample(duration);
            var mix = new StringBuilder();
            int lanes = 0;
            foreach (var lane in sequence.Lanes)
            {
                var parts = new StringBuilder();
                int part = 0;
                long cursor = 0;
                void Append(string filters)
                {
                    string label = $"[a{(int)lane}_{part++}]";
                    graph.Add(filters + label);
                    parts.Append(label);
                }
                void Silence(long samples)
                {
                    if (samples > 0) Append($"anullsrc=r=48000:cl=stereo,atrim=end_sample={samples},asetpts=N/SR/TB");
                }
                foreach (var clip in clips.Where(c => c.Lane == lane && c.Source.HasAudio && sequence.Gain(c) > 0))
                {
                    long start = Sample(clip.Start), end = Math.Min(total, Sample(clip.End));
                    if (end <= start) continue;
                    Silence(start - cursor);
                    string effects = "";
                    double rate = clip.Rate;
                    while (rate > 2) { effects += "atempo=2,"; rate /= 2; }
                    while (rate < .5) { effects += "atempo=0.5,"; rate *= 2; }
                    if (rate != 1) effects += $"atempo={Number(rate)},";
                    if (clip.AudioIn > 0) effects += $"afade=in:d={Number(Math.Min(clip.AudioIn,clip.Length))},";
                    if (clip.AudioOut > 0) effects += $"afade=out:st={Number(Math.Max(0,clip.Length-clip.AudioOut))}:d={Number(Math.Min(clip.AudioOut,clip.Length))},";
                    Append($"[{index[clip.Id]}:a:0]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo," +
                        $"{effects}volume={Number(sequence.Gain(clip))},apad=whole_len={end - start},atrim=end_sample={end - start},asetpts=N/SR/TB");
                    cursor = end;
                }
                if (part == 0) continue;
                Silence(total - cursor);
                string output = $"[lane{lanes++}]";
                graph.Add($"{parts}concat=n={part}:v=0:a=1{output}");
                mix.Append(output);
            }
            if (lanes == 0) graph.Add($"anullsrc=r=48000:cl=stereo,atrim=end_sample={total}[audio]");
            else graph.Add($"{mix}amix=inputs={lanes}:normalize=0:duration=longest,alimiter=limit=0.98:level=0:latency=1,atrim=end_sample={total}[audio]");
        }
        string audioOutput = withAudio ? "-map \"[audio]\" -c:a aac -b:a 192k -ar 48000 -ac 2" : "-an";

        string video = job.Preset.VideoCodec switch
        {
            VideoCodec.Vp9 when sticker => $"libvpx-vp9 -crf {30+attempt*12} -auto-alt-ref 0 -deadline good -cpu-used 4 -row-mt 1 -threads 6",
            VideoCodec.H264_Nvenc => "h264_nvenc -preset p4 -rc vbr",
            VideoCodec.H265_Nvenc => "hevc_nvenc -preset p4 -rc vbr",
            VideoCodec.H265 => "libx265 -preset fast",
            _ => "libx264 -preset veryfast"
        };
        string script = Path.Combine(Path.GetTempPath(), $"renderpard_{Guid.NewGuid():N}.ffgraph");
        try
        {
            await File.WriteAllTextAsync(script, string.Join(";\n", graph), ct);
            string output = sticker ? "-pix_fmt yuva420p -f webm" : "-pix_fmt yuv420p -movflags +faststart -f mp4";
            int bitrate = job.Preset.TargetVideoBitrateKbps >> attempt;
            string args = $"{inputs}-filter_complex_threads 4 -filter_complex_script \"{script}\" " +
                $"-map \"[base{layers}]\" {audioOutput} -c:v {video} -b:v {bitrate}k " +
                $"-r {fps} -t {Number(duration)} {output} \"{target}\"";
            if (args.Length > 32000) throw new InvalidOperationException("Слишком много путей для одной команды Windows. Разделите проект на части.");
            return await ExecuteAsync(args, [job], ct);
        }
        finally { OutputPaths.TryDelete(script); }
    }

    public async Task CreateProxyAsync(MediaSource media, string target, CancellationToken ct)
    {
        string codec = media.HasVideo
            ? "-map 0:V:0 -vf \"scale='min(iw,960)':'min(ih,720)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuv420p\" -c:v libx264 -threads 3 -preset ultrafast -g 15 -crf 26"
            : "-vn";
        var args = $"-nostdin -loglevel error -n -i \"{media.Path}\" {codec} -map 0:a:0? -c:a aac -ac 2 -ar 48000 \"{target}\"";
        try
        {
            var error = await ExecuteAsync(args, [], ct);
            if (error != null) throw new InvalidDataException(error);
        }
        catch { OutputPaths.TryDelete(target); throw; }
    }
}
