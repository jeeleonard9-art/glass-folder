using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using GlassFolder.Services;

namespace GlassFolder.Controls;

/// <summary>
/// 玻璃材质的可视外壳，被文件夹、右键菜单、重命名框共用，保证同一套设计语言：
/// 阴影（只在玻璃之外）→ 模糊背景 → 着色 → 顶部高光 → 内容 → 渐变描边。
/// 自身尺寸 = 玻璃尺寸 + 四周阴影留白；玻璃区域带圆角裁剪（抗锯齿）。
/// </summary>
public sealed class GlassSurface : Grid
{
    private readonly Grid _shadowHost;
    private readonly Image _shadowImage;
    private readonly Dictionary<string, BitmapSource> _shadowCache = new();
    private double _shadowBitmapW;
    private double _shadowBitmapH;
    private double _animW;
    private double _animH;
    private double _animR;
    private double _animM;
    private readonly Grid _glass;
    private readonly Image _backdrop;
    private readonly Border _tint;
    private readonly Border _highlight;
    private readonly Border _rim;
    private readonly Grid _content;

    private ThemePalette _palette = ThemePalette.Dark;

    public GlassSurface()
    {
        // 阴影用「渲染一次、之后只缩放」的位图：BlurEffect 在软件渲染下非常贵，
        // 如果每帧都实时模糊，展开/收起动画会明显卡顿。
        _shadowImage = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0, 0)
        };
        RenderOptions.SetBitmapScalingMode(_shadowImage, BitmapScalingMode.Linear);

        _shadowHost = new Grid { IsHitTestVisible = false };
        _shadowHost.Children.Add(_shadowImage);

        // 关键：玻璃必须整体可命中。WPF 的点击与 OLE 拖放都要先做可视化树命中测试，
        // 若玻璃各层都不可命中，点在图标之外的空白处、以及第二次以后的拖入都会路由不到本窗口。
        _glass = new Grid { Background = Brushes.Transparent };
        _backdrop = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_backdrop, BitmapScalingMode.Linear);

        _tint = new Border { IsHitTestVisible = false };
        _highlight = new Border { IsHitTestVisible = false };
        _content = new Grid();
        _rim = new Border { BorderThickness = new Thickness(1), IsHitTestVisible = false };

        _glass.Children.Add(_backdrop);
        _glass.Children.Add(_tint);
        _glass.Children.Add(_highlight);
        _glass.Children.Add(_content);
        _glass.Children.Add(_rim);

        Children.Add(_shadowHost);
        Children.Add(_glass);

        SetPalette(_palette);
    }

    /// <summary>玻璃内部的内容容器（已带圆角裁剪）。</summary>
    public Grid Content => _content;

    public double GlassWidth { get; private set; } = 100;
    public double GlassHeight { get; private set; } = 100;
    public double Radius { get; private set; } = 20;

    /// <summary>玻璃四周为阴影预留的留白（DIP）。</summary>
    public double ShadowMargin { get; private set; } = 18;

    /// <summary>调试/预览用：是否绘制阴影。</summary>
    public bool ShadowsEnabled
    {
        get => _shadowHost.Visibility == Visibility.Visible;
        set => _shadowHost.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 设置几何。animate 为 true 时（动画帧）不重新模糊阴影，只把缓存位图缩放到当前尺寸。
    /// </summary>
    public void SetGeometry(double width, double height, double radius, double margin, bool animate = false)
    {
        GlassWidth = Math.Max(1, width);
        GlassHeight = Math.Max(1, height);
        Radius = Math.Max(0, Math.Min(radius, Math.Min(GlassWidth, GlassHeight) / 2));
        ShadowMargin = Math.Max(0, margin);

        Width = GlassWidth + 2 * ShadowMargin;
        Height = GlassHeight + 2 * ShadowMargin;

        var glassRect = new Rect(ShadowMargin, ShadowMargin, GlassWidth, GlassHeight);

        _glass.Width = GlassWidth;
        _glass.Height = GlassHeight;
        _glass.Margin = new Thickness(ShadowMargin);
        _glass.Clip = new RectangleGeometry(new Rect(0, 0, GlassWidth, GlassHeight), Radius, Radius);
        _content.Width = GlassWidth;
        _content.Height = GlassHeight;

        // 阴影只允许出现在玻璃之外：用一个「巨大矩形 − 玻璃圆角矩形」的裁剪把内部挖掉，
        // 否则半透明玻璃会把身后的阴影透出来，形成一块不该有的暗区。
        var outer = new RectangleGeometry(new Rect(-4000, -4000, GlassWidth + 8000, GlassHeight + 8000));
        var inner = new RectangleGeometry(glassRect, Radius, Radius);
        _shadowHost.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);

        if (animate && _animW > 0)
        {
            // 动画帧：使用「目标几何」的阴影位图，按当前帧尺寸缩放（不做任何模糊计算）
            var bitmap = GetOrRenderShadow(_animW, _animH, _animR, _animM);
            ApplyShadow(bitmap, _animW + 2 * _animM, _animH + 2 * _animM);
            _shadowImage.RenderTransform = new ScaleTransform(
                Width / _shadowBitmapW, Height / _shadowBitmapH);
        }
        else
        {
            var bitmap = GetOrRenderShadow(GlassWidth, GlassHeight, Radius, ShadowMargin);
            ApplyShadow(bitmap, GlassWidth + 2 * ShadowMargin, GlassHeight + 2 * ShadowMargin);
            _shadowImage.RenderTransform = Transform.Identity;
        }

        _rim.Width = Math.Max(1, GlassWidth - 1);
        _rim.Height = Math.Max(1, GlassHeight - 1);
        _rim.Margin = new Thickness(0.5);
        _rim.CornerRadius = new CornerRadius(Math.Max(0, Radius - 0.5));
    }

    public void SetPalette(ThemePalette palette)
    {
        _palette = palette;

        _tint.Background = new LinearGradientBrush(palette.TintTop, palette.TintBottom,
            new Point(0, 0), new Point(0, 1));

        _highlight.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(palette.Highlight, 0.0),
                new GradientStop(Colors.Transparent, 0.52),
                new GradientStop(Colors.Transparent, 1.0)
            }
        };

        _rim.BorderBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop(palette.RimStart, 0.0),
                new GradientStop(palette.RimEnd, 1.0)
            }
        };

        // 配色变了，阴影需要重新渲染
        _shadowCache.Clear();
    }

    /// <summary>动画开始前调用：记录目标几何并把它的阴影预渲染进缓存（不改变当前显示）。</summary>
    public void BeginAnimatedShadow(double width, double height, double radius, double margin)
    {
        _animW = Math.Max(1, width);
        _animH = Math.Max(1, height);
        _animR = Math.Max(0, radius);
        _animM = Math.Max(0, margin);
        GetOrRenderShadow(_animW, _animH, _animR, _animM);
    }

    private void ApplyShadow(BitmapSource bitmap, double w, double h)
    {
        _shadowBitmapW = w;
        _shadowBitmapH = h;
        _shadowImage.Source = bitmap;
        _shadowImage.Width = w;
        _shadowImage.Height = h;
    }

    /// <summary>取缓存里的阴影位图；没有才渲染（渲染一次，后续全部复用）。</summary>
    private BitmapSource GetOrRenderShadow(double width, double height, double radius, double margin)
    {
        var key = $"{Math.Round(width)},{Math.Round(height)},{Math.Round(radius)},{Math.Round(margin)}";
        if (_shadowCache.TryGetValue(key, out var cached)) return cached;

        var rendered = RenderShadow(width, height, radius, margin);
        if (_shadowCache.Count >= 8) _shadowCache.Clear();
        _shadowCache[key] = rendered;
        return rendered;
    }

    /// <summary>把「主阴影 + 贴身阴影」渲染成一张位图（只在几何或配色首次出现时执行一次）。</summary>
    private BitmapSource RenderShadow(double width, double height, double radius, double margin)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var r = Math.Max(0, Math.Min(radius, Math.Min(w, h) / 2));
        var m = Math.Max(0, margin);

        var inset = 2.0;
        var offsetY = Math.Round(m * 0.28, 1);

        var main = new Border
        {
            Width = Math.Max(1, w - 2 * inset),
            Height = Math.Max(1, h - 2 * inset),
            CornerRadius = new CornerRadius(Math.Max(0, r - inset)),
            Background = new SolidColorBrush(_palette.Shadow),
            Margin = new Thickness(m + inset, m + inset + offsetY, m + inset, m + inset - offsetY),
            Effect = new BlurEffect { Radius = Math.Max(4, m * 0.55), KernelType = KernelType.Gaussian }
        };

        var soft = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(r),
            Background = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Min(255, _palette.Shadow.A * 0.55), 0, 0, 0)),
            Margin = new Thickness(m, m + 1.5, m, m - 1.5),
            Effect = new BlurEffect { Radius = 3, KernelType = KernelType.Gaussian }
        };

        var host = new Grid { Width = w + 2 * m, Height = h + 2 * m };
        host.Children.Add(main);
        host.Children.Add(soft);
        host.Measure(new Size(host.Width, host.Height));
        host.Arrange(new Rect(0, 0, host.Width, host.Height));

        var rtb = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(host.Width)),
            Math.Max(1, (int)Math.Ceiling(host.Height)),
            96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>
    /// 把模糊背景对齐到当前玻璃的屏幕位置。
    /// 直接从快照里裁出玻璃对应的那一小块再拉伸，避免「整屏大图 + 平移」被布局裁剪截断。
    /// </summary>
    public void SetBackdrop(BitmapSource? snapshot, Rect virtualBounds, Point glassScreenPos, double dpi)
    {
        if (snapshot is null || virtualBounds.Width <= 0 || virtualBounds.Height <= 0 ||
            snapshot.PixelWidth <= 0 || snapshot.PixelHeight <= 0)
        {
            _backdrop.Visibility = Visibility.Collapsed;
            return;
        }

        var kx = snapshot.PixelWidth / virtualBounds.Width;
        var ky = snapshot.PixelHeight / virtualBounds.Height;
        var glassW = GlassWidth * dpi / 96.0;
        var glassH = GlassHeight * dpi / 96.0;

        var sx = (glassScreenPos.X - virtualBounds.X) * kx;
        var sy = (glassScreenPos.Y - virtualBounds.Y) * ky;
        var sw = glassW * kx;
        var sh = glassH * ky;

        var x0 = Math.Clamp((int)Math.Floor(sx), 0, snapshot.PixelWidth - 1);
        var y0 = Math.Clamp((int)Math.Floor(sy), 0, snapshot.PixelHeight - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(sx + sw), x0 + 1, snapshot.PixelWidth);
        var y1 = Math.Clamp((int)Math.Ceiling(sy + sh), y0 + 1, snapshot.PixelHeight);

        try
        {
            var crop = new CroppedBitmap(snapshot, new Int32Rect(x0, y0, x1 - x0, y1 - y0));
            crop.Freeze();

            _backdrop.Visibility = Visibility.Visible;
            _backdrop.Source = crop;
            _backdrop.Width = GlassWidth;
            _backdrop.Height = GlassHeight;
        }
        catch (Exception ex)
        {
            Log.Warn($"背景裁剪失败：{ex.Message}");
            _backdrop.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>点是否落在玻璃（圆角矩形）内。坐标为本体坐标系（DIP）。</summary>
    public bool IsInsideGlass(Point p)
    {
        var x = p.X - ShadowMargin;
        var y = p.Y - ShadowMargin;
        if (x < 0 || y < 0 || x > GlassWidth || y > GlassHeight) return false;

        var r = Math.Min(Radius, Math.Min(GlassWidth, GlassHeight) / 2);
        if (r <= 0) return true;

        var cx = x < r ? r : x > GlassWidth - r ? GlassWidth - r : x;
        var cy = y < r ? r : y > GlassHeight - r ? GlassHeight - r : y;
        var dx = x - cx;
        var dy = y - cy;
        return dx * dx + dy * dy <= r * r;
    }
}
