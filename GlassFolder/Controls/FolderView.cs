using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using GlassFolder.Models;
using GlassFolder.Services;

namespace GlassFolder.Controls;

/// <summary>一帧的几何与透明度状态：由窗口动画逐帧给出。</summary>
public readonly record struct GlassLayout(
    double GlassW,
    double GlassH,
    double Radius,
    double Margin,
    double LabelH,
    double CollapsedScale,
    double CollapsedOpacity,
    double ExpandedScale,
    double ExpandedOpacity,
    double LabelOpacity);

/// <summary>
/// 单个玻璃文件夹的视觉：
/// 折叠态 = 圆角方块 + 3×3 图标预览 + 名称；
/// 展开态 = 玻璃面板 + 标题 + 4 列图标网格。
/// 两套内容都按固定尺寸排版，再整体缩放居中，因此展开/收起是「整体放大」而不是重新排版。
/// </summary>
public sealed class FolderView : Grid
{
    public const double CellDip = 88;
    public const double GapDip = 14;
    public const double PadDip = 22;
    public const double HeaderDip = 38;
    public const int Columns = 4;
    public const int MaxRows = 6;
    public const double LabelDip = 24;

    /// <summary>折叠态三档尺寸（DIP）。</summary>
    public static readonly double[] SizeDips = { 92, 108, 128 };

    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");

    private readonly GlassSurface _surface = new();
    private readonly Grid _collapsedRoot = new();
    private readonly Grid _expandedRoot = new();
    private readonly TextBlock _label = new();
    private readonly Border _labelPill = new();
    private readonly Grid _labelHost = new();
    private readonly TextBlock _title = new();
    private readonly TextBlock _count = new();

    private readonly List<Border> _cells = new();
    private readonly List<Image> _cellIcons = new();

    private FolderModel _folder = new();
    private IReadOnlyList<IconInfo> _icons = Array.Empty<IconInfo>();
    private ThemePalette _palette = ThemePalette.Dark;

    private int _hover = -1;
    private int _drop = -1;
    private int _dragging = -1;

    public FolderView()
    {
        _collapsedRoot.HorizontalAlignment = HorizontalAlignment.Center;
        _collapsedRoot.VerticalAlignment = VerticalAlignment.Center;
        _collapsedRoot.RenderTransformOrigin = new Point(0.5, 0.5);
        _collapsedRoot.RenderTransform = new ScaleTransform(1, 1);

        _expandedRoot.HorizontalAlignment = HorizontalAlignment.Center;
        _expandedRoot.VerticalAlignment = VerticalAlignment.Center;
        _expandedRoot.RenderTransformOrigin = new Point(0.5, 0.5);
        _expandedRoot.RenderTransform = new ScaleTransform(1, 1);
        _expandedRoot.Visibility = Visibility.Collapsed;

        _surface.Content.Children.Add(_collapsedRoot);
        _surface.Content.Children.Add(_expandedRoot);

        _label.FontFamily = UiFont;
        _label.FontSize = 12.5;
        _label.FontWeight = FontWeights.SemiBold;
        _label.TextAlignment = TextAlignment.Center;
        _label.TextTrimming = TextTrimming.CharacterEllipsis;

        // 名称带一块半透明底板：文件夹常常压在桌面图标文字上，
        // 只靠文字描边在这种情况下仍然读不清。
        _labelPill.CornerRadius = new CornerRadius(9);
        _labelPill.Padding = new Thickness(9, 2, 9, 2);
        _labelPill.BorderThickness = new Thickness(1);
        _labelPill.HorizontalAlignment = HorizontalAlignment.Center;
        _labelPill.VerticalAlignment = VerticalAlignment.Top;
        _labelPill.Child = _label;

        _labelHost.HorizontalAlignment = HorizontalAlignment.Left;
        _labelHost.VerticalAlignment = VerticalAlignment.Top;
        _labelHost.Children.Add(_labelPill);

        Children.Add(_surface);
        Children.Add(_labelHost);

        SetPalette(_palette);
    }

    public GlassSurface Surface => _surface;

    public double SizeDip => SizeDips[Math.Clamp(_folder.Size, 0, SizeDips.Length - 1)];

    public int Rows { get; private set; } = 2;

    public double ExpandedWidthDip => PadDip * 2 + Columns * CellDip + (Columns - 1) * GapDip;

    public double ExpandedHeightDip => PadDip * 2 + HeaderDip + Rows * CellDip + Math.Max(0, Rows - 1) * GapDip;

    /// <summary>展开内容是否可交互（收起过程中为 false）。</summary>
    public bool IsExpandedInteractive { get; private set; }

    /// <summary>离线预览用：单元格状态直接定格，不走动画。</summary>
    public bool InstantTransitions { get; set; }

    public void Bind(FolderModel folder, IReadOnlyList<IconInfo> icons, ThemePalette palette)
    {
        _folder = folder;
        _icons = icons;
        _palette = palette;
        _hover = _drop = _dragging = -1;
        SetPalette(palette);
        Rebuild();
        UpdateHeaderText();
    }

    public void SetPalette(ThemePalette palette)
    {
        _palette = palette;
        _surface.SetPalette(palette);

        _label.Foreground = new SolidColorBrush(palette.LabelText);
        _labelPill.Background = new SolidColorBrush(palette.LabelPlate);
        _labelPill.BorderBrush = new SolidColorBrush(palette.RimEnd);

        _title.Foreground = new SolidColorBrush(palette.Text);
        _count.Foreground = new SolidColorBrush(palette.TextSubtle);
    }

    /// <summary>根据模型重建两套内容（折叠预览 + 展开网格）。</summary>
    public void Rebuild()
    {
        BuildCollapsed();
        BuildExpanded();
    }

    private void BuildCollapsed()
    {
        var size = SizeDip;
        var pad = Math.Round(size * 0.13);
        var gap = Math.Round(size * 0.055);

        // 注意：内层网格尺寸要扣除 padding，否则 Margin 会把第三行/第三列挤出可视区
        var inner = size - 2 * pad;
        var cell = inner / 3;
        var icon = Math.Max(4, cell - gap);

        var grid = new Grid
        {
            Width = inner,
            Height = inner,
            Margin = new Thickness(pad),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        for (var i = 0; i < 3; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var count = Math.Min(9, _folder.Items.Count);
        for (var i = 0; i < count; i++)
        {
            var img = MakeIcon(IconAt(i), icon, small: true);
            img.Margin = new Thickness(gap / 2);
            Grid.SetRow(img, i / 3);
            Grid.SetColumn(img, i % 3);
            grid.Children.Add(img);
        }

        if (count == 0)
        {
            var plus = new TextBlock
            {
                Text = "+",
                FontFamily = UiFont,
                FontSize = size * 0.34,
                FontWeight = FontWeights.Light,
                Foreground = new SolidColorBrush(_palette.TextSubtle),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75
            };
            Grid.SetRow(plus, 1);
            Grid.SetColumn(plus, 1);
            grid.Children.Add(plus);
        }

        _collapsedRoot.Children.Clear();
        _collapsedRoot.Children.Add(grid);
        _collapsedRoot.Width = size;
        _collapsedRoot.Height = size;
    }

    private void BuildExpanded()
    {
        // 标题与计数是复用字段：重建前必须先从上一轮的容器里摘下来，
        // 否则第二次拖入会抛「元素已有逻辑父级」，导致条目丢失、文件夹看起来卡死。
        DetachFromParent(_title);
        DetachFromParent(_count);

        var count = _folder.Items.Count;
        Rows = count == 0 ? 2 : Math.Clamp((int)Math.Ceiling(count / (double)Columns), 2, MaxRows);

        var root = new Grid { Width = ExpandedWidthDip, Height = ExpandedHeightDip };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderDip) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid { Margin = new Thickness(PadDip, 0, PadDip, 0) };
        _title.Text = _folder.Name;
        _title.FontFamily = UiFont;
        _title.FontSize = 15;
        _title.FontWeight = FontWeights.SemiBold;
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.Margin = new Thickness(2, 0, 48, 0);

        _count.FontFamily = UiFont;
        _count.FontSize = 12;
        _count.VerticalAlignment = VerticalAlignment.Center;
        _count.HorizontalAlignment = HorizontalAlignment.Right;
        _count.TextTrimming = TextTrimming.CharacterEllipsis;
        _count.MaxWidth = 240;
        UpdateHeaderText();

        header.Children.Add(_title);
        header.Children.Add(_count);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _cells.Clear();
        _cellIcons.Clear();

        if (count == 0)
        {
            var hint = new TextBlock
            {
                Text = "把桌面快捷方式拖到这里",
                FontFamily = UiFont,
                FontSize = 13,
                Foreground = new SolidColorBrush(_palette.TextSubtle),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(PadDip, 0, PadDip, PadDip)
            };
            Grid.SetRow(hint, 1);
            root.Children.Add(hint);
        }
        else
        {
            var totalRows = (int)Math.Ceiling(count / (double)Columns);
            var grid = new Grid { Margin = new Thickness(0) };
            for (var c = 0; c < Columns; c++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CellDip) });
                if (c < Columns - 1)
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GapDip) });
            }

            for (var r = 0; r < totalRows; r++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CellDip) });
                if (r < totalRows - 1)
                    grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(GapDip) });
            }

            for (var i = 0; i < count; i++)
            {
                var iconSize = CellDip - 24;
                var img = MakeIcon(IconAt(i), iconSize, small: false);

                // 注意：不要给单元格挂 ToolTip。WPF 的提示框是独立弹出窗口，
                // 会拦截鼠标按下事件，导致「点图标没反应」「拖不出面板」。
                // 悬停名称改为显示在面板标题栏右侧。
                var cell = new Border
                {
                    Width = CellDip,
                    Height = CellDip,
                    CornerRadius = new CornerRadius(18),
                    Background = Brushes.Transparent,
                    Tag = i,
                    Child = img
                };

                Grid.SetRow(cell, (i / Columns) * 2);
                Grid.SetColumn(cell, (i % Columns) * 2);
                grid.Children.Add(cell);

                _cells.Add(cell);
                _cellIcons.Add(img);
            }

            if (totalRows > MaxRows)
            {
                // 只有超出可视行数时才套滚动容器（它会拦截鼠标事件）
                var scroll = new ScrollViewer
                {
                    Content = grid,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Margin = new Thickness(PadDip, 0, PadDip, PadDip),
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent
                };
                Grid.SetRow(scroll, 1);
                root.Children.Add(scroll);
            }
            else
            {
                grid.Margin = new Thickness(PadDip, 0, PadDip, PadDip);
                Grid.SetRow(grid, 1);
                root.Children.Add(grid);
            }
        }

        _expandedRoot.Children.Clear();
        _expandedRoot.Children.Add(root);
        _expandedRoot.Width = ExpandedWidthDip;
        _expandedRoot.Height = ExpandedHeightDip;
    }

    private static void DetachFromParent(FrameworkElement element)
    {
        switch (element.Parent)
        {
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case ContentControl content:
                content.Content = null;
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
        }
    }

    private IconInfo IconAt(int index)
    {
        if (index >= 0 && index < _icons.Count) return _icons[index];
        var name = index >= 0 && index < _folder.Items.Count ? _folder.Items[index].Name : "?";
        var fallback = IconService.Generic(name);
        return new IconInfo(fallback, fallback, true);
    }

    private static Image MakeIcon(IconInfo info, double size, bool small)
    {
        // 图标已在 IconService 里裁掉透明边、拟合到方形并烘焙圆角，这里只负责显示与缩放
        var img = new Image
        {
            Source = small ? info.Small : info.Large,
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1)
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    /// <summary>
    /// 应用一帧几何/透明度状态。
    /// animate 为 true 表示动画中间帧：窗口尺寸保持不变，内容通过偏移在窗口内移动。
    /// </summary>
    public void SetLayout(GlassLayout layout, bool animate = false, double offsetX = 0, double offsetY = 0)
    {
        _surface.SetGeometry(layout.GlassW, layout.GlassH, layout.Radius, layout.Margin, animate);
        RenderTransform = animate
            ? new TranslateTransform(offsetX, offsetY)
            : Transform.Identity;
        Width = layout.GlassW + 2 * layout.Margin;
        Height = layout.GlassH + 2 * layout.Margin + layout.LabelH;

        _collapsedRoot.RenderTransform = new ScaleTransform(layout.CollapsedScale, layout.CollapsedScale);
        _collapsedRoot.Opacity = layout.CollapsedOpacity;
        _collapsedRoot.Visibility = layout.CollapsedOpacity <= 0.01 ? Visibility.Collapsed : Visibility.Visible;

        _expandedRoot.RenderTransform = new ScaleTransform(layout.ExpandedScale, layout.ExpandedScale);
        _expandedRoot.Opacity = layout.ExpandedOpacity;
        _expandedRoot.Visibility = layout.ExpandedOpacity <= 0.01 ? Visibility.Collapsed : Visibility.Visible;

        _labelHost.Margin = new Thickness(layout.Margin, layout.Margin + layout.GlassH + 4, layout.Margin, 0);
        _labelHost.Width = Math.Max(1, layout.GlassW);
        _label.Text = _folder.Name;
        _labelHost.Opacity = layout.LabelOpacity;
        _labelHost.Visibility = layout.LabelOpacity <= 0.01 ? Visibility.Collapsed : Visibility.Visible;

        IsExpandedInteractive = layout.ExpandedOpacity > 0.5;
    }

    public void SetBackdrop(BitmapSource? snapshot, Rect virtualBounds, Point glassScreenPos, double dpi) =>
        _surface.SetBackdrop(snapshot, virtualBounds, glassScreenPos, dpi);

    public bool IsInsideGlass(Point p) => _surface.IsInsideGlass(p);

    public bool IsInsideLabel(Point p)
    {
        if (_labelHost.Visibility != Visibility.Visible) return false;
        try
        {
            if (_labelPill.ActualWidth <= 0) return false;
            var rect = _labelPill.TransformToAncestor(this)
                .TransformBounds(new Rect(0, 0, _labelPill.ActualWidth, _labelPill.ActualHeight));
            return rect.Contains(p);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>点是否落在展开面板的标题文字上。</summary>
    public bool IsInsideTitle(Point p)
    {
        if (!IsExpandedInteractive) return false;
        try
        {
            if (_title.ActualWidth <= 0) return false;
            var rect = _title.TransformToAncestor(this)
                .TransformBounds(new Rect(0, 0, _title.ActualWidth, _title.ActualHeight));
            return rect.Contains(p);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>命中展开网格中的图标，返回索引；未命中返回 -1。坐标为本体坐标系（DIP）。</summary>
    public int HitTestItem(Point p)
    {
        if (!IsExpandedInteractive) return -1;
        for (var i = 0; i < _cells.Count; i++)
        {
            if (TryGetCellRect(i, out var rect) && rect.Contains(p)) return i;
        }

        return -1;
    }

    public bool TryGetCellRect(int index, out Rect rect)
    {
        rect = Rect.Empty;
        if (index < 0 || index >= _cells.Count) return false;
        try
        {
            var cell = _cells[index];
            if (cell.ActualWidth <= 0) return false;
            rect = cell.TransformToAncestor(this).TransformBounds(new Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>根据面板内坐标推算「应该插入到第几格」，用于排序与拖入。</summary>
    public int SlotFromPoint(Point p)
    {
        if (!IsExpandedInteractive || _cells.Count == 0) return -1;
        if (!_surface.IsInsideGlass(p)) return -1;

        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _cells.Count; i++)
        {
            if (!TryGetCellRect(i, out var rect)) continue;
            var dx = p.X - (rect.X + rect.Width / 2);
            var dy = p.Y - (rect.Y + rect.Height / 2);
            var dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }

        return best;
    }

    public void SetHover(int index)
    {
        if (_hover == index) return;
        var old = _hover;
        _hover = index;
        RefreshCell(old);
        RefreshCell(index);
        UpdateHeaderText();
    }

    /// <summary>标题栏右侧：悬停时显示条目名称，否则显示条目数量。</summary>
    private void UpdateHeaderText()
    {
        var count = _folder.Items.Count;
        if (_hover >= 0 && _hover < count)
        {
            _count.Text = _folder.Items[_hover].Name;
            return;
        }

        _count.Text = count > 0 ? count.ToString() : string.Empty;
    }

    public void SetDropIndex(int index)
    {
        if (_drop == index) return;
        var old = _drop;
        _drop = index;
        RefreshCell(old);
        RefreshCell(index);
    }

    public void SetDraggingIndex(int index)
    {
        if (_dragging == index) return;
        var old = _dragging;
        _dragging = index;
        RefreshCell(old);
        RefreshCell(index);
    }

    private void RefreshCell(int index)
    {
        if (index < 0 || index >= _cells.Count) return;
        var cell = _cells[index];
        var icon = _cellIcons[index];

        var isDrop = _drop == index;
        var isHover = _hover == index;

        cell.Background = isDrop
            ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF))
            : isHover
                ? new SolidColorBrush(_palette.Hover)
                : Brushes.Transparent;

        icon.Opacity = _dragging == index ? 0.25 : 1.0;

        var target = isDrop ? 1.04 : isHover ? 1.07 : 1.0;
        if (icon.RenderTransform is not ScaleTransform st) return;

        if (InstantTransitions)
        {
            st.ScaleX = target;
            st.ScaleY = target;
            return;
        }

        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    /// <summary>悬停/拖入高亮时用到的调色板（供菜单等复用）。</summary>
    public ThemePalette Palette => _palette;
}
