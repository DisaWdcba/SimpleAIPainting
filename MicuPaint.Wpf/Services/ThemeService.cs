using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace MicuPaint.Services;

public static class ThemeService
{
    public static event Action? ThemeChanged;

    public static bool IsDark { get; private set; }
    private static string? _appliedAccent;

    /// <summary>一套主题色（品牌色三档，对应网页版 Tailwind brand-500/600/700）。</summary>
    public record AccentPalette(string Key, string Label, Color C500, Color C600, Color C700);

    public const string DefaultAccent = "matcha";

    public static readonly AccentPalette[] Accents =
    [
        new("sakura",   "樱花粉", Rgb(0xEC4899), Rgb(0xDB2777), Rgb(0xBE185D)),
        new("sky",      "天空蓝", Rgb(0x0EA5E9), Rgb(0x0284C7), Rgb(0x0369A1)),
        new("matcha",   "抹茶绿", Rgb(0x22C55E), Rgb(0x16A34A), Rgb(0x15803D)),
        new("obsidian", "曜石黑", Rgb(0x71717A), Rgb(0x52525B), Rgb(0x3F3F46)),
    ];

    public static void Apply(string theme) => Apply(theme, AppState.Options.Accent);

    public static void Apply(string theme, string accent)
    {
        var resolved = theme switch
        {
            "dark" => ApplicationTheme.Dark,
            "light" => ApplicationTheme.Light,
            _ => SystemThemeIsDark() ? ApplicationTheme.Dark : ApplicationTheme.Light,
        };
        var dark = resolved == ApplicationTheme.Dark;
        if (_appliedAccent == accent && IsDark == dark) return;
        IsDark = dark;
        ApplyAccent(accent, resolved);
        // Apply the accent first so theme-derived brushes are created from the new colors.
        ApplicationThemeManager.Apply(resolved, WindowBackdropType.None, updateAccent: false);
        RefreshOpenWindows();
        _appliedAccent = accent;
        ThemeChanged?.Invoke();
    }

    /// <summary>Synchronizes the latest WPF-UI resources into every open window.</summary>
    private static void RefreshOpenWindows()
    {
        if (Application.Current is null) return;
        foreach (Window window in Application.Current.Windows)
        {
            ApplicationThemeManager.Apply(window);
            window.SetResourceReference(Window.BackgroundProperty,
                window is MainWindow ? "AppBackgroundBrush" : "SurfaceBrush");
            window.InvalidateVisual();
        }
    }

    /// <summary>运行时替换 App.xaml 里的 Brand 资源 + WPF-UI 强调色（主按钮 / 焦点圈等）。</summary>
    private static void ApplyAccent(string accent, ApplicationTheme theme)
    {
        var p = Accents.FirstOrDefault(a => a.Key == accent) ?? Accents.First(a => a.Key == DefaultAccent);
        var res = Application.Current.Resources;
        var dark = theme == ApplicationTheme.Dark;

        res["Brand500Color"] = p.C500;
        res["Brand600Color"] = p.C600;
        res["Brand700Color"] = p.C700;
        res["Brand500Brush"] = Frozen(new SolidColorBrush(p.C500));
        res["Brand600Brush"] = Frozen(new SolidColorBrush(p.C600));
        res["Brand700Brush"] = Frozen(new SolidColorBrush(p.C700));

        var bubble = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop(p.C500, 0),
                new GradientStop(p.C600, 1),
            },
        };
        res["UserBubbleBrush"] = Frozen(bubble);

        // 品牌色浅调（brand-50/100/200/400 + focus ring）；暗色用半透明叠加
        res["Brand50Brush"] = Brush(dark ? WithAlpha(p.C500, 0x1F) : Mix(Colors.White, p.C500, 0.06));
        res["Brand100Brush"] = Brush(dark ? WithAlpha(p.C500, 0x33) : Mix(Colors.White, p.C500, 0.16));
        res["Brand200Brush"] = Brush(dark ? WithAlpha(p.C500, 0x55) : Mix(Colors.White, p.C500, 0.30));
        res["Brand400Brush"] = Brush(Mix(p.C500, Colors.White, 0.22));
        res["BrandRingBrush"] = Brush(WithAlpha(p.C500, dark ? (byte)0x30 : (byte)0x1A));
        res["BrandSoftTextBrush"] = Brush(dark ? Mix(p.C500, Colors.White, 0.45) : p.C700);
        res["BrandShadow"] = Frozen(new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = p.C500, BlurRadius = 14, ShadowDepth = 4, Direction = 270, Opacity = dark ? 0.22 : 0.28,
        });

        ApplySlatePalette(res, dark);

        // 页面背景（对应网页版 body background：亮色 = 品牌色调白，如抹茶 #f7fbf6；暗色 = slate-900 微调品牌色）
        var bg = dark ? Mix(Rgb(0x0F172A), p.C500, 0.05) : Mix(Colors.White, p.C500, 0.045);
        res["AppBackgroundColor"] = bg;
        res["AppBackgroundBrush"] = Frozen(new SolidColorBrush(bg));

        // 左上光晕（对应网页版 .bg-gradient-blob 的 radial-gradient + blur）
        var blobColor = dark
            ? Color.FromArgb(0x2E, p.C500.R, p.C500.G, p.C500.B)               // rgba(brand,0.18)
            : WithAlpha(Mix(Colors.White, p.C500, 0.16), 0xCC);                // brand-100 @ 0.8
        res["BlobBrush"] = Frozen(new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5, RadiusY = 0.5,
            GradientStops =
            {
                new GradientStop(blobColor, 0),
                new GradientStop(WithAlpha(blobColor, 0), 1),
            },
        });

        // 点阵纹理（对应网页版 .bg-pattern：32px 网格 1px 圆点）
        var dotColor = dark
            ? Color.FromArgb(0x0E, 0x94, 0xA3, 0xB8)
            : Color.FromArgb(0x59, 0xCB, 0xD5, 0xE1);
        var dots = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 32, 32),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 32, 32),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
            Drawing = new GeometryDrawing(
                Frozen(new SolidColorBrush(dotColor)), null,
                new EllipseGeometry(new Point(1, 1), 1, 1)),
        };
        res["DotPatternBrush"] = Frozen(dots);

        // WPF-UI 会按明暗模式自动衍生 Primary / Secondary 强调色变体
        ApplicationAccentColorManager.Apply(p.C600, theme);
    }

    /// <summary>
    /// Tailwind slate 语义色（对应网页版 .bg-white / .text-slate-* / .border-slate-* 及 html.dark 覆盖），
    /// 并在 Application 顶层覆盖 WPF-UI 的文本 / 描边 / 卡片画刷，让内置控件也统一到同一套配色。
    /// </summary>
    private static void ApplySlatePalette(ResourceDictionary res, bool dark)
    {
        var tokens = dark
            ? new Dictionary<string, uint>
            {
                ["SurfaceBrush"] = 0xFF111827, ["SurfaceMutedBrush"] = 0xFF1E293B, ["SurfaceHeaderBrush"] = 0xFF162032,
                ["SurfaceSunkenBrush"] = 0xFF1E293B, ["SurfaceHoverBrush"] = 0xFF25344A, ["SurfacePressedBrush"] = 0xFF2C3D57,
                ["HeaderBarBrush"] = 0xE00F172A,
                ["LineBrush"] = 0xFF334155, ["LineSoftBrush"] = 0xFF263244, ["LineStrongBrush"] = 0xFF475569,
                ["TextStrongBrush"] = 0xFFE2E8F0, ["TextBodyBrush"] = 0xFFCBD5E1, ["TextMutedBrush"] = 0xFF94A3B8,
                ["TextFaintBrush"] = 0xFF64748B, ["TextGhostBrush"] = 0xFF475569,
                ["OverlayChipBrush"] = 0xE60F172A, ["OverlayChipTextBrush"] = 0xFFE2E8F0,
                ["RoseSoftBrush"] = 0x33F43F5E, ["RoseLineBrush"] = 0x66F43F5E,
                ["AmberSoftBrush"] = 0x22F59E0B, ["AmberLineBrush"] = 0x55D97706, ["AmberTextBrush"] = 0xFFFCD34D,

                ["TextFillColorPrimaryBrush"] = 0xFFE2E8F0, ["TextFillColorSecondaryBrush"] = 0xFF94A3B8,
                ["TextFillColorTertiaryBrush"] = 0xFF64748B, ["ControlStrokeColorDefaultBrush"] = 0xFF334155,
                ["CardBackgroundFillColorDefaultBrush"] = 0xFF111827, ["ControlFillColorSecondaryBrush"] = 0xFF1E293B,
            }
            : new Dictionary<string, uint>
            {
                ["SurfaceBrush"] = 0xFFFFFFFF, ["SurfaceMutedBrush"] = 0xFFF8FAFC,
                ["SurfaceHeaderBrush"] = 0xFFFBFCFD, ["SurfaceSunkenBrush"] = 0xFFF1F5F9,
                ["SurfaceHoverBrush"] = 0xFFF1F5F9, ["SurfacePressedBrush"] = 0xFFE2E8F0,
                ["HeaderBarBrush"] = 0xCCFFFFFF,
                ["LineBrush"] = 0xFFE2E8F0, ["LineSoftBrush"] = 0xFFF1F5F9,
                ["LineStrongBrush"] = 0xFFCBD5E1,
                ["TextStrongBrush"] = 0xFF1E293B, ["TextBodyBrush"] = 0xFF475569,
                ["TextMutedBrush"] = 0xFF64748B, ["TextFaintBrush"] = 0xFF94A3B8,
                ["TextGhostBrush"] = 0xFFCBD5E1,
                ["OverlayChipBrush"] = 0xE6FFFFFF, ["OverlayChipTextBrush"] = 0xFF334155,
                ["RoseSoftBrush"] = 0xFFFFF1F2, ["RoseLineBrush"] = 0xFFFECDD3,
                ["AmberSoftBrush"] = 0x99FFFBEB, ["AmberLineBrush"] = 0x99FDE68A,
                ["AmberTextBrush"] = 0xFF78350F,

                ["TextFillColorPrimaryBrush"] = 0xFF1E293B, ["TextFillColorSecondaryBrush"] = 0xFF64748B,
                ["TextFillColorTertiaryBrush"] = 0xFF94A3B8, ["ControlStrokeColorDefaultBrush"] = 0xFFE2E8F0,
                ["CardBackgroundFillColorDefaultBrush"] = 0xFFFFFFFF, ["ControlFillColorSecondaryBrush"] = 0xFFF8FAFC,
            };

        foreach (var (key, argb) in tokens)
            res[key] = Brush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

        var tileA = dark ? Rgb(0x1E293B) : Rgb(0xF1F5F9);
        var tileB = dark ? Rgb(0x162032) : Rgb(0xF8FAFC);
        res["EmptyTileBrush"] = Frozen(new LinearGradientBrush(tileA, tileB, new Point(0, 0), new Point(1, 1)));

        // .checkerboard（暗色：#1e293b / #0f172a）
        var cbBase = dark ? Rgb(0x0F172A) : Colors.White;
        var cbAlt = dark ? Rgb(0x1E293B) : Rgb(0xF1F5F9);
        var squares = new GeometryGroup();
        squares.Children.Add(new RectangleGeometry(new Rect(0, 0, 8, 8)));
        squares.Children.Add(new RectangleGeometry(new Rect(8, 8, 8, 8)));
        res["CheckerboardBrush"] = Frozen(new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 16, 16),
            ViewportUnits = BrushMappingMode.Absolute,
            Drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(Brush(cbBase), null, new RectangleGeometry(new Rect(0, 0, 16, 16))),
                    new GeometryDrawing(Brush(cbAlt), null, squares),
                },
            },
        });
    }

    private static SolidColorBrush Brush(Color c) => Frozen(new SolidColorBrush(c));

    public static bool SystemThemeIsDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    private static Color Rgb(int hex) =>
        Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);

    /// <summary>base 向 tint 混合 amount（0~1），即网页版「品牌色调白 / 调深」的手法。</summary>
    private static Color Mix(Color baseColor, Color tint, double amount) => Color.FromRgb(
        (byte)(baseColor.R + (tint.R - baseColor.R) * amount),
        (byte)(baseColor.G + (tint.G - baseColor.G) * amount),
        (byte)(baseColor.B + (tint.B - baseColor.B) * amount));

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static T Frozen<T>(T brush) where T : Freezable
    {
        brush.Freeze();
        return brush;
    }
}
