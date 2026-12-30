using System.IO.Compression;
using System.Security.Cryptography;

namespace RenderPard.Core;

// Only run verified releases. A portable build can also carry these two files alongside the app.
internal static class YouTubeTools
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly string Cache = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenderPard", "YouTube");

    public static Task<string> DownloaderAsync(CancellationToken token) => EnsureAsync("yt-dlp.exe",
        "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp.exe",
        "4ECF269CF8D492DF9A1E5C8B52658A2B531BB18CB7739045229707FA3D8C76B6", token);

    public static Task<string> RuntimeAsync(CancellationToken token) => EnsureAsync("deno.exe",
        "https://github.com/denoland/deno/releases/download/v2.9.10/deno-x86_64-pc-windows-msvc.zip",
        "428008EA031E5DE664A50D321E1F628BDE45D6D40D333E861868B1AF412340B2", token,
        "A450F28DE01BCAD49005EB4A1963883E871C19A0A1F642292882E5D079F3482D");

    private static async Task<bool> MatchesAsync(string file, string sha256, CancellationToken token)
    {
        if (!File.Exists(file)) return false;
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) == sha256;
    }

    private static async Task<string> EnsureAsync(string name, string url, string hash,
        CancellationToken token, string? zipHash = null)
    {
        var portable = Path.Combine(AppContext.BaseDirectory, name);
        if (await MatchesAsync(portable, hash, token)) return portable;
        var file = Path.Combine(Cache, name);
        if (await MatchesAsync(file, hash, token)) return file;

        Directory.CreateDirectory(Cache);
        string part = file + "." + Guid.NewGuid().ToString("N") + ".part";
        string download = zipHash == null ? part : part + ".zip";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await using (var source = await Client.GetStreamAsync(url, timeout.Token))
            await using (var target = File.Open(download, FileMode.CreateNew, FileAccess.Write))
                await source.CopyToAsync(target, timeout.Token);

            if (zipHash != null)
            {
                if (!await MatchesAsync(download, zipHash, token)) throw new InvalidDataException("SHA-256: " + name);
                using var archive = ZipFile.OpenRead(download);
                var entry = archive.GetEntry(name) ?? throw new InvalidDataException(name);
                await using var source = entry.Open();
                await using var target = File.Open(part, FileMode.CreateNew, FileAccess.Write);
                await source.CopyToAsync(target, token);
            }
            if (!await MatchesAsync(part, hash, token)) throw new InvalidDataException("SHA-256: " + name);
            File.Move(part, file, true);
            return file;
        }
        finally
        {
            OutputPaths.TryDelete(part);
            if (zipHash != null) OutputPaths.TryDelete(download);
        }
    }
}
