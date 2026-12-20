using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using RenderPard.Core;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private VoiceTake? _recording;
    private double _voiceStart;
    private double _voiceEnd;
    private bool _finishing;

    private void Record(object sender, RoutedEventArgs e)
    {
        if (_recording != null) { FinishRecording(); return; }
        if (_busy || _finishing) return;
        Pause();
        HideSource(sender,e);
        if (_project.Duration <= 0 || _time >= _project.Duration)
        {
            Notify(L("Поместите курсор внутри основного видео.", "Place the cursor inside the main video."));
            return;
        }
        var next = _project.Track(Lane.Voice).FirstOrDefault(c => c.End > _time);
        _voiceEnd = Math.Min(next?.Start ?? _project.Duration, _project.Duration);
        if (_voiceEnd - _time < .1)
        {
            Notify(L("Для записи выберите свободное место на дорожке озвучки.", "Choose an empty section of the voice track."));
            return;
        }
        if (MessageBox.Show(this, L("Записать голос с микрофона по умолчанию? Используйте наушники. Для остановки нажмите пробел.",
            "Record from the default microphone? Use headphones. Press Space to stop."), Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try
        {
            _voiceStart = _time;
            _recording = new VoiceTake();
            RecordButton.Content = L("■ Остановить запись", "■ Stop recording");
            Timeline.IsEnabled = Mixer.IsEnabled = Inspector.IsEnabled = false;
            StartPlayback();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private async void FinishRecording()
    {
        if (_recording == null || _finishing) return;
        _finishing = _busy = true;
        Pause();
        var take = _recording;
        _recording = null;
        RecordButton.Content = L("● Записать голос", "● Record voice");
        try
        {
            take.Stop();
            var dialog = new SaveFileDialog { Filter = "WAV (*.wav)|*.wav", FileName = $"Voice_{DateTime.Now:yyyyMMdd_HHmmss}.wav" };
            if (dialog.ShowDialog(this) != true) return;
            if (_sources.ContainsKey(dialog.FileName)) throw new IOException(L("Выберите новое имя.", "Choose a new name."));
            take.Save(dialog.FileName);
            var media = await ReadAsync(dialog.FileName);
            if (_closed) return;
            Register(media);
            var next = _project.Add(media, Lane.Voice, _voiceStart);
            var clip = next.Track(Lane.Voice).Single(c => _project.Find(c.Id) == null);
            // Capture can run a few milliseconds past the next clip while the UI receives a tick.
            next = next.Update(clip with { Start = _voiceStart, Out = Math.Min(media.Duration, _voiceEnd - _voiceStart) });
            Commit(next, clip.Id);
            SeekTo(_voiceStart);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
        finally
        {
            take.Dispose();
            Timeline.IsEnabled = Mixer.IsEnabled = Inspector.IsEnabled = true;
            _finishing = _busy = false;
        }
    }

    // MCI uses the Windows default recording device. No capture is opened until Record is confirmed.
    private sealed class VoiceTake : IDisposable
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int mciSendString(string command, StringBuilder? result, int size, IntPtr callback);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern bool mciGetErrorString(int code, StringBuilder text, int size);
        private readonly string _name = "rp" + Guid.NewGuid().ToString("N")[..12];

        private static void Send(string command)
        {
            int error = mciSendString(command, null, 0, IntPtr.Zero);
            if (error == 0) return;
            var text = new StringBuilder(512);
            mciGetErrorString(error, text, text.Capacity);
            throw new InvalidOperationException($"Microphone ({error})  {text}");
        }

        public VoiceTake()
        {
            Send($"open new type waveaudio alias {_name}");
            try
            {
                Send($"set {_name} format tag pcm channels 1 samplespersec 48000 bitspersample 16 alignment 2 bytespersec 96000");
                Send($"record {_name}");
            }
            catch { Dispose(); throw; }
        }

        public void Stop() => Send($"stop {_name}");
        public void Save(string path)
        {
            var temp = OutputPaths.Temporary(path);
            try
            {
                Send($"save {_name} \"{temp}\"");
                Send($"close {_name}");
                _closed = true;
                File.Move(temp, path, true);
            }
            finally { OutputPaths.TryDelete(temp); }
        }
        private bool _closed;
        public void Dispose()
        {
            if (!_closed) mciSendString($"close {_name}", null, 0, IntPtr.Zero);
            _closed = true;
        }
    }
}
