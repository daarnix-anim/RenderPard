using System.Diagnostics;
using RenderPard.Core.Models;

namespace RenderPard.Core;

public partial class FFmpegWrapper
{
    // One decoder can feed several independent video encoders. Keep filtered timelines separate.
    public static bool CanShareInput(TranscodeTask first, TranscodeTask second)
    {
        static bool Simple(TranscodeTask job) =>
            job.Edit == null && job.Preset.Container == ContainerFormat.Mp4 && !job.IsLosslessCopy && !job.WritesMask &&
            !job.IsMultiSegmentMerge && !job.IsTempSource && !job.Preset.MatchSourceProperties &&
            job.Preset.MaxOutputKiB == 0;
        return Simple(first) && Simple(second) && OutputPaths.Same(first.SourceFilePath, second.SourceFilePath) &&
            first.TrimStartSeconds == second.TrimStartSeconds && first.TrimEndSeconds == second.TrimEndSeconds &&
            first.Preset.MaxDurationSeconds == second.Preset.MaxDurationSeconds &&
            !OutputPaths.Same(first.TargetFilePath, second.TargetFilePath);
    }

    private async Task<string?> ExecuteAsync(string arguments, IReadOnlyList<TranscodeTask> jobs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(_ffmpegPath, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            }
        };
        process.Start();
        using var registration = ct.Register(() => Stop(process));
        var errors = new Queue<string>();
        // Drain stderr even after cancellation. Do not remove partial files until FFmpeg has exited.
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out long time))
            {
                foreach (var job in jobs)
                    if (job.EffectiveDurationSeconds > 0)
                        job.Progress = Math.Clamp(time / 1e6 / job.EffectiveDurationSeconds, 0, 0.999);
            }
            else if (!line.Contains('=') || line.StartsWith('['))
            {
                if (errors.Count == 8) errors.Dequeue();
                errors.Enqueue(line);
            }
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode == 0) return null;
        return errors.Count == 0 ? $"FFmpeg ({process.ExitCode})" : string.Join(" | ", errors);
    }

    private sealed class PendingOutput(TranscodeTask task) : IDisposable
    {
        public TranscodeTask Job { get; } = task;
        public string Main { get; } = OutputPaths.Temporary(task.TargetFilePath);
        public string? Mask { get; } = task.WritesMask ? OutputPaths.Temporary(task.MaskPath) : null;

        public void Validate()
        {
            if (Job.Edit?.Clips.Any(c => OutputPaths.Same(c.Source.Path, Job.TargetFilePath)) == true ||
                Job.Edit?.Library.Any(s => OutputPaths.Same(s.Path, Job.TargetFilePath)) == true ||
                OutputPaths.Same(Job.SourceFilePath, Job.TargetFilePath) ||
                (Mask != null && OutputPaths.Same(Job.SourceFilePath, Job.MaskPath)))
                throw new IOException("Нельзя перезаписать исходный файл.");
            if (!Job.AllowOverwrite && File.Exists(Job.TargetFilePath))
                throw new IOException($"Файл уже существует — {Job.TargetFilePath}");
            if (Mask != null && File.Exists(Job.MaskPath))
                throw new IOException($"Маска уже существует — {Job.MaskPath}");
        }

        public long CheckFiles()
        {
            if (!File.Exists(Main) || new FileInfo(Main).Length == 0)
                throw new IOException("FFmpeg не создал выходной файл.");
            if (Mask != null && (!File.Exists(Mask) || new FileInfo(Mask).Length == 0))
                throw new IOException("FFmpeg не создал альфа-маску.");
            return new FileInfo(Main).Length;
        }

        public void Commit()
        {
            Validate();
            if (Mask != null) File.Move(Mask, Job.MaskPath);
            try { File.Move(Main, Job.TargetFilePath, Job.AllowOverwrite); }
            catch
            {
                if (Mask != null) OutputPaths.TryDelete(Job.MaskPath);
                throw;
            }
            Job.Progress = 1;
            Job.Status = TranscodeTaskStatus.Completed;
        }

        public void Dispose()
        {
            OutputPaths.TryDelete(Main);
            if (Mask != null) OutputPaths.TryDelete(Mask);
        }
    }

    public Task RunEncodeAsync(TranscodeTask task, CancellationToken cancellationToken) =>
        RunBatchAsync([task], cancellationToken);

    public async Task RunBatchAsync(IReadOnlyList<TranscodeTask> jobs, CancellationToken ct)
    {
        if (jobs.Count == 0) return;
        if (jobs.Count > 1 && (jobs.Count > 2 || !CanShareInput(jobs[0], jobs[1])))
        {
            foreach (var job in jobs) await RunEncodeAsync(job, ct);
            return;
        }
        try
        {
            foreach (var job in jobs)
            {
                ct.ThrowIfCancellationRequested();
                if (job.Status == TranscodeTaskStatus.Cancelled) throw new OperationCanceledException();
                job.Status = TranscodeTaskStatus.Encoding;
                job.ErrorMessage = "";
                await CheckEncoderAsync(job, ct);
            }
            for (int attempt = 0; ; attempt++)
            {
                var files = jobs.Select(job => new PendingOutput(job)).ToList();
                try
                {
                    foreach (var file in files) file.Validate();
                    string? error;
                    if (jobs[0].Edit is { } sequence)
                        error = await RenderSequenceAsync(sequence, files[0].Main, jobs[0], attempt, ct);
                    else
                    {
                        string args = Input(jobs[0]) + string.Join(" ", files.Select(file =>
                            BuildOutput(file.Job, file.Main, file.Mask, attempt)));
                        error = await ExecuteAsync(args, jobs, ct);
                    }
                    if (error != null) throw new InvalidDataException(error);
                    bool retry = false;
                    foreach (var file in files)
                    {
                        long length = file.CheckFiles();
                        long limit = file.Job.Preset.MaxOutputKiB * 1024L;
                        if (limit <= 0 || length <= limit) continue;
                        if (attempt >= 2 || file.Job.Preset.VideoCodec != VideoCodec.Vp9)
                            throw new InvalidDataException($"Файл занимает {(length + 1023) / 1024} КБ при лимите {limit / 1024} КБ. Сократите ролик или уменьшите частоту кадров.");
                        retry = true;
                        file.Job.Progress = 0;
                    }
                    ct.ThrowIfCancellationRequested();
                    if (retry) continue;
                    foreach (var file in files) file.Commit();
                    return;
                }
                finally
                {
                    foreach (var file in files) file.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var job in jobs.Where(j => j.Status != TranscodeTaskStatus.Completed))
                job.Status = TranscodeTaskStatus.Cancelled;
        }
        catch (Exception ex)
        {
            // Isolate failures so a bad preset cannot discard a second export.
            foreach (var job in jobs.Where(j => j.Status != TranscodeTaskStatus.Completed))
            {
                if (jobs.Count > 1) await RunEncodeAsync(job, ct);
                else
                {
                    job.Status = TranscodeTaskStatus.Failed;
                    job.ErrorMessage = ex.Message;
                }
            }
        }
    }
}
