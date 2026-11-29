using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MicuPaint.Services;
using Microsoft.Win32;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace MicuPaint.Views;

/// <summary>一张参考图（对应网页版 images[] 元素）。</summary>
public class RefImage
{
    public required byte[] Bytes { get; set; }
    public required string Mime { get; set; }
    public required string FileName { get; set; }
    public long OriginalSize { get; set; }
    public bool Compressed { get; set; }
    public required BitmapSource Bitmap { get; init; }
    public int NaturalWidth => Bitmap.PixelWidth;
    public int NaturalHeight => Bitmap.PixelHeight;

    // 涂抹遮罩：保存 InkCanvas 笔画 + 编辑时的显示尺寸（用于换算到原图坐标）
    public StrokeCollection Strokes { get; set; } = new();
    public double MaskDisplayW { get; set; }
    public double MaskDisplayH { get; set; }
    public bool HasMask => Strokes.Count > 0;
}

public partial class GenerateView
{
    private const string ProModel = "gpt-image-2-pro";
    private const string NonProModel = "gpt-image-2";
    private const int ReferenceJsonTargetBytes = 3 * 1024 * 1024;
    private const int ReferenceJsonOverheadBytes = 128 * 1024;

    // Value 为 null 表示分组标题（对应网页版 <optgroup label>）
    private static readonly (string? Value, string Label)[] SizePresets =
    {
        (null, "1K · OpenAI native"),
        ("1024x1024", "1024×1024 · 1:1"),
        ("1024x1536", "1024×1536 · 2:3 竖"),
        ("1536x1024", "1536×1024 · 3:2 横"),
        (null, "2K · OpenAI native（仅 pro）"),
        ("2048x2048", "2048×2048 · 1:1"),
        ("2048x1152", "2048×1152 · 16:9 横"),
        ("1152x2048", "1152×2048 · 9:16 竖"),
        (null, "4K · OpenAI native（仅 pro）"),
        ("3840x2160", "3840×2160 · 16:9 横"),
        ("2160x3840", "2160×3840 · 9:16 竖"),
        (null, "其他"),
        ("__custom__", "自定义…（16 倍数, ≤3840）"),
    };

    private readonly List<RefImage> _images = new();
    private int _attachmentRevision;
    private readonly HashSet<string> _warnedCombos = new(); // 相同 size|model 组合本会话只弹一次
    private bool _batchUserTouched;
    private bool _suppressBatchEvents;
    private bool _initDone;

    public GenerateView()
    {
        InitializeComponent();

        var groupStyle = (Style)FindResource("ComboGroupHeader");
        foreach (var (value, label) in SizePresets)
            SizeCombo.Items.Add(value == null
                ? new ComboBoxItem { Content = label, Style = groupStyle }
                : new ComboBoxItem { Content = label, Tag = value });

        LoadFromConfig();

        if (AppState.Options.PersistPrompt && !string.IsNullOrEmpty(AppState.LastPrompt))
            PromptBox.Text = AppState.LastPrompt;

        UpdatePromptPlaceholder();
        DataObject.AddPastingHandler(PromptBox, OnPromptPaste);
        _initDone = true;
    }

    // ============================== 配置同步 ==============================

    private void LoadFromConfig()
    {
        var cfg = AppState.Config;
        SelectComboByTag(SizeCombo, SizePresets.Any(p => p.Value == cfg.Size) ? cfg.Size : "__custom__");
        if (!SizePresets.Any(p => p.Value == cfg.Size))
        {
            CustomSizeBox.Text = cfg.Size;
            CustomSizeShell.Visibility = Visibility.Visible;
        }
        SelectComboByTag(QualityCombo, cfg.Quality);
        SelectComboByTag(FormatCombo, cfg.Format);
        NBox.Text = Math.Max(1, cfg.N).ToString();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Tag as string == tag) { combo.SelectedItem = item; return; }
        }
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag != null);
    }

    private static string TagOf(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private string CurrentSize()
    {
        var tag = TagOf(SizeCombo);
        return tag == "__custom__" ? CustomSizeBox.Text.Trim() : tag;
    }

    private void SyncConfigFromUi()
    {
        var cfg = AppState.Config;
        cfg.Size = CurrentSize();
        cfg.Quality = TagOf(QualityCombo);
        cfg.Format = TagOf(FormatCombo);
        cfg.N = CurrentN();
    }

    private int CurrentN() => int.TryParse(NBox.Text.Trim(), out var n) ? Math.Clamp(n, 1, 10) : 1;

    // ---- N 输入框：仅数字、↑↓/滚轮调整、失焦归一（对应网页版 <input type=number min=1>） ----

    private void NBox_PreviewTextInput(object sender, TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsDigit);

    private void NBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down)
        {
            StepN(e.Key == Key.Up ? 1 : -1);
            e.Handled = true;
        }
    }

    private void NBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!NBox.IsKeyboardFocusWithin) return;
        StepN(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void StepN(int delta)
    {
        NBox.Text = Math.Clamp(CurrentN() + delta, 1, 10).ToString();
        NBox.CaretIndex = NBox.Text.Length;
    }

    private void NBox_LostFocus(object sender, RoutedEventArgs e) => NBox.Text = CurrentN().ToString();

    public void SetPrompt(string prompt)
    {
        PromptBox.Text = prompt;
        PromptBox.Focus();
        PromptBox.CaretIndex = PromptBox.Text.Length;
    }

    public void OnSettingsChanged()
    {
        // 设置窗口里可能改了模型：重新跑 size/model 分流门
        _ = RunSizeModelGate(interactive: true);
    }

    /// <summary>设置页清除全部本地数据后，恢复与网页刷新相同的初始工作台状态。</summary>
    public void ResetAfterDataClear()
    {
        ++_attachmentRevision;
        _images.Clear();
        _batchUserTouched = false;
        LoadFromConfig();
        PromptBox.Text = "";
        RenderAttachGrid();
        ChatPanel.Children.Clear();
        EmptyState.Visibility = Visibility.Visible;
        DebugCard.Visibility = Visibility.Collapsed;
        DebugCard.IsExpanded = false;
        DebugText.Text = "（尚未请求）";
        SetStatus("", null);
    }

    // ============================== Size / Model 分流 ==============================

    private int MaxEdge()
    {
        var m = Regex.Match(CurrentSize(), @"^(\d+)x(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? Math.Max(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : 0;
    }

    private string Tier()
    {
        var e = MaxEdge();
        if (e == 0) return "unknown";
        if (e < 1024) return "small";
        if (e < 1600) return "1k";
        if (e < 3000) return "2k";
        return "4k";
    }

    private async Task RunSizeModelGate(bool interactive)
    {
        var tier = Tier();
        NBox.ToolTip = tier is "2k" or "4k"
            ? "≥2K + N>1 历史代理限流严格，是否已放宽需实测"
            : "数量";

        if (!_initDone || !interactive) return;

        var model = AppState.Config.Model.Trim();
        if (tier is "2k" or "4k" && model == NonProModel)
        {
            var combo = CurrentSize() + "|" + model;
            if (_warnedCombos.Add(combo))
            {
                var mb = new Wpf.Ui.Controls.MessageBox
                {
                    Title = "尺寸需要 gpt-image-2-pro",
                    Content = new TextBlock
                    {
                        Text = $"你当前选择 gpt-image-2，但请求尺寸 {CurrentSize()} 仅 gpt-image-2-pro 支持。\n继续生成会被后端压回 1024 等小尺寸。",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 380,
                    },
                    PrimaryButtonText = "切到 image-2-pro",
                    CloseButtonText = "保持 image-2",
                };
                var result = await mb.ShowDialogAsync();
                if (result == Wpf.Ui.Controls.MessageBoxResult.Primary)
                {
                    AppState.Config.Model = ProModel;
                    AppState.Save();
                }
            }
        }
        else if (tier == "small" && Regex.IsMatch(model, "pro", RegexOptions.IgnoreCase))
        {
            SetStatus($"小图建议改用 {NonProModel}（更便宜、更快）", null);
            _ = ClearStatusLater(4500);
        }
    }

    private async Task ClearStatusLater(int ms)
    {
        var snapshot = GenStatus.Text;
        await Task.Delay(ms);
        if (GenStatus.Text == snapshot) SetStatus("", null);
    }

    private void SizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomSizeBox == null) return;
        var custom = TagOf(SizeCombo) == "__custom__";
        CustomSizeShell.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom && _initDone) CustomSizeBox.Focus();
        _ = RunSizeModelGate(interactive: true);
    }

    private void CustomSizeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // 校正到 OpenAI 后端硬约束：W/H 各自 16 倍数，max edge ≤ 3840
        var v = CustomSizeBox.Text.Trim();
        var m = Regex.Match(v, @"^(\d+)\s*[x×*]\s*(\d+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return;
        var w = int.Parse(m.Groups[1].Value);
        var h = int.Parse(m.Groups[2].Value);
        var rw = Math.Min(3840, Math.Max(16, (int)Math.Round(w / 16.0) * 16));
        var rh = Math.Min(3840, Math.Max(16, (int)Math.Round(h / 16.0) * 16));
        CustomSizeBox.Text = $"{rw}x{rh}";
        _ = RunSizeModelGate(interactive: true);
    }

    // ============================== 参考图管理 ==============================

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp|所有文件|*.*",
        };
        if (dlg.ShowDialog() == true) AddImageFiles(dlg.FileNames);
    }

    public void AddImageFiles(IEnumerable<string> paths)
    {
        var candidates = new List<(string name, string mime, Func<byte[]> read)>();
        foreach (var path in paths)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                _ => null,
            };
            if (mime == null) continue;
            candidates.Add((Path.GetFileName(path), mime, () => File.ReadAllBytes(path)));
        }
        if (candidates.Count > 0) _ = AddImagesAsync(candidates);
    }

    private async Task AddImagesAsync(List<(string name, string mime, Func<byte[]> read)> candidates)
    {
        var revision = _attachmentRevision;
        SetStatus($"正在处理 {candidates.Count} 张图...", null);
        foreach (var (name, mime, read) in candidates)
        {
            try
            {
                var (image, bmp) = await Task.Run(() =>
                {
                    var bytes = read();
                    var original = ImageUtils.LoadBitmap(bytes);
                    var image = ImageUtils.CompressIfNeeded(bytes, name, mime, original);
                    return (image, image.compressed ? ImageUtils.LoadBitmap(image.bytes) : original);
                });
                if (revision != _attachmentRevision) return;
                _images.Add(new RefImage
                {
                    Bytes = image.bytes,
                    Mime = image.mime,
                    FileName = image.fileName,
                    OriginalSize = image.originalSize,
                    Compressed = image.compressed,
                    Bitmap = bmp,
                });
            }
            catch { }
            if (revision != _attachmentRevision) return;
        }
        SetStatus("", null);
        RenderAttachGrid();
    }

    private void AttachClear_Click(object sender, RoutedEventArgs e)
    {
        ++_attachmentRevision;
        _images.Clear();
        SetStatus("", null);
        RenderAttachGrid();
    }

    private void BatchCheck_Touched(object sender, RoutedEventArgs e)
    {
        if (!_suppressBatchEvents) _batchUserTouched = true;
    }

    private void UpdatePromptPlaceholder()
    {
        MicuPaint.Themes.Ui.SetPlaceholder(PromptBox, _images.Count > 0
            ? "描述要如何使用/修改这些图片，例如：把第一张图里的天空换成第二张图里的夕阳"
            : "描述你要生成的画面内容…（Shift + Enter 换行）");
    }

    private void RenderAttachGrid()
    {
        AttachGrid.Children.Clear();
        AttachCountRun.Text = _images.Count > 0 ? " · " + _images.Count : "";
        AttachPanel.Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePromptPlaceholder();

        _suppressBatchEvents = true;
        if (_images.Count >= 2)
        {
            BatchPanel.Visibility = Visibility.Visible;
            BatchHint.Text = $"启用后：{_images.Count} 张图 → {_images.Count} 个独立请求 → {_images.Count} 张输出。" +
                             "N 张数参数失效（强制每图 1 张）。并发上限 5。";
            if (!_batchUserTouched) BatchCheck.IsChecked = true;
        }
        else
        {
            BatchPanel.Visibility = Visibility.Collapsed;
            BatchCheck.IsChecked = false;
            _batchUserTouched = false;
        }
        _suppressBatchEvents = false;

        for (var i = 0; i < _images.Count; i++)
        {
            var idx = i;
            var im = _images[i];
            var tile = new Grid { Height = 86, Margin = new Thickness(3), Cursor = Cursors.Hand };
            var border = new Border
            {
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Background = (Brush)FindResource("SurfaceSunkenBrush"),
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
            };
            MicuPaint.Themes.Ui.RoundClip(border, 10);
            var inner = new Grid();
            inner.Children.Add(new Image { Source = im.Bitmap, Stretch = Stretch.UniformToFill });

            inner.Children.Add(MakeBadge("#" + (idx + 1), (Brush)FindResource("OverlayChipBrush"),
                (Brush)FindResource("OverlayChipTextBrush"), HorizontalAlignment.Left, VerticalAlignment.Top));
            if (im.Compressed)
            {
                var badge = MakeBadge($"已压缩 {(im.OriginalSize / 1024.0 / 1024.0):F1}MB→{im.Bytes.Length / 1024}KB",
                    new SolidColorBrush(Color.FromArgb(230, 5, 150, 105)), Brushes.White,
                    HorizontalAlignment.Left, VerticalAlignment.Bottom);
                badge.ToolTip = "原图过大，已自动压缩到 ≤2048px / JPEG q=0.85，避免请求体撑爆代理";
                inner.Children.Add(badge);
            }
            if (im.HasMask)
                inner.Children.Add(MakeBadge("已涂抹",
                    new SolidColorBrush(Color.FromArgb(240, 244, 63, 94)), Brushes.White,
                    HorizontalAlignment.Right, VerticalAlignment.Top));

            // hover 操作层
            var overlay = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)),
                Visibility = Visibility.Collapsed,
            };
            var ops = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var editBtn = SmallOverlayButton(im.HasMask ? "修改涂抹" : "编辑涂抹", "Brand600Brush");
            editBtn.Click += (_, _) => OpenMaskEditor(idx);
            var rmBtn = SmallOverlayButton("移除", new SolidColorBrush(Color.FromArgb(230, 225, 29, 72)));
            rmBtn.Click += (_, _) => { _images.RemoveAt(idx); RenderAttachGrid(); };
            ops.Children.Add(editBtn);
            rmBtn.Margin = new Thickness(0, 4, 0, 0);
            ops.Children.Add(rmBtn);
            overlay.Child = ops;
            inner.Children.Add(overlay);

            tile.MouseEnter += (_, _) => overlay.Visibility = Visibility.Visible;
            tile.MouseLeave += (_, _) => overlay.Visibility = Visibility.Collapsed;

            border.Child = inner;
            tile.Children.Add(border);
            AttachGrid.Children.Add(tile);
        }
    }

    private static Border MakeBadge(string text, Brush bg, Brush fg, HorizontalAlignment ha, VerticalAlignment va)
    {
        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 2),
            Margin = new Thickness(5),
            IsHitTestVisible = false,
            HorizontalAlignment = ha,
            VerticalAlignment = va,
            Child = new TextBlock { Text = text, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = fg },
        };
    }

    /// <summary>bg 传 Brush 为固定色；传资源 key（string）则动态引用，跟随主题色切换。</summary>
    private static Button SmallOverlayButton(string text, object bg)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("BtnBase"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4),
            MinWidth = 64,
        };
        MicuPaint.Themes.Ui.SetCornerRadius(btn, new CornerRadius(5));
        if (bg is string key) btn.SetResourceReference(Button.BackgroundProperty, key);
        else btn.Background = (Brush)bg;
        return btn;
    }

    private void OpenMaskEditor(int idx)
    {
        if (idx < 0 || idx >= _images.Count) return;
        var win = new MaskEditorWindow(_images[idx], idx) { Owner = Window.GetWindow(this) };
        win.ShowDialog();
        RenderAttachGrid();
    }

    private void OnPromptPaste(object sender, DataObjectPastingEventArgs e)
    {
        try
        {
            if (e.DataObject.GetDataPresent(DataFormats.FileDrop) &&
                e.DataObject.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                AddImageFiles(files);
                e.CancelCommand();
                return;
            }
            if (e.DataObject.GetDataPresent(DataFormats.Bitmap) && Clipboard.ContainsImage())
            {
                var src = Clipboard.GetImage();
                if (src != null)
                {
                    var image = (BitmapSource)src.GetAsFrozen();
                    _ = AddImagesAsync([("clipboard.png", "image/png", () => ImageUtils.EncodePng(image))]);
                    e.CancelCommand();
                }
            }
        }
        catch { }
    }

    // ============================== Chat UI ==============================

    private void ClearChat_Click(object sender, RoutedEventArgs e)
    {
        ChatPanel.Children.Clear();
        EmptyState.Visibility = Visibility.Visible;
        SetStatus("", null);
    }

    private void PromptBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            Send_Click(sender, e);
        }
    }

    private Border AddMsg(bool user, object content)
    {
        EmptyState.Visibility = Visibility.Collapsed;

        var wrap = new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 20),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        var who = new TextBlock
        {
            Text = user ? "You" : "AI Assistant",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 0, 4, 4),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        who.SetResourceReference(TextBlock.ForegroundProperty, user ? "Brand500Brush" : "TextFaintBrush");
        wrap.Children.Add(who);

        // .msg-user：品牌渐变 + 右下小圆角；.msg-bot：白底描边 + 左下小圆角
        var bubble = new Border
        {
            CornerRadius = user ? new CornerRadius(18, 18, 4, 18) : new CornerRadius(18, 18, 18, 4),
            Padding = new Thickness(18, 13, 18, 13),
            MaxWidth = 740,
            BorderThickness = new Thickness(user ? 0 : 1),
        };
        bubble.SetResourceReference(Border.BackgroundProperty, user ? "UserBubbleBrush" : "SurfaceBrush");
        if (!user) bubble.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        if (content is string s)
        {
            var tb = new TextBlock
            {
                Text = s,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                LineHeight = 22,
            };
            if (user) tb.Foreground = Brushes.White;
            else tb.SetResourceReference(TextBlock.ForegroundProperty, "TextBodyBrush");
            bubble.Child = tb;
        }
        else if (content is UIElement el)
            bubble.Child = el;

        wrap.Children.Add(bubble);
        ChatPanel.Children.Add(wrap);
        ScrollChatToEnd();
        return bubble;
    }

    private void ScrollChatToEnd() =>
        Dispatcher.BeginInvoke(new Action(() => ChatScroll.ScrollToEnd()),
            System.Windows.Threading.DispatcherPriority.Loaded);

    private UIElement BuildLoader(string text = "正在生成图像...")
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var ring = new Wpf.Ui.Controls.ProgressRing
        {
            IsIndeterminate = true, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
        };
        ring.SetResourceReference(Control.ForegroundProperty, "Brand500Brush");
        panel.Children.Add(ring);
        var label = new TextBlock
        {
            Text = text,
            FontSize = 13.5,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        // animate-pulse
        label.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(1000))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
        });
        panel.Children.Add(label);
        return panel;
    }

    private void SetStatus(string msg, bool? ok)
    {
        GenStatus.Text = msg;
        GenStatus.Visibility = string.IsNullOrEmpty(msg) ? Visibility.Collapsed : Visibility.Visible;
        GenStatus.Foreground = ok switch
        {
            true => (Brush)FindResource("SuccessBrush"),
            false => (Brush)FindResource("RoseBrush"),
            _ => (Brush)FindResource("TextMutedBrush"),
        };
    }

    // ============================== 请求体构建 ==============================

    private static void ApplyExtraParams(Dictionary<string, object> body, string model)
    {
        var cfg = AppState.Config;
        if (cfg.Quality is not ("" or "auto")) body["quality"] = cfg.Quality;
        if (cfg.Background is not ("" or "auto")) body["background"] = cfg.Background;
        if (cfg.Format is not ("" or "png")) body["output_format"] = cfg.Format;
        if (cfg.Format is "jpeg" or "webp") body["output_compression"] = cfg.Compression;
        if (cfg.Moderation is not ("" or "auto")) body["moderation"] = cfg.Moderation;
        ApiClient.ApplyModelExtraBody(body, model);
    }

    private static void ApplyExtraParams(List<KeyValuePair<string, string>> fields, string model)
    {
        var cfg = AppState.Config;
        if (cfg.Quality is not ("" or "auto")) fields.Add(new("quality", cfg.Quality));
        if (cfg.Background is not ("" or "auto")) fields.Add(new("background", cfg.Background));
        if (cfg.Format is not ("" or "png")) fields.Add(new("output_format", cfg.Format));
        if (cfg.Format is "jpeg" or "webp") fields.Add(new("output_compression", cfg.Compression.ToString()));
        if (cfg.Moderation is not ("" or "auto")) fields.Add(new("moderation", cfg.Moderation));
        if (ApiClient.IsSeedream50Pro(model)) fields.Add(new("watermark", "false"));
    }

    private static EndpointSpec BuildJsonSpec(string url, object body, long maxRequestBytes = 10 * 1024 * 1024)
    {
        var json = JsonSerializer.Serialize(body);
        return new EndpointSpec
        {
            Url = url,
            BuildContent = () => new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json"),
            EstimatedBytes = Encoding.UTF8.GetByteCount(json),
            MaxRequestBytes = maxRequestBytes,
        };
    }

    private static Dictionary<string, object> BuildChatBody(string model, List<object> content)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new object[] { new Dictionary<string, object> { ["role"] = "user", ["content"] = content } },
        };
        ApiClient.ApplyModelExtraBody(body, model);
        return body;
    }

    private static (string aspectRatio, string resolution) XAiSizeParams(string size)
    {
        var aspectRatio = "auto";
        var resolution = "1k";
        var match = Regex.Match(size, @"^(\d+)x(\d+)$", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var width = int.Parse(match.Groups[1].Value);
            var height = int.Parse(match.Groups[2].Value);
            var divisor = Gcd(width, height);
            var ratio = $"{width / divisor}:{height / divisor}";
            var allowed = new HashSet<string>
            {
                "1:1", "16:9", "9:16", "4:3", "3:4", "3:2", "2:3", "2:1", "1:2", "13:6", "20:9", "9:20",
            };
            if (allowed.Contains(ratio)) aspectRatio = ratio;
            resolution = Math.Max(width, height) >= 1600 ? "2k" : "1k";
        }
        else if (size.Contains("2k", StringComparison.OrdinalIgnoreCase))
        {
            resolution = "2k";
        }
        return (aspectRatio, resolution);
    }

    private static string? VolcengineSizeParam(string size)
    {
        var raw = size.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        if (Regex.IsMatch(raw, @"^[124]k$", RegexOptions.IgnoreCase)) return raw.ToUpperInvariant();
        var match = Regex.Match(raw, @"^(\d+)x(\d+)$", RegexOptions.IgnoreCase);
        if (!match.Success) return raw;
        var edge = Math.Max(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
        return edge >= 3000 ? "4K" : edge >= 1600 ? "2K" : "1K";
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0) (a, b) = (b, a % b);
        return a == 0 ? 1 : a;
    }

    private static List<string> BuildProviderImageInputs(IEnumerable<RefImage> images, bool includeMasked)
    {
        var items = images.ToList();
        var variantCount = items.Sum(im => 1 + (includeMasked && im.HasMask ? 1 : 0));
        if (variantCount == 0) return new List<string>();

        // Match the web client: keep the whole JSON request around 3MB and split the
        // binary budget across every original/overlay variant in this request.
        var binaryBudget = Math.Max(
            64 * 1024,
            (int)Math.Floor((ReferenceJsonTargetBytes - ReferenceJsonOverheadBytes) * 0.72 / variantCount));
        var inputs = new List<string>();
        foreach (var im in items)
        {
            var rawSupported = Regex.IsMatch(im.Mime ?? "", @"^image/(?:png|jpe?g|webp)$", RegexOptions.IgnoreCase);
            if (rawSupported && im.Bytes.Length <= binaryBudget &&
                im.NaturalWidth <= ImageUtils.MaxEdge && im.NaturalHeight <= ImageUtils.MaxEdge)
            {
                inputs.Add(ImageUtils.ToDataUrl(im.Bytes, im.Mime ?? "image/png"));
            }
            else
            {
                var encoded = ImageUtils.EncodeReferenceVariant(im.Bytes, null, 0, 0, binaryBudget);
                inputs.Add(ImageUtils.ToDataUrl(encoded.bytes, encoded.mime));
            }

            if (includeMasked && im.HasMask)
            {
                var masked = ImageUtils.EncodeReferenceVariant(
                    im.Bytes, im.Strokes, im.MaskDisplayW, im.MaskDisplayH, binaryBudget);
                inputs.Add(ImageUtils.ToDataUrl(masked.bytes, masked.mime));
            }
        }
        return inputs;
    }

    private static EndpointSpec BuildGenerationsSpec(string baseurl, ApiProvider provider, string prompt,
        string model, string size, IReadOnlyList<string>? imageInputs = null)
    {
        if (provider == ApiProvider.XAi)
        {
            var (aspectRatio, resolution) = XAiSizeParams(size);
            return BuildJsonSpec(ApiClient.ImageGenerationsUrl(baseurl, provider), new Dictionary<string, object>
            {
                ["model"] = model,
                ["prompt"] = prompt,
                ["n"] = 1,
                ["response_format"] = "b64_json",
                ["aspect_ratio"] = aspectRatio,
                ["resolution"] = resolution,
            });
        }

        if (provider == ApiProvider.Volcengine)
        {
            var body = new Dictionary<string, object>
            {
                ["model"] = model,
                ["prompt"] = prompt,
                ["response_format"] = "url",
                ["watermark"] = !ApiClient.IsSeedream50Pro(model),
            };
            var volcSize = VolcengineSizeParam(size);
            if (volcSize != null) body["size"] = volcSize;
            if (imageInputs is { Count: > 0 })
                body["image"] = imageInputs.Count == 1 ? imageInputs[0] : imageInputs.ToArray();
            return BuildJsonSpec(ApiClient.ImageGenerationsUrl(baseurl, provider), body, 30 * 1024 * 1024);
        }

        var openAiBody = new Dictionary<string, object>
        {
            ["model"] = model,
            ["prompt"] = prompt,
            ["n"] = 1,
            ["size"] = size,
            ["response_format"] = "b64_json",
        };
        ApplyExtraParams(openAiBody, model);
        return BuildJsonSpec(ApiClient.ImageGenerationsUrl(baseurl, provider), openAiBody);
    }

    /// <summary>对应网页版 buildEditsForm：/v1/images/edits 的 multipart 构造器（可重复构建）。</summary>
    private static EndpointSpec BuildEditsSpec(string baseurl, RefImage im, string prompt, string size, bool useMask, string model)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("model", model),
            new("prompt", prompt),
        };
        if (!string.IsNullOrEmpty(size)) fields.Add(new("size", size));
        fields.Add(new("response_format", "b64_json"));
        ApplyExtraParams(fields, model);

        // 与网页版 fileToPngBlob 一致：仅改 content-type 为 image/png，不重编码
        var imgBytes = im.Bytes;
        var fileName = string.IsNullOrEmpty(im.FileName) ? "image.png" : im.FileName;
        byte[]? maskPng = null;
        if (useMask && im.HasMask)
            maskPng = ImageUtils.BuildAlphaMaskPng(im.Strokes, im.MaskDisplayW, im.MaskDisplayH, im.NaturalWidth, im.NaturalHeight);

        long est = imgBytes.LongLength + (maskPng?.LongLength ?? 0) + fields.Sum(f => f.Value.Length + 64);
        return new EndpointSpec
        {
            Url = ApiClient.ImageEditsUrl(baseurl),
            Multipart = true,
            EstimatedBytes = est,
            BuildContent = () =>
            {
                var mp = new System.Net.Http.MultipartFormDataContent();
                foreach (var f in fields)
                    mp.Add(new System.Net.Http.StringContent(f.Value), f.Key);
                var ic = new System.Net.Http.ByteArrayContent(imgBytes);
                ic.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                mp.Add(ic, "image", fileName);
                if (maskPng != null)
                {
                    var mc = new System.Net.Http.ByteArrayContent(maskPng);
                    mc.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                    mp.Add(mc, "mask", "mask.png");
                }
                return mp;
            },
        };
    }

    private static (string directive, string suffix, Match sizeMatch) SizeDirectives(string size)
    {
        var m = Regex.Match(size, @"^(\d+)x(\d+)$", RegexOptions.IgnoreCase);
        var directive = m.Success
            ? $"Output the full edited image at exactly {m.Groups[1].Value}x{m.Groups[2].Value} pixels."
            : "Output the full edited image, same dimensions as the input.";
        var suffix = m.Success ? $" At exactly {m.Groups[1].Value}x{m.Groups[2].Value} pixels." : "";
        return (directive, suffix, m);
    }

    /// <summary>单参考图的 primary/fallback 端点（对应网页版 buildSingleEndpoints）。</summary>
    private (EndpointSpec primary, EndpointSpec? fallback) BuildSingleEndpoints(
        string baseurl, ApiProvider provider, RefImage im, string prompt, string size, string effModel)
    {
        var (sizeDirective, _, sizeMatch) = SizeDirectives(size);
        var masked = im.HasMask;
        var header = masked
            ? "You are given two attached images: the FIRST is the original; the SECOND is the same image with a semi-transparent red overlay marking the ONLY region you may modify. Treat the red overlay as an instruction, NOT as image content. Modify ONLY pixels inside the red region; every pixel outside must remain pixel-identical to the original. " + sizeDirective + "\n\nInstruction:\n" + prompt
            : "Edit the attached image as described. " + sizeDirective + "\n\nInstruction:\n" + prompt;

        if (provider == ApiProvider.Volcengine)
        {
            var inputs = BuildProviderImageInputs(new[] { im }, includeMasked: true);
            return (BuildGenerationsSpec(baseurl, provider, header, effModel, size, inputs), null);
        }

        var editsEp = BuildEditsSpec(baseurl, im, prompt, size, masked, effModel);
        var chatContent = new List<object>
        {
            new Dictionary<string, object> { ["type"] = "text", ["text"] = header },
        };
        foreach (var dataUrl in BuildProviderImageInputs(new[] { im }, includeMasked: true))
        {
            chatContent.Add(new Dictionary<string, object>
            {
                ["type"] = "image_url",
                ["image_url"] = new Dictionary<string, object> { ["url"] = dataUrl },
            });
        }
        var chatEp = BuildJsonSpec(ApiClient.ChatCompletionsUrl(baseurl, provider), BuildChatBody(effModel, chatContent));

        // pro + ≥2K：绕开会压缩输出的 edits，直接 chat（无 fallback）
        var effBypass = Regex.IsMatch(effModel, "pro", RegexOptions.IgnoreCase) && sizeMatch.Success &&
                        Math.Max(int.Parse(sizeMatch.Groups[1].Value), int.Parse(sizeMatch.Groups[2].Value)) >= 1600;
        return effBypass ? (chatEp, null) : (editsEp, chatEp);
    }

    // ============================== 发送主流程 ==============================

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        DebugCard.Visibility = Visibility.Collapsed;
        DebugCard.IsExpanded = false;

        SyncConfigFromUi();
        var cfg = AppState.Config;
        var baseurl = cfg.BaseUrl.Trim().TrimEnd('/');
        var key = cfg.ApiKey.Trim();
        var model = cfg.Model.Trim();
        var provider = ApiClient.DetectProvider(baseurl, model);
        var mode = _images.Count > 0 ? "edits" : "images";
        var size = CurrentSize();
        var n = CurrentN();
        var prompt = PromptBox.Text.Trim();

        if (string.IsNullOrEmpty(baseurl) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(model) || string.IsNullOrEmpty(prompt))
        {
            SetStatus("请填写完整的接口配置与 Prompt（右上角设置里配置 Base URL / API Key / 模型）", false);
            return;
        }

        var (_, sizeSuffix, sizeMatch) = SizeDirectives(size);
        var bypassEdits = Regex.IsMatch(model, "pro", RegexOptions.IgnoreCase) && sizeMatch.Success &&
                          Math.Max(int.Parse(sizeMatch.Groups[1].Value), int.Parse(sizeMatch.Groups[2].Value)) >= 1600;

        if (AppState.Options.PersistPrompt && !string.IsNullOrEmpty(prompt)) AppState.LastPrompt = prompt;
        AppState.Save();

        // 用户消息气泡（图生图带缩略图条）
        var imagesSnapshot = _images.ToList();
        if (mode == "edits")
        {
            var wrap = new StackPanel();
            var strip = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var im in imagesSnapshot)
            {
                var box = new Grid { Margin = new Thickness(0, 0, 6, 0) };
                var b = new Border
                {
                    Width = 64, Height = 64, CornerRadius = new CornerRadius(8), ClipToBounds = true,
                    Child = new Image { Source = im.Bitmap, Stretch = Stretch.UniformToFill },
                };
                MicuPaint.Themes.Ui.RoundClip(b, 8);
                box.Children.Add(b);
                if (im.HasMask)
                    box.Children.Add(new Ellipse
                    {
                        Width = 12, Height = 12,
                        Fill = (Brush)FindResource("RoseBrush"),
                        Stroke = Brushes.White, StrokeThickness = 2,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, -3, -3, 0),
                        ToolTip = "已涂抹",
                    });
                strip.Children.Add(box);
            }
            wrap.Children.Add(strip);
            wrap.Children.Add(new TextBlock
            {
                Text = prompt, TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = Brushes.White,
            });
            AddMsg(true, wrap);
        }
        else
        {
            AddMsg(true, prompt);
        }

        // 提交后清空（受设置控制）
        if (AppState.Options.ClearOnSubmit)
        {
            PromptBox.Text = "";
            if (mode == "edits")
            {
                ++_attachmentRevision;
                _images.Clear();
                RenderAttachGrid();
            }
        }

        var botBubble = AddMsg(false, BuildLoader());
        SetStatus("请求发送中...", null);

        // ===== 批处理模式 =====
        var batchMode = mode == "edits" && imagesSnapshot.Count >= 2 && BatchCheck.IsChecked == true;
        if (batchMode)
        {
            await RunBatch(botBubble, imagesSnapshot, baseurl, provider, key, model, prompt, size, sizeMatch);
            return;
        }

        // ===== 普通（单请求 + N 并发扇出）路径 =====
        EndpointSpec? primary = null, fallback = null;
        string rawText = "";
        try
        {
            if (mode == "images")
            {
                primary = BuildGenerationsSpec(baseurl, provider, prompt, model, size);
            }
            else if (imagesSnapshot.Count == 1)
            {
                (primary, fallback) = await Task.Run(() =>
                    Dispatcher.Invoke(() => BuildSingleEndpoints(baseurl, provider, imagesSnapshot[0], prompt, size, model)));
            }
            else
            {
                // 多图（未勾批处理）：单次多图 chat 请求
                var anyMasked = imagesSnapshot.Any(im => im.HasMask);
                var header = anyMasked
                    ? "Attached are " + imagesSnapshot.Count + " reference image(s). For any image IMMEDIATELY FOLLOWED BY a duplicate with a semi-transparent red overlay, the red overlay marks the ONLY region to edit in that image — treat the red overlay as an instruction, NOT as image content. For those images: modify ONLY pixels inside the red region; every pixel outside must remain pixel-identical to the original. For images without a following red-overlay duplicate, use them as reference/context as the instruction dictates.\n\nInstruction:\n" + prompt + "\n\nOutput one image." + sizeSuffix
                    : "Attached are " + imagesSnapshot.Count + " reference images. Treat them as visual context/inspiration for the instruction below. Output ONE image per the instruction." + sizeSuffix + " Do NOT collage, tile, montage, or arrange the input images side-by-side unless the instruction explicitly asks for that.\n\nInstruction:\n" + prompt;
                if (provider == ApiProvider.Volcengine)
                {
                    var inputs = BuildProviderImageInputs(imagesSnapshot, includeMasked: true);
                    primary = BuildGenerationsSpec(baseurl, provider, header, model, size, inputs);
                }
                else
                {
                    var chatContent = new List<object> { new Dictionary<string, object> { ["type"] = "text", ["text"] = header } };
                    foreach (var dataUrl in BuildProviderImageInputs(imagesSnapshot, includeMasked: true))
                    {
                        chatContent.Add(new Dictionary<string, object>
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new Dictionary<string, object> { ["url"] = dataUrl },
                        });
                    }
                    primary = BuildJsonSpec(ApiClient.ChatCompletionsUrl(baseurl, provider), BuildChatBody(model, chatContent));
                }
            }

            var proRetry = Regex.IsMatch(model, "pro", RegexOptions.IgnoreCase) || bypassEdits;
            var probe = await ApiClient.TryWithRetry(primary, key, proRetry);
            var usedFallback = false;
            if (!probe.Ok && fallback != null && ApiClient.FallbackStatuses.Contains(probe.Status))
            {
                usedFallback = true;
                probe = await ApiClient.TryWithRetry(fallback, key, proRetry);
            }
            rawText = probe.Text;

            var chosen = usedFallback ? fallback! : primary;
            var allResps = new List<ProbeResult> { probe };
            if (n > 1 && probe.Ok)
            {
                var extras = await Task.WhenAll(Enumerable.Range(0, n - 1)
                    .Select(_ => ApiClient.TryEndpointSafe(chosen, key)));
                allResps.AddRange(extras);
            }

            // 调试面板
            var notices = new List<string>();
            if (usedFallback)
                notices.Add($"[主路径失败，已自动切换到次选路径：{primary.Url.Replace(baseurl, "")} → {fallback!.Url.Replace(baseurl, "")}；所用模型不变]");
            if (allResps.Count > 1)
                notices.Add($"[N={n}：客户端已并发请求 {allResps.Count} 次（每次单图），下方调试面板仅展示第 1 次响应]");
            DebugText.Text = (notices.Count > 0 ? string.Join("\n", notices) + "\n\n" : "") + ApiClient.PrettyJson(probe.Text);

            if (!probe.Ok)
            {
                var detail = ApiClient.ExtractErrorDetail(probe.Text);
                throw new Exception("HTTP " + probe.Status +
                                    (string.IsNullOrEmpty(probe.StatusText) ? "" : " " + probe.StatusText) +
                                    (string.IsNullOrEmpty(detail) ? "" : "\n→ " + detail));
            }

            // 提取图片
            var hits = new List<GenHit>();
            var hitJsons = new List<string>();
            var textFallback = "";
            foreach (var res in allResps.Where(r => r.Ok))
            {
                var node = ApiClient.TryParseJson(res.Text);
                var hit = ImageExtractor.ExtractImage(node, res.Text);
                if (hit != null)
                {
                    hits.Add(hit);
                    hitJsons.Add(res.Text);
                }
                else if (string.IsNullOrEmpty(textFallback))
                {
                    textFallback = ImageExtractor.ExtractTextFallback(node);
                }
            }

            if (hits.Count > 0)
            {
                RenderResults(botBubble, hits, hitJsons, allResps.Count, prompt);
                var okMsg = (hits.Count > 1 ? $"生成完成 {hits.Count}/{allResps.Count} 张" : "生成完成") +
                            (usedFallback ? "（已切换次选路径）" : "");
                SetStatus(okMsg, true);
                HistoryService.Add(new HistoryEntry
                {
                    Prompt = prompt, Mode = mode, Model = model, Size = size, N = hits.Count,
                    Hits = hits.Select(h => new HistoryHit { Link = h.Link, IsData = h.IsData }).ToList(),
                });
            }
            else
            {
                botBubble.Child = new TextBlock
                {
                    Text = string.IsNullOrEmpty(textFallback) ? "响应中未找到图片，请查看调试面板。" : textFallback,
                    TextWrapping = TextWrapping.Wrap, FontSize = 14,
                    Foreground = (Brush)FindResource("TextFillColorPrimaryBrush"),
                };
                SetStatus("未识别到图片内容", false);
                DebugCard.Visibility = Visibility.Visible;
                DebugCard.IsExpanded = true;
            }
        }
        catch (Exception ex)
        {
            RenderError(botBubble, ex.Message, BuildBodySizeHint(mode, imagesSnapshot, n));
            SetStatus("请求失败", false);
            if (string.IsNullOrEmpty(DebugText.Text) || DebugText.Text == "（尚未请求）")
                DebugText.Text = string.IsNullOrEmpty(rawText) ? ex.ToString() : rawText;
            DebugCard.Visibility = Visibility.Visible;
            DebugCard.IsExpanded = true;
        }
        ScrollChatToEnd();
    }

    private string? BuildBodySizeHint(string mode, List<RefImage> images, int n)
    {
        try
        {
            if (mode != "edits" || images.Count == 0) return null;
            long total = images.Sum(im => (long)im.Bytes.Length +
                (im.HasMask ? ImageUtils.BuildMaskedCompositePng(im.Bytes, im.Strokes, im.MaskDisplayW, im.MaskDisplayH).LongLength : 0));
            var isBatch = images.Count >= 2 && BatchCheck.IsChecked == true;
            // N generates independent requests. It does not multiply one request's body.
            var inflated = total * 1.33;
            if (inflated > 4 * 1024 * 1024)
                return $"⚠ 单次请求 body 估算 {inflated / 1024 / 1024:F1}MB，常见转发层上限约 4–6MB。" +
                       (isBatch ? "\n→ 当前已启用批处理，每个请求只含 1 张参考图。" : $"\n→ 推荐勾上「批处理模式」（每请求只 1 张图，最多 {images.Count} 个独立请求），或减少参考图。");
        }
        catch { }
        return null;
    }

    private void RenderError(Border bubble, string message, string? hint)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "ERROR ENCOUNTERED",
            FontSize = 11, FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("RoseBrush"),
            Margin = new Thickness(0, 0, 0, 6),
        });
        var errBox = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Child = new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("Rose600Brush"),
            },
        };
        errBox.SetResourceReference(Border.BackgroundProperty, "RoseSoftBrush");
        errBox.SetResourceReference(Border.BorderBrushProperty, "RoseLineBrush");
        panel.Children.Add(errBox);
        if (!string.IsNullOrEmpty(hint))
        {
            panel.Children.Add(new Border
            {
                Margin = new Thickness(0, 8, 0, 0),
                Background = (Brush)FindResource("ControlFillColorSecondaryBrush"),
                BorderBrush = (Brush)FindResource("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Child = new TextBlock
                {
                    Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                    Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
                },
            });
        }
        bubble.Child = panel;
    }

    // ============================== 结果渲染 ==============================

    private void RenderResults(Border bubble, List<GenHit> hits, List<string> rawJsons, int totalReqs, string prompt)
    {
        var root = new StackPanel();
        var isMulti = hits.Count > 1;

        if (isMulti)
        {
            var grid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 10) };
            for (var i = 0; i < hits.Count; i++)
                grid.Children.Add(BuildHitImageElement(hits[i], 260, $"{i + 1}/{hits.Count}"));
            root.Children.Add(grid);
        }
        else
        {
            root.Children.Add(BuildHitImageElement(hits[0], 400, null));
        }

        var meta = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (isMulti)
            meta.Children.Add(new TextBlock
            {
                Text = $"共 {hits.Count} 张图（客户端并发 {totalReqs} 次单图请求；点击图片用系统查看器打开）",
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
                Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
            });
        for (var i = 0; i < hits.Count; i++)
            meta.Children.Add(BuildHitMetaRow(hits[i], i, i < rawJsons.Count ? rawJsons[i] : null, isMulti, ok: true, errText: null, retry: null));
        root.Children.Add(meta);
        bubble.Child = root;
    }

    /// <summary>图片元素 + 实际尺寸角标（对应网页版 sizeChip）。</summary>
    private FrameworkElement BuildHitImageElement(GenHit hit, double maxH, string? indexTag)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, isTagged() ? 4 : 0, isTagged() ? 4 : 0) };
        bool isTagged() => indexTag != null;

        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Background = (Brush)FindResource("CheckerboardBrush"),
            BorderBrush = (Brush)FindResource("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        MicuPaint.Themes.Ui.RoundClip(border, 12);
        var img = new Image
        {
            MaxHeight = maxH,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            Cursor = Cursors.Hand,
        };
        border.Child = img;

        var chip = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "…", FontSize = 10, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), Foreground = Brushes.White },
        };

        if (hit.IsData)
        {
            try
            {
                var decoded = ImageUtils.NormalizeToDataUrl(hit.DataUrl!);
                var bmp = ImageUtils.TryLoadBitmap(decoded.Bytes);
                if (bmp != null)
                {
                    img.Source = bmp;
                    ((TextBlock)chip.Child).Text = $"{bmp.PixelWidth}×{bmp.PixelHeight}";
                    img.MouseLeftButtonUp += (_, _) => OpenBytesExternally(decoded.Bytes, decoded.Mime);
                }
            }
            catch { }
        }
        else if (hit.Url != null)
        {
            img.MouseLeftButtonUp += (_, _) => OpenLink(hit.Url);
            _ = LoadRemoteImageAsync(hit.Url, img, (TextBlock)chip.Child);
        }

        // 位置微调：先加 chip，再加 index tag
        var chipHost = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        chipHost.Children.Add(border);
        chipHost.Children.Add(chip);
        if (indexTag != null)
        {
            chipHost.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock { Text = indexTag, FontSize = 10, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), Foreground = Brushes.White },
            });
        }
        grid.Children.Clear();
        grid.Children.Add(chipHost);
        return grid;
    }

    /// <summary>异步加载远程结果图，避免 BitmapImage.OnLoad 在 UI 线程同步等待网络。</summary>
    private static async Task LoadRemoteImageAsync(string url, Image target, TextBlock sizeChip)
    {
        try
        {
            var bytes = await ApiClient.DownloadBytes(url);
            var bmp = await Task.Run(() => ImageUtils.TryLoadBitmap(bytes));
            if (bmp == null) return;
            await target.Dispatcher.InvokeAsync(() =>
            {
                target.Source = bmp;
                sizeChip.Text = $"{bmp.PixelWidth}×{bmp.PixelHeight}";
            });
        }
        catch
        {
            // The link and the download button remain usable even when preview CORS/network fails.
        }
    }

    /// <summary>meta 行：链接 + 复制 + 下载 + 原始 JSON 折叠（对应网页版 renderHitMeta）。</summary>
    private FrameworkElement BuildHitMetaRow(GenHit? hit, int idx, string? rawJson, bool showIndex, bool ok, string? errText, Button? retry)
    {
        var row = new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(10, 4, 0, 4),
            Margin = new Thickness(0, 6, 0, 0),
        };
        row.SetResourceReference(Border.BorderBrushProperty, ok ? "Brand500Brush" : "RoseBrush");
        var panel = new StackPanel();

        var head = new WrapPanel();
        if (ok && hit != null)
        {
            var link = hit.Link;
            var isData = hit.IsData;
            var label = isData ? $"内嵌 Base64 数据（{link.Length / 1024.0:F0} KB）" : link;

            head.Children.Add(new TextBlock
            {
                Text = (showIndex ? $"#{idx + 1} " : "") + "资源链接：",
                FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
            });
            var linkText = new TextBlock
            {
                Text = label.Length > 90 ? label[..90] + "…" : label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 380,
                Cursor = isData ? Cursors.Arrow : Cursors.Hand,
                ToolTip = isData ? null : link,
            };
            linkText.SetResourceReference(TextBlock.ForegroundProperty, "Brand600Brush");
            if (!isData) linkText.MouseLeftButtonUp += (_, _) => OpenLink(link);
            head.Children.Add(linkText);

            var copyBtn = MetaButton("复制");
            copyBtn.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(link);
                    copyBtn.Content = "已复制";
                    _ = ResetButtonLater(copyBtn, "复制", 1200);
                }
                catch { }
            };
            head.Children.Add(copyBtn);

            var dlBtn = MetaButton("下载");
            dlBtn.Click += async (_, _) => await DownloadHit(hit, idx, dlBtn);
            head.Children.Add(dlBtn);

            if (hit.IsData)
            {
                var decBtn = MetaButton("解析");
                decBtn.ToolTip = "在 Base64 解析页打开";
                decBtn.Click += (_, _) => (Window.GetWindow(this) as MainWindow)?.OpenInDecoder(hit.DataUrl!);
                head.Children.Add(decBtn);
            }
        }
        else
        {
            head.Children.Add(new TextBlock
            {
                Text = $"#{idx + 1} 失败：",
                FontSize = 12, FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("RoseBrush"),
            });
            head.Children.Add(new TextBlock
            {
                Text = (errText ?? "未知错误").Length > 200 ? errText![..200] : errText ?? "未知错误",
                FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 460,
                Foreground = (Brush)FindResource("RoseBrush"),
            });
            if (retry != null) head.Children.Add(retry);
        }
        panel.Children.Add(head);

        if (!string.IsNullOrEmpty(rawJson))
        {
            var exp = new Expander
            {
                Header = "原始 JSON 响应",
                Margin = new Thickness(0, 5, 0, 0),
                Style = (Style)FindResource("InlineExpander"),
            };
            var pre = new TextBox
            {
                Text = ApiClient.PrettyJson(rawJson),
                IsReadOnly = true,
                Style = (Style)FindResource("BareTextBox"),
                Padding = new Thickness(0),
                TextWrapping = TextWrapping.Wrap,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 10.5,
                MaxHeight = 190,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            pre.SetResourceReference(Control.ForegroundProperty, "TextBodyBrush");
            exp.Content = pre;
            panel.Children.Add(exp);
        }

        row.Child = panel;
        return row;
    }

    private static Button MetaButton(string text) => new()
    {
        Content = text,
        Style = (Style)Application.Current.FindResource("MetaChipButton"),
    };

    private static async Task ResetButtonLater(Button btn, string text, int ms)
    {
        await Task.Delay(ms);
        btn.Content = text;
        btn.IsEnabled = true;
    }

    private async Task DownloadHit(GenHit hit, int idx, Button btn)
    {
        var ext = hit.IsData
            ? (Regex.Match(hit.DataUrl!, @"^data:image/(\w+)") is { Success: true } m
                ? (m.Groups[1].Value == "jpeg" ? "jpg" : m.Groups[1].Value) : "png")
            : (Regex.Match(hit.Url ?? "", @"\.(png|jpe?g|webp|gif)(?:\?|$)", RegexOptions.IgnoreCase) is { Success: true } um
                ? um.Groups[1].Value.ToLowerInvariant().Replace("jpeg", "jpg") : "png");
        var fileName = $"micu-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{idx + 1}.{ext}";
        var dlg = new SaveFileDialog { FileName = fileName, Filter = $"图片 (*.{ext})|*.{ext}|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            btn.Content = "下载中…";
            btn.IsEnabled = false;
            byte[] bytes;
            if (hit.IsData)
                bytes = ImageUtils.NormalizeToDataUrl(hit.DataUrl!).Bytes;
            else
                bytes = await ApiClient.DownloadBytes(hit.Url!);
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            btn.Content = "已下载";
            _ = ResetButtonLater(btn, "下载", 2000);
        }
        catch (Exception ex)
        {
            btn.Content = "下载失败";
            btn.ToolTip = ex.Message;
            _ = ResetButtonLater(btn, "下载", 4000);
        }
    }

    private static void OpenLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private static void OpenBytesExternally(byte[] bytes, string mime)
    {
        try
        {
            var ext = mime.Split('/').Last();
            if (ext == "jpeg") ext = "jpg";
            var path = Path.Combine(Path.GetTempPath(), $"micu-view-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{ext}");
            File.WriteAllBytes(path, bytes);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    // ============================== 批处理模式 ==============================

    private async Task RunBatch(Border botBubble, List<RefImage> batch, string baseurl, ApiProvider provider, string key,
        string model, string prompt, string size, Match sizeMatch)
    {
        var total = batch.Count;
        var root = new StackPanel();
        var grid = new UniformGrid { Columns = Math.Min(3, total), Margin = new Thickness(0, 0, 0, 10) };
        root.Children.Add(grid);
        var metaText = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
        };
        var metaHost = new StackPanel();
        metaHost.Children.Add(metaText);
        root.Children.Add(metaHost);
        botBubble.Child = root;

        var cells = new List<Grid>();
        for (var i = 0; i < total; i++)
        {
            var cell = new Grid { Width = 160, Height = 160, Margin = new Thickness(3) };
            grid.Children.Add(cell);
            cells.Add(cell);
            RenderBatchCellLoading(cell, i, total);
        }

        int done = 0, failed = 0;
        var fallbackUsedAny = false;
        var progressGate = new object();
        string? firstResp = null;
        var cellHits = new GenHit?[total];
        var cellResps = new string?[total];
        var cellErrs = new string?[total];

        (int Done, int Failed, bool FallbackUsed, string? FirstResponse) SnapshotProgress()
        {
            lock (progressGate) return (done, failed, fallbackUsedAny, firstResp);
        }

        string BatchSummary()
        {
            var s = SnapshotProgress();
            return (s.Failed == 0 ? $"批处理完成 {s.Done}/{total}" : $"批处理 {s.Done}/{total} 成功 · {s.Failed} 失败") +
                   (s.FallbackUsed ? "（原生 edits 失败已回落到 chat/completions）" : "");
        }

        void UpdateProgress()
        {
            var s = SnapshotProgress();
            var msg = $"生成中 {s.Done + s.Failed}/{total}" + (s.Failed > 0 ? $" · 失败 {s.Failed}" : "");
            SetStatus(msg, null);
            metaText.Text = $"批处理：{s.Done + s.Failed}/{total} 完成" + (s.Failed > 0 ? $"（{s.Failed} 失败）" : "") +
                            (s.FallbackUsed ? " · 原生 edits 失败已回落到 chat/completions" : "");
        }
        UpdateProgress();

        async Task RunOne(RefImage im, int idx, string? useModel)
        {
            var effModel = useModel ?? model;
            try
            {
                var (primary, fallback) = BuildSingleEndpoints(baseurl, provider, im, prompt, size, effModel);
                var effBypass = Regex.IsMatch(effModel, "pro", RegexOptions.IgnoreCase) && sizeMatch.Success &&
                                Math.Max(int.Parse(sizeMatch.Groups[1].Value), int.Parse(sizeMatch.Groups[2].Value)) >= 1600;
                var proRetry = Regex.IsMatch(effModel, "pro", RegexOptions.IgnoreCase) || effBypass;

                var usedFallback = false;
                var probe = await ApiClient.TryWithRetry(primary, key, proRetry);
                if (!probe.Ok && fallback != null && ApiClient.FallbackStatuses.Contains(probe.Status))
                {
                    usedFallback = true;
                    probe = await ApiClient.TryWithRetry(fallback, key, proRetry);
                }
                if (usedFallback)
                    lock (progressGate) fallbackUsedAny = true;

                if (!probe.Ok)
                {
                    var detail = ApiClient.ExtractErrorDetail(probe.Text, 200);
                    var code = probe.Status == 0
                        ? $"网络层失败 ({(string.IsNullOrEmpty(probe.StatusText) ? "连接断/超时" : probe.StatusText)}; pro 模型已重试 2 次仍失败 → 代理对 pro 当前不稳，建议过几分钟再试或换 {NonProModel})"
                        : "HTTP " + probe.Status;
                    throw new Exception(code + (string.IsNullOrEmpty(detail) ? "" : " " + detail));
                }

                lock (progressGate)
                {
                    if (firstResp == null) firstResp = probe.Text;
                }
                var node = ApiClient.TryParseJson(probe.Text);
                var hit = ImageExtractor.ExtractImage(node, probe.Text) ?? throw new Exception("未识别到图片");
                await Dispatcher.InvokeAsync(() => RenderBatchCellHit(cells[idx], hit, idx, total));
                cellHits[idx] = hit;
                cellResps[idx] = probe.Text;
                lock (progressGate) done++;
            }
            catch (Exception e)
            {
                var retryWith = provider == ApiProvider.OpenAi &&
                                Regex.IsMatch(effModel, "pro", RegexOptions.IgnoreCase)
                    ? NonProModel
                    : null;
                lock (progressGate)
                {
                    cellErrs[idx] = e.Message;
                    failed++;
                }
                await Dispatcher.InvokeAsync(() =>
                    RenderBatchCellError(cells[idx], e.Message, idx, total, retryWith, async () =>
                    {
                        lock (progressGate)
                        {
                            if (cellErrs[idx] != null)
                            {
                                failed = Math.Max(0, failed - 1);
                                cellErrs[idx] = null;
                            }
                        }
                        RenderBatchCellLoading(cells[idx], idx, total);
                        UpdateProgress();
                        await RunOne(batch[idx], idx, retryWith);
                        FinishBatchMeta();
                    }));
            }
            finally
            {
                await Dispatcher.InvokeAsync(UpdateProgress);
            }
        }

        // 并发：非 pro 5；pro 串行 + 1.5s gap
        var bypassAll = Regex.IsMatch(model, "pro", RegexOptions.IgnoreCase) && sizeMatch.Success &&
                        Math.Max(int.Parse(sizeMatch.Groups[1].Value), int.Parse(sizeMatch.Groups[2].Value)) >= 1600;
        var concurrency = Regex.IsMatch(model, "pro", RegexOptions.IgnoreCase) || bypassAll ? 1 : 5;
        var interGap = concurrency == 1 ? 1500 : 0;
        var cursor = 0;
        async Task Worker()
        {
            while (true)
            {
                int i;
                lock (cells) { if (cursor >= batch.Count) return; i = cursor++; }
                if (i > 0 && interGap > 0) await Task.Delay(interGap);
                await RunOne(batch[i], i, null);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(concurrency, batch.Count)).Select(_ => Worker()));

        var finalProgress = SnapshotProgress();
        SetStatus(BatchSummary(), finalProgress.Failed == 0);
        if (finalProgress.Failed > 0)
        {
            DebugCard.Visibility = Visibility.Visible;
            DebugCard.IsExpanded = true;
        }

        var okHits = cellHits.Where(h => h != null).Cast<GenHit>().ToList();
        if (okHits.Count > 0)
        {
            HistoryService.Add(new HistoryEntry
            {
                Prompt = prompt, Mode = "edits", Model = model, Size = size, N = okHits.Count,
                Hits = okHits.Select(h => new HistoryHit { Link = h.Link, IsData = h.IsData }).ToList(),
            });
        }

        void FinishBatchMeta()
        {
            metaHost.Children.Clear();
            metaHost.Children.Add(new TextBlock
            {
                Text = BatchSummary() + $" · 共发出 {total} 个独立请求，每请求含 1 张参考图",
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4),
                Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
            });
            for (var i = 0; i < total; i++)
            {
                metaHost.Children.Add(BuildHitMetaRow(
                    cellHits[i], i, cellResps[i], showIndex: true,
                    ok: cellHits[i] != null, errText: cellErrs[i], retry: null));
            }
        }
        FinishBatchMeta();

        DebugText.Text = $"[批处理模式：{total} 个独立请求（并发上限 {concurrency}）。下方仅展示首个成功响应。]\n\n" +
                         (finalProgress.FirstResponse == null ? "（无可展示响应）" : ApiClient.PrettyJson(finalProgress.FirstResponse));
        ScrollChatToEnd();
    }

    private void RenderBatchCellLoading(Grid cell, int idx, int total)
    {
        cell.Children.Clear();
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("ControlFillColorSecondaryBrush"),
            BorderBrush = (Brush)FindResource("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new Wpf.Ui.Controls.ProgressRing
            {
                IsIndeterminate = true, Width = 22, Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        cell.Children.Add(border);
        cell.Children.Add(BatchTag($"{idx + 1}/{total}", false));
    }

    private void RenderBatchCellHit(Grid cell, GenHit hit, int idx, int total)
    {
        cell.Children.Clear();
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Background = (Brush)FindResource("CheckerboardBrush"),
            BorderBrush = (Brush)FindResource("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
        };
        MicuPaint.Themes.Ui.RoundClip(border, 8);
        var img = new Image { Stretch = Stretch.UniformToFill, Cursor = Cursors.Hand };
        if (hit.IsData)
        {
            try
            {
                var decoded = ImageUtils.NormalizeToDataUrl(hit.DataUrl!);
                img.Source = ImageUtils.TryLoadBitmap(decoded.Bytes);
                img.MouseLeftButtonUp += (_, _) => OpenBytesExternally(decoded.Bytes, decoded.Mime);
            }
            catch { }
        }
        else if (hit.Url != null)
        {
            img.MouseLeftButtonUp += (_, _) => OpenLink(hit.Url);
            _ = LoadRemoteBatchImageAsync(hit.Url, img);
        }
        border.Child = img;
        cell.Children.Add(border);
        cell.Children.Add(BatchTag($"{idx + 1}/{total}", false));
    }

    private void RenderBatchCellError(Grid cell, string errMsg, int idx, int total, string? retryWith, Func<Task> retryAction)
    {
        cell.Children.Clear();
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(26, 244, 63, 94)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(96, 244, 63, 94)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
        };
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = errMsg.Length > 120 ? errMsg[..120] : errMsg,
            FontSize = 10, TextWrapping = TextWrapping.Wrap, MaxHeight = 60,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            Foreground = (Brush)FindResource("RoseBrush"),
        });
        if (retryWith != null)
        {
            var btn = new Button
            {
                Content = $"用 {retryWith} 重试",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Background = (Brush)FindResource("AmberBrush"),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = "单独计费",
            };
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                await retryAction();
            };
            panel.Children.Add(btn);
        }
        border.Child = panel;
        cell.Children.Add(border);
        cell.Children.Add(BatchTag($"{idx + 1}/{total} ✕", true));
    }

    private static Border BatchTag(string text, bool error)
    {
        return new Border
        {
            Background = new SolidColorBrush(error ? Color.FromArgb(230, 225, 29, 72) : Color.FromArgb(140, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = text, FontSize = 10, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), Foreground = Brushes.White },
        };
    }

    private static async Task LoadRemoteBatchImageAsync(string url, Image target)
    {
        try
        {
            var bytes = await ApiClient.DownloadBytes(url);
            var bmp = await Task.Run(() => ImageUtils.TryLoadBitmap(bytes));
            if (bmp != null)
                await target.Dispatcher.InvokeAsync(() => target.Source = bmp);
        }
        catch { }
    }
}
