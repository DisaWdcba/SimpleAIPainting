using System.Windows;
using MicuPaint.Views;

namespace MicuPaint;

public partial class MainWindow
{
    private DecodeView Decoder => (DecodeView)(DecodeHost.Content ??= new DecodeView());

    public MainWindow()
    {
        InitializeComponent();

        // 全窗口拖放参考图（对应网页版全页面 drag & drop）
        Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                SwitchTab(generate: true);
                GeneratePanel.AddImageFiles(files);
            }
        };
        DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
    }

    private void TabGenerate_Click(object sender, RoutedEventArgs e)
    {
        // The initially checked radio is loaded before the page hosts.
        if (DecodeHost == null) return;
        DecodeHost.Visibility = Visibility.Collapsed;
        GeneratePanel.Visibility = Visibility.Visible;
    }

    private void TabDecode_Click(object sender, RoutedEventArgs e)
    {
        _ = Decoder;
        GeneratePanel.Visibility = Visibility.Collapsed;
        DecodeHost.Visibility = Visibility.Visible;
    }

    public void SwitchTab(bool generate) => (generate ? TabGenerateBtn : TabDecodeBtn).IsChecked = true;

    /// <summary>把某张图带到 Base64 解析页（对应网页版 openAnyImageInDecoder）。</summary>
    public void OpenInDecoder(string dataUrl)
    {
        SwitchTab(generate: false);
        Decoder.LoadDataUrl(dataUrl);
    }

    /// <summary>历史记录「复用」：切回生成页并填入 prompt。</summary>
    public void ReusePrompt(string prompt)
    {
        SwitchTab(generate: true);
        GeneratePanel.SetPrompt(prompt);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow { Owner = this };
        win.ShowDialog();
        if (win.DataCleared)
            GeneratePanel.ResetAfterDataClear();
        else
            GeneratePanel.OnSettingsChanged();
    }

    private void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        var win = new HistoryWindow { Owner = this };
        win.ShowDialog();
    }

    private void OpenAbout_Click(object sender, RoutedEventArgs e)
    {
        var win = new AboutWindow { Owner = this };
        win.ShowDialog();
    }
}
