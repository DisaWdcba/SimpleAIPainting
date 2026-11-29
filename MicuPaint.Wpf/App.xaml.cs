using System.Windows;
using MicuPaint.Services;

namespace MicuPaint;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppState.Load();
        AppState.ApplyCommandLineOverrides(e.Args);
        ThemeService.Apply(AppState.Options.Theme);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppState.Save();
        base.OnExit(e);
    }
}
