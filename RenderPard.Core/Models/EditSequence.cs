using System.Text.Json;
using System.Text.Json.Serialization;

namespace RenderPard.Core.Models;

public enum Lane { Video, Cutaway, Music, Voice }

public sealed record MediaSource(string Path, double Duration, int Width, int Height, double Fps, bool HasAudio)
{
    [JsonIgnore] public bool HasVideo => Width > 0 && Height > 0;
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public string Description =>
        $"{(int)(Duration / 60):00}:{(int)Duration % 60:00}   ·   " + (HasVideo ? $"{Width} × {Height}" : "Audio");
    public static MediaSource FromProbe(TranscodeTask job) =>
        new(System.IO.Path.GetFullPath(job.SourceFilePath), job.DurationSeconds, job.DisplayWidth,
            job.DisplayHeight, job.Fps, job.HasAudio);
}

public sealed record EditClip(Guid Id, MediaSource Source, Lane Lane, double Start, double In, double Out, double Gain)
{
    [JsonIgnore] public double Length => Out - In;
    [JsonIgnore] public double End => Start + Length;
    public double SourceTime(double time) => Math.Clamp(In + time - Start, In, Out);
}

// All intervals are half-open in seconds. V1 ripples. The other lanes stay anchored to project time.
// Edits return new snapshots, so playback, undo and a running export never share mutable clip state.
public sealed record EditSequence
{
    public const double MinClip = 0.02;
    public int Version { get; init; } = 1;
    public IReadOnlyList<MediaSource> Library { get; init; } = [];
    public IReadOnlyList<EditClip> Clips { get; init; } = [];
    public IReadOnlyList<double> Levels { get; init; } = [1, 1, .35, 1];
    public IReadOnlyList<bool> Muted { get; init; } = [false, false, false, false];
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 30;
    [JsonIgnore] public double Duration => Track(Lane.Video).LastOrDefault()?.End ?? 0;
    [JsonIgnore] public double Extent => Clips.Count == 0 ? 0 : Clips.Max(c => c.End);
    public IEnumerable<EditClip> Track(Lane lane) => Clips.Where(c => c.Lane == lane);
    public EditClip? Find(Guid id) => Clips.FirstOrDefault(c => c.Id == id);
    public double Gain(EditClip clip) => Muted[(int)clip.Lane] ? 0 : Levels[(int)clip.Lane] * clip.Gain;

    public EditSequence Mix(Lane lane, double level, bool muted)
    {
        var levels = Levels.ToArray();
        var mute = Muted.ToArray();
        levels[(int)lane] = Math.Clamp(level, 0, 1);
        mute[(int)lane] = muted;
        return this with { Levels = levels, Muted = mute };
    }

    private EditSequence Arrange(IEnumerable<EditClip> clips)
    {
        var result = new List<EditClip>();
        double cursor = 0;
        foreach (var clip in clips.OrderBy(c => c.Lane).ThenBy(c => c.Lane == Lane.Video ? 0 : c.Start))
        {
            if (clip.Lane == Lane.Video)
            {
                result.Add(clip with { Start = cursor });
                cursor += clip.Length;
            }
            else result.Add(clip);
        }
        var next = this with { Clips = result.AsReadOnly() };
        next.Validate();
        return next;
    }

    public EditSequence Add(MediaSource source, Lane lane, double at)
    {
        var sequence = this;
        if (lane == Lane.Video && Duration == 0)
        {
            double ratio = Math.Min(1, 3840.0 / Math.Max(1, Math.Max(source.Width, source.Height)));
            sequence = this with
            {
                Width = Math.Max(2, (int)Math.Round(source.Width * ratio) & ~1),
                Height = Math.Max(2, (int)Math.Round(source.Height * ratio) & ~1),
                Fps = source.Fps is >= 1 and <= 60 ? source.Fps : 30
            };
        }
        double start = lane == Lane.Video ? Duration : Math.Max(0, at);
        foreach (var other in Track(lane))
            if (start < other.End && start + source.Duration > other.Start) start = other.End;
        return sequence.Arrange(Clips.Append(new EditClip(Guid.NewGuid(), source, lane, start, 0,
            source.Duration, lane == Lane.Cutaway ? 0 : 1)));
    }

    public EditSequence Update(EditClip clip) => Arrange(Clips.Select(c => c.Id == clip.Id ? clip : c));
    public EditSequence Remove(Guid id) => Arrange(Clips.Where(c => c.Id != id));

    public EditSequence Split(Guid id, double time)
    {
        var clip = Find(id) ?? throw new InvalidOperationException();
        if (time - clip.Start < MinClip || clip.End - time < MinClip)
            throw new InvalidOperationException("Поместите курсор внутри выбранного клипа.");
        var point = clip.SourceTime(time);
        var list = Clips.ToList();
        int i = list.IndexOf(clip);
        list[i] = clip with { Out = point };
        list.Insert(i + 1, clip with { Id = Guid.NewGuid(), Start = time, In = point });
        return Arrange(list);
    }

    public EditSequence Replace(Guid id, MediaSource source, double sourceIn = 0)
    {
        var clip = Find(id) ?? throw new InvalidOperationException();
        return Update(clip with { Source = source, In = sourceIn, Out = Math.Min(source.Duration, sourceIn + clip.Length) });
    }

    public EditSequence Reorder(Guid id, int index)
    {
        var clips = Track(Lane.Video).ToList();
        var clip = clips.First(c => c.Id == id);
        clips.Remove(clip);
        clips.Insert(Math.Clamp(index, 0, clips.Count), clip);
        return Arrange(clips.Concat(Clips.Where(c => c.Lane != Lane.Video)));
    }

    private IEnumerable<MediaSource> Sources() => Clips.Select(c => c.Source).Concat(Library)
        .DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase);

    private static bool ValidMedia(MediaSource? source) =>
        source != null && !string.IsNullOrWhiteSpace(source.Path) && Path.IsPathFullyQualified(source.Path) &&
        source.Path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && double.IsFinite(source.Duration) &&
        source.Duration > 0 && (source.HasAudio || source.HasVideo);

    public void Validate()
    {
        if (Version != 1 || Width is < 2 or > 8192 || Height is < 2 or > 8192 || (Width | Height) % 2 != 0 ||
            !double.IsFinite(Fps) || Fps is < 1 or > 120 || Levels == null || Levels.Count != 4 ||
            Muted == null || Muted.Count != 4 || Levels.Any(g => !double.IsFinite(g) || g < 0 || g > 1) || Clips == null)
            throw new InvalidDataException("Некорректные параметры проекта.");
        if (Library == null || Library.Any(s => !ValidMedia(s)))
            throw new InvalidDataException("Проверьте файлы медиатеки.");
        var ids = new HashSet<Guid>();
        var ends = new double[4];
        foreach (var c in Clips)
        {
            if (c?.Source == null || !Enum.IsDefined(c.Lane) || !ids.Add(c.Id) || c.Id == Guid.Empty ||
                !ValidMedia(c.Source) ||
                !double.IsFinite(c.Start + c.In + c.Out + c.Gain + c.Source.Duration) ||
                c.Start < 0 || c.In < 0 || c.Length < MinClip - 1e-8 || c.Out > c.Source.Duration + 1e-6 ||
                c.Gain is < 0 or > 1 || c.End > 864000)
                throw new InvalidDataException("Проверьте начало и конец клипа и длительность исходника.");
            if (c.Lane is Lane.Video or Lane.Cutaway ? !c.Source.HasVideo : !c.Source.HasAudio)
                throw new InvalidDataException($"В файле {c.Source.Name} нет нужной дорожки.");
            double gap = c.Start - ends[(int)c.Lane];
            if (gap < -1e-6 || (c.Lane == Lane.Video && gap > 1e-6))
                throw new InvalidDataException("На этой дорожке уже есть клип. Измените позицию или границы.");
            ends[(int)c.Lane] = c.End;
        }
    }

    public static async Task<EditSequence> LoadAsync(string path)
    {
        await using var file = File.OpenRead(path);
        var project = await JsonSerializer.DeserializeAsync<EditSequence>(file)
            ?? throw new InvalidDataException("Файл проекта пуст.");
        project.Validate();
        foreach (var source in project.Sources().Select(s => s.Path))
            if (!File.Exists(source)) throw new FileNotFoundException($"Не найден исходник {source}");
        return project;
    }

    public async Task SaveAsync(string path)
    {
        Validate();
        if (Sources().Any(s => OutputPaths.Same(s.Path, path)))
            throw new IOException("Нельзя перезаписать исходник.");
        var tmp = OutputPaths.Temporary(path);
        try
        {
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(file, this, new JsonSerializerOptions { WriteIndented = true });
            File.Move(tmp, path, true);
        }
        finally { OutputPaths.TryDelete(tmp); }
    }

    public TranscodeTask CreateExport(string path, VideoCodec codec, int kbps)
    {
        Validate();
        if (Duration <= 0) throw new InvalidOperationException("Добавьте видео на основную дорожку.");
        if (Sources().Any(s => OutputPaths.Same(s.Path, path))) throw new IOException("Нельзя перезаписать исходник.");
        return new TranscodeTask
        {
            Edit = this, SourceFilePath = Track(Lane.Video).First().Source.Path, TargetFilePath = path,
            OriginalFileName = Path.GetFileName(path), DurationSeconds = Duration, Fps = Fps,
            VideoWidth = Width, VideoHeight = Height, HasAudio = true,
            Preset = new Preset { Name = "Монтаж", VideoCodec = codec, TargetVideoBitrateKbps = kbps,
                AudioMode = AudioMode.Encode, KeepOriginalResolution = true }
        };
    }
}
