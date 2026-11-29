using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MicuPaint.Services;

namespace MicuPaint.Views;

public partial class SettingsWindow
{
    private const string CustomTag = "__custom__";
    private bool _loading = true;
    private bool _syncingModel;

    /// <summary>本窗口是否执行过“清除全部本地数据”，供主窗口同步清空当前工作台。</summary>
    public bool DataCleared { get; private set; }

    public SettingsWindow()
    {
        InitializeComponent();
        PopulateModelPreset(new List<string>
        {
            "gpt-image-2",
            "gpt-image-2-pro",
            "grok-imagine-image",
            "doubao-seedream-5-0-pro-260628",
        });
        BuildAccentSwatches();
        LoadFromState();
        _loading = false;
        Closing += (_, _) => SaveAll();
    }

    private void LoadFromState()
    {
        var cfg = AppState.Config;
        BaseUrlBox.Text = cfg.BaseUrl;
        ApiKeyBox.Password = cfg.ApiKey;
        ApiKeyPlain.Text = cfg.ApiKey;
        ModelBox.Text = cfg.Model;
        SyncModelPresetFromInput();
        SelectByTag(BackgroundCombo, cfg.Background);
        SelectByTag(ModerationCombo, cfg.Moderation);
        CompressionSlider.Value = cfg.Compression;
        CompressionLabel.Text = cfg.Compression.ToString();

        var opts = AppState.Options;
        ClearOnSubmitToggle.IsChecked = opts.ClearOnSubmit;
        PersistPromptToggle.IsChecked = opts.PersistPrompt;
        TimeoutBox.Text = opts.TimeoutSeconds.ToString();
        (opts.Theme switch
        {
            "light" => ThemeLight,
            "dark" => ThemeDark,
            _ => ThemeSystem,
        }).IsChecked = true;
        SyncAccentSwatches(opts.Accent);
    }

    private void SaveAll()
    {
        var cfg = AppState.Config;
        cfg.BaseUrl = BaseUrlBox.Text.Trim();
        cfg.ApiKey = ApiKeyValue;
        cfg.Model = ModelBox.Text.Trim();
        cfg.Background = TagOf(BackgroundCombo);
        cfg.Moderation = TagOf(ModerationCombo);
        cfg.Compression = (int)CompressionSlider.Value;

        var opts = AppState.Options;
        opts.ClearOnSubmit = ClearOnSubmitToggle.IsChecked == true;
        opts.PersistPrompt = PersistPromptToggle.IsChecked == true;
        opts.TimeoutSeconds = CurrentTimeout();
        opts.Theme = ThemeLight.IsChecked == true ? "light" : ThemeDark.IsChecked == true ? "dark" : "system";
        opts.Accent = SelectedAccent();

        AppState.Save();
    }

    // ---------- 主题色色卡（对应网页版主题切换，扩展为四色）----------

    public record AccentSwatchVm(string Key, string Label, Brush C500Brush);

    private void BuildAccentSwatches()
    {
        AccentGrid.Children.Clear();
        var style = (Style)AccentGrid.FindResource("AccentSwatch");
        foreach (var p in ThemeService.Accents)
        {
            var btn = new RadioButton
            {
                GroupName = "accent",
                Style = style,
                Tag = new AccentSwatchVm(p.Key, p.Label, new SolidColorBrush(p.C500)),
            };
            btn.Checked += Opt_Changed;
            AccentGrid.Children.Add(btn);
        }
    }

    private void SyncAccentSwatches(string accent)
    {
        foreach (RadioButton btn in AccentGrid.Children)
            btn.IsChecked = ((AccentSwatchVm)btn.Tag).Key == accent;
    }

    private string SelectedAccent()
    {
        foreach (RadioButton btn in AccentGrid.Children)
            if (btn.IsChecked == true) return ((AccentSwatchVm)btn.Tag).Key;
        return ThemeService.DefaultAccent;
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
            if (item.Tag as string == tag) { combo.SelectedItem = item; return; }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string TagOf(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";

    // ---------- Model preset <-> input 联动（对应网页版 wirePresetInput）----------

    private void PopulateModelPreset(List<string> models)
    {
        var cur = ModelBox?.Text?.Trim() ?? AppState.Config.Model;
        ModelPresetCombo.Items.Clear();
        foreach (var m in models)
            ModelPresetCombo.Items.Add(new ComboBoxItem { Content = m, Tag = m });
        ModelPresetCombo.Items.Add(new ComboBoxItem { Content = "自定义…", Tag = CustomTag });
        _syncingModel = true;
        SelectByTag(ModelPresetCombo, models.Contains(cur) ? cur : CustomTag);
        _syncingModel = false;
    }

    private void ModelPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingModel || ModelBox == null) return;
        var tag = TagOf(ModelPresetCombo);
        if (tag == CustomTag)
        {
            _syncingModel = true;
            ModelBox.Text = "";
            _syncingModel = false;
            ModelBox.Focus();
        }
        else
        {
            _syncingModel = true;
            ModelBox.Text = tag;
            _syncingModel = false;
        }
    }

    private void ModelBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingModel || _loading) return;
        SyncModelPresetFromInput();
    }

    private void SyncModelPresetFromInput()
    {
        _syncingModel = true;
        var cur = ModelBox.Text.Trim();
        var found = false;
        foreach (ComboBoxItem item in ModelPresetCombo.Items)
        {
            if (item.Tag as string == cur && cur != CustomTag)
            {
                ModelPresetCombo.SelectedItem = item;
                found = true;
                break;
            }
        }
        if (!found) SelectByTag(ModelPresetCombo, CustomTag);
        _syncingModel = false;
    }

    // ---------- 获取模型列表 ----------

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        var baseurl = BaseUrlBox.Text.Trim().TrimEnd('/');
        var key = ApiKeyValue;
        if (string.IsNullOrEmpty(baseurl) || string.IsNullOrEmpty(key))
        {
            SetFetchStatus("请先填写 Base URL 和 API Key", false);
            return;
        }
        SetFetchStatus("正在获取模型列表…", null);
        try
        {
            var all = await ApiClient.FetchModels(baseurl, key);
            var filtered = all.Where(id => Regex.IsMatch(id, "image|seedream|grok", RegexOptions.IgnoreCase)).ToList();
            if (filtered.Count == 0)
            {
                SetFetchStatus($"已返回 {all.Count} 个模型，但没有匹配 image / seedream / grok 的绘图模型", false);
                return;
            }
            PopulateModelPreset(filtered);
            if (TagOf(ModelPresetCombo) != CustomTag) ModelBox.Text = TagOf(ModelPresetCombo);
            SetFetchStatus($"已加载 {filtered.Count} 个绘图模型（从 {all.Count} 个中过滤）", true);
        }
        catch (Exception ex)
        {
            SetFetchStatus("获取失败：" + ex.Message, false);
        }
    }

    private void SetFetchStatus(string msg, bool? ok)
    {
        ModelFetchStatus.Text = msg;
        ModelFetchStatus.Foreground = ok switch
        {
            true => (Brush)FindResource("SuccessBrush"),
            false => (Brush)FindResource("RoseBrush"),
            _ => (Brush)FindResource("TextMutedBrush"),
        };
    }

    // ---------- 其它 ----------

    private void CompressionSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CompressionLabel != null) CompressionLabel.Text = ((int)e.NewValue).ToString();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        SaveStatus.Text = "配置已保存到本地";
        await Task.Delay(2000);
        SaveStatus.Text = "";
    }

    private void Opt_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveAll();
        if (sender is RadioButton) ThemeService.Apply(AppState.Options.Theme);
    }

    // ---------- API Key 显示 / 隐藏（对应网页版 cfg-key-toggle）----------

    private string ApiKeyValue =>
        (ApiKeyPlain.Visibility == Visibility.Visible ? ApiKeyPlain.Text : ApiKeyBox.Password).Trim();

    private void KeyReveal_Click(object sender, RoutedEventArgs e)
    {
        var reveal = ApiKeyPlain.Visibility != Visibility.Visible;
        if (reveal)
        {
            ApiKeyPlain.Text = ApiKeyBox.Password;
            ApiKeyPlain.Visibility = Visibility.Visible;
            ApiKeyBox.Visibility = Visibility.Collapsed;
            ApiKeyPlain.Focus();
            ApiKeyPlain.CaretIndex = ApiKeyPlain.Text.Length;
        }
        else
        {
            ApiKeyBox.Password = ApiKeyPlain.Text;
            ApiKeyBox.Visibility = Visibility.Visible;
            ApiKeyPlain.Visibility = Visibility.Collapsed;
        }
        KeyRevealIcon.Symbol = reveal ? Wpf.Ui.Controls.SymbolRegular.EyeOff24 : Wpf.Ui.Controls.SymbolRegular.Eye24;
    }

    // ---------- 超时输入 ----------

    private int CurrentTimeout() =>
        int.TryParse(TimeoutBox.Text.Trim(), out var v) ? Math.Clamp(v, 10, 3600) : AppState.Options.TimeoutSeconds;

    private void TimeoutBox_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsDigit);

    private void TimeoutBox_LostFocus(object sender, RoutedEventArgs e)
    {
        TimeoutBox.Text = CurrentTimeout().ToString();
        if (!_loading) SaveAll();
    }

    /// <summary>整行可点（对应网页版 &lt;label&gt; 包住 checkbox）。</summary>
    private void OptionRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: System.Windows.Controls.Primitives.ToggleButton toggle } &&
            e.OriginalSource is DependencyObject src && !IsWithin(src, toggle))
            toggle.IsChecked = toggle.IsChecked != true;
    }

    private static bool IsWithin(DependencyObject node, DependencyObject ancestor)
    {
        for (var cur = node; cur != null; cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur))
            if (cur == ancestor) return true;
        return false;
    }

    // ---------- 清除所有本地数据（页内二次确认）----------

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmPanel.Visibility = Visibility.Visible;
        ClearAllBtn.Visibility = Visibility.Collapsed;
    }

    private void ClearCancel_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmPanel.Visibility = Visibility.Collapsed;
        ClearAllBtn.Visibility = Visibility.Visible;
    }

    private void ClearConfirm_Click(object sender, RoutedEventArgs e)
    {
        ClearCancel_Click(sender, e);
        AppState.ClearAllData();
        DataCleared = true;
        _loading = true;
        LoadFromState();
        _loading = false;
        ThemeService.Apply(AppState.Options.Theme);
        SetFetchStatus("", null);
        SaveStatus.Text = "已清除全部本地数据";
    }
}
