using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using RenderPard.Core;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private readonly FFmpegWrapper _engine = new();
    private const string MediaFilter = "Video & audio|*.mp4;*.mov;*.m4v;*.mkv;*.webm;*.avi;*.mxf;*.ts;*.mts;*.m2ts;*.wmv;*.flv;*.mp3;*.wav;*.m4a;*.ogg;*.opus;*.aac;*.flac;*.wma;*.aiff;*.aif;*.caf|All files|*.*";
    private const string ProjectFilter = "RenderPard (*.rpedit)|*.rpedit";
    private Point _binStart;
    private readonly Dictionary<string, MediaSource> _sources = new(StringComparer.OrdinalIgnoreCase);

    private int _savedCount;
    private bool IsSaved => _project == _saved && _sources.Count == _savedCount;
    private EditSequence Snapshot() => _project with { Library = _sources.Values.ToArray() };

    private void Register(MediaSource source)
    {
        if (!_sources.TryAdd(source.Path, source)) return;
        Bin.Items.Add(source);
        BinHelp.Visibility = Visibility.Collapsed;
        _ = _cache.AnalyzeAsync(source);
    }

    private async Task<MediaSource> ReadAsync(string path)
    {
        string full = Path.GetFullPath(path);
        if (_sources.TryGetValue(full, out var cached)) return cached;
        var job = new TranscodeTask { SourceFilePath = full };
        var ct = _stop.Token;
        await Task.Run(() => _engine.ProbeTaskAsync(job, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (job.Status == TranscodeTaskStatus.Failed || job.DurationSeconds <= 0 ||
            (job.VideoWidth == 0 && !job.HasAudio))
            throw new InvalidDataException(L("Не удалось открыть ", "Cannot open ") + Path.GetFileName(path) + "  " + job.ErrorMessage);
        return MediaSource.FromProbe(job);
    }

    private async Task ImportAsync(string[] files, Lane? lane, double time, bool insert)
    {
        if (_busy || files.Length == 0 || _recording != null || _closed) return;
        _busy = true;
        try
        {
            var loaded = new MediaSource?[files.Length];
            var errors = new string?[files.Length];
            Notify(L("Читаю файлы…", "Reading media…"));
            using var limit = new SemaphoreSlim(3);
            async Task Probe(int i)
            {
                await limit.WaitAsync(_stop.Token);
                try { loaded[i] = await ReadAsync(files[i]); }
                catch (Exception ex) when (ex is not OperationCanceledException) { errors[i] = ex.Message; }
                finally { limit.Release(); }
            }
            await Task.WhenAll(Enumerable.Range(0, files.Length).Select(Probe));
            if (_closed) return;
            var next = _project;
            EditClip? firstAdded = null;
            for (int i = 0; i < loaded.Length; ++i)
            {
                if (loaded[i] is not { } source) continue;
                Register(source);
                Bin.SelectedItem = source;
                if (!insert) continue;
                try
                {
                    Lane target = lane ?? (source.HasVideo ? Lane.Video : Lane.Music);
                    var result = next.Add(source, target, time);
                    var added = result.Track(target).Last(c => next.Find(c.Id) == null);
                    firstAdded ??= added;
                    next = result;
                    if (target != Lane.Video) time = added.End;
                }
                catch (InvalidDataException ex) { errors[i] = ex.Message; }
            }
            if (firstAdded != null)
            {
                Commit(next, firstAdded.Id);
                SeekTo(firstAdded.Start);
            }
            else UpdateTitle();
            Notify(errors.FirstOrDefault(e => e != null) ?? (insert
                ? L("Клип добавлен. Потяните за край для обрезки.", "Clip added. Drag an edge to trim.")
                : L("Перетащите файл из медиатеки на дорожку.", "Drag media onto a track.")));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Notify(ex.Message); }
        finally { _busy = false; }
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        if (_busy || _recording != null) return;
        var dialog = new OpenFileDialog { Filter = MediaFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true) await ImportAsync(dialog.FileNames, null, _time, false);
    }

    private static Lane ButtonLane(object sender) => Enum.Parse<Lane>(((Button)sender).Tag.ToString()!);

    private async void AddFiles(object sender, RoutedEventArgs e)
    {
        if (_busy || _recording != null) return;
        var dialog = new OpenFileDialog { Filter = MediaFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true) await ImportAsync(dialog.FileNames, ButtonLane(sender), _time, true);
    }

    private async void AddFromBin(object sender, RoutedEventArgs e)
    {
        if (Bin.SelectedItem is MediaSource source)
            await ImportAsync([source.Path], ButtonLane(sender), _time, true);
        else AddFiles(sender, e);
    }

    private async void BinDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Bin.SelectedItem is MediaSource source) await ImportAsync([source.Path], null, _time, true);
    }
    private void BinDown(object sender, MouseButtonEventArgs e) => _binStart = e.GetPosition(Bin);
    private void BinMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || Bin.SelectedItem is not MediaSource source ||
            (e.GetPosition(Bin) - _binStart).Length < SystemParameters.MinimumHorizontalDragDistance) return;
        DragDrop.DoDragDrop(Bin, new DataObject(DataFormats.FileDrop, new[] { source.Path }), DragDropEffects.Copy);
    }

    private async void DropFiles(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || _recording != null || _busy) return;
        if (paths.Length == 1 && string.Equals(Path.GetExtension(paths[0]), ".rpedit", StringComparison.OrdinalIgnoreCase))
        {
            await LoadProjectAsync(paths[0]);
            return;
        }
        var p = e.GetPosition(Timeline);
        var track = p.X >= 0 && p.X <= Timeline.ActualWidth ? TimelineView.LaneAt(p.Y) : null;
        var binPoint = e.GetPosition(Bin);
        bool inBin = new Rect(Bin.RenderSize).Contains(binPoint);
        await ImportAsync(paths, track, track.HasValue ? Timeline.Time(p.X) : _time, !inBin);
    }

    private async void Replace(object sender, RoutedEventArgs e)
    {
        if (_busy || Selected is not { } old || _recording != null) return;
        var dialog = new OpenFileDialog { Filter = MediaFilter };
        Pause();
        if (dialog.ShowDialog(this) != true) return;
        _busy = true;
        try
        {
            var source = await ReadAsync(dialog.FileName);
            if (_closed || _project.Find(old.Id) != old) return;
            if (source.Duration < old.Length - .001 &&
                MessageBox.Show(this, L("Новый файл короче. Укоротить клип до его длительности?", "The source is shorter. Shorten this clip?"),
                    Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var next = _project.Replace(old.Id, source);
            Register(source);
            Commit(next, old.Id);
            SeekTo(old.Start);
            Notify(L("Клип заменён. Вход и выход можно изменить справа.", "Clip replaced. Adjust in and out on the right."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Notify(ex.Message); }
        finally { _busy = false; }
    }

    private async void MakeProxy(object sender, RoutedEventArgs e)
    {
        if (Selected is { } clip) await _cache.ProxyAsync(clip.Source);
    }

    private async Task<bool> SaveAsync(bool choose)
    {
        if (_busy || _recording != null) return false;
        string? path = _projectPath;
        if (path == null || choose)
        {
            var dialog = new SaveFileDialog { Filter = ProjectFilter, DefaultExt = ".rpedit", FileName = Path.GetFileName(path) ?? "Montage.rpedit" };
            if (dialog.ShowDialog(this) != true) return false;
            path = dialog.FileName;
        }
        var snapshot = _project;
        try
        {
            _busy = true;
            var saved = Snapshot();
            await saved.SaveAsync(path);
            _savedCount = saved.Library.Count;
            _projectPath = path;
            _saved = snapshot;
            UpdateTitle();
            Notify(L("Проект сохранён", "Project saved"));
            return _project == snapshot;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); return false; }
        finally { _busy = false; }
    }

    private async void SaveProject(object sender, RoutedEventArgs e) => await SaveAsync(false);
    private async void SaveAs(object sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task<bool> ConfirmChangesAsync()
    {
        if (IsSaved) return true;
        var answer = MessageBox.Show(this, L("Сохранить изменения в проекте?", "Save project changes?"),
            Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer == MessageBoxResult.No || (answer == MessageBoxResult.Yes && await SaveAsync(false));
    }

    private async void OpenProject(object sender, RoutedEventArgs e)
    {
        if (_busy || _recording != null) return;
        var dialog = new OpenFileDialog { Filter = ProjectFilter };
        if (dialog.ShowDialog(this) == true) await LoadProjectAsync(dialog.FileName);
    }

    private async Task LoadProjectAsync(string path)
    {
        Pause();
        if (!await ConfirmChangesAsync()) return;
        try
        {
            _busy = true;
            var project = await Task.Run(() => EditSequence.LoadAsync(path));
            if (_closed) return;
            _undo.Clear();
            _redo.Clear();
            _projectPath = path;
            _project = _saved = project;
            _selected = project.Clips.FirstOrDefault()?.Id ?? Guid.Empty;
            _time = 0;
            Bin.Items.Clear();
            BinHelp.Visibility = Visibility.Visible;
            _sources.Clear();
            foreach (var media in project.Library) Register(media);
            foreach (var clip in project.Clips) Register(clip.Source);
            _savedCount = _sources.Count;
            Refresh();
            Fit(this, new RoutedEventArgs());
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
        finally { _busy = false; }
    }

    private void ShowExport(object sender, RoutedEventArgs e)
    {
        if (_recording != null || _busy) return;
        Pause();
        if (_project.Duration <= 0)
        {
            Notify(L("Добавьте хотя бы один ролик на основную дорожку.", "Add video to the main track first."));
            return;
        }
        ExportInfo.Text = FormatLabel.Text + "    " + Stamp(_project.Duration);
        ExportPanel.Visibility = Visibility.Visible;
    }
    private void HideExport(object sender, RoutedEventArgs e) => ExportPanel.Visibility = Visibility.Collapsed;

    private void Export(object sender, RoutedEventArgs e)
    {
        if (!Parse(Bitrate.Text, out double rate) || rate is < .1 or > 500)
        {
            MessageBox.Show(this, L("Выберите битрейт от 0,1 до 500 Мбит/с.", "Use a bitrate between 0.1 and 500 Mbps."), Title);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "MP4 (*.mp4)|*.mp4", DefaultExt = ".mp4", FileName = Path.GetFileNameWithoutExtension(_projectPath ?? "Montage") + ".mp4",
            InitialDirectory = Path.GetDirectoryName(_project.Track(Lane.Video).First().Source.Path)
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var codec = Codec.SelectedIndex switch { 0 => VideoCodec.H264_Nvenc, 1 => VideoCodec.H265_Nvenc, _ => VideoCodec.H264 };
            var job = Snapshot().CreateExport(dialog.FileName, codec, (int)Math.Round(rate * 1000));
            job.AllowOverwrite = File.Exists(dialog.FileName);
            _enqueue(job);
            ExportPanel.Visibility = Visibility.Collapsed;
            Notify(L("В очереди  ·  ", "Queued  ·  ") + job.TargetFilePath);
            job.PropertyChanged += ReportExport;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void ReportExport(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TranscodeTask job || e.PropertyName is not ("Progress" or "Status" or "ErrorMessage")) return;
        if (_closed || job.Status is TranscodeTaskStatus.Completed or TranscodeTaskStatus.Cancelled ||
            (job.Status == TranscodeTaskStatus.Failed && job.ErrorMessage.Length > 0)) job.PropertyChanged -= ReportExport;
        if (!_closed) Dispatcher.InvokeAsync(() => Notify($"{job.Status}  ·  {job.Progress:P0}  ·  " +
            (job.ErrorMessage.Length == 0 ? job.TargetFilePath : job.ErrorMessage)));
    }

    private bool _canClose, _confirming;
    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        if (_confirming || _finishing) return;
        if (_recording != null) { FinishRecording(); return; }
        Pause();
        _confirming = true;
        try
        {
            if (!await ConfirmChangesAsync()) return;
            _canClose = true;
            await Dispatcher.InvokeAsync(Close, System.Windows.Threading.DispatcherPriority.Background);
        }
        finally { _confirming = false; }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _tick.Stop();
        _stop.Cancel();
        _recording?.Dispose();
        Monitor.Close();
        _cache.Dispose();
        base.OnClosed(e);
    }
}
