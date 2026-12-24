using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassFolder.Interop;

namespace GlassFolder.Services;

/// <summary>一个条目的图标资源：大图用于展开面板，小图用于九宫格预览。Rounded 表示已烘焙圆角。</summary>
public sealed record IconInfo(BitmapSource Large, BitmapSource Small, bool Rounded);

/// <summary>
/// 图标提取、规范化与缓存。
/// - 只读取文件系统的图标资源，不修改任何文件。
/// - 规范化：裁掉透明边 → 等比拟合到方形画布 → 把圆角烘焙进位图。
///   方形图标（含不透明白底）统一裁成圆角方形；圆形/异形图标只有在「几乎不裁到内容」时才裁，
///   因此不会把图标切坏，但整体视觉节奏是一致的。
/// </summary>
public static class IconService
{
    private const int LargeSize = 160;
    private const int SmallSize = 48;
    private const byte AlphaCutoff = 24;
    private const double CornerRadiusRatio = 0.24;

    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private readonly record struct CacheEntry(IconInfo Info, long Stamp);

    public static IconInfo Get(string path, string displayName)
    {
        lock (Gate)
        {
            var stamp = Stamp(path);
            if (Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Info;

            IconInfo info;
            try
            {
                info = Build(path, displayName);
            }
            catch (Exception ex)
            {
                // 图标失败绝不能影响主流程（否则拖入会丢数据）
                Log.Warn($"图标处理异常 {path}：{ex.Message}");
                var fallback = Generic(displayName);
                info = new IconInfo(fallback, Resize(fallback, SmallSize), true);
            }

            Cache[path] = new CacheEntry(info, stamp);
            return info;
        }
    }

    public static void Clear()
    {
        lock (Gate) Cache.Clear();
    }

    /// <summary>用最后写入时间 + 文件大小做缓存戳；快捷方式被替换后下次取图标会重新提取。</summary>
    private static long Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return 0;
            return info.LastWriteTimeUtc.Ticks ^ (info.Length * 397);
        }
        catch
        {
            return 0;
        }
    }

    private static IconInfo Build(string path, string displayName)
    {
        BitmapSource raw;
        try
        {
            raw = ShellIcons.Extract(path, 256) ?? Generic(displayName);
        }
        catch (Exception ex)
        {
            Log.Warn($"图标提取失败 {path}: {ex.Message}");
            raw = Generic(displayName);
        }

        var normalized = Normalize(raw, out var rounded);
        return new IconInfo(normalized, Resize(normalized, SmallSize), rounded);
    }

    /// <summary>裁掉透明边、拟合到方形画布、按需烘焙圆角。</summary>
    private static BitmapSource Normalize(BitmapSource src, out bool rounded)
    {
        rounded = false;
        try
        {
            var bgra = ToBgra32(src);
            var w = bgra.PixelWidth;
            var h = bgra.PixelHeight;
            var stride = w * 4;
            var buf = new byte[stride * h];
            bgra.CopyPixels(Int32Rect.Empty, buf, stride, 0);

            // 1) 不透明包围盒
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (var y = 0; y < h; y++)
            {
                var row = y * stride;
                for (var x = 0; x < w; x++)
                {
                    if (buf[row + x * 4 + 3] <= AlphaCutoff) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            if (maxX < 0) return src;

            var bw = maxX - minX + 1;
            var bh = maxY - minY + 1;

            // 2) 裁剪后等比拟合到 S×S 画布
            var cropped = new byte[bw * bh * 4];
            for (var y = 0; y < bh; y++)
                Buffer.BlockCopy(buf, (minY + y) * stride + minX * 4, cropped, y * bw * 4, bw * 4);
            var cropSource = BitmapSource.Create(bw, bh, 96, 96, PixelFormats.Bgra32, null, cropped, bw * 4);

            const int S = LargeSize;
            var scale = Math.Min(S / (double)bw, S / (double)bh);
            var dw = Math.Max(1, (int)Math.Round(bw * scale));
            var dh = Math.Max(1, (int)Math.Round(bh * scale));
            var ox = (S - dw) / 2;
            var oy = (S - dh) / 2;

            var canvas = RenderToCanvas(cropSource, S, dw, dh, ox, oy);
            var pixels = new byte[S * S * 4];
            canvas.CopyPixels(Int32Rect.Empty, pixels, S * 4, 0);

            // 3) 圆角遮罩（只作用于图标本体矩形）
            var r = CornerRadiusRatio * Math.Min(dw, dh);
            if (r >= 1)
            {
                var cornerFill = MeasureCornerFill(pixels, S, ox, oy, dw, dh, r);
                var (total, cut) = MeasureCut(pixels, S, ox, oy, dw, dh, r);

                // 四角基本填满 → 方形图标，直接裁；否则只在「几乎不裁到内容」时才裁
                var apply = cornerFill > 0.8 || (total > 0 && cut <= Math.Max(8, total * 0.002));
                if (apply)
                {
                    ApplyMask(pixels, S, ox, oy, dw, dh, r);
                    rounded = true;
                }
            }

            var result = BitmapSource.Create(S, S, 96, 96, PixelFormats.Pbgra32, null, pixels, S * 4);
            result.Freeze();
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"图标规范化失败：{ex.Message}");
            return src;
        }
    }

    private static BitmapSource RenderToCanvas(BitmapSource src, int size, int dw, int dh, int ox, int oy)
    {
        var img = new System.Windows.Controls.Image
        {
            Source = src,
            Width = dw,
            Height = dh,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(ox, oy, 0, 0)
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var host = new System.Windows.Controls.Border
        {
            Width = size,
            Height = size,
            Background = Brushes.Transparent,
            Child = img
        };
        host.Measure(new Size(size, size));
        host.Arrange(new Rect(0, 0, size, size));

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>图标本体四角（边长 r 的方块）被不透明像素填满的比例。</summary>
    private static double MeasureCornerFill(byte[] pixels, int size, int ox, int oy, int dw, int dh, double r)
    {
        var side = Math.Max(1, (int)Math.Round(r));
        var corners = new (int X, int Y)[]
        {
            (ox, oy), (ox + dw - side, oy), (ox, oy + dh - side), (ox + dw - side, oy + dh - side)
        };

        var filled = 0;
        foreach (var (cx, cy) in corners)
        {
            for (var y = cy; y < cy + side; y++)
            for (var x = cx; x < cx + side; x++)
            {
                if (x < 0 || y < 0 || x >= size || y >= size) continue;
                if (pixels[(y * size + x) * 4 + 3] > AlphaCutoff) filled++;
            }
        }

        return filled / (double)(side * side * corners.Length);
    }

    /// <summary>统计会被圆角裁掉的不透明像素数量。</summary>
    private static (int Total, int Cut) MeasureCut(byte[] pixels, int size, int ox, int oy, int dw, int dh, double r)
    {
        int total = 0, cut = 0;
        for (var y = oy; y < oy + dh; y++)
        for (var x = ox; x < ox + dw; x++)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) continue;
            if (pixels[(y * size + x) * 4 + 3] <= AlphaCutoff) continue;
            total++;
            if (SignedDistance(x + 0.5, y + 0.5, ox, oy, dw, dh, r) > 0.5) cut++;
        }

        return (total, cut);
    }

    private static void ApplyMask(byte[] pixels, int size, int ox, int oy, int dw, int dh, double r)
    {
        for (var y = oy; y < oy + dh; y++)
        for (var x = ox; x < ox + dw; x++)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) continue;
            var coverage = Math.Clamp(0.5 - SignedDistance(x + 0.5, y + 0.5, ox, oy, dw, dh, r), 0, 1);
            if (coverage >= 1) continue;

            var o = (y * size + x) * 4;
            pixels[o] = (byte)(pixels[o] * coverage);
            pixels[o + 1] = (byte)(pixels[o + 1] * coverage);
            pixels[o + 2] = (byte)(pixels[o + 2] * coverage);
            pixels[o + 3] = (byte)(pixels[o + 3] * coverage);
        }
    }

    /// <summary>点到圆角矩形的有符号距离（内部为负）。</summary>
    private static double SignedDistance(double px, double py, double rx, double ry, double rw, double rh, double r)
    {
        var cx = rx + rw / 2.0;
        var cy = ry + rh / 2.0;
        var qx = Math.Abs(px - cx) - (rw / 2.0 - r);
        var qy = Math.Abs(py - cy) - (rh / 2.0 - r);
        var outside = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
        var inside = Math.Min(Math.Max(qx, qy), 0);
        return outside + inside - r;
    }

    private static BitmapSource Resize(BitmapSource src, int target)
    {
        if (src.PixelWidth <= target && src.PixelHeight <= target) return src;

        var w = target;
        var h = Math.Max(1, (int)Math.Round(src.PixelHeight * (double)target / src.PixelWidth));
        var img = new System.Windows.Controls.Image
        {
            Source = src,
            Width = w,
            Height = h,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var host = new System.Windows.Controls.Border
        {
            Width = w,
            Height = h,
            Background = Brushes.Transparent,
            Child = img
        };
        host.Measure(new Size(w, h));
        host.Arrange(new Rect(0, 0, w, h));

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource ToBgra32(BitmapSource src)
    {
        if (src.Format == PixelFormats.Bgra32) return src;
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        conv.Freeze();
        return conv;
    }

    /// <summary>兜底图标：圆角方块 + 名称首字母。</summary>
    public static BitmapSource Generic(string name)
    {
        const int size = LargeSize;
        var letter = string.IsNullOrWhiteSpace(name) ? "?" : char.ToUpperInvariant(name.Trim()[0]).ToString();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, size, size);
            var brush = new LinearGradientBrush(
                Color.FromRgb(0x9A, 0xA4, 0xB4),
                Color.FromRgb(0x62, 0x6D, 0x80),
                new Point(0, 0), new Point(1, 1));
            dc.DrawRoundedRectangle(brush, null, rect, size * 0.24, size * 0.24);

            var ft = new FormattedText(
                letter,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                size * 0.5,
                Brushes.White,
                96);
            dc.DrawText(ft, new Point((size - ft.Width) / 2, (size - ft.Height) / 2));
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }
}
