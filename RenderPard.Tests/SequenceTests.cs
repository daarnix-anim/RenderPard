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
        var silent = new EditSequence().Add(blue, Lane.Video, 0).Add(music, Lane.Music, 0).Mix(Lane.Music, 1, true);
        await Encode(silent.CreateExport(PathFor("silent.mp4"), VideoCodec.H264, 1000));
        await Make("-i silent.mp4 -vn -ac 1 -ar 48000 -f f32le silence.raw");
        pcm = File.ReadAllBytes(PathFor("silence.raw"));
        Check(Tone(.1, 880) < .001, "mute and video without audio");
        await Engine.CreateProxyAsync(blue, PathFor("proxy.mp4"), default);
        Check((await Info("proxy.mp4")).Contains("codec_name=h264"), "preview proxy");
    }
}
