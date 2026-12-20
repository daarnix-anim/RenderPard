namespace RenderPard.Core.Models;

public sealed record EditorPreset(string Name, int Width, int Height, double Fps, Framing Frame,
    int Codec = 0, int Kbps = 12000, bool Audio = true, bool Sticker = false)
{
    public bool IsValid() => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 60 &&
        Width is >= 2 and <= 8192 && Height is >= 2 and <= 8192 && ((Width | Height) & 1) == 0 &&
        Fps is >= 1 and <= 120 && Frame is { Valid:true } && Codec is >= 0 and <= 2 &&
        Kbps is >= 100 and <= 500000 &&
        (!Sticker || (Math.Max(Width,Height)==512 && Fps <= 30 && !Audio));

    public override string ToString() => Name;
}

public sealed partial record EditSequence
{
    public EditorPreset? Profile { get; init; }
    public Framing DefaultFrame { get; init; } = new();

    public EditSequence UseProfile(EditorPreset preset)
    {
        if (!preset.IsValid()) throw new InvalidDataException("Проверьте параметры пресета.");
        return this with
        {
            Profile = preset, Width = preset.Width, Height = preset.Height, FixedCanvas = true,
            DefaultFrame = preset.Frame, Fps = preset.Fps,
            Clips = Clips.Select(c => IsVideo(c.Lane) ? c with { Frame = preset.Frame } : c).ToArray()
        };
    }

    public IEnumerable<(double Start,double End)> StickerRanges()
    {
        var main = Lanes.FirstOrDefault(l => IsVideo(l) && Track(l).Any());
        foreach (var clip in Track(main))
        {
            int count = Math.Max(1,(int)Math.Ceiling(clip.Length / 3 - 1e-9));
            for (int i=0; i<count; i++)
                yield return (clip.Start + clip.Length*i/count, clip.Start + clip.Length*(i+1)/count);
        }
    }

    public (int Width,int Height,double Fps) StickerSize()
    {
        double scale = 512d / Math.Max(Width,Height);
        return (Math.Max(2,(int)Math.Round(Width*scale) & ~1),
            Math.Max(2,(int)Math.Round(Height*scale) & ~1), Math.Clamp(Math.Round(Fps),1,30));
    }

    public TranscodeTask CreateSticker(string path, double start, double end)
    {
        if (!double.IsFinite(start + end) || start < 0 || end-start < MinClip-1e-8 ||
            end-start > 3.000001 || end > Duration + 1e-6)
            throw new InvalidDataException("Длительность стикера должна быть до 3 секунд.");
        var size = StickerSize();
        var parts = new List<EditClip>();
        foreach (var c in Clips.Where(c => IsVideo(c.Lane)))
        {
            double a = Math.Max(c.Start,start), b = Math.Min(c.End,end);
            if (b-a < MinClip-1e-8) continue;
            parts.Add(c with { In = c.SourceTime(a), Out = c.SourceTime(b), Start = a-start,
                FadeIn = a > c.Start ? 0 : c.FadeIn, FadeOut = b < c.End ? 0 : c.FadeOut,
                VideoOnly = true, Crossfade = 0, AudioIn = 0, AudioOut = 0 });
        }
        var sticker = (this with
        {
            Width = size.Width, Height = size.Height, Fps = size.Fps, Ripple = false, FixedCanvas = true
        }).Arrange(parts);
        var job = sticker.CreateExport(path,VideoCodec.Vp9,450,false);
        job.Preset.Name = "TGstick";
        job.Preset.CustomIcon = "telegram";
        job.Preset.Container = ContainerFormat.WebM;
        job.Preset.MaxOutputKiB = 256;
        job.Preset.MaxDurationSeconds = 3;
        job.Preset.MaxFps = 30;
        return job;
    }
}
