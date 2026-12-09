using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassFolder.Interop;

[ComImport]
[Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemImageFactory
{
    void GetImage(SIZE size, int flags, out IntPtr phbm);
}

/// <summary>
/// 从文件系统路径提取高质量图标（.lnk / .url / .exe / .ico 均可）。
/// 首选 IShellItemImageFactory（Win10/11 上质量最好），失败时回退 SHDefExtractIcon / ExtractIconEx。
/// 全程只读，不修改任何文件。
/// </summary>
internal static class ShellIcons
{
    private const int SIIGBF_BIGGERSIZEOK = 0x1;
    private const int SIIGBF_ICONONLY = 0x4;

    private static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHDefExtractIcon(
        [MarshalAs(UnmanagedType.LPWStr)] string pszIconFile,
        int iIndex,
        uint uFlags,
        out IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIconSize);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszFile,
        int nIconIndex,
        out IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>提取图标为 BitmapSource；失败返回 null。</summary>
    public static BitmapSource? Extract(string path, int size)
    {
        // 1) IShellItemImageFactory
        try
        {
            var iid = IID_IShellItemImageFactory;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var obj);
            if (obj is IShellItemImageFactory factory)
            {
                factory.GetImage(new SIZE { cx = size, cy = size },
                    SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, out var hbmp);
                if (hbmp != IntPtr.Zero)
                {
                    try
                    {
                        var src = FromHBitmap(hbmp);
                        if (src is not null) return src;
                    }
                    finally
                    {
                        NativeMethods.DeleteObject(hbmp);
                    }
                }
            }
        }
        catch
        {
            // 回退到下一条路径
        }

        // 2) SHDefExtractIcon
        try
        {
            SHDefExtractIcon(path, 0, 0, out var hLarge, out var hSmall, (uint)size);
            try
            {
                if (hLarge != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(hLarge, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
            }
            finally
            {
                if (hLarge != IntPtr.Zero) DestroyIcon(hLarge);
                if (hSmall != IntPtr.Zero) DestroyIcon(hSmall);
            }
        }
        catch
        {
            // 回退到下一条路径
        }

        // 3) ExtractIconEx（32px 兜底）
        try
        {
            if (ExtractIconEx(path, 0, out var hLarge, out var hSmall, 1) > 0)
            {
                try
                {
                    if (hLarge != IntPtr.Zero)
                    {
                        var src = Imaging.CreateBitmapSourceFromHIcon(hLarge, Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        return src;
                    }
                }
                finally
                {
                    if (hLarge != IntPtr.Zero) DestroyIcon(hLarge);
                    if (hSmall != IntPtr.Zero) DestroyIcon(hSmall);
                }
            }
        }
        catch
        {
            // 全部失败
        }

        return null;
    }

    /// <summary>HBITMAP → BitmapSource（保留 alpha，并自动判断是否预乘）。</summary>
    private static BitmapSource? FromHBitmap(IntPtr hbmp)
    {
        var bm = new BITMAP();
        if (NativeMethods.GetObject(hbmp, Marshal.SizeOf<BITMAP>(), ref bm) == 0) return null;
        if (bm.bmWidth <= 0 || bm.bmHeight <= 0) return null;

        var w = bm.bmWidth;
        var h = Math.Abs(bm.bmHeight);
        var stride = w * 4;
        var buffer = new byte[stride * h];

        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
                biSizeImage = (uint)(stride * h)
            },
            bmiColors = new uint[3]
        };

        var hdc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        try
        {
            if (NativeMethods.GetDIBits(hdc, hbmp, 0, (uint)h, buffer, ref info, 0) == 0) return null;
        }
        finally
        {
            NativeMethods.DeleteDC(hdc);
        }

        var format = LooksPremultiplied(buffer) ? PixelFormats.Pbgra32 : PixelFormats.Bgra32;
        var src = BitmapSource.Create(w, h, 96, 96, format, null, buffer, stride);
        src.Freeze();
        return src;
    }

    /// <summary>预乘 alpha 的像素不可能出现「通道值 &gt; alpha」；据此判断数据是否已预乘。</summary>
    private static bool LooksPremultiplied(byte[] bgra)
    {
        for (var i = 0; i + 3 < bgra.Length; i += 4 * 5)
        {
            var a = bgra[i + 3];
            if (a == 0 || a == 255) continue;
            if (bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a) return false;
        }

        // 未发现「通道值 > alpha」的半透明像素：按预乘处理（无半透明像素时两种格式结果一致）。
        return true;
    }
}
