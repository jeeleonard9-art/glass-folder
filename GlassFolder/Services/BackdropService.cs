using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassFolder.Interop;

namespace GlassFolder.Services;

/// <summary>
/// 「磨砂玻璃」的背景来源：对桌面做一次快照 → 大幅缩小 → 多遍盒式模糊（约等于高斯）。
/// 每个文件夹窗口按自己的屏幕位置从这张模糊图里取对应区域，因此移动文件夹时背景天然对齐。
/// PrintWindow 只渲染桌面窗口，拍不到我们的文件夹；整屏抓图回退时才会临时隐藏自有窗口。
/// </summary>
public sealed class BackdropService
{
    /// <summary>模糊后的整张虚拟桌面（低分辨率，已冻结）。</summary>
    public BitmapSource? Snapshot { get; private set; }

    /// <summary>快照对应的虚拟桌面物理像素范围。</summary>
    public Rect VirtualBounds { get; private set; }

    public event Action? Changed;

    /// <summary>
    /// 拍摄桌面快照。优先用 PrintWindow 直接渲染桌面窗口（Progman），
    /// 这样得到的只有「壁纸 + 桌面图标」：不会拍到我们的文件夹窗口（因此刷新时无需隐藏窗口，
    /// 也就不会打断正在进行的拖拽），也不会把其他程序窗口和任务栏拍进玻璃背景。
    /// PrintWindow 不可用时退回整屏抓图。
    /// </summary>
    public void CaptureDesktop(IReadOnlyList<IntPtr>? hideWindows = null)
    {
        try
        {
            var bounds = NativeMethods.GetVirtualScreen();
            var w = (int)bounds.Width;
            var h = (int)bounds.Height;
            if (w <= 0 || h <= 0) return;

            var full = TryPrintDesktop(w, h, bounds);
            if (full is null || IsBlank(full))
            {
                if (full is not null) Log.Warn("PrintWindow 抓桌面得到空白画面，改用整屏抓图");
                full = CaptureScreenHiding(hideWindows, out bounds);
            }

            if (full is null) return;
            Build(full, bounds);
        }
        catch (Exception ex)
        {
            Log.Warn($"背景快照失败：{ex.Message}");
        }
    }

    /// <summary>用 PrintWindow 把桌面窗口渲染到内存位图。</summary>
    private static BitmapSource? TryPrintDesktop(int w, int h, Rect virtualBounds)
    {
        var progman = NativeMethods.GetShellWindow();
        if (progman == IntPtr.Zero) return null;

        // Progman 通常只覆盖主显示器。虚拟桌面更大或原点为负时，PrintWindow 填不满整张图，
        // 必须退回整屏抓图，否则副屏上的玻璃会裁到错误的背景。
        if (NativeMethods.GetWindowRect(progman, out var rc))
        {
            if (rc.Left > virtualBounds.X || rc.Top > virtualBounds.Y ||
                rc.Right < virtualBounds.X + virtualBounds.Width ||
                rc.Bottom < virtualBounds.Y + virtualBounds.Height)
                return null;
        }

        if (!TryCreateSurface(w, h, out var hdcScreen, out var hdcMem, out var hbmp, out var old))
            return null;

        try
        {
            if (!NativeMethods.PrintWindow(progman, hdcMem, NativeMethods.PW_RENDERFULLCONTENT))
                return null;

            NativeMethods.SelectObject(hdcMem, old);
            old = IntPtr.Zero;

            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            ReleaseSurface(hdcScreen, hdcMem, hbmp, old);
        }
    }

    /// <summary>画面是否几乎为单一颜色（说明没抓到内容）。</summary>
    private static bool IsBlank(BitmapSource src)
    {
        try
        {
            var w = src.PixelWidth;
            var h = src.PixelHeight;
            var stride = w * 4;
            var buf = new byte[stride * h];
            src.CopyPixels(Int32Rect.Empty, buf, stride, 0);

            double sum = 0, sumSq = 0;
            var n = 0;
            for (var y = 0; y < h; y += Math.Max(1, h / 48))
            for (var x = 0; x < w; x += Math.Max(1, w / 48))
            {
                var o = y * stride + x * 4;
                var v = (buf[o] + buf[o + 1] + buf[o + 2]) / 3.0;
                sum += v;
                sumSq += v * v;
                n++;
            }

            if (n == 0) return true;
            var mean = sum / n;
            var variance = sumSq / n - mean * mean;
            return variance < 4.0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>整屏抓图前临时隐藏自有窗口，避免把玻璃文件夹拍进背景。</summary>
    private static BitmapSource? CaptureScreenHiding(IReadOnlyList<IntPtr>? hideWindows, out Rect bounds)
    {
        var hidden = new List<IntPtr>();
        if (hideWindows is not null)
        {
            foreach (var hwnd in hideWindows)
            {
                if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd)) continue;
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
                hidden.Add(hwnd);
            }
        }

        try
        {
            return CaptureScreen(out bounds);
        }
        finally
        {
            foreach (var hwnd in hidden)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }
    }

    /// <summary>抓取整块虚拟桌面的原始画面（物理像素）。失败返回 null。</summary>
    public static BitmapSource? CaptureScreen(out Rect bounds)
    {
        bounds = NativeMethods.GetVirtualScreen();
        var w = (int)bounds.Width;
        var h = (int)bounds.Height;
        if (w <= 0 || h <= 0) return null;

        if (!TryCreateSurface(w, h, out var hdcScreen, out var hdcMem, out var hbmp, out var old))
            return null;

        try
        {
            if (!NativeMethods.BitBlt(hdcMem, 0, 0, w, h, hdcScreen, (int)bounds.X, (int)bounds.Y,
                    NativeMethods.SRCCOPY))
                return null;

            NativeMethods.SelectObject(hdcMem, old);
            old = IntPtr.Zero;

            var full = Imaging.CreateBitmapSourceFromHBitmap(
                hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            full.Freeze();
            return full;
        }
        finally
        {
            ReleaseSurface(hdcScreen, hdcMem, hbmp, old);
        }
    }

    private static bool TryCreateSurface(int w, int h, out IntPtr hdcScreen, out IntPtr hdcMem,
        out IntPtr hbmp, out IntPtr old)
    {
        hdcScreen = IntPtr.Zero;
        hdcMem = IntPtr.Zero;
        hbmp = IntPtr.Zero;
        old = IntPtr.Zero;

        hdcScreen = NativeMethods.GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return false;

        hdcMem = NativeMethods.CreateCompatibleDC(hdcScreen);
        if (hdcMem == IntPtr.Zero)
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen);
            hdcScreen = IntPtr.Zero;
            return false;
        }

        hbmp = NativeMethods.CreateCompatibleBitmap(hdcScreen, w, h);
        if (hbmp == IntPtr.Zero)
        {
            NativeMethods.DeleteDC(hdcMem);
            NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen);
            hdcMem = IntPtr.Zero;
            hdcScreen = IntPtr.Zero;
            return false;
        }

        old = NativeMethods.SelectObject(hdcMem, hbmp);
        return true;
    }

    private static void ReleaseSurface(IntPtr hdcScreen, IntPtr hdcMem, IntPtr hbmp, IntPtr old)
    {
        if (hdcMem != IntPtr.Zero && old != IntPtr.Zero)
            NativeMethods.SelectObject(hdcMem, old);
        if (hbmp != IntPtr.Zero) NativeMethods.DeleteObject(hbmp);
        if (hdcMem != IntPtr.Zero) NativeMethods.DeleteDC(hdcMem);
        if (hdcScreen != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen);
    }

    /// <summary>从给定图片生成快照（离线预览用）。</summary>
    public void CaptureFromImage(BitmapSource image, Rect bounds)
    {
        Build(image, bounds);
    }

    private void Build(BitmapSource full, Rect bounds)
    {
        var minSide = Math.Min(full.PixelWidth, full.PixelHeight);
        var scale = Math.Max(2, (int)Math.Round(minSide / 240.0));
        var w = Math.Max(8, full.PixelWidth / scale);
        var h = Math.Max(8, full.PixelHeight / scale);

        var small = Downscale(full, w, h);
        // 目标模糊半径约 20 个屏幕像素：既明显磨砂，又保留壁纸的大块结构与色彩
        var radius = Math.Clamp((int)Math.Round(20.0 / scale), 1, 6);
        Snapshot = BoxBlur(small, radius);
        VirtualBounds = bounds;
        Changed?.Invoke();
    }

    private static BitmapSource Downscale(BitmapSource src, int w, int h)
    {
        var img = new Image
        {
            Source = src,
            Width = w,
            Height = h,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var host = new Border { Width = w, Height = h, Background = Brushes.Transparent, Child = img };
        host.Measure(new Size(w, h));
        host.Arrange(new Rect(0, 0, w, h));

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>三遍盒式模糊 ≈ 高斯；边缘按夹取处理，避免边缘发暗。附带极轻微的饱和度提升。</summary>
    private static BitmapSource BoxBlur(BitmapSource src, int radius)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        var stride = w * 4;
        var a = new byte[stride * h];
        src.CopyPixels(Int32Rect.Empty, a, stride, 0);
        var b = new byte[a.Length];

        for (var pass = 0; pass < 3; pass++)
        {
            BlurHorizontal(a, b, w, h, radius);
            BlurVertical(b, a, w, h, radius);
        }

        const float boost = 1.16f;
        for (var i = 0; i + 3 < a.Length; i += 4)
        {
            var bb = a[i];
            var gg = a[i + 1];
            var rr = a[i + 2];
            var gray = 0.299f * rr + 0.587f * gg + 0.114f * bb;
            a[i] = Clamp(gray + (bb - gray) * boost);
            a[i + 1] = Clamp(gray + (gg - gray) * boost);
            a[i + 2] = Clamp(gray + (rr - gray) * boost);
            a[i + 3] = 255;
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, a, stride);
        result.Freeze();
        return result;
    }

    private static byte Clamp(float v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)v;

    private static void BlurHorizontal(byte[] src, byte[] dst, int w, int h, int r)
    {
        var win = 2 * r + 1;
        var half = win / 2;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
            for (var k = -r; k <= r; k++)
            {
                var o = row + Math.Clamp(k, 0, w - 1) * 4;
                s0 += src[o];
                s1 += src[o + 1];
                s2 += src[o + 2];
                s3 += src[o + 3];
            }

            for (var x = 0; x < w; x++)
            {
                var o = row + x * 4;
                dst[o] = (byte)((s0 + half) / win);
                dst[o + 1] = (byte)((s1 + half) / win);
                dst[o + 2] = (byte)((s2 + half) / win);
                dst[o + 3] = (byte)((s3 + half) / win);

                var oOut = row + Math.Clamp(x - r, 0, w - 1) * 4;
                var oIn = row + Math.Clamp(x + r + 1, 0, w - 1) * 4;
                s0 += src[oIn] - src[oOut];
                s1 += src[oIn + 1] - src[oOut + 1];
                s2 += src[oIn + 2] - src[oOut + 2];
                s3 += src[oIn + 3] - src[oOut + 3];
            }
        }
    }

    private static void BlurVertical(byte[] src, byte[] dst, int w, int h, int r)
    {
        var win = 2 * r + 1;
        var half = win / 2;
        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
            for (var k = -r; k <= r; k++)
            {
                var o = Math.Clamp(k, 0, h - 1) * w * 4 + col;
                s0 += src[o];
                s1 += src[o + 1];
                s2 += src[o + 2];
                s3 += src[o + 3];
            }

            for (var y = 0; y < h; y++)
            {
                var o = y * w * 4 + col;
                dst[o] = (byte)((s0 + half) / win);
                dst[o + 1] = (byte)((s1 + half) / win);
                dst[o + 2] = (byte)((s2 + half) / win);
                dst[o + 3] = (byte)((s3 + half) / win);

                var oOut = Math.Clamp(y - r, 0, h - 1) * w * 4 + col;
                var oIn = Math.Clamp(y + r + 1, 0, h - 1) * w * 4 + col;
                s0 += src[oIn] - src[oOut];
                s1 += src[oIn + 1] - src[oOut + 1];
                s2 += src[oIn + 2] - src[oOut + 2];
                s3 += src[oIn + 3] - src[oOut + 3];
            }
        }
    }
}
