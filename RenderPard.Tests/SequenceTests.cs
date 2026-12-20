using System.IO;
using RenderPard.Core.Models;

internal static partial class Program
{
    private static async Task TestSequence()
    {
        await Make("-f lavfi -i color=red:s=320x180:r=25:d=2 -f lavfi -i sine=f=330:d=2 -c:v libx264 -c:a aac red.mp4");
        await Make("-f lavfi -i color=blue:s=180x320:r=30:d=2 -c:v libx264 blue.mp4");
        await Make("-f lavfi -i color=green:s=320x180:r=24:d=2 -c:v libx264 green.mp4");
        await Make("-f lavfi -i sine=f=880:d=2 -ar 44100 music.wav");
        await Make("-f lavfi -i sine=f=1200:d=1 -ar 48000 voice.wav");
        async Task<MediaSource> Read(string name) => MediaSource.FromProbe(await Prepare("temp.mp4", null, name));
        var red = await Read("red.mp4");
        var blue = await Read("blue.mp4");
        var green = await Read("green.mp4");
        var music = await Read("music.wav");
        var voice = await Read("voice.wav");
        var seq = new EditSequence().Add(red, Lane.Video, 0);
        var original = seq;
        seq = seq.Split(seq.Clips[0].Id, 1);
        seq = seq.Replace(seq.Clips[1].Id, blue, .25);
        Check(seq.Duration == 2 && original.Clips.Count == 1 && seq.Clips[1].In == .25, "replace shot preserves timing and undo snapshot");
        var moved = seq.Reorder(seq.Clips[1].Id, 0);
        Check(moved.Clips[0].Source == blue && moved.Clips[1].Start == 1, "ripple reorder");
        seq = seq.Add(green, Lane.Cutaway, .32);
        seq = seq.Update(seq.Clips.Last() with { In = .1, Out = .5 });
        seq = seq.Add(music, Lane.Music, .5);
        seq = seq.Update(seq.Clips.Last() with { In = .4, Out = 1.4 });
        seq = seq.Add(voice, Lane.Voice, 1);
        var binOnly = new EditSequence { Library = [music] };
        await binOnly.SaveAsync(PathFor("library.rpedit"));
        var restored = await EditSequence.LoadAsync(PathFor("library.rpedit"));
        Check(restored.Clips.Count == 0 && restored.Library.Single() == music, "restore unused library media");
        bool protectedMedia = false;
        try { await restored.SaveAsync(music.Path); } catch (IOException) { protectedMedia = true; }
        Check(protectedMedia, "protect library sources from project overwrite");
        await seq.SaveAsync(PathFor("тест.rpedit"));
        seq = await EditSequence.LoadAsync(PathFor("тест.rpedit"));
        Check(seq.Clips.Count == 5 && seq.Duration == 2 && seq.Clips[3].Start == .5, "save and restore multitrack project");
        var export = seq.CreateExport(PathFor("montage.mp4"), VideoCodec.H264, 2500);
        await Engine.ProbeTaskAsync(export);
        string info = await Encode(export);
        Check(info.Contains("width=320|height=180") && info.Contains("codec_name=aac") && export.EffectiveDurationSeconds == 2, "multitrack export");
        await Make("-i montage.mp4 -vf scale=2:2 -pix_fmt rgb24 -f rawvideo video.raw");
        var rgb = File.ReadAllBytes(PathFor("video.raw"));
        Check(rgb.Length == 50 * 12, "exact frame count");
        int Color(int frame) => rgb[frame * 12] > 170 ? 0 : rgb[frame * 12 + 1] > 80 ? 1 : 2;
        Check(Color(0) == 0 && Color(7) == 0 && Color(8) == 1 && Color(17) == 1 && Color(18) == 0 && Color(25) == 2,
            "cutaway and shot boundaries");
        await Make("-i montage.mp4 -vn -ac 1 -ar 48000 -f f32le sound.raw");
        var pcm = File.ReadAllBytes(PathFor("sound.raw"));
        double Tone(double time, int hz)
        {
            double real = 0, imaginary = 0;
            for (int i = 0; i < 4800; ++i)
            {
                double angle = 2 * Math.PI * hz * i / 48000;
                float sample = BitConverter.ToSingle(pcm, ((int)(time * 48000) + i) * 4);
                real += sample * Math.Cos(angle);
                imaginary += sample * Math.Sin(angle);
            }
            return Math.Sqrt(real * real + imaginary * imaginary) / 4800;
        }
        Check(Tone(.1, 330) > .02 && Tone(.55, 330) > .02 && Tone(1.1, 330) < .003, "original speech continues under cutaway");
        Check(Tone(.1, 880) < .003 && Tone(.6, 880) > .008 && Tone(1.2, 880) > .008 && Tone(1.7, 880) < .003, "trimmed music at offset");
        Check(Tone(.55, 1200) < .003 && Tone(1.2, 1200) > .02 && Tone(1.8, 1200) > .02, "overlapping voice and music");
        var fractional = seq with { Fps = 30000.0 / 1001 };
        var cut = fractional.Track(Lane.Cutaway).Single();
        fractional = fractional.Update(cut with { Start = 11 / fractional.Fps, Out = cut.In + 8 / fractional.Fps });
        var withoutCut = fractional.Remove(cut.Id);
        Check(withoutCut.Clips.Count == 4 && withoutCut.Duration == 2, "remove cutaway without changing program duration");
        var gpu = fractional.CreateExport(PathFor("fractional.mp4"), VideoCodec.H264_Nvenc, 2500);
        await Encode(gpu);
        await Make("-i fractional.mp4 -vf scale=2:2 -pix_fmt rgb24 -f rawvideo fractional.raw");
        rgb = File.ReadAllBytes(PathFor("fractional.raw"));
        Check(rgb.Length == 60 * 12 && Color(10) == 0 && Color(11) == 1 && Color(18) == 1 &&
            Color(19) == 0 && Color(29) == 0 && Color(30) == 2, $"fractional frame rate cuts ({gpu.Preset.VideoCodec})");
        var free = (new EditSequence { Ripple = false }).Add(red,Lane.Video,0,0,.5)
            .Add(red,Lane.Video,.5,0,.5).Add(red,Lane.Video,1,0,1);
        var gap = free.Remove(free.Clips[1].Id);
        Check(gap.Clips[1].Start == 1 && gap.Duration == 2, "delete preserves timing");
        var filled = gap.Add(blue,Lane.Video,.5,.25);
        Check(filled.Clips[1].In == .25 && filled.Clips[1].Out == .75 && filled.Clips[2].Start == 1, "insert fits gap");
        Check((free with { Ripple = true }).Remove(free.Clips[1].Id).Clips[1].Start == .5, "ripple deletion");
        await Encode(gap.CreateExport(PathFor("gap.mp4"), VideoCodec.H264, 1200));
        await Make("-ss 0.75 -i gap.mp4 -frames:v 1 -vf scale=2:2 -pix_fmt rgb24 -f rawvideo gap.raw");
        Check(File.ReadAllBytes(PathFor("gap.raw")).All(x => x < 12),"black video in gap");
        var extended = new EditSequence { Ripple = false }.AddTrack(true).AddTrack(false)
            .Add(red,Lane.Video,0,0,2,true).Add(await Read("alpha.mov"),(Lane)4,0,0,1)
            .Add(music,(Lane)5,0,0,1);
        var upper = extended.Track((Lane)4).Single();
        extended = extended.Update(upper with { Scale = .5, X = 0, Y = 0 });
        var sound = extended.Track((Lane)5).Single();
        extended = extended.Update(sound with { Rate = .5, AudioIn = .8, AudioOut = .8 });
        var baseClip = extended.Clips[0];
        extended = extended.Update(baseClip with { FadeOut = .8, Color = "FFFFFF" });
        await extended.SaveAsync(PathFor("layers.rpedit"));
        extended = await EditSequence.LoadAsync(PathFor("layers.rpedit"));
        Check(extended.Levels.Count == 6 && !extended.Ripple && extended.Clips[1].Source.Alpha && extended.Clips[2].Length == 2,
            "dynamic lanes, alpha and stretch roundtrip");
        await Encode(extended.CreateExport(PathFor("layers.mp4"),VideoCodec.H264,1800));
        await Make("-ss 0.32 -i layers.mp4 -frames:v 1 -pix_fmt rgb24 -f rawvideo layers.raw");
        rgb = File.ReadAllBytes(PathFor("layers.raw"));
        int Pixel(int x,int y,int c) => rgb[(y*320+x)*3+c];
        Check(Pixel(20,20,2)>150 && Pixel(120,50,0)>160 && Pixel(240,110,0)>160, "alpha and picture in picture");
        await Make("-ss 1.92 -i layers.mp4 -frames:v 1 -vf scale=2:2 -pix_fmt rgb24 -f rawvideo white.raw");
        Check(File.ReadAllBytes(PathFor("white.raw")).All(x => x > 200), "fade to chosen color");
        await Make("-i layers.mp4 -vn -ac 1 -ar 48000 -f f32le layers.pcm.raw");
        pcm = File.ReadAllBytes(PathFor("layers.pcm.raw"));
        Check(Tone(.9,330)<.002 && Tone(.9,880)>.02 && Tone(.01,880)<.01 && Tone(1.88,880)<.01,
            "video only and time stretched audio fades");
        await Make("-i alpha.mov -frames:v 1 overlay-alpha.png");
        var png = new MediaSource(PathFor("overlay-alpha.png"),5,640,360,30,false) { Alpha = true, Still = true };
        var slide = original.Add(png,Lane.Cutaway,.4,0,.8);
        await Encode(slide.CreateExport(PathFor("still-layer.mp4"),VideoCodec.H264,1500));
        await Make("-ss 1 -i still-layer.mp4 -frames:v 1 -pix_fmt rgb24 -f rawvideo still-layer.raw");
        rgb = File.ReadAllBytes(PathFor("still-layer.raw"));
        Check(Pixel(36,36,2)>150 && Pixel(200,150,0)>160, "transparent PNG over video");
        var legacy = original with { Version = 1 };
        await legacy.SaveAsync(PathFor("legacy.rpedit"));
        Check((await EditSequence.LoadAsync(PathFor("legacy.rpedit"))).Version == 2, "open previous project");
        var transitions = new EditSequence { Ripple=false }.Add(red,Lane.Video,0).Add(blue,Lane.Video,2)
            .Add(music,Lane.Music,0).Add(voice,Lane.Music,2);
        transitions = transitions.DragFade(transitions.Clips[0],false,false,.8,false);
        transitions = transitions.DragFade(transitions.Clips[3],true,true,.8,false);
        await transitions.SaveAsync(PathFor("transitions.rpedit"));
        transitions = await EditSequence.LoadAsync(PathFor("transitions.rpedit"));
        var playback = transitions.PlaybackPlan();
        Check(transitions.Duration == 4 && transitions.Clips[1].Start == 2 &&
            playback.Clips.Count(c => playback.IsVideo(c.Lane) && c.Start <= 2 && c.End > 2) == 2,
            "dissolve preserves edit points after project reload");
        await Encode(transitions.CreateExport(PathFor("dissolve.mp4"),VideoCodec.H264,2000));
        await Make("-ss 2 -i dissolve.mp4 -frames:v 1 -vf crop=8:8 -pix_fmt rgb24 -f rawvideo dissolve.raw");
        rgb = File.ReadAllBytes(PathFor("dissolve.raw"));
        Check(rgb[0] is > 80 and < 180 && rgb[2] is > 80 and < 180 && rgb[1] < 30, "red and blue blended at cut");
        await Make("-i dissolve.mp4 -vn -ac 1 -ar 48000 -f f32le dissolve-audio.raw");
        pcm = File.ReadAllBytes(PathFor("dissolve-audio.raw"));
        Check(Tone(1.95,880)>.003 && Tone(1.95,1200)>.003 && Tone(1.2,1200)<.001 && Tone(2.6,880)<.001,
            "same lane audio crossfade");
        var reset = transitions.DragFade(transitions.Clips[0],false,false,0,false);
        Check(reset.Clips[1].Dissolve == 0 && reset.Clips[3].Crossfade == .8, "remove only selected transition");
        var movedLane = transitions.AddTrack(true).Update(transitions.Clips[1] with {Lane=(Lane)4});
        Check(movedLane.Track((Lane)4).Single().Dissolve == 0 && movedLane.Duration == 4,"moving to a new lane unlinks transition");
        var trimmed = new EditSequence { Ripple=false }.Add(red,Lane.Video,0,0,1).Add(blue,Lane.Video,1,.5,1.5);
        var overlap = trimmed.DragFade(trimmed.Clips[1],true,false,.4,false).PlaybackPlan();
        Check(overlap.Clips.Count(c => !c.VideoOnly) == 1 && overlap.Clips.Where(c => c.VideoOnly).All(c => c.Rate == 1)
            && overlap.Clips.Any(c => c.OpacityRamp == .4 && Math.Abs(c.In-.3)<1e-6), "use trimmed handles at original speed");
        var independent = transitions.DragFade(transitions.Clips[1],true,false,.25,true);
        Check(independent.Clips[1].Dissolve == 0 && independent.Clips[1].FadeIn == .25 && independent.Clips[0].FadeOut == 0,
            "independent fade on joined edge");
        var noAudio = transitions.CreateExport(PathFor("no-track.mp4"), VideoCodec.H264, 1200, false);
        var noAudioInfo = await Encode(noAudio);
        Check(noAudioInfo.Contains("codec_name=h264") && !noAudioInfo.Contains("codec_name=aac") &&
            noAudio.Preset.AudioMode==AudioMode.None && !noAudio.HasAudio, "omit audio stream with transitions");
        await Make("-f lavfi -i color=red:s=320x180:r=30:d=1,drawbox=x=160:y=0:w=160:h=180:color=blue:t=fill -c:v libx264 halves.mp4");
        var halves = await Read("halves.mp4");
        var custom = new EditorPreset("custom",202,310,25,new Framing(true,1.3,1,.5),2,2000,false);
        var framed = new EditSequence().UseProfile(custom).Add(halves,Lane.Video,0);
        await framed.SaveAsync(PathFor("framing.rpedit"));
        framed = await EditSequence.LoadAsync(PathFor("framing.rpedit"));
        Check(framed.Profile==custom && framed.Clips[0].Frame==custom.Frame && framed.Fps==25, "custom framing before import and project roundtrip");
        string cropInfo=await Encode(framed.CreateExport(PathFor("frame-right.mp4"),VideoCodec.H264,2000,false));
        await Make("-i frame-right.mp4 -frames:v 1 -vf scale=2:2 -pix_fmt rgb24 -f rawvideo frame-right.raw");
        rgb=File.ReadAllBytes(PathFor("frame-right.raw"));
        Check(cropInfo.Contains("width=202|height=310") && rgb[0]<20 && rgb[2]>200, "custom crop picks right half without bars");
        var stories=framed.UseProfile(new EditorPreset("Stories",1080,1920,30,new(true),0,8000));
        Check((await Encode(stories.CreateExport(PathFor("stories.mp4"),VideoCodec.H264_Nvenc,8000))).Contains("width=1080|height=1920"), "stories portrait output");
        var pack=new EditSequence().UseProfile(new EditorPreset("Telegram",512,512,30,new(),0,450,false,true))
            .Add(await Read("alpha.mov"),Lane.Video,0).Add(red,Lane.Video,1);
        var ranges=pack.StickerRanges().ToArray();
        Check(ranges.Length==2 && ranges[1].Start==1 && ranges[1].End==3, "one sticker per timeline shot");
        var alphaSticker=pack.CreateSticker(PathFor("pack1.webm"),0,1);
        await Engine.ProbeTaskAsync(alphaSticker);
        var webm=await Encode(alphaSticker);
        Check(webm.Contains("codec_name=vp9") && webm.Contains("width=512|height=512") &&
            !webm.Contains("codec_name=opus") && new FileInfo(alphaSticker.TargetFilePath).Length<=256*1024,"editor WebM VP9 output");
        await Make("-c:v libvpx-vp9 -i pack1.webm -frames:v 1 -vf alphaextract -pix_fmt gray -f rawvideo transparency.raw");
        var alpha=File.ReadAllBytes(PathFor("transparency.raw"));
        Check(alpha[0]<10 && alpha[165*512+55]>240 && alpha[200*512+300]<10,"sticker preserves transparent pixels and padding");
        var longer = original.Update(original.Clips[0] with { Rate=.5 });
        Check(longer.StickerRanges().Count()==2 && longer.StickerRanges().All(r=>r.End-r.Start<=3),"split long clip without losing tail");
        var exact = original.Update(original.Clips[0] with { Rate=2d/3 });
        var three = exact.CreateSticker(PathFor("three.webm"),0,3);
        await Encode(three);
        var probe = await Read("three.webm");
        Check(!probe.HasAudio && probe.Width==512 && probe.Height<=512 && probe.Fps<=30 && probe.Duration<=3 &&
            probe.Duration>2.95, "real Telegram duration, dimensions, fps and no audio stream");
        var restore=framed.UseProfile(stories.Profile!).UseProfile(custom);
        Check(restore.Width==202 && restore.Clips[0].Frame.X==1 && restore.Profile?.Audio==false && restore.Profile.Kbps==2000,
            "switch back to saved framing and export settings");
        var silent = new EditSequence().Add(blue, Lane.Video, 0).Add(music, Lane.Music, 0).Mix(Lane.Music, 1, true);
        await Encode(silent.CreateExport(PathFor("silent.mp4"), VideoCodec.H264, 1000));
        await Make("-i silent.mp4 -vn -ac 1 -ar 48000 -f f32le silence.raw");
        pcm = File.ReadAllBytes(PathFor("silence.raw"));
        Check(Tone(.1, 880) < .001, "mute and video without audio");
        await Engine.CreateProxyAsync(blue, PathFor("proxy.mp4"), default);
        Check((await Info("proxy.mp4")).Contains("codec_name=h264"), "preview proxy");
    }
}
