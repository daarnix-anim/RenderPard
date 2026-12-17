using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RenderPard.UI;

public class FfmpegDownloader
{
    private const string DownloadUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    public async Task DownloadAndExtractAsync(string targetDirectory, IProgress<double> progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        string tempZipPath = Path.Combine(targetDirectory, $"ffmpeg-{Guid.NewGuid():N}.zip");
        
        try
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            var canReportProgress = totalBytes > 0;

            using (var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
            {
                var totalRead = 0L;
                var buffer = new byte[8192];
                var isMoreToRead = true;

                do
                {
                    var read = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                    if (read == 0)
                    {
                        isMoreToRead = false;
                    }
                    else
                    {
                        await fileStream.WriteAsync(buffer, 0, read, cancellationToken);
                        totalRead += read;

                        if (canReportProgress)
                        {
                            progress.Report((double)totalRead / totalBytes);
                        }
                    }
                }
                while (isMoreToRead);
            }

            // Extract specific files
            progress.Report(1.0); // Extraction started
            
            using var archive = ZipFile.OpenRead(tempZipPath);
            foreach (string name in new[] { "ffmpeg.exe", "ffprobe.exe" })
            {
                var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.Length == 0) throw new InvalidDataException($"В архиве отсутствует {name}.");
                string destination = Path.Combine(targetDirectory, name);
                string part = destination + ".part";
                try
                {
                    await using (var source = entry.Open())
                    await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                        await source.CopyToAsync(file, cancellationToken);
                    File.Move(part, destination, true);
                }
                finally { Core.OutputPaths.TryDelete(part); }
            }
        }
        finally
        {
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { }
            }
        }
    }

}
