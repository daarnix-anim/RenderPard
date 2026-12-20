using System.IO;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class MontageWindow
{
    private readonly List<EditorPreset> _profiles = [], _userProfiles = [];
    private static string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RenderPard", "montage-presets.json");

    private void LoadProfiles()
    {
        _profiles.AddRange([
            new(L("Исходный","Source"),1920,1080,30,new()),
            new(L("Горизонтальный","Landscape"),1920,1080,30,new(true)),
            new(L("Вертикальный","Portrait"),1080,1920,30,new(true)),
            new(L("Квадрат","Square"),1080,1080,30,new(true)),
            new(L("Сторис","Stories"),1080,1920,30,new(true),0,8000),
            new("Telegram · WebM",512,512,30,new(),0,450,false,true)
        ]);
        try
        {
            if (File.Exists(ProfilePath))
                _userProfiles.AddRange((JsonSerializer.Deserialize<EditorPreset[]>(File.ReadAllText(ProfilePath)) ?? [])
                    .Where(p => p != null && p.IsValid()).DistinctBy(p => p.Name,StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) { Notify(ex.Message); }
        _profiles.AddRange(_userProfiles);
        Profiles.ItemsSource = _profiles.ToArray();
    }

    private void PickProfile(object sender,SelectionChangedEventArgs e)
    {
        if (_refresh || Profiles.SelectedItem is not EditorPreset preset) return;
        if (_busy || _recording != null)
        {
            _refresh=true;
            Profiles.SelectedItem = _profiles.FirstOrDefault(p => p.Name==_project.Profile?.Name) ?? _profiles[0];
            _refresh=false;
            return;
        }
        Pause();
        HideSource(sender,e);
        if (preset == _profiles[0])
        {
            var first = _project.Clips.FirstOrDefault(c => _project.IsVideo(c.Lane));
            if (first != null)
            {
                var src=first.Source;
                preset=preset with { Width=Math.Clamp(src.Width & ~1,2,8192), Height=Math.Clamp(src.Height & ~1,2,8192),
                    Fps=src.Fps is >=1 and <=120 ? src.Fps : 30 };
            }
            Commit(_project.UseProfile(preset) with { Profile=null, FixedCanvas=false },_selected);
        }
        else Commit(_project.UseProfile(preset),_selected);
    }

    private void StoreProfiles(List<EditorPreset> items, EditorPreset? chosen)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath)!);
        string temporary = ProfilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(items));
            File.Move(temporary,ProfilePath,true);
        }
        finally { RenderPard.Core.OutputPaths.TryDelete(temporary); }
        _refresh=true;
        _profiles.RemoveAll(_userProfiles.Contains);
        _userProfiles.Clear();
        _userProfiles.AddRange(items);
        _profiles.AddRange(items);
        Profiles.ItemsSource=_profiles.ToArray();
        _refresh=false;
        if (chosen != null) Commit(_project with { Profile=chosen, FixedCanvas=true, DefaultFrame=chosen.Frame,
            Width=chosen.Width, Height=chosen.Height, Fps=chosen.Fps },_selected);
        else Commit(_project with { Profile=_project.Profile != null && !_profiles.Contains(_project.Profile) ? null : _project.Profile },_selected);
    }

    private void SaveProfile(object sender,RoutedEventArgs e)
    {
        var name=PresetName.Text.Trim();
        if (name.Length==0) { MessageBox.Show(this,L("Введите имя пресета.","Enter a preset name.")); return; }
        var previous=_profiles.FirstOrDefault(p => p.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
        if (previous != null && !_userProfiles.Contains(previous))
        { MessageBox.Show(this,L("Выберите другое имя для копии встроенного пресета.","Choose a new name for this preset.")); return; }
        bool sticker=ExportType.SelectedIndex==1;
        double rate=.45;
        if (!sticker && (!Parse(Bitrate.Text,out rate) || rate is < .1 or > 500))
        { MessageBox.Show(this,L("Битрейт от 0,1 до 500 Мбит/с.","Use 0.1 to 500 Mbps.")); return; }
        var frame=Selected is { } clip && _project.IsVideo(clip.Lane) ? clip.Frame : _project.DefaultFrame;
        var preset=new EditorPreset(name,_project.Width,_project.Height,_project.Fps,frame,Codec.SelectedIndex,
            (int)Math.Round(rate*1000),!sticker && NoAudio.IsChecked!=true,sticker);
        if (sticker) preset=preset with { Width=StickerSize().Width, Height=StickerSize().Height, Fps=StickerSize().Fps };
        if (previous!=null && MessageBox.Show(this,L("Обновить пресет ","Update preset ")+name+"?",Title,MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
        try
        {
            StoreProfiles([.. _userProfiles.Where(p => p!=previous),preset],preset);
            Notify(L("Пресет сохранён · ","Preset saved · ")+name);
            ExportPanel.Visibility=Visibility.Collapsed;
        }
        catch(Exception ex) { MessageBox.Show(this,ex.Message,Title); }
    }

    private void DeleteProfile(object sender,RoutedEventArgs e)
    {
        var entry=_userProfiles.FirstOrDefault(p => p.Name.Equals(PresetName.Text.Trim(),StringComparison.OrdinalIgnoreCase));
        if (entry==null) { MessageBox.Show(this,L("Введите имя своего пресета.","Enter a custom preset name.")); return; }
        if (MessageBox.Show(this,L("Удалить пресет ","Delete preset ")+entry.Name+"?",Title,MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
        try { StoreProfiles(_userProfiles.Where(p => p!=entry).ToList(),null); PresetName.Text=""; }
        catch(Exception ex) { MessageBox.Show(this,ex.Message,Title); }
    }

    private void OutputChanged(object sender,SelectionChangedEventArgs e)
    {
        if (IsLoaded) UpdateOutput();
    }

    private (int Width,int Height,double Fps) StickerSize() => _project.StickerSize();
    private void UpdateOutput()
    {
        bool sticker=ExportType.SelectedIndex==1;
        StickerSettings.Visibility=sticker ? Visibility.Visible : Visibility.Collapsed;
        Mp4Settings.Visibility=sticker ? Visibility.Collapsed : Visibility.Visible;
        ExportButton.Content=sticker ? L("Экспорт WebM…","Export WebM…") : FindResource("MontageSaveMp4");
        ExportInfo.Text=FormatLabel.Text + "    " + Stamp(_project.Duration);
        if (_project.Duration<=0) ExportInfo.Text += L("  ·  Добавьте видео для экспорта","  ·  Add video for export");
        if (!sticker) return;
        var size=StickerSize();
        ExportInfo.Text=$"{size.Width} × {size.Height}  ·  {size.Fps} fps  ·  VP9  ·  ≤ 256 KB";
        int count=_project.StickerRanges().Count();
        StickerHint.Text=L($"Набор из {count} шт. по клипам первой видеодорожки. Длинные клипы делятся на части до 3 с. Один стикер — до 3 с от начала выбранного клипа. Без звука.",
            $"{count} stickers from the first video track, split into parts up to 3 s. Single sticker uses up to 3 s from the selected clip start. No audio.");
    }

    private async void ExportStickers()
    {
        if (_busy || _closed) return;
        var snapshot=Snapshot();
        try
        {
            if (StickerMode.SelectedIndex==1)
            {
                var clip=Selected is { } c && snapshot.IsVideo(c.Lane) ? c :
                    snapshot.Clips.FirstOrDefault(v => snapshot.IsVideo(v.Lane) && v.Start<=_time && v.End>_time);
                if (clip==null) { MessageBox.Show(this,L("Выберите видеоклип.","Select a video clip.")); return; }
                var file=new SaveFileDialog { Filter="WebM|*.webm", DefaultExt=".webm", FileName="Sticker.webm" };
                if (file.ShowDialog(this)!=true) return;
                var job=snapshot.CreateSticker(file.FileName,clip.Start,Math.Min(clip.End,clip.Start+3));
                job.AllowOverwrite=File.Exists(file.FileName);
                _enqueue(job);
                job.PropertyChanged+=ReportExport;
                Notify(L("В очереди · ","Queued · ")+job.TargetFilePath);
            }
            else
            {
                int count = snapshot.StickerRanges().Count();
                if (count > 50 && MessageBox.Show(this,L($"Добавить {count} стикеров в очередь?", $"Queue {count} stickers?"),
                    Title,MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                var folder=new OpenFolderDialog { Title=L("Папка для набора стикеров","Sticker pack folder") };
                if (folder.ShowDialog(this)!=true) return;
                string directory=folder.FolderName;
                _busy=true;
                ExportButton.IsEnabled=false;
                try
                {
                    var token=_stop.Token;
                    var jobs=await Task.Run(() => snapshot.StickerRanges().Select((range,i) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return snapshot.CreateSticker(Path.Combine(directory,$"Sticker_{i+1:D3}.webm"),range.Start,range.End);
                    }).ToArray(),token);
                    if (_closed || !ExportPanel.IsVisible) return;
                    int done=0, failed=0;
                    void Completed(object? s,PropertyChangedEventArgs args)
                    {
                        if (args.PropertyName!=nameof(TranscodeTask.Status) || s is not TranscodeTask task ||
                            task.Status is not (TranscodeTaskStatus.Completed or TranscodeTaskStatus.Failed or TranscodeTaskStatus.Cancelled)) return;
                        task.PropertyChanged-=Completed;
                        if (_closed) return;
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (task.Status!=TranscodeTaskStatus.Completed) failed++;
                            done++;
                            Notify(L($"Стикеры · готово {done-failed} из {count} · ошибок или отмен {failed}",
                                $"Stickers · completed {done-failed} of {count} · failed or cancelled {failed}"));
                        });
                    }
                    foreach (var job in jobs)
                    {
                        job.PropertyChanged += Completed;
                        _enqueue(job);
                    }
                }
                finally { _busy=false; ExportButton.IsEnabled=true; }
                Notify(L("Стикеров в очереди · ","Stickers queued · ")+count);
            }
            ExportPanel.Visibility=Visibility.Collapsed;
        }
        catch(OperationCanceledException) { }
        catch(Exception ex) { if (!_closed) MessageBox.Show(this,ex.Message,Title); }
    }
}
