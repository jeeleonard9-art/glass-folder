using System.Windows;
using System.Windows.Media;
using GlassFolder.Controls;
using GlassFolder.Services;

namespace GlassFolder;

/// <summary>几何与缓动的纯函数，窗口与离线预览共用，保证两边算出来完全一致。</summary>
public static class GlassMath
{
    public const double MarginCollapsed = 18;
    public const double MarginExpanded = 30;
    public const double PanelRadius = 26;

    public static double Lerp(double a, double b, double t) => a + (b - a) * t;

    public static Rect Lerp(Rect a, Rect b, double t) => new(
        Lerp(a.X, b.X, t),
        Lerp(a.Y, b.Y, t),
        Lerp(a.Width, b.Width, t),
        Lerp(a.Height, b.Height, t));

    public static double EaseOutCubic(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);

    public static double Clamp01(double v) => Math.Clamp(v, 0, 1);

    /// <summary>折叠态圆角：与尺寸成比例，保证三档尺寸观感一致。</summary>
    public static double CollapsedRadius(double sizeDip) => sizeDip * 0.27;

    /// <summary>由「当前玻璃矩形 + 展开进度 t」算出一帧布局（DIP）。</summary>
    public static GlassLayout LayoutFor(double sizeDip, double expandedW, double expandedH,
        Rect glassPx, double t, double dpi)
    {
        var s = 96.0 / dpi;
        var gw = glassPx.Width * s;
        var gh = glassPx.Height * s;

        var margin = Lerp(MarginCollapsed, MarginExpanded, t);
        var radius = Lerp(CollapsedRadius(sizeDip), PanelRadius, t);
        var collapsedScale = Math.Min(gw / sizeDip, gh / sizeDip);
        var expandedScale = Math.Min(gw / expandedW, gh / expandedH);

        return new GlassLayout(
            gw, gh, radius, margin, FolderView.LabelDip,
            collapsedScale,
            1 - Clamp01(t * 2.2),
            expandedScale,
            Clamp01((t - 0.3) / 0.7),
            1 - Clamp01(t * 3));
    }

    /// <summary>窗口矩形 = 玻璃矩形 + 阴影留白 + 底部名称区（物理像素）。</summary>
    public static Rect WindowRectFor(Rect glassPx, double marginDip, double labelDip, double dpi)
    {
        var m = (int)Math.Round(marginDip * dpi / 96.0);
        var lab = (int)Math.Round(labelDip * dpi / 96.0);
        return new Rect(glassPx.X - m, glassPx.Y - m, glassPx.Width + 2 * m, glassPx.Height + 2 * m + lab);
    }

    public static int ToPx(double dip, double dpi) => (int)Math.Round(dip * dpi / 96.0);

    public static int ClampToRange(int value, int lo, int hi) =>
        hi < lo ? (lo + hi) / 2 : Math.Clamp(value, lo, hi);
}

/// <summary>基于 CompositionTarget.Rendering 的逐帧动画，窗口每帧自己算几何。</summary>
public sealed class FrameAnimation
{
    private readonly int _durationMs;
    private readonly Action<double> _tick;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private bool _finished;

    public FrameAnimation(int durationMs, Action<double> tick)
    {
        _durationMs = Math.Max(1, durationMs);
        _tick = tick;
        CompositionTarget.Rendering += OnFrame;
    }

    private int _frames;
    private double _worst;
    private double _worstWork;
    private double _last;

    private void OnFrame(object? sender, EventArgs e)
    {
        if (_finished) return;

        var now = _clock.Elapsed.TotalMilliseconds;
        var t = Math.Clamp(now / _durationMs, 0, 1);
        _frames++;
        if (_last > 0) _worst = Math.Max(_worst, now - _last);
        _last = now;
        var work = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _tick(t);
            _worstWork = Math.Max(_worstWork, work.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            Log.Error("动画帧异常", ex);
            Finish();
            return;
        }

        if (t >= 1)
        {
            Finish();
            // 只在真的卡顿时记录，正常动画不写日志
            if (_worst > 40 || _worstWork > 40)
            {
                Log.Warn($"动画卡顿：{_frames} 帧 / {_durationMs}ms，最长帧间隔 {Math.Round(_worst, 1)}ms，" +
                         $"单帧最长计算 {Math.Round(_worstWork, 1)}ms");
            }
        }
    }

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        CompositionTarget.Rendering -= OnFrame;
    }

    public void Cancel() => Finish();
}
