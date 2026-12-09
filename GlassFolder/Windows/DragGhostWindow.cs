using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using GlassFolder.Interop;

namespace GlassFolder.Windows;

/// <summary>
/// 面板内排序/拖出时的跟随图标。置顶、鼠标穿透（不参与命中测试），
/// 拖到面板外时变为半透明并显示红色 ×，提示「松手即从文件夹移除」。
/// </summary>
public sealed class DragGhostWindow : Window
{
    private const double PaddingDip = 16;

    private readonly Image _image;
    private readonly Border _badge;
    private readonly double _boxDip;
    private IntPtr _hwnd;

    public DragGhostWindow(BitmapSource icon, double iconDip)
    {
        _boxDip = iconDip + 2 * PaddingDip;

        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = _boxDip;
        Height = _boxDip;

        _image = new Image
        {
            Source = icon,
            Width = iconDip,
            Height = iconDip,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.45 }
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

        _badge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0xE5, 0x3D, 0x2F)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var root = new Grid { Width = _boxDip, Height = _boxDip };
        root.Children.Add(_image);
        root.Children.Add(_badge);
        Content = root;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        var ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT);
    }

    public void MoveTo(int screenX, int screenY, double dpi)
    {
        if (_hwnd == IntPtr.Zero) return;
        var w = GlassMath.ToPx(_boxDip, dpi);
        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, screenX - w / 2, screenY - w / 2, w, w,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    public void SetRemoveMode(bool remove)
    {
        _image.Opacity = remove ? 0.55 : 1.0;
        _badge.Visibility = remove ? Visibility.Visible : Visibility.Collapsed;
    }
}
