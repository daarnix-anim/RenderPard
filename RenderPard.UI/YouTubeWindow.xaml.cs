using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using RenderPard.Core;

namespace RenderPard.UI;

public partial class YouTubeWindow : Window
{
    private CancellationTokenSource? _active;
    private bool _closeRequested;
    public string? SavedFile { get; private set; }

    public YouTubeWindow()
    {
        InitializeComponent();
        VersionText.Text = "RenderPard v" + ChromeHost.Version;
        Quality.ItemsSource = YouTubeDownloader.Resolutions.Select(size =>
            size == 0 ? Label("Best") : string.Format(Label("UpTo"), size)).ToList();
        Quality.SelectedIndex = 0;
    }

    private string Label(string key) => (string)FindResource("Yt" + key);

    private void Help_Click(object sender, RoutedEventArgs e) => new YouTubeHelpWindow { Owner = this }.ShowDialog();

    private void ConnectChrome_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ChromeHost.Register();
            Status.Text = Label("ChromeReady");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        try { Link.Text = Clipboard.GetText().Trim(); }
        catch (System.Runtime.InteropServices.COMException) { Link.Focus(); }
    }

    private void Link_Changed(object sender, RoutedEventArgs e)
    {
        if (End == null) return;
        var video = YouTubeVideo.Parse(Link.Text);
        Start.Text = VideoRange.Display(video?.Start ?? TimeSpan.Zero);
        End.Text = video?.End is { } end ? VideoRange.Display(end) : "";
        Mode.SelectedIndex = video?.End != null ? 1 : 0;
        ResetResult();
    }

    private void Time_Changed(object sender, RoutedEventArgs e)
    {
        if (LengthText == null) return;
        var range = VideoRange.Parse(Start.Text, End.Text);
        LengthText.Text = range == null ? "—" : VideoRange.Display(range.Duration);
        ResetResult();
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (RangePanel == null || Status == null) return;
        RangePanel.Visibility = Mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        ResetResult();
    }

    private void ResetResult()
    {
        SavedFile = null;
        Check.Visibility = Visibility.Visible;
        Folder.Visibility = Edit.Visibility = Visibility.Collapsed;
        Status.Text = Label("Info");
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await RunAsync(false);
    private async void Check_Click(object sender, RoutedEventArgs e) => await RunAsync(true);

    private async Task RunAsync(bool checkOnly)
    {
        if (_active != null) return;
        var video = YouTubeVideo.Parse(Link.Text);
        if (video == null) { Status.Text = Label("InvalidLink"); Link.Focus(); return; }
        var range = Mode.SelectedIndex == 0 ? null : VideoRange.Parse(Start.Text, End.Text);
        if (!checkOnly && range == null && Mode.SelectedIndex != 0) { Status.Text = Label("InvalidTime"); End.Focus(); return; }
        int resolution = YouTubeDownloader.Resolutions[Quality.SelectedIndex];
        string folder = "";
        string? name = null;
        if (!checkOnly && AutoName.IsChecked == true)
        {
            var picker = new OpenFolderDialog { Title = Label("Save") };
            if (picker.ShowDialog(this) != true) return;
            folder = picker.FolderName;
        }
        else if (!checkOnly)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "MP4 (*.mp4)|*.mp4", DefaultExt = ".mp4", FileName = video.Id + ".mp4",
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != true) return;
            if (File.Exists(dialog.FileName) || !Path.GetExtension(dialog.FileName).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                Status.Text = Label("NewFile");
                return;
            }
            folder = Path.GetDirectoryName(dialog.FileName)!;
            name = Path.GetFileName(dialog.FileName);
        }

        ResetResult();
        using var cts = _active = new CancellationTokenSource();
        Inputs.IsEnabled = Save.IsEnabled = false;
        Check.Visibility = Visibility.Collapsed;
        Busy.IsIndeterminate = true;
        Busy.Visibility = Cancel.Visibility = Visibility.Visible;
        var idle = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (idle.Elapsed.TotalSeconds < 10) return;
            Delay.Text = string.Format(Label("Idle"), (int)idle.Elapsed.TotalSeconds);
            Delay.Visibility = Visibility.Visible;
        };
        timer.Start();
        var progress = new Progress<DownloadProgress>(update =>
        {
            if (_active != cts || cts.IsCancellationRequested) return;
            idle.Restart();
            Delay.Visibility = Visibility.Collapsed;
            Busy.IsIndeterminate = !update.Percent.HasValue;
            Busy.Value = update.Percent ?? 0;
            var parts = new List<string> { Label(update.Stage.ToString()) };
            if (update.Percent is double percent) parts.Add($"{percent:0.#}%");
            if (update.Bytes is long bytes)
            {
                string size = $"{bytes / 1048576d:0.##}";
                if (update.Total is long total) size += $" / {total / 1048576d:0.##}";
                parts.Add(size + " " + Label("MB"));
            }
            if (update.Speed is double speed) parts.Add($"{speed / 1048576d:0.##} " + Label("Speed"));
            Status.Text = string.Join("  ·  ", parts);
        });
        try
        {
            if (checkOnly)
            {
                await Task.Run(() => YouTubeDownloader.CheckAsync(video, resolution, progress, cts.Token));
                Status.Text = Label("Available");
                return;
            }
            string file = await Task.Run(() => YouTubeDownloader.DownloadAsync(video, range, resolution, folder, progress, cts.Token, name));
            SavedFile = file;
            Status.Text = Label("Saved") + " " + file;
            Folder.Visibility = Edit.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Status.Text = Label("Cancelled"); }
        catch (TimeoutException) { Status.Text = Label(checkOnly ? "CheckTimeout" : "Timeout"); }
        catch (InvalidOperationException ex)
        {
            string key = ChromeHost.Failure(ex.Message);
            Status.Text = TryFindResource("YtFailure_" + key) as string ?? Label("Error");
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("SHA-256")) { Status.Text = ex.Message; }
        catch (InvalidDataException) { Status.Text = Label("InvalidVideo"); }
        catch (Exception ex)
        {
            Status.Text = Label("Error") + " " + ex.Message[..Math.Min(ex.Message.Length, 280)];
        }
        finally
        {
            timer.Stop();
            Delay.Visibility = Visibility.Collapsed;
            if (SavedFile == null) Check.Visibility = Visibility.Visible;
            if (checkOnly && ChromeHost.EnvironmentProxy is { } proxy)
                Status.Text += "  " + Label("Proxy") + " " + proxy;
            _active = null;
            Busy.Visibility = Cancel.Visibility = Visibility.Collapsed;
            Inputs.IsEnabled = Save.IsEnabled = true;
            if (_closeRequested) Close();
        }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", $"/select,\"{SavedFile}\""); }
        catch (Win32Exception ex) { Status.Text = ex.Message; }
    }

    private void Edit_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => _active?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_active == null) return;
        e.Cancel = _closeRequested = true;
        _active.Cancel();
    }
}
