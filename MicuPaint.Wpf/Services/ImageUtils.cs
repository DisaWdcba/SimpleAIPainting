using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MicuPaint.Services;

public record DecodedBase64(string DataUrl, string Mime, string B64, byte[] Bytes);

public static class ImageUtils
{
    // 与网页版一致的压缩阈值：>1.5MB 或任一边 >2048px → 缩到 ≤2048px；JPEG q≈0.85；PNG 保留 alpha
    public const long CompressThresholdBytes = (long)(1.5 * 1024 * 1024);
    public const int MaxEdge = 2048;
    private const int ReferenceDefaultQuality = 86;

    /// <summary>对应网页版 normalizeToDataUrl：清洗 Base64 / DataURL，按魔数嗅探 MIME。</summary>
    public static DecodedBase64 NormalizeToDataUrl(string raw)
    {
        var s = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(s)) throw new Exception("输入内容不能为空");
        var prefixRe = new Regex(@"^data:[^;,]+;base64,", RegexOptions.IgnoreCase);
        while (prefixRe.IsMatch(s)) s = prefixRe.Replace(s, "", 1);
        s = Regex.Replace(s, @"\s+", "");
        if (!Regex.IsMatch(s, @"^[A-Za-z0-9+/=]+$")) throw new Exception("包含非法的 Base64 字符");

        byte[] bytes;
        try
        {
            var padded = s.Length % 4 == 0 ? s : s.PadRight((s.Length + 3) / 4 * 4, '=');
            bytes = Convert.FromBase64String(padded);
        }
        catch (Exception e) { throw new Exception("Base64 解码失败：" + e.Message); }

        var b = bytes;
        var mime = "image/png";
        if (b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4e && b[3] == 0x47) mime = "image/png";
        else if (b.Length >= 3 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff) mime = "image/jpeg";
        else if (b.Length >= 3 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) mime = "image/gif";
        else if (b.Length >= 12 && b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 &&
                 b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) mime = "image/webp";
        return new DecodedBase64("data:" + mime + ";base64," + s, mime, s, bytes);
    }

    public static BitmapSource LoadBitmap(byte[] bytes)
    {
        using var source = new MemoryStream(bytes, writable: false);
        return LoadBitmap(source);
    }

    public static BitmapSource LoadThumbnail(Stream source, int pixels)
    {
        var frame = BitmapFrame.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        var side = Math.Min(width, height);
        source.Position = 0;
        return LoadBitmap(source, Math.Min(pixels, side),
            new Int32Rect((width - side) / 2, (height - side) / 2, side, side));
    }

    private static BitmapSource LoadBitmap(Stream source, int decodeWidth = 0, Int32Rect crop = default)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeWidth;
        bmp.SourceRect = crop;
        bmp.StreamSource = source;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static BitmapSource? TryLoadBitmap(byte[] bytes)
    {
        try { return LoadBitmap(bytes); } catch { return null; }
    }

    public static byte[] EncodePng(BitmapSource source)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static byte[] EncodeJpeg(BitmapSource source, int quality = 85)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>对应网页版 compressIfNeeded：过大参考图自动压缩，避免请求体撑爆代理。</summary>
    public static (byte[] bytes, string mime, string fileName, long originalSize, bool compressed)
        CompressIfNeeded(byte[] bytes, string fileName, string mime, BitmapSource? bitmap = null)
    {
        var bmp = bitmap ?? TryLoadBitmap(bytes);
        if (bmp == null) return (bytes, mime, fileName, bytes.Length, false);

        var isPng = mime == "image/png" || fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        var needsResize = bmp.PixelWidth > MaxEdge || bmp.PixelHeight > MaxEdge;
        if (bytes.LongLength <= CompressThresholdBytes && !needsResize)
            return (bytes, mime, fileName, bytes.Length, false);

        BitmapSource src = bmp;
        if (needsResize)
        {
            var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(bmp.PixelWidth, bmp.PixelHeight));
            var tb = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
            tb.Freeze();
            src = tb;
        }

        var outBytes = isPng ? EncodePng(src) : EncodeJpeg(src, 85);
        if (outBytes.LongLength >= bytes.LongLength)
            return (bytes, mime, fileName, bytes.Length, false); // 压缩没帮助，保留原图

        var ext = isPng ? "png" : "jpg";
        var newName = Regex.Replace(string.IsNullOrEmpty(fileName) ? "image" : fileName, @"\.[^.]+$", "") + ".compressed." + ext;
        return (outBytes, isPng ? "image/png" : "image/jpeg", newName, bytes.LongLength, true);
    }

    /// <summary>
    /// 编码 JSON 图片输入时使用的体积预算。HTML 版会按本次请求中的图片数量均分约 3MB
    /// 预算，并在超出时缩放到 2048 边长、以 JPEG 质量 0.86 逐步压缩；桌面端保持相同策略。
    /// </summary>
    public static (byte[] bytes, string mime) EncodeReferenceVariant(
        byte[] imageBytes,
        StrokeCollection? strokes,
        double displayW,
        double displayH,
        int maxBinaryBytes)
    {
        if (maxBinaryBytes <= 0) maxBinaryBytes = 64 * 1024;
        var image = LoadBitmap(imageBytes);
        var sourceW = image.PixelWidth;
        var sourceH = image.PixelHeight;
        var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(sourceW, sourceH));
        var quality = ReferenceDefaultQuality;
        byte[]? last = null;

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var width = Math.Max(1, (int)Math.Round(sourceW * scale));
            var height = Math.Max(1, (int)Math.Round(sourceH * scale));
            var rendered = RenderReferenceBitmap(image, strokes, displayW, displayH, width, height);
            last = EncodeJpeg(rendered, quality);
            if (last.Length <= maxBinaryBytes) return (last, "image/jpeg");

            var ratio = Math.Sqrt((double)maxBinaryBytes / last.Length) * 0.94;
            if (ratio < 0.92)
                scale *= Math.Max(0.5, Math.Min(0.88, ratio));
            else if (quality > 50)
                quality = Math.Max(50, quality - 10);
            else
                scale *= 0.82;
        }

        return (last ?? EncodeJpeg(image, 50), "image/jpeg");
    }

    public static string ToDataUrl(byte[] bytes, string mime) =>
        "data:" + mime + ";base64," + Convert.ToBase64String(bytes);

    /// <summary>把 InkCanvas 笔画栅格化到目标（原图）尺寸，返回 Pbgra32 像素缓冲。</summary>
    public static byte[] RasterizeStrokes(StrokeCollection strokes, double displayW, double displayH, int natW, int natH)
    {
        var sc = strokes.Clone();
        if (displayW > 0 && displayH > 0)
        {
            var m = Matrix.Identity;
            m.Scale(natW / displayW, natH / displayH);
            sc.Transform(m, true);
        }
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            foreach (var s in sc) s.Draw(dc);
        }
        var rtb = new RenderTargetBitmap(natW, natH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var pixels = new byte[natW * natH * 4];
        rtb.CopyPixels(pixels, natW * 4, 0);
        return pixels;
    }

    /// <summary>
    /// 对应网页版 buildAlphaMaskBlob：白底 + destination-out 涂抹区 → OpenAI 规范 alpha mask
    /// （alpha 低的区域表示要修改）。
    /// </summary>
    public static byte[] BuildAlphaMaskPng(StrokeCollection strokes, double displayW, double displayH, int natW, int natH)
    {
        var strokePixels = RasterizeStrokes(strokes, displayW, displayH, natW, natH);
        var outPixels = new byte[natW * natH * 4]; // Bgra32
        for (int i = 0; i < outPixels.Length; i += 4)
        {
            var strokeA = strokePixels[i + 3];
            var a = (byte)(255 - strokeA); // dest-out: 255 * (1 - srcA/255)
            outPixels[i] = 255;     // B
            outPixels[i + 1] = 255; // G
            outPixels[i + 2] = 255; // R
            outPixels[i + 3] = a;
        }
        var wb = new WriteableBitmap(natW, natH, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, natW, natH), outPixels, natW * 4, 0);
        wb.Freeze();
        return EncodePng(wb);
    }

    /// <summary>对应网页版 buildMaskedComposite：原图 + 半透明红色涂抹叠加 → PNG。</summary>
    public static byte[] BuildMaskedCompositePng(byte[] imageBytes, StrokeCollection strokes, double displayW, double displayH)
    {
        var img = LoadBitmap(imageBytes);
        int natW = img.PixelWidth, natH = img.PixelHeight;
        return EncodePng(RenderReferenceBitmap(img, strokes, displayW, displayH, natW, natH));
    }

    public static bool StrokesHaveInk(StrokeCollection? strokes) => strokes is { Count: > 0 };

    private static BitmapSource RenderReferenceBitmap(
        BitmapSource image,
        StrokeCollection? strokes,
        double displayW,
        double displayH,
        int width,
        int height)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // JPEG has no alpha. The browser implementation paints a white base before
            // drawing the source image, so transparent inputs retain the same appearance.
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawImage(image, new Rect(0, 0, width, height));
            if (strokes is { Count: > 0 })
            {
                var sc = strokes.Clone();
                var dw = displayW > 0 ? displayW : image.PixelWidth;
                var dh = displayH > 0 ? displayH : image.PixelHeight;
                var m = Matrix.Identity;
                m.Scale(width / dw, height / dh);
                sc.Transform(m, true);
                foreach (var stroke in sc) stroke.Draw(dc);
            }
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
