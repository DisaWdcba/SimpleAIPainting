using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using MicuPaint.Services;

namespace MicuPaint.Views;

public partial class MaskEditorWindow
{
    private readonly RefImage _image;
    private bool _canvasReady;

    // 与网页版一致的涂抹色：rgba(239, 68, 68, 0.55)
    private static readonly Color MaskColor = Color.FromArgb(140, 239, 68, 68);

    public MaskEditorWindow(RefImage image, int index)
    {
        InitializeComponent();
        _image = image;
        TitleText.Text = $"编辑第 {index + 1} 张（可选）";
        EditImage.Source = image.Bitmap;
        EditImage.MaxHeight = 460;
        EditImage.MaxWidth = 660;

        EditImage.SizeChanged += (_, _) => SetupCanvas();
        Loaded += (_, _) => SetupCanvas();
        Closing += (_, _) => PersistMask();
        UpdateDrawingAttributes();
    }

    private void SetupCanvas()
    {
        var w = EditImage.ActualWidth;
        var h = EditImage.ActualHeight;
        if (w <= 0 || h <= 0) return;

        Ink.Width = w;
        Ink.Height = h;
        Ink.ClipToBounds = true;

        if (!_canvasReady)
        {
            _canvasReady = true;
            // 恢复已有涂抹（按旧显示尺寸 → 新显示尺寸缩放）
            if (_image.HasMask && _image.MaskDisplayW > 0 && _image.MaskDisplayH > 0)
            {
                var sc = _image.Strokes.Clone();
                var m = Matrix.Identity;
                m.Scale(w / _image.MaskDisplayW, h / _image.MaskDisplayH);
                sc.Transform(m, true);
                Ink.Strokes = sc;
            }
        }
    }

    private void UpdateDrawingAttributes()
    {
        if (Ink == null) return;
        var size = BrushSlider?.Value ?? 32;
        Ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = MaskColor,
            Width = size,
            Height = size,
            FitToCurve = true,
            IsHighlighter = true, // 半透明叠加不叠色，等效网页版固定 alpha 涂抹
            StylusTip = StylusTip.Ellipse,
        };
    }

    private void Tool_Changed(object sender, RoutedEventArgs e)
    {
        if (Ink == null || BrushBtn == null || EraserBtn == null) return;
        if (ReferenceEquals(sender, BrushBtn))
        {
            EraserBtn.IsChecked = false;
            Ink.EditingMode = InkCanvasEditingMode.Ink;
        }
        else
        {
            BrushBtn.IsChecked = false;
            Ink.EditingMode = InkCanvasEditingMode.EraseByPoint;
            var size = BrushSlider?.Value ?? 32;
            Ink.EraserShape = new EllipseStylusShape(size, size);
        }
    }

    private void BrushSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BrushSizeLabel != null) BrushSizeLabel.Text = ((int)e.NewValue).ToString();
        UpdateDrawingAttributes();
        if (Ink != null && Ink.EditingMode == InkCanvasEditingMode.EraseByPoint)
            Ink.EraserShape = new EllipseStylusShape(e.NewValue, e.NewValue);
    }

    private void ClearMask_Click(object sender, RoutedEventArgs e) => Ink.Strokes.Clear();

    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private void PersistMask()
    {
        _image.Strokes = Ink.Strokes.Clone();
        _image.MaskDisplayW = Ink.Width is double.NaN ? EditImage.ActualWidth : Ink.Width;
        _image.MaskDisplayH = Ink.Height is double.NaN ? EditImage.ActualHeight : Ink.Height;
    }
}
