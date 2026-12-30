using System.Diagnostics;
using System.IO;
using System.Windows;

namespace RenderPard.UI;

public partial class YouTubeHelpWindow : Window
{
    public YouTubeHelpWindow() => InitializeComponent();

    private void OpenExtension_Click(object sender, RoutedEventArgs e)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "RenderPard.Chrome");
        try { Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }
}
