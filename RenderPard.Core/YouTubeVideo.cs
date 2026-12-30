using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;

namespace RenderPard.Core;

public sealed record YouTubeVideo(string Id, TimeSpan? Start, TimeSpan? End)
{
    public static YouTubeVideo? Parse(string text)
    {
        text = text.Trim();
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || !url.IsDefaultPort || url.UserInfo.Length != 0)
            return null;

        var query = HttpUtility.ParseQueryString(url.Query);
        string path = url.AbsolutePath.TrimEnd('/');
        string? id = url.Host switch
        {
            "youtu.be" or "www.youtu.be" => path.TrimStart('/'),
            "youtube.com" or "www.youtube.com" or "m.youtube.com" => path switch
            {
                "/watch" => query["v"],
                _ when path.StartsWith("/shorts/", StringComparison.Ordinal) => path[8..],
                _ when path.StartsWith("/embed/", StringComparison.Ordinal) => path[7..],
                _ => null
            },
            _ => null
        };
        if (id == null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z")) return null;

        var hash = HttpUtility.ParseQueryString(url.Fragment.TrimStart('#'));
        return new(id, ParseTimestamp(query["start"] ?? query["t"] ?? hash["t"]), ParseTimestamp(query["end"]));
    }

    private static TimeSpan? ParseTimestamp(string? text)
    {
        if (text == null) return null;
        if (VideoRange.ParseTime(text) is { } time) return time;
        var match = Regex.Match(text, @"\A(?:(\d{1,3})h)?(?:(\d{1,4})m)?(?:(\d{1,6})s)?\z");
        if (!match.Success || text.Length == 0) return null;
        int Unit(int i) => int.TryParse(match.Groups[i].Value, out int n) ? n : 0;
        return TimeSpan.FromSeconds(Unit(1) * 3600 + Unit(2) * 60 + Unit(3));
    }
}

public sealed record VideoRange(TimeSpan Start, TimeSpan End)
{
    public TimeSpan Duration => End - Start;

    public static VideoRange? Parse(string start, string end) =>
        ParseTime(start) is { } a && ParseTime(end) is { } b && b > a ? new(a, b) : null;

    public static TimeSpan? ParseTime(string text)
    {
        string[] fields = text.Trim().Replace(',', '.').Split(':');
        if (fields.Length > 3 || !Regex.IsMatch(fields[^1], @"\A[0-9]{1,7}(\.[0-9]{1,3})?\z"))
            return null;
        decimal seconds = decimal.Parse(fields[^1], CultureInfo.InvariantCulture);
        if (fields.Length > 1 && seconds >= 60) return null;
        for (int i = 2; i <= fields.Length; i++)
        {
            if (!int.TryParse(fields[^i], NumberStyles.None, CultureInfo.InvariantCulture, out var unit)
                || unit > 99999 || (i < fields.Length && unit >= 60)) return null;
            seconds += unit * (i == 2 ? 60 : 3600);
        }
        return seconds <= 9999999 ? TimeSpan.FromMilliseconds((long)(seconds * 1000)) : null;
    }

    public static string Display(TimeSpan time) =>
        FormattableString.Invariant($@"{(int)time.TotalHours:00}:{time:mm\:ss\.fff}");
}
