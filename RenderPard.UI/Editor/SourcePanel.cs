using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private readonly Dictionary<string,(double From,double Until)> _ranges = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _sourceTick = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly Stopwatch _sourceClock = new();
    private double _sourceStart;
    private MediaSource? _source;
    private Point _sourceDown;
    private (double From,double Until) RangeFor(MediaSource media) => _ranges.GetValueOrDefault(media.Path,(0,media.Duration));

    private void OpenSource(MediaSource media)
    {
        Pause();
        StopSource();
        _source = media;
        SourceName.Text = media.Name;
        AudioSourceLabel.Visibility = media.HasVideo ? Visibility.Collapsed : Visibility.Visible;
        SourceView.Visibility = Visibility.Visible;
        SourceMonitor.Cache = _cache;
        SourceMonitor.Width = media.HasVideo ? media.Width : 640;
        SourceMonitor.Height = media.HasVideo ? media.Height : 360;
        var sequence = new EditSequence().Add(media, media.HasVideo ? Lane.Video : Lane.Music, 0).Mix(Lane.Music,1,false);
        SourceMonitor.SetSequence(sequence);
        DragVideo.IsEnabled = media.HasVideo;
        DragAudio.IsEnabled = media.HasAudio;
        SourceSlider.Maximum = media.Duration;
        SourceSlider.Value = RangeFor(media).From;
        _sourceTick.Tick -= UpdateSource;
        _sourceTick.Tick += UpdateSource;
        SyncSource(true);
        Notify($"{_keys[3]} / {_keys[4]} — границы. Из медиатеки перетаскивается весь выбранный фрагмент со звуком.");
    }

    private void HideSource(object sender, RoutedEventArgs e)
    {
        StopSource();
        SourceView.Visibility = Visibility.Collapsed;
        SourceMonitor.Close();
        _source = null;
    }
    private void StopSource()
    {
        _sourceTick.Stop();
        _sourceClock.Reset();
        SourcePlay.Content = "▶";
        SyncSource(true);
    }
    private void PlaySource(object sender, RoutedEventArgs e)
    {
        if (_sourceClock.IsRunning) { StopSource(); return; }
        if (SourceSlider.Value >= SourceSlider.Maximum) SourceSlider.Value = 0;
        _sourceStart = SourceSlider.Value;
        _sourceClock.Restart();
        SourcePlay.Content = "Ⅱ";
        SyncSource(true);
        _sourceTick.Start();
    }
    private bool _updatingSource;
    private void UpdateSource(object? sender, EventArgs e)
    {
        _updatingSource = true;
        SourceSlider.Value = _sourceStart + _sourceClock.Elapsed.TotalSeconds;
        _updatingSource = false;
        if (SourceSlider.Value >= SourceSlider.Maximum) StopSource();
    }
    private void SourceSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_source == null) return;
        if (!_updatingSource && _sourceClock.IsRunning) { _sourceStart = e.NewValue; _sourceClock.Restart(); }
        SyncSource(!_updatingSource);
    }
    private void SyncSource(bool seek)
    {
        if (_source == null) return;
        var range = RangeFor(_source);
        SourceTime.Text = $"{SourceSlider.Value:0.00} с   [{range.From:0.00} — {range.Until:0.00}]";
        SourceMonitor.Sync(Math.Min(SourceSlider.Value, Math.Max(0,_source.Duration-.001)), _sourceClock.IsRunning,seek);
    }
    private void SourceIn(object sender, RoutedEventArgs e) => MarkSource(true);
    private void SourceOut(object sender, RoutedEventArgs e) => MarkSource(false);
    private void MarkSource(bool left)
    {
        if (_source == null) return;
        var range = RangeFor(_source);
        if (left) range.From = SourceSlider.Value; else range.Until = SourceSlider.Value;
        if (range.Until - range.From < EditSequence.MinClip) { Notify("Выход должен быть позже входа."); return; }
        _ranges[_source.Path] = range;
        SyncSource(false);
    }
    private void ResetSource(object sender, RoutedEventArgs e)
    {
        if (_source != null) _ranges.Remove(_source.Path);
        SyncSource(false);
    }
    private void SourceDown(object sender, MouseButtonEventArgs e) => _sourceDown = e.GetPosition(this);
    private void SourceDrag(object sender, MouseEventArgs e)
    {
        if (_source == null || e.LeftButton != MouseButtonState.Pressed || (e.GetPosition(this)-_sourceDown).Length < 4) return;
        StopSource();
        var button = (Button)sender;
        var data = new DataObject(DataFormats.FileDrop, new[] {_source.Path});
        data.SetData("RenderPard.Part",button.Tag.ToString()!);
        DragDrop.DoDragDrop(button,data,DragDropEffects.Copy);
    }
}
