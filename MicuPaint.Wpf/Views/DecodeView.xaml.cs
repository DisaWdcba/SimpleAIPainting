using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using MicuPaint.Services;
using Microsoft.Win32;

namespace MicuPaint.Views;

public partial class DecodeView
{
    private DecodedBase64? _decoded;
    private int _request;

    public DecodeView()
    {
        InitializeComponent();
        InputBox.TextChanged += (_, _) =>
        {
            if (DecodeButton.IsEnabled) return;
            ++_request;
            DecodeButton.IsEnabled = true;
            SetStatus("", null);
        };
    }

    public void LoadDataUrl(string dataUrl)
    {
        InputBox.Text = dataUrl;
        _ = DecodeAsync();
    }

    private async void Decode_Click(object sender, RoutedEventArgs e) => await DecodeAsync();

    private async Task DecodeAsync()
    {
        var request = ++_request;
        var input = InputBox.Text;
        DecodeButton.IsEnabled = false;
        ResetPreview();
        SetStatus("正在解析…", null);
        try
        {
            var (decoded, bmp) = await Task.Run(() =>
            {
                var data = ImageUtils.NormalizeToDataUrl(input);
                var bitmap = ImageUtils.TryLoadBitmap(data.Bytes)
                             ?? throw new Exception("字节流不是可识别的图像格式");
                return (data, bitmap);
            });
            if (request != _request) return;
            _decoded = decoded;
            PreviewImage.Source = bmp;
            MetaMime.Text = decoded.Mime;
            MetaSize.Text = $"{Math.Round(decoded.B64.Length * 0.75 / 1024)} KB";
            MetaDims.Text = $"{bmp.PixelWidth} × {bmp.PixelHeight}";
            MetaChars.Text = decoded.B64.Length.ToString("N0");
            PreviewPanel.Visibility = Visibility.Visible;
            SetStatus("解析成功", true);
        }
        catch (Exception ex)
        {
            if (request == _request) SetStatus(ex.Message, false);
        }
        finally
        {
            if (request == _request) DecodeButton.IsEnabled = true;
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ++_request;
        InputBox.Clear();
        ResetPreview();
        DecodeButton.IsEnabled = true;
        SetStatus("", null);
    }

    private void ResetPreview()
    {
        _decoded = null;
        PreviewImage.Source = null;
        PreviewPanel.Visibility = Visibility.Collapsed;
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_decoded == null) return;
        var ext = _decoded.Mime.Split('/')[1];
        if (ext == "jpeg") ext = "jpg";
        var dlg = new SaveFileDialog
        {
            FileName = "image." + ext,
            Filter = $"图片 (*.{ext})|*.{ext}|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.WriteAllBytes(dlg.FileName, _decoded.Bytes);
                SetStatus("已保存到 " + dlg.FileName, true);
            }
            catch (Exception ex) { SetStatus("保存失败：" + ex.Message, false); }
        }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_decoded == null) return;
        try
        {
            var ext = _decoded.Mime.Split('/')[1];
            if (ext == "jpeg") ext = "jpg";
            var path = Path.Combine(Path.GetTempPath(), $"micu-preview-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{ext}");
            File.WriteAllBytes(path, _decoded.Bytes);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus("打开失败：" + ex.Message, false); }
    }

    private void PreviewImage_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        OpenExternal_Click(sender, e);

    private void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source is not System.Windows.Media.Imaging.BitmapSource bmp) return;
        try
        {
            Clipboard.SetImage(bmp);
            SetStatus("已复制图片到剪贴板", true);
        }
        catch (Exception ex) { SetStatus("复制失败：" + ex.Message, false); }
    }

    private void SetStatus(string msg, bool? ok)
    {
        StatusText.Text = msg;
        StatusText.Foreground = ok switch
        {
            true => (Brush)FindResource("SuccessBrush"),
            false => (Brush)FindResource("RoseBrush"),
            _ => (Brush)FindResource("TextMutedBrush"),
        };
    }
}
