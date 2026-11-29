using System.Windows;

namespace MicuPaint.Themes;

/// <summary>样式用的附加属性：圆角 / 占位文字（自定义模板通过 TemplateBinding 读取）。</summary>
public static class Ui
{
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Ui),
        new FrameworkPropertyMetadata(new CornerRadius(10), FrameworkPropertyMetadataOptions.AffectsRender));

    public static CornerRadius GetCornerRadius(DependencyObject d) => (CornerRadius)d.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject d, CornerRadius v) => d.SetValue(CornerRadiusProperty, v);

    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject d) => (string)d.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject d, string v) => d.SetValue(PlaceholderProperty, v);

    /// <summary>按圆角裁剪内容（WPF 的 ClipToBounds 只能裁直角，图片会溢出 Border 圆角）。</summary>
    public static readonly DependencyProperty ClipRadiusProperty = DependencyProperty.RegisterAttached(
        "ClipRadius", typeof(double), typeof(Ui), new PropertyMetadata(0.0, OnClipRadiusChanged));

    public static double GetClipRadius(DependencyObject d) => (double)d.GetValue(ClipRadiusProperty);
    public static void SetClipRadius(DependencyObject d, double v) => d.SetValue(ClipRadiusProperty, v);

    /// <summary>代码里创建元素时的便捷写法。</summary>
    public static T RoundClip<T>(T el, double radius) where T : FrameworkElement
    {
        SetClipRadius(el, radius);
        return el;
    }

    private static void OnClipRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        fe.SizeChanged -= UpdateClip;
        fe.SizeChanged += UpdateClip;
        ApplyClip(fe);
    }

    private static void UpdateClip(object sender, SizeChangedEventArgs e) => ApplyClip((FrameworkElement)sender);

    private static void ApplyClip(FrameworkElement fe)
    {
        var r = GetClipRadius(fe);
        fe.Clip = r <= 0 ? null : new System.Windows.Media.RectangleGeometry(
            new Rect(0, 0, fe.ActualWidth, fe.ActualHeight), r, r);
    }
}
