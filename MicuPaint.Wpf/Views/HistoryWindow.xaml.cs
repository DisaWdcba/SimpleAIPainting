using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MicuPaint.Services;

namespace MicuPaint.Views;

public partial class HistoryWindow
{
    private CancellationTokenSource? _refresh;
    private int _entryCount;

    public HistoryWindow()
    {
        InitializeComponent();
        ContentRendered += (_, _) => _ = RefreshAsync();
        Closed += (_, _) => _refresh?.Cancel();
    }

    private async Task RefreshAsync()
    {
        _refresh?.Cancel();
        using var refresh = new CancellationTokenSource();
        _refresh = refresh;
        var token = refresh.Token;
        try
        {
            var entries = await Task.Run(HistoryService.Load, token);
            token.ThrowIfCancellationRequested();
            var thumbnails = Render(entries);
            var pixels = (int)Math.Ceiling(52 * VisualTreeHelper.GetDpi(this).PixelsPerDip);
            await Parallel.ForEachAsync(thumbnails, new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = 3,
                TaskScheduler = TaskScheduler.Default,
            }, async (item, ct) =>
            {
                var bitmap = await LoadThumbnailAsync(item.Hit, pixels, ct);
                if (bitmap != null)
                    await Dispatcher.InvokeAsync(() =>
                        item.Target.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill },
                        System.Windows.Threading.DispatcherPriority.Background, ct);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_refresh == refresh) _refresh = null;
        }
    }

    private List<(HistoryHit Hit, Border Target)> Render(List<HistoryEntry> list)
    {
        var thumbnails = new List<(HistoryHit, Border)>();
        _entryCount = list.Count;
        CountRun.Text = $"({list.Count}/{HistoryService.Max})";
        ClearAllBtn.IsEnabled = list.Count > 0;
        ListPanel.Children.Clear();

        if (list.Count == 0)
        {
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 60, 0, 60) };
            var icon = PlaceholderIcon();
            ((FrameworkElement)icon).Margin = new Thickness(0, 0, 0, 8);
            ((Wpf.Ui.Controls.SymbolIcon)icon).FontSize = 30;
            empty.Children.Add(icon);
            empty.Children.Add(new TextBlock
            {
                Text = "暂无历史记录",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)FindResource("TextFaintBrush"),
            });
            ListPanel.Children.Add(empty);
            return thumbnails;
        }

        foreach (var entry in list)
        {
            // flex gap-3 p-2 rounded-lg bg-white hover:bg-slate-50 border border-slate-100
            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9),
                Margin = new Thickness(0, 0, 0, 7),
                BorderThickness = new Thickness(1),
                Style = HoverRowStyle,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 缩略图
            var thumbBorder = new Border
            {
                Width = 52, Height = 52,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Background = (Brush)FindResource("SurfaceSunkenBrush"),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            MicuPaint.Themes.Ui.RoundClip(thumbBorder, 8);
            var firstHit = entry.Hits.FirstOrDefault();
            thumbBorder.Child = PlaceholderIcon();
            if (firstHit != null && !string.IsNullOrEmpty(firstHit.Link))
                thumbnails.Add((firstHit, thumbBorder));
            Grid.SetColumn(thumbBorder, 0);
            grid.Children.Add(thumbBorder);

            // 文本
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var promptShort = entry.Prompt.Length > 80 ? entry.Prompt[..80] + "…" : entry.Prompt;
            textCol.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(promptShort) ? "(无 prompt)" : promptShort,
                FontSize = 12.5,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                FontStyle = string.IsNullOrEmpty(promptShort) ? FontStyles.Italic : FontStyles.Normal,
                Foreground = (Brush)FindResource(string.IsNullOrEmpty(promptShort) ? "TextFaintBrush" : "TextBodyBrush"),
                ToolTip = entry.Prompt.Length > 80 ? entry.Prompt : null,
            });
            textCol.Children.Add(new TextBlock
            {
                Text = $"{(string.IsNullOrEmpty(entry.Model) ? "?" : entry.Model)} · {(string.IsNullOrEmpty(entry.Size) ? "?" : entry.Size)} · {entry.Hits.Count}张 · {HistoryService.FormatRelativeTime(entry.Ts)}",
                FontSize = 10.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = (Brush)FindResource("TextFaintBrush"),
            });
            Grid.SetColumn(textCol, 1);
            grid.Children.Add(textCol);

            // 操作
            var ops = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) };
            if (!string.IsNullOrEmpty(entry.Prompt))
            {
                var reuseBtn = SmallButton("复用", false);
                reuseBtn.ToolTip = "把这条 prompt 填回输入框";
                reuseBtn.Click += (_, _) =>
                {
                    (Owner as MainWindow)?.ReusePrompt(entry.Prompt);
                    Close();
                };
                ops.Children.Add(reuseBtn);
            }
            if (firstHit != null && !string.IsNullOrEmpty(firstHit.Link))
            {
                var openBtn = SmallButton("打开", false);
                openBtn.Margin = new Thickness(0, 4, 0, 0);
                openBtn.Click += (_, _) => OpenHit(firstHit);
                ops.Children.Add(openBtn);
            }
            var delBtn = SmallButton("删除", true);
            delBtn.Margin = new Thickness(0, 4, 0, 0);
            delBtn.Click += async (_, _) => { HistoryService.Delete(entry.Id); await RefreshAsync(); };
            ops.Children.Add(delBtn);
            Grid.SetColumn(ops, 2);
            grid.Children.Add(ops);

            row.Child = grid;
            ListPanel.Children.Add(row);
        }
        return thumbnails;
    }

    private UIElement PlaceholderIcon() => new Wpf.Ui.Controls.SymbolIcon
    {
        Symbol = Wpf.Ui.Controls.SymbolRegular.Image24,
        FontSize = 20,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = (Brush)FindResource("TextFaintBrush"),
    };

    private Style HoverRowStyle => _hoverRowStyle ??= BuildHoverRowStyle();
    private Style? _hoverRowStyle;

    private static Style BuildHoverRowStyle()
    {
        var st = new Style(typeof(Border));
        st.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("SurfaceBrush")));
        st.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("LineSoftBrush")));
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush")));
        st.Triggers.Add(hover);
        return st;
    }

    private static async Task<BitmapSource?> LoadThumbnailAsync(HistoryHit hit, int pixels, CancellationToken token)
    {
        try
        {
            using Stream source = hit.Link switch
            {
                var link when link.StartsWith("data:", StringComparison.OrdinalIgnoreCase) =>
                    new MemoryStream(ImageUtils.NormalizeToDataUrl(link).Bytes, writable: false),
                var link when link.StartsWith("http", StringComparison.OrdinalIgnoreCase) =>
                    new MemoryStream(await ApiClient.DownloadBytes(link, token), writable: false),
                _ when hit.IsData => File.Open(hit.Link, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete),
                _ => Stream.Null,
            };
            token.ThrowIfCancellationRequested();
            return ImageUtils.LoadThumbnail(source, pixels);
        }
        catch { }
        return null;
    }

    private static void OpenHit(HistoryHit hit)
    {
        try
        {
            if (hit.IsData && File.Exists(hit.Link))
                Process.Start(new ProcessStartInfo(hit.Link) { UseShellExecute = true });
            else if (hit.IsData && hit.Link.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var decoded = ImageUtils.NormalizeToDataUrl(hit.Link);
                var ext = decoded.Mime.Split('/').LastOrDefault() ?? "png";
                if (ext.Equals("jpeg", StringComparison.OrdinalIgnoreCase)) ext = "jpg";
                var path = Path.Combine(Path.GetTempPath(), $"micu-history-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{ext}");
                File.WriteAllBytes(path, decoded.Bytes);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else if (hit.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(hit.Link) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>品牌色描边小按钮；danger = 玫红描边（删除）。</summary>
    private static Button SmallButton(string text, bool danger)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource(danger ? "DangerGhostButton" : "MetaChipButton"),
            FontSize = 11,
            Padding = new Thickness(9, 2, 9, 3),
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (danger)
        {
            btn.SetResourceReference(Control.ForegroundProperty, "RoseBrush");
            btn.SetResourceReference(Control.BorderBrushProperty, "RoseLineBrush");
            MicuPaint.Themes.Ui.SetCornerRadius(btn, new CornerRadius(5));
        }
        return btn;
    }

    // ---------- 清空全部（页内二次确认，对应网页 confirm()）----------

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        var n = _entryCount;
        if (n == 0) return;
        ClearConfirmText.Text = $"确认清空全部 {n} 条历史记录？";
        ClearConfirmPanel.Visibility = Visibility.Visible;
        ClearAllBtn.Visibility = Visibility.Collapsed;
    }

    private void ClearCancel_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmPanel.Visibility = Visibility.Collapsed;
        ClearAllBtn.Visibility = Visibility.Visible;
    }

    private async void ClearConfirm_Click(object sender, RoutedEventArgs e)
    {
        ClearCancel_Click(sender, e);
        HistoryService.ClearAll();
        await RefreshAsync();
    }
}
