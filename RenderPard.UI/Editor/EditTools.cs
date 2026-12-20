using System.IO;
using System.Windows.Controls.Primitives;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private IEnumerable<Lane> OrderedRows() => _project.Lanes.Where(_project.IsVideo).Reverse()
        .Concat(_project.Lanes.Where(l => !_project.IsVideo(l)));

    private void RowsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refresh) return;
        _refresh = true;
        CreateMixer();
        _refresh = false;
    }

    private void AddVideoLane(object sender, RoutedEventArgs e) => AddLane(true);
    private void AddAudioLane(object sender, RoutedEventArgs e) => AddLane(false);
    private void AddLane(bool video) => TryEdit(() =>
    {
        Commit(_project.AddTrack(video), _selected);
        RowScroll.Value = video ? 0 : RowScroll.Maximum;
    });

    private void ToggleRipple(object sender, RoutedEventArgs e)
    {
        bool enabled = RippleBox.IsChecked == true;
        RippleBox.IsChecked = _project.Ripple;
        TryEdit(() => Commit(_project with { Ripple = enabled }, _selected));
    }

    private void ToggleStretch(object sender, RoutedEventArgs e)
    {
        Timeline.StretchEdge = !Timeline.StretchEdge;
        StretchButton.Foreground = Timeline.StretchEdge ? Brushes.Orange : Brushes.White;
        EditHint.Text = Timeline.StretchEdge ? L("Тяните край для смены скорости","Drag an edge to change speed") : L("Тяните край для обрезки","Drag an edge to trim");
        Timeline.Focus();
    }

    private static readonly string[] Actions = App.Settings.Language == "en-US" ? ["Split", "Rate stretch", "Ripple", "In", "Out", "Delete", "Play / pause"] : ["Разрезать", "Растянуть", "Схлопывать", "Начало", "Конец", "Удалить", "Пуск / пауза"];
    private static readonly Key[] Defaults = [Key.C, Key.R, Key.G, Key.I, Key.O, Key.Delete, Key.Space];
    private Key[] _keys = Defaults.ToArray();
    private static string KeyFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RenderPard", "editor-keys.json");
    private void ReadKeys()
    {
        try
        {
            if (File.Exists(KeyFile) && JsonSerializer.Deserialize<Key[]>(File.ReadAllText(KeyFile)) is { } keys &&
                keys.Length == Defaults.Length && keys.Distinct().Count() == keys.Length && keys.All(k => Enum.IsDefined(k)))
                _keys = keys;
        }
        catch (Exception ex) { Notify(ex.Message); }
        KeyLabels();
    }

    private void KeyLabels()
    {
        SourceInButton.Content = _keys[3].ToString();
        SourceOutButton.Content = _keys[4].ToString();
        SplitButton.ToolTip = _keys[0].ToString();
        StretchButton.ToolTip = _keys[1].ToString();
        RippleBox.ToolTip = _keys[2].ToString();
        PlayButton.ToolTip = _keys[6].ToString();
        ShortcutInfo.Text = $"{_keys[6]}  {Actions[6]}    {_keys[0]}  {Actions[0]}    {_keys[1]}  {Actions[1]}    {_keys[2]}  {Actions[2]}";
        MarkInButton.Content = L("Вход","In") + $" [{_keys[3]}]";
        MarkOutButton.Content = L("Выход","Out") + $" [{_keys[4]}]";
    }

    private void ConfigureKeys(object sender, RoutedEventArgs e)
    {
        Pause();
        if (_source != null) StopSource();
        var panel = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window { Owner = this, Title = L("Горячие клавиши","Shortcuts"), Content = panel,
            Width = 340, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, ResizeMode = System.Windows.ResizeMode.NoResize };
        var choices = Enum.GetValues<Key>().Where(k => k is >= Key.A and <= Key.Z or >= Key.F1 and <= Key.F12
            or >= Key.D0 and <= Key.D9 or Key.Delete or Key.Space or Key.Back).Distinct().ToList();
        var boxes = new List<ComboBox>();
        for (int i = 0; i < Actions.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0,4,0,4) };
            var box = new ComboBox { ItemsSource = choices, SelectedItem = _keys[i], Width = 105 };
            boxes.Add(box);
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = Actions[i], VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White });
            panel.Children.Add(row);
        }
        var reset = new Button { Content = L("По умолчанию","Reset defaults"), Margin = new Thickness(0,12,0,6) };
        reset.Click += (_,_) => { for (int i = 0; i < boxes.Count; i++) boxes[i].SelectedItem = Defaults[i]; };
        panel.Children.Add(reset);
        var save = new Button { Content = L("Сохранить","Save") };
        save.Click += (_,_) =>
        {
            var keys = boxes.Select(b => (Key)b.SelectedItem).ToArray();
            if (keys.Distinct().Count() != keys.Length) { MessageBox.Show(dialog,L("Одна клавиша назначена дважды.","Duplicate key assignment.")); return; }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
                File.WriteAllText(KeyFile, JsonSerializer.Serialize(keys));
                _keys = keys;
                KeyLabels();
                dialog.Close();
            }
            catch (Exception ex) { MessageBox.Show(dialog,ex.Message); }
        };
        panel.Children.Add(save);
        dialog.ShowDialog();
    }

    private Action? _applyFields;

    private void ShowEffects(EditClip clip)
    {
        Effects.Children.Clear();
        bool video = _project.IsVideo(clip.Lane);
        bool audio = clip.Source.HasAudio && !clip.VideoOnly;
        TextBox Field(string title, string value, bool show)
        {
            var row = new DockPanel { Margin = new Thickness(0,4,0,0) };
            var input = new TextBox { Text = value, Width = 75 };
            input.LostKeyboardFocus += (_,_) =>
            {
                if (!_refresh && Effects.IsAncestorOf(input) && _selected == clip.Id) _applyFields?.Invoke();
            };
            DockPanel.SetDock(input,Dock.Right);
            row.Children.Add(input);
            row.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Caption") });
            if (show) Effects.Children.Add(row);
            return input;
        }
        var rate = Field(L("Скорость ×","Speed ×"), Seconds(clip.Rate), true);
        var size = Field(L("Масштаб, %","Scale, %"), Seconds(clip.Scale * 100), video);
        var x = Field(L("Слева, %","Left, %"), Seconds(clip.X * 100), video);
        var y = Field(L("Сверху, %","Top, %"), Seconds(clip.Y * 100), video);
        var enter = Field(L("Видео вход, с","Video fade in, s"), Seconds(clip.FadeIn), video);
        var exit = Field(L("Затухание, с","Video fade out, s"), Seconds(clip.FadeOut), video);
        var color = Field(L("Цвет HEX","Color HEX"), clip.Color, video);
        if (video)
        {
            var colors = new UniformGrid { Rows = 1, Margin = new Thickness(0,5,0,0) };
            foreach (string hex in new[] { "000000", "FFFFFF", "23263A", "A52C44", "236FAA", "FFB54A" })
            {
                var swatch = new Button { Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#"+hex)), Height = 18, ToolTip = hex };
                swatch.Click += (_,_) => { color.Text = hex; _applyFields?.Invoke(); };
                colors.Children.Add(swatch);
            }
            Effects.Children.Add(colors);
        }
        var up = Field(L("Звук вход, с","Audio fade in, s"), Seconds(clip.AudioIn), audio);
        var down = Field(L("Звук выход, с","Audio fade out, s"), Seconds(clip.AudioOut), audio);
        var hint = new TextBlock { Text = L("Enter или Tab — сохранить значение","Enter or Tab to save a value"),
            Style = (Style)FindResource("Caption"), Margin = new Thickness(0,7,0,0), TextWrapping = TextWrapping.Wrap };
        Effects.Children.Add(hint);
        _applyFields = () => TryEdit(() =>
        {
            if (_selected != clip.Id || _refresh) return;
            double Value(TextBox box) => Parse(box.Text, out double n) ? n : throw new InvalidDataException(L("Проверьте число.","Check your value."));
            var current = _project.Find(clip.Id)!;
            var updated = current with { Rate = Value(rate), Scale = Value(size)/100, X = Value(x)/100, Y = Value(y)/100,
                FadeIn = Value(enter), FadeOut = Value(exit), AudioIn = Value(up), AudioOut = Value(down),
                Color = color.Text.Trim().TrimStart('#') };
            if (updated == current) return;
            var next = _project.Update(updated);
            Pause();
            Commit(next,clip.Id,"properties"+clip.Id);
            ClipMeta.Text = $"{Stamp(updated.Length)}  /  {Stamp(updated.Source.Duration)}";
            TotalText.Text = Stamp(_project.Duration);
            RefreshScale();
            Sync(true);
        });
    }
}
