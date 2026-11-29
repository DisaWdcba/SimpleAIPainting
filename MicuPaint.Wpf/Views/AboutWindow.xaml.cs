using System.Diagnostics;
using System.Reflection;
using System.Windows;

namespace MicuPaint.Views;

public partial class AboutWindow
{
    public AboutWindow()
    {
        InitializeComponent();
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v != null) VersionRun.Text = $"  v{v.Major}.{v.Minor}.{v.Build}";
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/DisaWdcba/SimpleAIPainting") { UseShellExecute = true });
        }
        catch { }
    }
}
