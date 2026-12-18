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
    private readonly Slider[] _levels = new Slider[4];
    private readonly Button[] _mutes = new Button[4];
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
    private static readonly (int W, int H)[] Sizes = [(1920,1080), (1080,1920), (1080,1080), (1280,720), (720,1280), (3840,2160)];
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
        _cache.ProxyReady += _ => Sync(true);
        Timeline.Message += Notify;
        Timeline.SelectClip += id => { _selected = id; ShowInspector(); Timeline.InvalidateVisual(); };
        Timeline.Seek += time => { if (_recording == null) { Pause(); SeekTo(time); } };
        Timeline.TrimPreview += (sequence, time) =>
        {
            if (_busy || _recording != null) return;
            Monitor.SetSequence(sequence ?? _project);
            _trimTime = sequence == null ? null : time;
            _seekPending = true;
            _tick.Start();
        };
        Timeline.Edited += next =>
        {
            if (_busy) return;
            Commit(next, _selected);
            if (Selected is { } c) SeekTo(Math.Clamp(_time, c.Start, Math.Max(c.Start, c.End - 1 / _project.Fps)));
        };
        Timeline.Zoom += (factor, x) => ZoomAt(Math.Log2(factor), x);
        CreateMixer();
        _tick.Tick += Tick;
        _project = project ?? new EditSequence();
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
        CanvasSize.ItemsSource = Sizes.Append((_project.Width, _project.Height)).Distinct().Select(x => $"{x.Item1} × {x.Item2}").ToList();
        CanvasSize.SelectedItem = $"{_project.Width} × {_project.Height}";
        FrameRate.ItemsSource = Rates.Prepend(_project.Fps).DistinctBy(x => Math.Round(x, 3)).Order().ToList();
        FrameRate.SelectedItem = _project.Fps;
        for (int i = 0; i < 4; i++)
        {
            _levels[i].Value = _project.Levels[i];
            _levels[i].ToolTip = $"{_levels[i].Value:P0}";
            _mutes[i].Content = _project.Muted[i] ? "\uE74F" : "\uE767";
            _mutes[i].Foreground = _project.Muted[i] ? Brushes.Salmon : Brushes.LightGray;
        }
        _refresh = false;
        ShowInspector();
        RefreshScale();
        SeekTo(_time);
        Sync(true);
    }

    private void ShowInspector()
    {
        _refresh = true;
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
            StartBox.IsEnabled = c.Lane != Lane.Video;
            Gain.IsEnabled = c.Source.HasAudio;
            Gain.Value = c.Source.HasAudio ? c.Gain : 0;
            GainText.Text = $"{Gain.Value:P0}";
        }
        _refresh = false;
    }

    private void CreateMixer()
    {
        string[] labels = [L("Видео", "Video"), L("Перебивки", "Cutaways"), L("Музыка", "Music"), L("Озвучка", "Voice")];
        string[] colors = ["#8ECAFF", "#BAB2FF", "#77E3C9", "#FFB1BE"];
        foreach (var lane in TimelineView.Rows)
        {
            int i = (int)lane;
            var grid = new Grid { Height = TimelineView.Row, Margin = new Thickness(5, 0, 3, 0) };
            var label = new Button { Content = labels[i], Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i])),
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
            Mixer.Children.Add(grid);
        }
    }

    private void FormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refresh || CanvasSize.SelectedItem is not string size || FrameRate.SelectedItem is not double fps) return;
        var parts = size.Split('×');
        Commit(_project with { Width = int.Parse(parts[0]), Height = int.Parse(parts[1]), Fps = fps }, _selected);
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
        var clip = c with { In = start, Out = end, Start = c.Lane == Lane.Video ? c.Start : position };
        Commit(_project.Update(clip), c.Id);
        SeekTo(clip.Start);
        Timeline.Focus();
    });

    private void MarkIn(object sender, RoutedEventArgs e) => Mark(true);
    private void MarkOut(object sender, RoutedEventArgs e) => Mark(false);
    private void Mark(bool left) => TryEdit(() =>
    {
        if (Selected is not { } c) return;
        if (_time < c.Start || _time > c.End) throw new InvalidDataException(L("Поставьте курсор внутри клипа.", "Move inside the selected clip."));
        var clip = left ? c with { In = c.SourceTime(_time), Start = c.Lane == Lane.Video ? c.Start : _time }
                        : c with { Out = c.SourceTime(_time) };
        Commit(_project.Update(clip), clip.Id);
        if (left) SeekTo(clip.Start);
    });

    private void Split(object sender, RoutedEventArgs e) => TryEdit(() =>
    {
        var clip = Selected ?? _project.Track(Lane.Video).FirstOrDefault(c => c.Start <= _time && c.End > _time);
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
        if (clip.Lane == Lane.Video)
            next = next.Reorder(added.Id, _project.Track(Lane.Video).ToList().IndexOf(clip) + 1);
        Commit(next, added.Id);
        SeekTo(Selected!.Start);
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
        var next = c.Lane == Lane.Video ? _project.Reorder(c.Id, _project.Track(c.Lane).ToList().IndexOf(c) + direction)
            : _project.Update(c with { Start = Math.Max(0, c.Start + direction / _project.Fps) });
        Commit(next, c.Id);
        SeekTo(Selected!.Start);
    });

    private void Undo(object sender, RoutedEventArgs e) => Travel(true);
    private void Redo(object sender, RoutedEventArgs e) => Travel(false);
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Exit(object sender, RoutedEventArgs e) => Close();
}
