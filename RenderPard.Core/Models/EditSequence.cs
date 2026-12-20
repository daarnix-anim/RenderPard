using System.Text.Json;
using System.Text.Json.Serialization;

namespace RenderPard.Core.Models;

public enum Lane { Video, Cutaway, Music, Voice }

public sealed record MediaSource(string Path, double Duration, int Width, int Height, double Fps, bool HasAudio)
{
    public bool Alpha { get; init; }
    public bool Still { get; init; }
    [JsonIgnore] public bool HasVideo => Width > 0 && Height > 0;
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public string Description =>
        $"{(int)(Duration / 60):00}:{(int)Duration % 60:00}   ·   " + (HasVideo ? $"{Width} × {Height}" : "Audio");
    public static MediaSource FromProbe(TranscodeTask job) =>
        new(System.IO.Path.GetFullPath(job.SourceFilePath), job.DurationSeconds, job.DisplayWidth,
            job.DisplayHeight, job.Fps, job.HasAudio) { Alpha = job.HasAlphaTag };
}

public sealed record EditClip(Guid Id, MediaSource Source, Lane Lane, double Start, double In, double Out, double Gain)
{
    public double Rate { get; init; } = 1;
    public bool VideoOnly { get; init; }
    public Framing Frame { get; init; } = new();
    public double Scale { get; init; } = 1;
    public double X { get; init; } = .5;
    public double Y { get; init; } = .5;
    public double FadeIn { get; init; }
    public double FadeOut { get; init; }
    public double AudioIn { get; init; }
    public double AudioOut { get; init; }
    public Guid Previous { get; init; }
    public double Dissolve { get; init; }
    public double Crossfade { get; init; }
    [JsonIgnore] public double OpacityRamp { get; init; }
    [JsonIgnore] public int? Layer { get; init; }
    public string Color { get; init; } = "000000";
    public double Envelope(double position, bool audio)
    {
        double a = Math.Min(Length, audio ? AudioIn : FadeIn);
        double b = Math.Min(Length, audio ? AudioOut : FadeOut);
        return (a > 0 ? Math.Clamp(position / a, 0, 1) : 1) *
               (b > 0 ? Math.Clamp((Length - position) / b, 0, 1) : 1);
    }
    [JsonIgnore] public double Length => (Out - In) / Rate;
    [JsonIgnore] public double End => Start + Length;
    public double SourceTime(double time) => Math.Clamp(In + (time - Start) * Rate, In, Out);
}

// Half-open seconds. Ripple edits shift only later clips on the edited lane.
// Edits return new snapshots, so playback, undo and a running export never share mutable clip state.
public sealed partial record EditSequence
{
    public const double MinClip = 0.02;
    public bool Ripple { get; init; } = true;
    public IReadOnlyList<bool> VideoTracks { get; init; } = [true, true, false, false];
    [JsonIgnore] public IEnumerable<Lane> Lanes => Enumerable.Range(0, VideoTracks.Count).Select(i => (Lane)i);
    public bool IsVideo(Lane lane) => VideoTracks[(int)lane];
    public EditSequence AddTrack(bool video) => this with
    {
        VideoTracks = [.. VideoTracks, video], Levels = [.. Levels, 1], Muted = [.. Muted, false]
    };
    public int Version { get; init; } = 2;
    public IReadOnlyList<MediaSource> Library { get; init; } = [];
    public IReadOnlyList<EditClip> Clips { get; init; } = [];
    public IReadOnlyList<double> Levels { get; init; } = [1, 1, .35, 1];
    public IReadOnlyList<bool> Muted { get; init; } = [false, false, false, false];
    public bool FixedCanvas { get; init; }
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 30;
    [JsonIgnore] public double Duration => Clips.Where(c => IsVideo(c.Lane)).Select(c => c.End).DefaultIfEmpty().Max();
    [JsonIgnore] public double Extent => Clips.Count == 0 ? 0 : Clips.Max(c => c.End);
    public IEnumerable<EditClip> Track(Lane lane) => Clips.Where(c => c.Lane == lane);
    public EditClip? Find(Guid id) => Clips.FirstOrDefault(c => c.Id == id);
    public double Gain(EditClip clip) => clip.VideoOnly || Muted[(int)clip.Lane] ? 0 : Levels[(int)clip.Lane] * clip.Gain;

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
        result.AddRange(clips.OrderBy(c => c.Lane).ThenBy(c => c.Start));
        for (int i = 0; i < result.Count; i++)
        {
            var c = result[i];
            if (c.Previous == Guid.Empty) continue;
            var prev = i > 0 ? result[i-1] : null;
            if (prev == null || prev.Id != c.Previous || !Touches(prev,c))
                result[i] = c with { Previous = Guid.Empty, Dissolve = 0, Crossfade = 0 };
            else result[i] = c with { Dissolve = Math.Min(c.Dissolve, Limit(prev,c)), Crossfade = Math.Min(c.Crossfade, Limit(prev,c)) };
        }
        var next = this with { Clips = result.AsReadOnly() };
        next.Validate();
        return next;
    }

    public EditSequence Add(MediaSource source, Lane lane, double at, double from = 0, double? until = null, bool videoOnly = false)
    {
        var sequence = this;
        if (IsVideo(lane) && Duration == 0)
        {
            double ratio = Math.Min(1, 3840.0 / Math.Max(1, Math.Max(source.Width, source.Height)));
            sequence = this with
            {
                Width = FixedCanvas ? Width : Math.Max(2, (int)Math.Round(source.Width * ratio) & ~1),
                Height = FixedCanvas ? Height : Math.Max(2, (int)Math.Round(source.Height * ratio) & ~1),
                Fps = FixedCanvas ? Fps : source.Fps is >= 1 and <= 60 ? source.Fps : 30
            };
        }
        double end = until ?? source.Duration;
        double start = Ripple && lane == Lane.Video ? Track(lane).LastOrDefault()?.End ?? 0 : Math.Max(0, at);
        foreach (var other in Track(lane))
        {
            if (start >= other.End - 1e-7) continue;
            if (start >= other.Start - 1e-7) { start = other.End; continue; }
            // In free mode an insert fits the open gap without displacing its neighbour.
            end = Math.Min(end, from + other.Start - start);
            break;
        }
        return sequence.Arrange(Clips.Append(new EditClip(Guid.NewGuid(), source, lane, start, from,
            end, lane == Lane.Cutaway && !videoOnly ? 0 : 1) { VideoOnly = videoOnly, Frame = IsVideo(lane) ? DefaultFrame : new() }));
    }

    public EditSequence Update(EditClip clip)
    {
        var old = Find(clip.Id) ?? throw new InvalidOperationException();
        double shift = Ripple && old.Start == clip.Start ? clip.Length - old.Length : 0;
        return Arrange(Clips.Select(c => c.Id == clip.Id ? clip :
            shift != 0 && c.Lane == old.Lane && c.Start >= old.End - 1e-7 ? c with { Start = c.Start + shift } : c));
    }
    public EditSequence Remove(Guid id)
    {
        var old = Find(id) ?? throw new InvalidOperationException();
        return Arrange(Clips.Where(c => c.Id != id).Select(c =>
            Ripple && c.Lane == old.Lane && c.Start >= old.End - 1e-7 ? c with { Start = c.Start - old.Length } : c));
    }

    public EditSequence Split(Guid id, double time)
    {
        var clip = Find(id) ?? throw new InvalidOperationException();
        if (time - clip.Start < MinClip || clip.End - time < MinClip)
            throw new InvalidOperationException("Поместите курсор внутри выбранного клипа.");
        var point = clip.SourceTime(time);
        var list = Clips.ToList();
        int i = list.IndexOf(clip);
        list[i] = clip with { Out = point, FadeOut = 0, AudioOut = 0 };
        var right = Guid.NewGuid();
        if (i+1 < list.Count && list[i+1].Previous == id) list[i+1] = list[i+1] with { Previous = right };
        list.Insert(i + 1, clip with { Id = right, Previous = Guid.Empty, Dissolve = 0, Crossfade = 0, Start = time, In = point, FadeIn = 0, AudioIn = 0 });
        return Arrange(list);
    }

    public EditSequence Replace(Guid id, MediaSource source, double sourceIn = 0)
    {
        var clip = Find(id) ?? throw new InvalidOperationException();
        return Update(clip with { Source = source, In = sourceIn, Out = Math.Min(source.Duration, sourceIn + clip.Length * clip.Rate) });
    }

    public EditSequence Reorder(Guid id, int index)
    {
        var clips = Track(Lane.Video).ToList();
        var clip = clips.First(c => c.Id == id);
        clips.Remove(clip);
        clips.Insert(Math.Clamp(index, 0, clips.Count), clip);
        double cursor = 0;
        for (int i = 0; i < clips.Count; i++)
        {
            clips[i] = clips[i] with { Start = cursor };
            cursor += clips[i].Length;
        }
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
        if (DefaultFrame is not { Valid:true } || (Profile != null && !Profile.IsValid()) || Version is not (1 or 2) || Width is < 2 or > 8192 || Height is < 2 or > 8192 || (Width | Height) % 2 != 0 ||
            !double.IsFinite(Fps) || Fps is < 1 or > 120 || Levels == null || VideoTracks == null || VideoTracks.Count < 4 || !VideoTracks.Take(4).SequenceEqual(new[] { true, true, false, false }) || Levels.Count != VideoTracks.Count ||
            Muted == null || Muted.Count != Levels.Count || Levels.Any(g => !double.IsFinite(g) || g < 0 || g > 1) || Clips == null)
            throw new InvalidDataException("Некорректные параметры проекта.");
        if (Library == null || Library.Any(s => !ValidMedia(s)))
            throw new InvalidDataException("Проверьте файлы медиатеки.");
        var ids = new HashSet<Guid>();
        var ends = new double[Levels.Count];
        foreach (var c in Clips)
        {
            if (c?.Source == null || (uint)c.Lane >= Levels.Count || c.Rate is < .125 or > 8 ||
                !double.IsFinite(c.Rate + c.Scale + c.X + c.Y + c.FadeIn + c.FadeOut + c.AudioIn + c.AudioOut + c.Dissolve + c.Crossfade) || c.Dissolve < 0 || c.Crossfade < 0 ||
                c.Frame is not { Valid:true } || c.Scale is < .05 or > 1 || c.X is < 0 or > 1 || c.Y is < 0 or > 1 ||
                c.FadeIn < 0 || c.FadeOut < 0 || c.AudioIn < 0 || c.AudioOut < 0 ||
                c.Color?.Length != 6 || !c.Color.All(Uri.IsHexDigit) || !ids.Add(c.Id) || c.Id == Guid.Empty ||
                !ValidMedia(c.Source) ||
                !double.IsFinite(c.Start + c.In + c.Out + c.Gain + c.Source.Duration) ||
                c.Start < 0 || c.In < 0 || c.Length < MinClip - 1e-8 || c.Out > c.Source.Duration + 1e-6 ||
                c.Gain is < 0 or > 1 || c.End > 864000)
                throw new InvalidDataException("Проверьте начало и конец клипа и длительность исходника.");
            if (IsVideo(c.Lane) ? !c.Source.HasVideo : !c.Source.HasAudio)
                throw new InvalidDataException($"В файле {c.Source.Name} нет нужной дорожки.");
            double gap = c.Start - ends[(int)c.Lane];
            if (gap < -1e-6)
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
        // Retain every original edit, even when an old cutaway extends beyond V1.
        if (project.Version == 1) project = project with { Version = 2 };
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

    public TranscodeTask CreateExport(string path, VideoCodec codec, int kbps, bool withAudio = true)
    {
        Validate();
        if (Duration <= 0) throw new InvalidOperationException("Добавьте видео на основную дорожку.");
        if (Sources().Any(s => OutputPaths.Same(s.Path, path))) throw new IOException("Нельзя перезаписать исходник.");
        return new TranscodeTask
        {
            Edit = this, SourceFilePath = Clips.First(c => IsVideo(c.Lane)).Source.Path, TargetFilePath = path,
            OriginalFileName = Path.GetFileName(path), DurationSeconds = Duration, Fps = Fps,
            VideoWidth = Width, VideoHeight = Height, HasAudio = withAudio,
            Preset = new Preset { Name = "Монтаж", VideoCodec = codec, TargetVideoBitrateKbps = kbps,
                AudioMode = withAudio ? AudioMode.Encode : AudioMode.None, KeepOriginalResolution = true }
        };
    }
}
