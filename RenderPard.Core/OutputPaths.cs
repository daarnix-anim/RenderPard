using RenderPard.Core.Models;

namespace RenderPard.Core;

public sealed class OutputPaths
{
    public static string Mask(string path) => Path.Combine(Path.GetDirectoryName(path) ?? "",
        Path.GetFileNameWithoutExtension(path) + "_mask" + Path.GetExtension(path));

    public static string Temporary(string path) => Path.Combine(Path.GetDirectoryName(path) ?? "",
        $".renderpard-{Guid.NewGuid():N}.part{Path.GetExtension(path)}");

    public static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // Dispatcher-owned index. Sources may be shared by multiple jobs. Keep the actual names
    // reserved at insertion time because matching a source can change the target extension.
    private readonly Dictionary<string, int> _used = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TranscodeTask, List<string>> _reservations = new();

    public void Release(TranscodeTask job)
    {
        if (!_reservations.Remove(job, out var paths)) return;
        foreach (string path in paths)
            if (--_used[path] == 0) _used.Remove(path);
    }

    public void Reserve(TranscodeTask job)
    {
        Release(job);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(job.SourceFilePath) };
        if (job.Edit != null)
        {
            foreach (var clip in job.Edit.Clips) sources.Add(Path.GetFullPath(clip.Source.Path));
            foreach (var source in job.Edit.Library) sources.Add(Path.GetFullPath(source.Path));
        }
        bool Taken(string path, bool replace = false)
        {
            string full = Path.GetFullPath(path);
            return sources.Contains(full) || _used.ContainsKey(full) ||
                Directory.Exists(full) || (!replace && File.Exists(full));
        }
        var original = job.TargetFilePath;
        var stem = Path.GetFileNameWithoutExtension(original);
        var directory = Path.GetDirectoryName(original) ?? "";
        var extension = Path.GetExtension(original);
        for (int n = 1; Taken(job.TargetFilePath, job.AllowOverwrite) || (job.WritesMask && Taken(job.MaskPath)); n++)
        {
            job.AllowOverwrite = false;
            job.TargetFilePath = Path.Combine(directory, $"{stem}_{n:D2}{extension}");
        }
        var paths = new List<string>(sources) { Path.GetFullPath(job.TargetFilePath) };
        if (job.WritesMask) paths.Add(Path.GetFullPath(job.MaskPath));
        foreach (string path in paths) _used[path] = _used.GetValueOrDefault(path) + 1;
        _reservations.Add(job, paths);
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
