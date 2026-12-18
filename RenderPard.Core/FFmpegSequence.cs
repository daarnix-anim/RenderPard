using System.Text;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public partial class FFmpegWrapper
{
    // One seek per used clip. Video and original audio share the demuxer. No intermediate renders.
    private async Task<string?> RenderSequenceAsync(EditSequence sequence, string target, TranscodeTask job, CancellationToken ct)
    {
        sequence.Validate();
        double duration = sequence.Duration;
        if (duration <= 0) throw new InvalidDataException("Пустая видеодорожка.");
        var inputs = new StringBuilder("-nostdin -hide_banner -loglevel error -nostats -progress pipe:2 -n ");
        var graph = new List<string>();
        var clips = sequence.Clips.Where(c => c.Start < duration &&
            (c.Lane is Lane.Video or Lane.Cutaway || sequence.Gain(c) > 0)).ToArray();
        var index = new Dictionary<Guid, int>();
        foreach (var clip in clips)
        {
            ct.ThrowIfCancellationRequested();
            index.Add(clip.Id, index.Count);
            if (clip.In > 0) inputs.Append($"-ss {Number(clip.In)} ");
            // Let the filters round the end to the nearest output frame/sample.
            inputs.Append($"-t {Number(Math.Min(clip.Length, duration - clip.Start) + .1)} ");
            if (clips.Length > 4) inputs.Append("-threads 2 ");
            if (clip.Lane is Lane.Music or Lane.Voice) inputs.Append("-vn ");
            if (!clip.Source.HasAudio || sequence.Gain(clip) == 0) inputs.Append("-an ");
            inputs.Append($"-i \"{clip.Source.Path}\" ");
        }

        string fps = Number(sequence.Fps);
        long Frame(double time) => (long)Math.Round(time * sequence.Fps, MidpointRounding.AwayFromZero);
        long Sample(double time) => (long)Math.Round(time * 48000, MidpointRounding.AwayFromZero);
        var primary = new StringBuilder();
        int count = 0;
        var overlays = new List<(int input, long start, long end)>();
        foreach (var c in clips.Where(c => c.Lane is Lane.Video or Lane.Cutaway))
        {
            long start = Frame(c.Start);
            long end = Frame(Math.Min(duration, c.End));
            if (end <= start) throw new InvalidDataException($"Слишком короткий кадр в клипе {c.Source.Name}.");
            int i = index[c.Id];
            string geometry = $"scale={sequence.Width}:{sequence.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2," +
                $"pad={sequence.Width}:{sequence.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";
            string offset = c.Lane == Lane.Cutaway ? $"+{start}" : "";
            graph.Add($"[{i}:V:0]setpts=PTS-STARTPTS,fps={fps},{geometry},tpad=stop_mode=clone:stop_duration=1," +
                      $"trim=end_frame={end - start},setpts=N{offset}[v{i}]");
            if (c.Lane == Lane.Video) { primary.Append($"[v{i}]"); count++; }
            else overlays.Add((i, start, end));
        }
        graph.Add($"{primary}concat=n={count}:v=1:a=0,settb=expr=1/{fps},setpts=N[base0]");
        for (int i = 0; i < overlays.Count; i++)
        {
            var cut = overlays[i];
            graph.Add($"[base{i}][v{cut.input}]overlay=eof_action=pass:repeatlast=0:enable='between(n,{cut.start},{cut.end - 1})'[base{i + 1}]");
        }

        // Concatenate samples and real gaps per lane. Large offsets do not allocate one long delay buffer per clip.
        long total = Sample(duration);
        var mix = new StringBuilder();
        int lanes = 0;
        foreach (var lane in Enum.GetValues<Lane>())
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
                Append($"[{index[clip.Id]}:a:0]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo," +
                    $"volume={Number(sequence.Gain(clip))},apad=whole_len={end - start},atrim=end_sample={end - start},asetpts=N/SR/TB");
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

        string video = job.Preset.VideoCodec switch
        {
            VideoCodec.H264_Nvenc => "h264_nvenc -preset p4 -rc vbr",
            VideoCodec.H265_Nvenc => "hevc_nvenc -preset p4 -rc vbr",
            VideoCodec.H265 => "libx265 -preset fast",
            _ => "libx264 -preset veryfast"
        };
        string script = Path.Combine(Path.GetTempPath(), $"renderpard_{Guid.NewGuid():N}.ffgraph");
        try
        {
            await File.WriteAllTextAsync(script, string.Join(";\n", graph), ct);
            string args = $"{inputs}-filter_complex_threads 4 -filter_complex_script \"{script}\" " +
                $"-map \"[base{overlays.Count}]\" -map \"[audio]\" -c:v {video} -b:v {job.Preset.TargetVideoBitrateKbps}k " +
                $"-pix_fmt yuv420p -r {fps} -c:a aac -b:a 192k -ar 48000 -ac 2 -t {Number(duration)} -movflags +faststart -f mp4 \"{target}\"";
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
