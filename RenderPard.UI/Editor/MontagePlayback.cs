using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private double? _trimTime;

    private void Sync(bool seek)
    {
        if (_closed) return;
        _seekPending = false;
        Monitor.Sync(_trimTime ?? Math.Min(_time, Math.Max(0, _project.Duration - .001)), _clock.IsRunning, seek);
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (_clock.IsRunning)
        {
            _time = Math.Min(_project.Duration, _started + _clock.Elapsed.TotalSeconds);
            if (_time >= _project.Duration || (_recording != null && _time >= _voiceEnd))
            {
                Pause();
                if (_recording != null) FinishRecording();
            }
            UpdateHead(true);
            Sync(_seekPending);
        }
        else
        {
            if (_seekPending) Sync(true);
            _tick.Stop();
        }
    }

    private void UpdateHead(bool follow)
    {
        double x = Timeline.X(_time);
        if (follow && !Timeline.Dragging && (x < 0 || x > Timeline.ActualWidth - 1))
            Scroll.Value = Math.Max(0, _time - Timeline.ActualWidth * .15 / Timeline.Scale);
        Canvas.SetLeft(Head, Math.Round(Timeline.X(_time)) - 6);
        ClockText.Text = Stamp(_time);
    }

    private void SeekTo(double time)
    {
        _time = Math.Clamp(time, 0, _project.Duration);
        if (_clock.IsRunning) { _started = _time; _clock.Restart(); }
        UpdateHead(true);
        // Collapse repeated drag events into one decoder seek per display tick.
        _seekPending = true;
        _tick.Start();
    }

    private void Pause()
    {
        if (!_clock.IsRunning) return;
        _clock.Stop();
        PlayButton.Content = "▶";
        Sync(true);
        _tick.Stop();
    }

    private void StartPlayback()
    {
        if (_project.Duration <= 0) return;
        if (_time >= _project.Duration) SeekTo(0);
        _started = _time;
        _clock.Restart();
        Sync(true);
        _tick.Start();
        PlayButton.Content = "Ⅱ";
    }

    private void Play(object sender, RoutedEventArgs e)
    {
        if (_recording != null) { FinishRecording(); return; }
        if (_clock.IsRunning) Pause(); else StartPlayback();
    }

    private void Jump(double time)
    {
        if (_recording != null) return;
        Pause();
        SeekTo(time);
    }
    private void Home(object sender, RoutedEventArgs e) => Jump(0);
    private void End(object sender, RoutedEventArgs e) => Jump(_project.Duration);
    private void BackFrame(object sender, RoutedEventArgs e) => Jump(_time - 1 / _project.Fps);
    private void NextFrame(object sender, RoutedEventArgs e) => Jump(_time + 1 / _project.Fps);

    private void RefreshScale()
    {
        double width = Timeline.ActualWidth;
        if (width <= 0) return;
        double range = _project.Duration > 0 ? _project.Duration : Math.Max(10, _project.Extent);
        Timeline.Scale = Math.Min(4000, width * .98 / range * Math.Pow(2, Magnification.Value));
        Scroll.ViewportSize = width / Timeline.Scale;
        Scroll.Maximum = Math.Max(0, _project.Extent + .01 - Scroll.ViewportSize);
        Scroll.SmallChange = .05 * Scroll.ViewportSize;
        Scroll.LargeChange = .8 * Scroll.ViewportSize;
        Timeline.Offset = Scroll.Value;
        Timeline.InvalidateVisual();
        UpdateHead(false);
    }

    private void ResizeTimeline(object sender, SizeChangedEventArgs e)
    {
        if (!_refresh) RefreshScale();
    }
    private void Scrolled(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refresh) return;
        Timeline.Offset = Scroll.Value;
        Timeline.InvalidateVisual();
        UpdateHead(false);
    }
    private void ZoomAt(double amount, double x)
    {
        double anchor = Timeline.Time(x);
        Magnification.Value = Math.Clamp(Magnification.Value + amount, 0, Magnification.Maximum);
        Scroll.Value = Math.Clamp(anchor - x / Timeline.Scale, 0, Scroll.Maximum);
    }
    private void ZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refresh) return;
        double pos = Timeline.X(_time);
        RefreshScale();
        Scroll.Value = Math.Clamp(_time - Math.Max(0, pos) / Timeline.Scale, 0, Scroll.Maximum);
    }
    private void ZoomIn(object sender, RoutedEventArgs e) => ZoomAt(1, Timeline.X(_time));
    private void ZoomOut(object sender, RoutedEventArgs e) => ZoomAt(-1, Timeline.X(_time));
    private void Fit(object sender, RoutedEventArgs e)
    {
        Magnification.Value = 0;
        Scroll.Value = 0;
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (ExportPanel.IsVisible)
        {
            if (e.Key == Key.Escape) HideExport(sender, e);
            return;
        }
        if (Keyboard.FocusedElement is TextBox)
        {
            if (e.Key == Key.Enter) { ApplyTrim(sender, e); e.Handled = true; }
            if (e.Key == Key.Escape) { ShowInspector(); Timeline.Focus(); }
            return;
        }
        if (_recording != null)
        {
            if (e.Key is Key.Space or Key.Escape) FinishRecording();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.Z: Travel(!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); break;
                case Key.Y: Travel(false); break;
                case Key.D: Duplicate(sender, e); break;
                case Key.O: OpenProject(sender, e); break;
                case Key.I: Import(sender, e); break;
                case Key.S:
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) SaveAs(sender, e);
                    else SaveProject(sender, e);
                    break;
                default: return;
            }
        }
        else switch (e.Key)
        {
            case Key.Space: if (!e.IsRepeat) Play(sender, e); break;
            case Key.S: Split(sender, e); break;
            case Key.I: Mark(true); break;
            case Key.O: Mark(false); break;
            case Key.F: Fit(sender, e); break;
            case Key.Delete: Delete(sender, e); break;
            case Key.Left: BackFrame(sender, e); break;
            case Key.Right: NextFrame(sender, e); break;
            case Key.Home: Home(sender, e); break;
            case Key.End: End(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }
}
