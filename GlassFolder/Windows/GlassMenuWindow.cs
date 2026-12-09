using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GlassFolder.Controls;
using GlassFolder.Interop;
using GlassFolder.Services;

namespace GlassFolder.Windows;

/// <summary>右键菜单项。Segment 用于「大小」这类分段选择。</summary>
public sealed record MenuEntry
{
    public string Text { get; init; } = string.Empty;
    public Action? Action { get; init; }
    public bool IsDanger { get; init; }
    public bool IsSeparator { get; init; }
    public string[]? Segments { get; init; }
    public int SelectedSegment { get; init; }
    public Action<int>? SegmentAction { get; init; }

    public bool IsSegment => Segments is not null;

    public static MenuEntry Item(string text, Action action, bool danger = false) =>
        new() { Text = text, Action = action, IsDanger = danger };

    public static MenuEntry Separator() => new() { IsSeparator = true };

    public static MenuEntry Segment(string caption, string[] labels, int selected, Action<int> onSelect) =>
        new() { Text = caption, Segments = labels, SelectedSegment = selected, SegmentAction = onSelect };
}

/// <summary>玻璃右键菜单的内容视图（可脱离窗口单独渲染，便于离线预览）。</summary>
public sealed class MenuView : Grid
{
    public const double MenuWidthDip = 212;
    public const double MarginDip = 20;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");

    private readonly GlassSurface _surface = new();
    private readonly StackPanel _panel = new();

    public MenuView()
    {
        _surface.Content.Children.Add(_panel);
        Children.Add(_surface);
    }

    public GlassSurface Surface => _surface;

    public event Action? CloseRequested;

    public void Build(IReadOnlyList<MenuEntry> entries, ThemePalette palette)
    {
        _surface.SetPalette(palette);
        _panel.Children.Clear();
        _panel.Margin = new Thickness(6);

        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                _panel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(10, 5, 10, 5),
                    Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF))
                });
            }
            else if (entry.IsSegment)
            {
                _panel.Children.Add(BuildSegment(entry, palette));
            }
            else
            {
                _panel.Children.Add(BuildItem(entry, palette));
            }
        }

        _panel.Measure(new Size(MenuWidthDip, double.PositiveInfinity));
        var height = Math.Ceiling(_panel.DesiredSize.Height) + 12;
        _surface.SetGeometry(MenuWidthDip, height, 18, MarginDip);
        Width = MenuWidthDip + 2 * MarginDip;
        Height = height + 2 * MarginDip;
    }

    private UIElement BuildItem(MenuEntry entry, ThemePalette palette)
    {
        var hover = new SolidColorBrush(palette.Hover);
        var text = new TextBlock
        {
            Text = entry.Text,
            FontFamily = UiFont,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
            Foreground = new SolidColorBrush(entry.IsDanger
                ? palette.IsLight ? Color.FromRgb(0xD9, 0x2D, 0x20) : Color.FromRgb(0xFF, 0x6B, 0x5E)
                : palette.Text)
        };

        var row = new Border
        {
            Height = 32,
            Margin = new Thickness(4, 1, 4, 1),
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent,
            Child = text,
            Cursor = Cursors.Arrow
        };

        row.MouseEnter += (_, _) => row.Background = hover;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke();
            entry.Action?.Invoke();
        };

        return row;
    }

    private UIElement BuildSegment(MenuEntry entry, ThemePalette palette)
    {
        var labels = entry.Segments!;
        var grid = new Grid { Margin = new Thickness(10, 3, 6, 3), Height = 30 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < labels.Length; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var caption = new TextBlock
        {
            Text = entry.Text,
            FontFamily = UiFont,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 10, 0),
            Foreground = new SolidColorBrush(palette.TextSubtle)
        };
        Grid.SetColumn(caption, 0);
        grid.Children.Add(caption);

        var active = new SolidColorBrush(Color.FromArgb(palette.IsLight ? (byte)0x90 : (byte)0x38,
            0xFF, 0xFF, 0xFF));
        var hover = new SolidColorBrush(palette.Hover);

        for (var i = 0; i < labels.Length; i++)
        {
            var index = i;
            var pill = new Border
            {
                Height = 24,
                Margin = new Thickness(2, 0, 2, 0),
                CornerRadius = new CornerRadius(12),
                Background = i == entry.SelectedSegment ? active : Brushes.Transparent,
                Cursor = Cursors.Arrow,
                Child = new TextBlock
                {
                    Text = labels[i],
                    FontFamily = UiFont,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(palette.Text)
                }
            };

            pill.MouseEnter += (_, _) => pill.Background = hover;
            pill.MouseLeave += (_, _) =>
                pill.Background = i == entry.SelectedSegment ? active : Brushes.Transparent;
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                CloseRequested?.Invoke();
                entry.SegmentAction?.Invoke(index);
            };

            Grid.SetColumn(pill, i + 1);
            grid.Children.Add(pill);
        }

        return grid;
    }
}

/// <summary>玻璃右键菜单窗口：置顶、不抢焦点、点击外部自动关闭。</summary>
public sealed class GlassMenuWindow : Window
{
    private readonly MenuView _view = new();
    private IntPtr _hwnd;
    private Point _openAt;
    private BackdropService? _backdrop;

    public GlassMenuWindow()
    {
        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _view;
        _view.CloseRequested += Close;
    }

    /// <summary>菜单在屏幕上的矩形（物理像素），用于判断点击是否落在菜单内。</summary>
    public Rect ScreenRect { get; private set; } = Rect.Empty;

    public void Prepare(IReadOnlyList<MenuEntry> entries, ThemePalette palette, BackdropService backdrop, Point openAt)
    {
        _backdrop = backdrop;
        _openAt = openAt;
        _view.Build(entries, palette);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        var ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);

        Place();
    }

    private void Place()
    {
        var dpi = NativeMethods.GetDpiAt((int)_openAt.X, (int)_openAt.Y);
        var w = GlassMath.ToPx(_view.Width, dpi);
        var h = GlassMath.ToPx(_view.Height, dpi);
        var margin = GlassMath.ToPx(MenuView.MarginDip, dpi);

        var x = (int)_openAt.X + 2;
        var y = (int)_openAt.Y + 2;

        var work = NativeMethods.GetWorkArea(NativeMethods.MonitorFromPoint(x, y));
        x = GlassMath.ClampToRange(x, work.Left + 4, work.Right - 4 - w);
        y = GlassMath.ClampToRange(y, work.Top + 4, work.Bottom - 4 - h);

        ScreenRect = new Rect(x, y, w, h);
        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

        _view.Surface.SetBackdrop(_backdrop?.Snapshot, _backdrop?.VirtualBounds ?? Rect.Empty,
            new Point(x + margin, y + margin), dpi);
    }
}
