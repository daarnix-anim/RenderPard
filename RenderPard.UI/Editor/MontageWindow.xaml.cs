using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow : Window
{
    private readonly CancellationTokenSource _stop = new();
    private readonly PreviewCache _cache;
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(20) };
    private readonly Stopwatch _clock = new();
    private readonly List<(EditSequence Project, Guid Selected)> _undo = [], _redo = [];
    private Slider[] _levels = new Slider[4];
    private Button[] _mutes = new Button[4];
    private readonly Action<TranscodeTask> _enqueue;
    private EditSequence _project = new();
    private EditSequence? _saved;
    private string? _projectPath;
    private Guid _selected;
    private EditClip? Selected => _project.Find(_selected);
    private double _time, _started;
    private bool _refresh = true, _seekPending, _busy, _closed;
    private long _lastGainChange;
    private string _lastGainKey = "";
    private static readonly double[] Rates = [23.976, 24, 25, 29.97, 30, 50, 59.94, 60];
    private static string L(string ru, string en) => App.Settings.Language == "en-US" ? en : ru;
    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static bool Parse(string text, out double value) =>
        double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    private static string Stamp(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    public MontageWindow(Action<TranscodeTask> enqueue, EditSequence? project = null, string[]? files = null)
    {
        _enqueue = enqueue;
        InitializeComponent();
        _cache = new PreviewCache(Timeline);
        Monitor.Cache = _cache;
        _cache.Message += Notify;
        Monitor.Message += Notify;
        SourceMonitor.Message += Notify;
        _cache.ProxyReady += _ => { Sync(true); SyncSource(true); };
        Timeline.Message += Notify;
        Timeline.SelectClip += id => { if (_source != null) HideSource(this, new RoutedEventArgs()); Pause(); _selected = id; ShowInspector(); Timeline.InvalidateVisual(); };
        Timeline.Seek += time => { if (_recording == null) { if (_source != null) HideSource(this, new RoutedEventArgs()); Pause(); SeekTo(time); } };
        Timeline.TrimPreview += (sequence, time) =>
        {
            if (sequence != null && (_busy || _recording != null)) return;
            Monitor.SetSequence(sequence ?? _project);
            _trimTime = sequence == null ? null : time;
            _seekPending = true;
            _tick.Start();
        };
        Timeline.Edited += next =>
        {
            if (_busy) return;
            bool added = next.Levels.Count > _project.Levels.Count;
            Commit(next, _selected);
            if (added) RowScroll.Value = next.VideoTracks[^1] ? 0 : RowScroll.Maximum;
        };
        Timeline.Zoom += (factor, x) => ZoomAt(Math.Log2(factor), x);
        ReadKeys();
        LoadProfiles();
        _tick.Tick += Tick;
        _project = project ?? new EditSequence { Ripple = false };
        _saved = project == null ? _project : null;
        _selected = _project.Clips.FirstOrDefault()?.Id ?? Guid.Empty;
        _refresh = false;
        Refresh();
        Loaded += async (_, _) =>
        {
            foreach (var media in _project.Library) Register(media);
            foreach (var clip in _project.Clips) Register(clip.Source);
            if (files is { Length: > 0 }) await ImportAsync(files, null, 0, true);
            Timeline.Focus();
        };
    }

    private void Notify(string text)
    {
        if (_closed) return;
        Status.Text = text;
        Status.ToolTip = text;
    }

    private void Commit(EditSequence next, Guid selection, string gainKey = "")
    {
        if (_recording != null || _closed) return;
        _trimTime = null;
        next.Validate();
        long now = Environment.TickCount64;
        if (gainKey == "" || gainKey != _lastGainKey || now - _lastGainChange > 400 || _project == _saved)
        {
            if (_undo.Count >= 100) _undo.RemoveAt(0);
            _undo.Add((_project, _selected));
        }
        _lastGainKey = gainKey;
        _lastGainChange = now;
        _redo.Clear();
        if (gainKey == "") Pause();
        _project = next;
        _selected = selection;
        if (gainKey == "") Refresh();
        else
        {
            Timeline.Sequence = next;
            Timeline.InvalidateVisual();
            Monitor.SetSequence(next);
            Sync(false);
            UpdateTitle();
        }
    }

    private void Travel(bool undo)
    {
        var from = undo ? _undo : _redo;
        var to = undo ? _redo : _undo;
        if (from.Count == 0 || _recording != null || _busy) return;
        Pause();
        to.Add((_project, _selected));
        (_project, _selected) = from[^1];
        from.RemoveAt(from.Count - 1);
        _lastGainKey = "";
        Refresh();
    }

    private void UpdateTitle()
    {
        TitleText.Text = (_projectPath == null ? L("Новый проект", "New project") : Path.GetFileName(_projectPath)) +
            (IsSaved ? "" : "  •");
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    private void Refresh()
    {
        _refresh = true;
        UpdateTitle();
        Timeline.Sequence = _project;
        Monitor.Width = _project.Width;
        Monitor.Height = _project.Height;
        Monitor.SetSequence(_project);
        EmptyHelp.Visibility = _project.Duration == 0 ? Visibility.Visible : Visibility.Collapsed;
        TotalText.Text = Stamp(_project.Duration);
        FormatLabel.Text = $"{_project.Width} × {_project.Height}  ·  {_project.Fps:0.###} fps";
        CanvasSize.Content = L("Кадр","Frame") + $"  {_project.Width} × {_project.Height}  ▾";
        Profiles.SelectedItem = _profiles.FirstOrDefault(p => p.Name==_project.Profile?.Name) ?? _profiles[0];
        FrameRate.ItemsSource = Rates.Prepend(_project.Fps).DistinctBy(x => Math.Round(x, 3)).Order().ToList();
        FrameRate.SelectedItem = _project.Fps;
        RippleBox.IsChecked = _project.Ripple;
        RowScroll.Maximum = _project.Levels.Count - 4;
        CreateMixer();
        _refresh = false;
        ShowInspector();
        RefreshScale();
        UpdateHead(false);
        Sync(true);
    }

    private void ShowInspector()
    {
        _refresh = true;
        _applyFields = null;
        Timeline.Selected = _selected;
        var c = Selected;
        Inspector.Visibility = c == null ? Visibility.Collapsed : Visibility.Visible;
        ClipName.Text = c?.Source.Name ?? L("Выберите клип на дорожке", "Select a clip on the timeline");
        ClipName.ToolTip = c?.Source.Path;
        ClipMeta.Text = c == null ? L("Тяните за край для обрезки или за середину для перемещения.", "Drag an edge to trim or the center to move.") :
            $"{Stamp(c.Length)}  /  {Stamp(c.Source.Duration)}";
        if (c != null)
        {
            InBox.Text = Seconds(c.In);
            OutBox.Text = Seconds(c.Out);
            StartBox.Text = Seconds(c.Start);
            StartBox.IsEnabled = !_project.Ripple || c.Lane != Lane.Video;
            ShowEffects(c);
            Gain.IsEnabled = c.Source.HasAudio && !c.VideoOnly;
            Gain.Value = c.Source.HasAudio ? c.Gain : 0;
            GainText.Text = $"{Gain.Value:P0}";
        }
        _refresh = false;
    }

    private void CreateMixer()
    {
        string[] labels = [L("Видео", "Video"), L("Перебивки", "Cutaways"), L("Музыка", "Music"), L("Озвучка", "Voice")];
        string[] colors = ["#8ECAFF", "#BAB2FF", "#77E3C9", "#FFB1BE"];
        Mixer.Children.RemoveRange(1, Mixer.Children.Count - 1);
        _levels = new Slider[_project.Levels.Count];
        _mutes = new Button[_levels.Length];
        Timeline.Rows = OrderedRows().Skip((int)RowScroll.Value).Take(4).ToArray();
        Timeline.InvalidateVisual();
        foreach (var lane in Timeline.Rows)
        {
            int i = (int)lane;
            bool video = _project.IsVideo(lane);
            string labelText = i < 4 ? labels[i] : (video ? "V" : "A") + _project.Lanes.Count(l => (int)l <= i && _project.IsVideo(l) == video);
            var grid = new Grid { Height = TimelineView.Row, Margin = new Thickness(5, 0, 3, 0) };
            var label = new Button { Content = labelText, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i < 4 ? i : video ? 1 : 2])),
                Style = (Style)FindResource("Tool"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Tag = lane, ToolTip = L("Добавить файл", "Add file") };
            label.Click += AddFiles;
            var level = _levels[i] = new Slider { Minimum = 0, Maximum = 1, SmallChange = .01, IsMoveToPointEnabled = true,
                Height = 18, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5, 0, 5, 3) };
            level.ValueChanged += (_, _) =>
            {
                if (_refresh) return;
                level.ToolTip = $"{level.Value:P0}";
                Commit(_project.Mix(lane, level.Value, _project.Muted[i]), _selected, $"track{i}");
            };
            var mute = _mutes[i] = new Button { FontFamily = new FontFamily("Segoe MDL2 Assets"), Style = (Style)FindResource("Tool"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0,0,29,0),
                ToolTip = L("Выключить или включить звук", "Mute or unmute") };
            mute.Click += (_, _) => Commit(_project.Mix(lane, level.Value, !_project.Muted[i]), _selected);
            var add = new Button { Content = "＋", Tag = lane, Style = (Style)FindResource("Tool"),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
            add.Click += AddFiles;
            grid.Children.Add(label);
            grid.Children.Add(mute);
            grid.Children.Add(add);
            grid.Children.Add(level);
            level.Value = _project.Levels[i];
            level.ToolTip = $"{level.Value:P0}";
            mute.Content = _project.Muted[i] ? "\uE74F" : "\uE767";
            mute.Foreground = _project.Muted[i] ? Brushes.Salmon : Brushes.LightGray;
            Mixer.Children.Add(grid);
        }
    }

    private void FormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refresh || FrameRate.SelectedItem is not double fps) return;
        Commit(_project with { Fps = fps }, _selected);
    }

    private void OpenFraming(object sender, RoutedEventArgs e)
    {
        if (_busy || _recording != null || _finishing) return;
        Pause();
        HideSource(sender,e);
        var clip = Selected is { } current && _project.IsVideo(current.Lane) ? current :
            _project.Clips.Where(c => _project.IsVideo(c.Lane) && c.Start <= _time && _time < c.End)
                .MaxBy(c => c.Lane) ?? _project.Clips.FirstOrDefault(c => _project.IsVideo(c.Lane));
        var dialog = new FrameWindow(_project,clip,_time,_cache) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } result)
            Commit(result,clip?.Id ?? _selected);
    }

    private void ClipGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refresh || Selected is not { } clip) return;
        GainText.Text = $"{Gain.Value:P0}";
        Commit(_project.Update(clip with { Gain = Gain.Value }), clip.Id, $"clip{clip.Id}");
    }

    private void TryEdit(Action change)
    {
        if (_recording != null || _busy) return;
        try { change(); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private void ApplyTrim(object sender, RoutedEventArgs e) => TryEdit(() =>
    {
        if (Selected is not { } c) return;
        if (!Parse(InBox.Text, out double start) || !Parse(OutBox.Text, out double end) || !Parse(StartBox.Text, out double position))
            throw new InvalidDataException(L("Введите время в секундах.", "Enter seconds."));
        var clip = c with { In = start, Out = end, Start = _project.Ripple && c.Lane == Lane.Video ? c.Start : position };
        Commit(_project.Update(clip), c.Id);
        Timeline.Focus();
    });

    private void MarkIn(object sender, RoutedEventArgs e) => Mark(true);
    private void MarkOut(object sender, RoutedEventArgs e) => Mark(false);
    private void Mark(bool left) => TryEdit(() =>
    {
        if (Selected is not { } c) return;
        if (_time < c.Start || _time > c.End) throw new InvalidDataException(L("Поставьте курсор внутри клипа.", "Move inside the selected clip."));
        var clip = left ? c with { In = c.SourceTime(_time), Start = _project.Ripple ? c.Start : _time }
                        : c with { Out = c.SourceTime(_time) };
        Commit(_project.Update(clip), clip.Id);
    });

    private void Split(object sender, RoutedEventArgs e) => TryEdit(() =>
    {
        var clip = _project.Track(Selected?.Lane ?? Lane.Video).FirstOrDefault(c => c.Start <= _time && c.End > _time);
        if (clip == null) return;
        var next = _project.Split(clip.Id, _time);
        Commit(next, next.Track(clip.Lane).First(c => Math.Abs(c.Start - _time) < 1e-6).Id);
    });

    private void Duplicate(object sender, RoutedEventArgs e) => TryEdit(() =>
    {
        if (Selected is not { } clip) return;
        var next = _project.Add(clip.Source, clip.Lane, clip.End);
        var added = next.Track(clip.Lane).Single(c => _project.Find(c.Id) == null);
        next = next.Update(clip with { Id = added.Id, Start = added.Start });
        if (_project.Ripple && clip.Lane == Lane.Video)
            next = next.Reorder(added.Id, _project.Track(Lane.Video).ToList().IndexOf(clip) + 1);
        Commit(next, added.Id);
    });

    private void Delete(object sender, RoutedEventArgs e) => TryEdit(() =>
    {
        if (Selected is not { } clip) return;
        var next = _project.Remove(clip.Id);
        var nearby = next.Track(clip.Lane).MinBy(c => Math.Abs(c.Start - clip.Start));
        Commit(next, nearby?.Id ?? Guid.Empty);
    });

    private void MoveLeft(object sender, RoutedEventArgs e) => Shift(-1);
    private void MoveRight(object sender, RoutedEventArgs e) => Shift(1);
    private void Shift(int direction) => TryEdit(() =>
    {
        if (Selected is not { } c) return;
        var next = _project.Ripple && c.Lane == Lane.Video ? _project.Reorder(c.Id, _project.Track(c.Lane).ToList().IndexOf(c) + direction)
            : _project.Update(c with { Start = Math.Max(0, c.Start + direction / _project.Fps) });
        Commit(next, c.Id);
    });

    private void Undo(object sender, RoutedEventArgs e) => Travel(true);
    private void Redo(object sender, RoutedEventArgs e) => Travel(false);
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Exit(object sender, RoutedEventArgs e) => Close();
}
