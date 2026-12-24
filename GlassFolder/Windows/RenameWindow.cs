using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using GlassFolder.Controls;
using GlassFolder.Interop;
using GlassFolder.Services;

namespace GlassFolder.Windows;

/// <summary>重命名输入框的内容视图（可脱离窗口单独渲染）。</summary>
public sealed class RenameView : Grid
{
    public const double BoxWidthDip = 300;
    public const double BoxHeightDip = 78;
    public const double MarginDip = 22;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");

    private readonly GlassSurface _surface = new();
    private readonly TextBlock _caption = new();
    private readonly Border _line = new();

    public RenameView()
    {
        Box = new TextBox
        {
            FontFamily = UiFont,
            FontSize = 17,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(2, 5, 2, 5),
            MaxLength = 24
        };

        _caption.Text = "文件夹名称";
        _caption.FontFamily = UiFont;
        _caption.FontSize = 11;
        _caption.Margin = new Thickness(2, 0, 0, 2);

        _line.Height = 1;
        _line.Margin = new Thickness(0, 3, 0, 0);

        var stack = new StackPanel { Margin = new Thickness(20, 14, 20, 14) };
        stack.Children.Add(_caption);
        stack.Children.Add(Box);
        stack.Children.Add(_line);

        _surface.Content.Children.Add(stack);
        Children.Add(_surface);
        _surface.SetGeometry(BoxWidthDip, BoxHeightDip, 20, MarginDip);

        Width = BoxWidthDip + 2 * MarginDip;
        Height = BoxHeightDip + 2 * MarginDip;
    }

    public TextBox Box { get; }

    public GlassSurface Surface => _surface;

    public void SetPalette(ThemePalette palette)
    {
        _surface.SetPalette(palette);
        _caption.Foreground = new SolidColorBrush(palette.TextSubtle);
        Box.Foreground = new SolidColorBrush(palette.Text);
        Box.CaretBrush = new SolidColorBrush(palette.Text);
        Box.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x0A, 0x84, 0xFF));
        _line.Background = new SolidColorBrush(palette.RimStart);
    }
}

/// <summary>重命名对话框：唯一需要键盘焦点的窗口，所以不设 NOACTIVATE。</summary>
public sealed class RenameWindow : Window
{
    private readonly RenameView _view = new();
    private readonly Action<string> _commit;
    private readonly Point _centerPx;
    private readonly BackdropService? _backdrop;
    private IntPtr _hwnd;
    private bool _done;

    public RenameWindow(string initial, ThemePalette palette, BackdropService backdrop, Point centerPx, Action<string> commit)
    {
        _commit = commit;
        _centerPx = centerPx;
        _backdrop = backdrop;

        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _view;

        _view.SetPalette(palette);
        _view.Box.Text = initial;

        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => Commit();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Commit();
                break;
            case Key.Escape:
                e.Handled = true;
                Cancel();
                break;
        }
    }

    private void Commit()
    {
        if (_done) return;
        _done = true;
        var text = _view.Box.Text.Trim();
        Close();
        if (text.Length > 0) _commit(text);
    }

    private void Cancel()
    {
        if (_done) return;
        _done = true;
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        var dpi = NativeMethods.GetDpiAt((int)_centerPx.X, (int)_centerPx.Y);
        var w = GlassMath.ToPx(_view.Width, dpi);
        var h = GlassMath.ToPx(_view.Height, dpi);
        var margin = GlassMath.ToPx(RenameView.MarginDip, dpi);
        var x = (int)_centerPx.X - w / 2;
        var y = (int)_centerPx.Y - h / 2;

        var work = NativeMethods.GetWorkArea(NativeMethods.MonitorFromPoint((int)_centerPx.X, (int)_centerPx.Y));
        x = GlassMath.ClampToRange(x, work.Left + 8, work.Right - 8 - w);
        y = GlassMath.ClampToRange(y, work.Top + 8, work.Bottom - 8 - h);

        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_SHOWWINDOW);

        _view.Surface.SetBackdrop(_backdrop?.Snapshot, _backdrop?.VirtualBounds ?? Rect.Empty,
            new Point(x + margin, y + margin), dpi);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        StealFocus();
    }

    /// <summary>
    /// 可靠地拿到键盘焦点。
    /// 我们的文件夹窗口都是 WS_EX_NOACTIVATE，进程通常没有前台权限，
    /// 直接 Activate 会被系统拒绝，导致键盘输入进不了输入框。
    /// 这里临时把当前线程与前台线程的输入队列挂接后再置前台，是标准的做法。
    /// </summary>
    private void StealFocus()
    {
        uint foregroundThread = 0;
        var myThread = NativeMethods.GetCurrentThreadId();
        var attached = false;
        try
        {
            var foreground = NativeMethods.GetForegroundWindow();
            foregroundThread = foreground == IntPtr.Zero
                ? 0
                : NativeMethods.GetWindowThreadProcessId(foreground, out _);

            if (foregroundThread != 0 && foregroundThread != myThread)
                attached = NativeMethods.AttachThreadInput(myThread, foregroundThread, true);

            NativeMethods.SetForegroundWindow(_hwnd);
            NativeMethods.SetFocus(_hwnd);
        }
        catch (Exception ex)
        {
            Log.Warn($"重命名框抢占焦点失败：{ex.Message}");
        }
        finally
        {
            if (attached)
                NativeMethods.AttachThreadInput(myThread, foregroundThread, false);
        }

        Activate();
        _view.Box.Focus();
        _view.Box.SelectAll();

        // 兜底：若第一次没成功，稍后再试
        var retry = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            if (_done) return;
            if (!_view.Box.IsFocused)
            {
                NativeMethods.SetForegroundWindow(_hwnd);
                Activate();
                _view.Box.Focus();
            }

            _view.Box.SelectAll();
        };
        retry.Start();
    }
}
