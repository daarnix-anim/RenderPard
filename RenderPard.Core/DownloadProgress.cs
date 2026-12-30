using System.Globalization;

namespace RenderPard.Core;

public enum DownloadStage { Downloader, Runtime, Connecting, Waiting, Video, Audio, Clip, Merging, Checking }

public sealed record DownloadProgress(DownloadStage Stage, double? Percent = null,
    long? Bytes = null, long? Total = null, double? Speed = null)
{
    internal static DownloadProgress? Parse(string line, VideoRange? range)
    {
        if (line.StartsWith("RP_MERGE|", StringComparison.Ordinal)) return new(DownloadStage.Merging);
        if (range != null)
        {
            const string time = "out_time_us=";
            if (line.StartsWith(time, StringComparison.Ordinal) && long.TryParse(line.AsSpan(time.Length), out var us) && us > 0)
                return new(DownloadStage.Clip, Math.Min(100, us / (range.Duration.TotalSeconds * 10000)));
            return null;
        }
        if (!line.StartsWith("RP|", StringComparison.Ordinal)) return null;
        string[] fields = line.Split('|');
        if (fields.Length != 7 || fields[1] is not ("downloading" or "finished") ||
            !long.TryParse(fields[4], out long bytes) || bytes <= 0) return null;
        long? total = long.TryParse(fields[5], out var size) && size > 0 ? size : null;
        double? speed = double.TryParse(fields[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
            && double.IsFinite(rate) && rate > 0 ? rate : null;
        return new(fields[2] == "none" ? DownloadStage.Audio : DownloadStage.Video,
            total.HasValue ? Math.Min(100, bytes * 100d / total.Value) : null, bytes, total, speed);
    }
}
