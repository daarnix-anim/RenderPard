using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RenderPard.Core.Models;

namespace RenderPard.UI.Editor;

public partial class FrameWindow : Window
{
    private readonly EditSequence _project;
    private readonly EditClip? _clip;
    private readonly PreviewCache _cache;
    private readonly double _position;
    private bool _ready, _fill;
    private Point _origin;
    private double _x, _y;
    internal EditSequence? Result { get; private set; }
    private static string L(string ru,string en) => App.Settings.Language == "en-US" ? en : ru;
    private Framing Frame => new(_fill,Zoom.Value,PanX.Value,PanY.Value);

    internal FrameWindow(EditSequence project, EditClip? clip, double time, PreviewCache cache)
    {
        _project = project;
        _clip = clip;
        _cache = cache;
        InitializeComponent();
        _position = clip != null && time >= clip.Start && time < clip.End ? time-clip.Start : 0;
        Picture.Cache = cache;
        cache.ProxyReady += Ready;
        Picture.Message += message => Info.Text = message;
        ClipLabel.Text = clip?.Source.Name ?? L("Новый проект","New project");
        FormatTitle.Text = L("Формат проекта","Project format");
        Landscape.ToolTip = L("Горизонтальный","Landscape") + " 1920 × 1080";
        Portrait.ToolTip = L("Вертикальный","Portrait") + " 1080 × 1920";
        Square.ToolTip = L("Квадрат","Square") + " 1080 × 1080";
        Original.Content = L("Исходник","Original");
        Original.IsEnabled = clip != null;
        Empty.Text = clip == null ? L("Размер для будущих клипов","Size for new clips") : "";
        FitButton.Content = L("Вписать","Fit");
        FillButton.Content = L("Заполнить","Fill");
        Help.Text = L("Ширина × высота в пикселях. Чётные, 2–8192.","Width × height in pixels. Even, 2–8192.");
        CenterButton.Content = L("По центру · сброс масштаба","Center and reset zoom");
        ApplyButton.Content = L("Применить","Apply");
        All.Content = L("Кадрировать все видеоклипы","Frame all video clips");
        Scope.Text = L("Размер меняется для всего проекта. Область кадра — для выбранного клипа.","Size applies to the whole project. Framing applies to the selected clip.");
        All.IsChecked = clip == null;
        All.IsEnabled = clip != null;
        var frame = clip?.Frame ?? project.DefaultFrame;
        _fill = frame.Fill;
        Zoom.Value = frame.Zoom;
        PanX.Value = frame.X;
        PanY.Value = frame.Y;
        SetSize(project.Width,project.Height);
    }

    private void Ready(string path) { if (path == _clip?.Source.Path) Refresh(); }
    protected override void OnClosed(EventArgs e)
    {
        _cache.ProxyReady -= Ready;
        Picture.Close();
        base.OnClosed(e);
    }
    private void SetSize(int width,int height)
    {
        _ready = false;
        W.Text = width.ToString();
        H.Text = height.ToString();
        _ready = true;
        Refresh();
    }
    private bool ReadSize(out int w,out int h)
    {
        int.TryParse(W.Text,out w);
        int.TryParse(H.Text,out h);
        return w is >= 2 and <= 8192 && h is >= 2 and <= 8192 && ((w|h)&1)==0;
    }
    private void Refresh()
    {
        if (!_ready) return;
        ApplyButton.IsEnabled = ReadSize(out int w,out int h);
        if (!ApplyButton.IsEnabled) { Info.Text = Help.Text; return; }
        FitButton.Foreground = !_fill ? Brushes.Orange : Brushes.White;
        FillButton.Foreground = _fill ? Brushes.Orange : Brushes.White;
        PanPanel.IsEnabled = CenterButton.IsEnabled = _fill;
        Picture.Cursor = _fill ? Cursors.SizeAll : Cursors.Arrow;
        ZoomLabel.Text = L("Увеличение","Zoom") + $"   {Zoom.Value:0.00}×";
        Picture.Width = w;
        Picture.Height = h;
        Info.Text = $"{w} × {h}";
        if (_clip == null) return;
        var area = Frame.Area(_clip.Source,w,h);
        Info.Text += _fill ? $"   ·   {area.Width} × {area.Height}   ·   " +
            L("Тяните кадр, колесо — масштаб","Drag to pan, scroll to zoom") : L("   ·   Исходник целиком","   ·   Full source");
        var sample = _clip with { Lane=Lane.Video, Start=0, Scale=1, Frame=Frame, VideoOnly=true,
            FadeIn=0, FadeOut=0, Dissolve=0, Crossfade=0, Previous=Guid.Empty };
        Picture.SetSequence(new EditSequence { Width=w, Height=h, Clips=[sample] });
        Picture.Sync(_position,false);
    }

    private void ResizeFrame(object sender, TextChangedEventArgs e) => Refresh();
    private void Changed(object sender,RoutedPropertyChangedEventArgs<double> e) => Refresh();
    private void Preset(object sender,RoutedEventArgs e)
    {
        string[] pair = ((string)((Button)sender).Tag).Split('x');
        SetSize(int.Parse(pair[0]),int.Parse(pair[1]));
    }
    private void Swap(object sender,RoutedEventArgs e) { if (ReadSize(out int w,out int h)) SetSize(h,w); }
    private void Fit(object sender,RoutedEventArgs e) { _fill=false; Refresh(); }
    private void FillFrame(object sender,RoutedEventArgs e) { _fill=true; Refresh(); }
    private void Center(object sender,RoutedEventArgs e)
    {
        _ready=false;
        PanX.Value = PanY.Value = .5;
        Zoom.Value=1;
        _ready=true;
        Refresh();
    }
    private void OriginalSize(object sender,RoutedEventArgs e)
    {
        if (_clip == null) return;
        _fill=false;
        SetSize(_clip.Source.Width & ~1,_clip.Source.Height & ~1);
    }
    private void Wheel(object sender,MouseWheelEventArgs e)
    {
        _fill=true;
        Zoom.Value *= e.Delta>0 ? 1.1 : 1/1.1;
        Refresh();
        e.Handled=true;
    }
    private void PanStart(object sender,MouseButtonEventArgs e)
    {
        if (!_fill) return;
        _origin=e.GetPosition(Picture);
        _x=PanX.Value;
        _y=PanY.Value;
        Picture.CaptureMouse();
    }
    private void PanMove(object sender,MouseEventArgs e)
    {
        if (!Picture.IsMouseCaptured || _clip==null || !ReadSize(out int w,out int h)) return;
        var delta=e.GetPosition(Picture)-_origin;
        var src=_clip.Source;
        var area=Frame.Area(src,w,h);
        _ready=false;
        if (area.Width<src.Width) PanX.Value=_x-delta.X*area.Width/w/(src.Width-area.Width);
        if (area.Height<src.Height) PanY.Value=_y-delta.Y*area.Height/h/(src.Height-area.Height);
        _ready=true;
        Refresh();
    }
    private void PanEnd(object sender,MouseButtonEventArgs e) => Picture.ReleaseMouseCapture();
    private void KeyPressed(object sender,KeyEventArgs e) { if (e.Key==Key.Escape) Close(); }
    private void Apply(object sender,RoutedEventArgs e)
    {
        if (!ReadSize(out int w,out int h)) return;
        bool all = All.IsChecked == true;
        Result = _project with
        {
            Width=w, Height=h, FixedCanvas=true,
            DefaultFrame=all ? Frame : _project.DefaultFrame,
            Clips=_project.Clips.Select(c => _project.IsVideo(c.Lane) && (all || c.Id==_clip?.Id)
                ? c with { Frame=Frame } : c).ToArray()
        };
        DialogResult=true;
    }
}
