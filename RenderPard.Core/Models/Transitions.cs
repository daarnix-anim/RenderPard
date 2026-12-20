namespace RenderPard.Core.Models;

public sealed partial record EditSequence
{
    private static bool Touches(EditClip a, EditClip b) => a.Lane == b.Lane && Math.Abs(a.End-b.Start) < 1e-6;
    private double Limit(EditClip a, EditClip b)
    {
        double shortest = Math.Min(a.Length,b.Length);
        return Math.Max(0,Math.Min(shortest * .8,shortest - Math.Max(MinClip,1 / Fps)));
    }

    public EditClip? Neighbour(EditClip c, bool left) => Track(c.Lane).FirstOrDefault(other =>
        left ? Touches(other,c) : Touches(c,other));

    public EditSequence DragFade(EditClip c, bool left, bool audio, double seconds, bool single)
    {
        var neighbour = Neighbour(c,left);
        if (audio && neighbour is not { VideoOnly:false, Source.HasAudio:true }) neighbour = null;
        var a = left ? neighbour : c;
        var b = left ? c : neighbour;
        double value = Math.Clamp(seconds,0,c.Length);
        if (a == null || b == null)
            return Update(audio ? left ? c with { AudioIn=value } : c with { AudioOut=value }
                                : left ? c with { FadeIn=value } : c with { FadeOut=value });

        double duration = single ? 0 : Math.Min(value,Limit(a,b));
        if (duration < Math.Max(.04,2/Fps)) duration = 0;
        var outgoing = audio ? a with { AudioOut=single ? left ? a.AudioOut : value : 0 }
                             : a with { FadeOut=single ? left ? a.FadeOut : value : 0 };
        var incoming = audio ? b with { AudioIn=single ? left ? value : b.AudioIn : 0, Crossfade=duration }
                             : b with { FadeIn=single ? left ? value : b.FadeIn : 0, Dissolve=duration };
        incoming = incoming with { Previous = incoming.Crossfade + incoming.Dissolve > 0 ? a.Id : Guid.Empty };
        return Arrange(Clips.Select(x => x.Id == a.Id ? outgoing : x.Id == b.Id ? incoming : x));
    }

    // Expand only for playback/export. Alternating decoder lanes allow overlapping neighbours
    // without moving a single edit point or mixing adjacent tracks into this transition.
    public EditSequence PlaybackPlan()
    {
        if (!Clips.Any(c => c.Crossfade > 0 || c.Dissolve > 0)) return this;
        var plan = this;
        var result = new List<EditClip>();
        Lane Extra(Lane source, bool video)
        {
            var lane = (Lane)plan.Levels.Count;
            plan = plan.AddTrack(video).Mix(lane,Levels[(int)source],Muted[(int)source]);
            return lane;
        }
        foreach (var lane in Lanes)
        {
            var track = Track(lane).ToArray();
            if (!track.Any(c => c.Crossfade > 0 || c.Dissolve > 0)) { result.AddRange(track); continue; }
            bool video = IsVideo(lane);
            if (video) Build(false,lane);
            if (track.Any(c => c.Source.HasAudio && !c.VideoOnly)) Build(true,video ? Extra(lane,false) : lane);

            void Build(bool audio, Lane main)
            {
                double Join(int i)
                {
                    if (i <= 0 || i >= track.Length) return 0;
                    var a = track[i-1];
                    var b = track[i];
                    if (a.Id != b.Previous || !Touches(a,b)) return 0;
                    if (audio && (!a.Source.HasAudio || !b.Source.HasAudio || a.VideoOnly || b.VideoOnly)) return 0;
                    double d = Math.Min(Limit(a,b),audio ? b.Crossfade : b.Dissolve);
                    return d >= Math.Max(.04,2/Fps) ? d : 0;
                }
                Lane? alternate = null;
                Lane current = main;
                for (int i=0;i<track.Length;i++)
                {
                    var c = track[i];
                    if (audio && (!c.Source.HasAudio || c.VideoOnly)) continue;
                    double before = Join(i), after = Join(i+1);
                    if (before == 0) current = main;
                    else if (current == main) current = alternate ??= Extra(lane,!audio);
                    else current = main;
                    var part = c with { Lane=current, Layer=(int)lane, VideoOnly=!audio,
                        Id=audio && video ? PartId(c.Id,1) : c.Id,
                        Dissolve=0, Crossfade=0, Previous=Guid.Empty };
                    double halfIn = before/2, halfOut = after/2;
                    double from = Math.Max(0,c.In-halfIn*c.Rate);
                    double until = Math.Min(c.Source.Duration,c.Out+halfOut*c.Rate);
                    bool shortageIn = halfIn*c.Rate > c.In + 1e-8;
                    bool shortageOut = c.Out + halfOut*c.Rate > c.Source.Duration + 1e-8;
                    // Keep the centre at normal speed. When a file ends exactly on the cut,
                    // stretch only the edge within the transition instead of repeating silence.
                    double coreIn = shortageIn ? c.In+halfIn*c.Rate : from;
                    double coreOut = shortageOut ? c.Out-halfOut*c.Rate : until;
                    var middle = part with { Start=c.Start+(shortageIn ? halfIn : -halfIn), In=coreIn, Out=coreOut,
                        OpacityRamp=audio || shortageIn ? 0 : before,
                        AudioIn=before>0 ? shortageIn ? 0 : before : c.AudioIn,
                        AudioOut=after>0 ? shortageOut ? 0 : after : c.AudioOut };
                    if (shortageIn)
                        result.Add(part with { Id=PartId(part.Id,2), Start=c.Start-halfIn, In=from, Out=coreIn,
                            Rate=(coreIn-from)/before, OpacityRamp=audio ? 0 : before, AudioIn=before, AudioOut=0, FadeOut=0 });
                    result.Add(middle);
                    if (shortageOut)
                        result.Add(part with { Id=PartId(part.Id,4), Start=c.End-halfOut, In=coreOut, Out=until,
                            Rate=(until-coreOut)/after, AudioIn=0, AudioOut=after, FadeIn=0 });
                }
            }
        }
        return plan with { Clips=result.OrderBy(c=>c.Lane).ThenBy(c=>c.Start).ToArray() };
    }

    private static Guid PartId(Guid id, byte mask)
    {
        var bytes = id.ToByteArray();
        bytes[0] ^= mask;
        return new Guid(bytes);
    }
}
