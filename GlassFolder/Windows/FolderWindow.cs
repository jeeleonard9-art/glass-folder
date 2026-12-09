using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GlassFolder.Controls;
using GlassFolder.Interop;
using GlassFolder.Models;
using GlassFolder.Services;

namespace GlassFolder.Windows;

/// <summary>
/// 一个玻璃文件夹的宿主窗口。
///
/// 层级：贴在桌面窗口（Progman）之上、所有普通窗口之下，不抢焦点、不进任务栏，
///       因此不会接管桌面，也不会挡住其他软件。
/// 命中：只有玻璃区域与名称接收鼠标；阴影留白返回 HTTRANSPARENT，点击直接落到桌面。
/// 拖入：注册为 OLE 放置目标，只接受 .lnk/.url/.exe/.ico，并且只返回 Copy，
///       保证资源管理器不会移动或复制用户的原始文件。
/// </summary>
public sealed class FolderWindow : Window
{
    private const int DragThresholdPx = 5;

    private readonly FolderManager _manager;
    private readonly FolderModel _model;
    private readonly FolderView _view = new();

    private IntPtr _hwnd;
    private HwndSource? _source;
    private List<IconInfo> _icons = new();

    private double _dpi = 96;
    private Rect _collapsedGlass;
    private Rect _expandedGlass;
    private Rect _curGlass;
    private Rect _windowRect;
    private Rect _animWindow;
    private bool _animating;
    private double _curT;
    private bool _isExpanded;

    private FrameAnimation? _anim;
    private FrameAnimation? _fade;

    private bool _pressed;
    private bool _dragging;
    private POINT _pressCursor;
    private int _pressModelX;
    private int _pressModelY;
    private int _pressItem = -1;
    private bool _pressOnPlate;
    private int _dragItem = -1;
    private DragGhostWindow? _ghost;

    public FolderWindow(FolderManager manager, FolderModel model)
    {
        _manager = manager;
        _model = model;

        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        Topmost = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _view;
        AllowDrop = true;
        _view.AllowDrop = true;

        // 一律使用隧道（Preview）事件：面板里的子元素（滚动容器等）会把冒泡的
        // MouseLeftButtonDown 标记为已处理，导致点击图标、拖动图标都收不到。
        // 隧道事件一定先经过本控件，再由我们标记为已处理即可完全接管。
        _view.PreviewMouseLeftButtonDown += OnLeftDown;
        _view.PreviewMouseLeftButtonUp += OnLeftUp;
        _view.PreviewMouseMove += OnMove;
        _view.PreviewMouseRightButtonUp += OnRightUp;
        _view.MouseLeave += (_, _) => _view.SetHover(-1);
        _view.LostMouseCapture += OnLostCapture;

        _view.DragEnter += OnDragEnter;
        _view.DragOver += OnDragOver;
        _view.DragLeave += (_, _) =>
        {
            _view.SetDropIndex(-1);
            Log.Info("DragLeave");
        };
        _view.Drop += OnDrop;

        LoadIcons();
        _view.Bind(_model, _icons, _manager.Theme.Palette);
    }

    public FolderModel Model => _model;
    public IntPtr Handle => _hwnd;
    public bool IsExpanded => _isExpanded;
    public bool IsInteracting => _pressed || _dragging;
    public double Dpi => _dpi;
    public Rect CollapsedGlassPx => _collapsedGlass;
    public Rect CurrentGlassPx => _curGlass;
    public FolderView View => _view;

    public bool IsPointOnGlass(int screenX, int screenY) => _curGlass.Contains(screenX, screenY);

    // ------------------------------------------------------------------ 生命周期

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        var ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        RecomputeGeometry();
        _curGlass = _collapsedGlass;
        _curT = 0;
        ApplyCurrent();

        _manager.RegisterWindow(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _anim?.Cancel();
        _fade?.Cancel();
        _source?.RemoveHook(WndProc);
        CloseGhost();
        _manager.UnregisterWindow(this);
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WM_NCHITTEST:
                handled = true;
                return HitTest(lParam);

            case NativeMethods.WM_WINDOWPOSCHANGING:
            {
                // 阻止「显示桌面」把文件夹一起藏起来
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((pos.flags & NativeMethods.SWP_HIDEWINDOW) != 0)
                {
                    pos.flags &= ~NativeMethods.SWP_HIDEWINDOW;
                    Marshal.StructureToPtr(pos, lParam, false);
                }

                break;
            }

            case NativeMethods.WM_GETMINMAXINFO:
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMinTrackSize = new POINT { X = 1, Y = 1 };
                Marshal.StructureToPtr(mmi, lParam, false);
                break;
            }

            case NativeMethods.WM_DPICHANGED:
                // 交给 WPF 更新自身 DPI，随后我们按新 DPI 重新摆放
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshGeometry));
                break;

            case NativeMethods.WM_SETTINGCHANGE:
                _manager.OnSystemSettingChanged(wParam.ToInt64());
                break;

            case NativeMethods.WM_DISPLAYCHANGE:
                _manager.OnDisplayChanged();
                break;
        }

        return IntPtr.Zero;
    }

    private IntPtr HitTest(IntPtr lParam)
    {
        var raw = lParam.ToInt64();
        var pt = new POINT
        {
            X = (short)(raw & 0xFFFF),
            Y = (short)((raw >> 16) & 0xFFFF)
        };

        if (!NativeMethods.ScreenToClient(_hwnd, ref pt)) return new IntPtr(NativeMethods.HTCLIENT);

        var s = 96.0 / _dpi;
        var p = new Point(pt.X * s, pt.Y * s);
        if (_animating)
        {
            // 动画期间内容整体偏移，命中点要换算回内容坐标系
            p.X -= (_curGlass.X - _windowRect.X) * s - _view.Surface.ShadowMargin;
            p.Y -= (_curGlass.Y - _windowRect.Y) * s - _view.Surface.ShadowMargin;
        }

        var inside = _view.IsInsideGlass(p) || _view.IsInsideLabel(p);
        return new IntPtr(inside ? NativeMethods.HTCLIENT : NativeMethods.HTTRANSPARENT);
    }

    // ------------------------------------------------------------------ 几何

    private void LoadIcons() =>
        _icons = _model.Items.Select(i => IconService.Get(i.Path, i.Name)).ToList();

    /// <summary>空闲时把展开态的阴影位图预渲染好，避免第一次展开时在动画起点卡一下。</summary>
    private void WarmUpShadow()
    {
        try
        {
            var expanded = GlassMath.LayoutFor(_view.SizeDip, _view.ExpandedWidthDip, _view.ExpandedHeightDip,
                _expandedGlass, 1.0, _dpi);
            _view.Surface.BeginAnimatedShadow(expanded.GlassW, expanded.GlassH,
                expanded.Radius, expanded.Margin);

            var collapsed = GlassMath.LayoutFor(_view.SizeDip, _view.ExpandedWidthDip, _view.ExpandedHeightDip,
                _collapsedGlass, 0.0, _dpi);
            _view.Surface.BeginAnimatedShadow(collapsed.GlassW, collapsed.GlassH,
                collapsed.Radius, collapsed.Margin);
        }
        catch (Exception ex)
        {
            Log.Warn($"阴影预热失败：{ex.Message}");
        }
    }

    private void RecomputeGeometry()
    {
        var sizeDip = _view.SizeDip;
        var approx = GlassMath.ToPx(sizeDip, _dpi);
        var centerX = _model.X + approx / 2;
        var centerY = _model.Y + approx / 2;

        _dpi = NativeMethods.GetDpiAt(centerX, centerY);

        var sizePx = GlassMath.ToPx(sizeDip, _dpi);
        _collapsedGlass = new Rect(_model.X, _model.Y, sizePx, sizePx);

        var work = NativeMethods.GetWorkArea(NativeMethods.MonitorFromPoint(centerX, centerY));
        var ew = GlassMath.ToPx(_view.ExpandedWidthDip, _dpi);
        var eh = GlassMath.ToPx(_view.ExpandedHeightDip, _dpi);
        var ex = GlassMath.ClampToRange(_model.X + sizePx / 2 - ew / 2, work.Left + 8, work.Right - 8 - ew);
        var ey = GlassMath.ClampToRange(_model.Y + sizePx / 2 - eh / 2, work.Top + 8, work.Bottom - 8 - eh);
        _expandedGlass = new Rect(ex, ey, ew, eh);

        // 几何变了，安排一次后台预热（不阻塞当前帧）
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(WarmUpShadow));
    }

    private void ApplyCurrent(bool animate = false)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var layout = GlassMath.LayoutFor(_view.SizeDip, _view.ExpandedWidthDip, _view.ExpandedHeightDip,
            _curGlass, _curT, _dpi);

        if (animate)
        {
            // 动画帧：窗口尺寸固定为 _animWindow，内容在窗口内偏移。
            // 逐帧调整分层窗口大小极其昂贵（实测单次可达数百毫秒），因此必须避免。
            _windowRect = _animWindow;
            var s = 96.0 / _dpi;
            var offsetX = (_curGlass.X - _animWindow.X) * s;
            var offsetY = (_curGlass.Y - _animWindow.Y) * s;
            _view.SetLayout(layout, true, offsetX, offsetY);
        }
        else
        {
            _view.SetLayout(layout);
            _windowRect = GlassMath.WindowRectFor(_curGlass, layout.Margin, FolderView.LabelDip, _dpi);
            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero,
                    (int)_windowRect.X, (int)_windowRect.Y, (int)_windowRect.Width, (int)_windowRect.Height,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
        }

        var afterWindow = clock.Elapsed.TotalMilliseconds;

        _view.SetBackdrop(_manager.Backdrop.Snapshot, _manager.Backdrop.VirtualBounds, _curGlass.TopLeft, _dpi);
        var afterBackdrop = clock.Elapsed.TotalMilliseconds;

        if (afterBackdrop > 50)
        {
            Log.Warn($"慢帧 {Math.Round(afterBackdrop, 1)}ms = 布局+窗口 {Math.Round(afterWindow, 1)}" +
                     $" + 背景 {Math.Round(afterBackdrop - afterWindow, 1)}");
        }
    }

    private void AnimateTo(Rect target, double targetT, int durationMs)
    {
        _anim?.Cancel();
        var from = _curGlass;
        var fromT = _curT;
        var expanding = targetT > fromT;

        // 目标几何的阴影位图：空闲时已预热过，这里通常直接命中缓存
        var targetLayout = GlassMath.LayoutFor(_view.SizeDip, _view.ExpandedWidthDip, _view.ExpandedHeightDip,
            target, targetT, _dpi);
        _view.Surface.BeginAnimatedShadow(targetLayout.GlassW, targetLayout.GlassH,
            targetLayout.Radius, targetLayout.Margin);

        var targetWindow = GlassMath.WindowRectFor(target, targetLayout.Margin, FolderView.LabelDip, _dpi);

        if (expanding)
        {
            // 展开：先把窗口一次性放大到目标尺寸，之后内容在窗口内长出来
            _animWindow = targetWindow;
            _windowRect = targetWindow;
            if (_hwnd != IntPtr.Zero)
            {
                var resizeClock = System.Diagnostics.Stopwatch.StartNew();
                NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero,
                    (int)targetWindow.X, (int)targetWindow.Y,
                    (int)targetWindow.Width, (int)targetWindow.Height,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                var resizeMs = resizeClock.Elapsed.TotalMilliseconds;
                if (resizeMs > 50) Log.Warn($"展开前放大窗口耗时 {Math.Round(resizeMs, 1)}ms");
            }
        }
        else
        {
            // 收起：窗口先保持展开尺寸，内容缩小结束后再一次性缩小窗口
            _animWindow = _windowRect;
        }

        _animating = true;

        _anim = new FrameAnimation(durationMs, t =>
        {
            var e = GlassMath.EaseOutCubic(t);
            _curGlass = GlassMath.Lerp(from, target, e);
            _curT = GlassMath.Lerp(fromT, targetT, e);

            if (t >= 1)
            {
                _animating = false;
                ApplyCurrent(animate: false); // 收尾：把窗口调整到最终尺寸
            }
            else
            {
                ApplyCurrent(animate: true);
            }
        });
    }

    // ------------------------------------------------------------------ 对外操作

    public void Expand()
    {
        if (_isExpanded) return;
        _isExpanded = true;
        _manager.SetExpanded(this);
        AnimateTo(_expandedGlass, 1.0, 320);
    }

    public void Collapse()
    {
        if (!_isExpanded) return;
        _isExpanded = false;
        _manager.NotifyCollapsed(this);
        AnimateTo(_collapsedGlass, 0.0, 220);
    }

    /// <summary>内容/尺寸/名称/主题变化后重建两套排版并重新摆放。</summary>
    public void Rebuild(int durationMs = 0)
    {
        LoadIcons();
        _view.Bind(_model, _icons, _manager.Theme.Palette);

        try
        {
            RecomputeGeometry();
        }
        catch (Exception ex)
        {
            Log.Error("重算几何失败", ex);
            return;
        }

        var target = _isExpanded ? _expandedGlass : _collapsedGlass;
        var targetT = _isExpanded ? 1.0 : 0.0;
        if (durationMs > 0)
        {
            AnimateTo(target, targetT, durationMs);
        }
        else
        {
            _anim?.Cancel();
            _animating = false;
            _curGlass = target;
            _curT = targetT;
            ApplyCurrent();
        }
    }

    public void RefreshGeometry()
    {
        RecomputeGeometry();
        _anim?.Cancel();
        _animating = false;
        _curGlass = _isExpanded ? _expandedGlass : _collapsedGlass;
        _curT = _isExpanded ? 1.0 : 0.0;
        ApplyCurrent();
    }

    public void ApplyBackdrop() =>
        _view.SetBackdrop(_manager.Backdrop.Snapshot, _manager.Backdrop.VirtualBounds, _curGlass.TopLeft, _dpi);

    /// <summary>
    /// 把本窗口沉到 Z 序最底。配合「把桌面窗口也压到最底」，
    /// 最终效果是：本窗口位于桌面之上、所有普通窗口之下。
    /// （实测 SetWindowPos(hwnd, Progman) 会把窗口放到桌面「之下」，不可用。）
    /// </summary>
    public void LowerToBottom()
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    public void PlayAppear()
    {
        Opacity = 0;
        _fade?.Cancel();
        _fade = new FrameAnimation(200, t => Opacity = GlassMath.EaseOutCubic(t));
    }

    public void PlayDelete(Action onDone)
    {
        _anim?.Cancel();
        _fade?.Cancel();
        _fade = new FrameAnimation(170, t =>
        {
            Opacity = 1 - t;
            if (t >= 1) onDone();
        });
    }

    public void Launch(int index)
    {
        if (index < 0 || index >= _model.Items.Count) return;
        var path = _model.Items[index].Path;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"启动失败 {path}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ 鼠标交互

    private void OnLeftDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // 接管，避免子元素再处理
        var p = e.GetPosition(_view);
        _pressOnPlate = _view.IsInsideLabel(p) || _view.IsInsideTitle(p);


        // 双击名称（折叠态名牌或展开态标题）直接重命名
        if (e.ClickCount == 2 && _pressOnPlate)
        {
            e.Handled = true;
            _manager.BeginRename(this);
            return;
        }

        NativeMethods.GetCursorPos(out _pressCursor);
        _pressed = true;
        _dragging = false;
        _pressItem = _view.HitTestItem(p);
        _pressModelX = _model.X;
        _pressModelY = _model.Y;
        _view.CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed)
        {
            _view.SetHover(_view.HitTestItem(e.GetPosition(_view)));
            return;
        }

        NativeMethods.GetCursorPos(out var cur);

        if (!_dragging)
        {
            var dx = Math.Abs(cur.X - _pressCursor.X);
            var dy = Math.Abs(cur.Y - _pressCursor.Y);
            if (dx < DragThresholdPx && dy < DragThresholdPx) return;

            _dragging = true;
            if (_isExpanded && _pressItem >= 0)
            {
                BeginItemDrag(_pressItem, cur);
            }
            else
            {
                _manager.BringToFront(this);
            }
        }

        if (_dragItem >= 0) UpdateItemDrag(cur);
        else UpdateMoveDrag(cur);
    }

    private void OnLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        e.Handled = true;
        _pressed = false;
        _view.ReleaseMouseCapture();

        if (_dragging)
        {
            _dragging = false;
            NativeMethods.GetCursorPos(out var cur);
            if (_dragItem >= 0) EndItemDrag(cur);
            else _manager.Save();
            return;
        }

        HandleClick(_pressItem);
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        if (_dragging)
        {
            _dragging = false;
            if (_dragItem >= 0) CancelItemDrag();
            else _manager.Save();
        }
    }

    private void HandleClick(int item)
    {
        // 名称是「名牌」：单击不展开也不收起（双击重命名），避免误触
        if (_pressOnPlate) return;

        if (!_isExpanded)
        {
            Expand();
            return;
        }

        if (item >= 0) Launch(item);
        Collapse();
    }

    private void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        NativeMethods.GetCursorPos(out var cur);
        var item = _view.HitTestItem(e.GetPosition(_view));
        var at = new Point(cur.X, cur.Y);

        if (_isExpanded && item >= 0) _manager.ShowItemMenu(this, item, at);
        else _manager.ShowFolderMenu(this, at);
    }

    // ------------------------------------------------------------------ 移动文件夹

    private void UpdateMoveDrag(POINT cur)
    {
        var dx = cur.X - _pressCursor.X;
        var dy = cur.Y - _pressCursor.Y;
        var v = NativeMethods.GetVirtualScreen();
        var sizePx = GlassMath.ToPx(_view.SizeDip, _dpi);

        _model.X = GlassMath.ClampToRange(_pressModelX + dx, (int)v.X, (int)(v.X + v.Width) - sizePx);
        _model.Y = GlassMath.ClampToRange(_pressModelY + dy, (int)v.Y, (int)(v.Y + v.Height) - sizePx);

        RecomputeGeometry();
        _anim?.Cancel();
        _curGlass = _isExpanded ? _expandedGlass : _collapsedGlass;
        _curT = _isExpanded ? 1.0 : 0.0;
        ApplyCurrent();
    }

    // ------------------------------------------------------------------ 面板内拖拽（排序 / 拖出移除）

    private void BeginItemDrag(int index, POINT cur)
    {
        _dragItem = index;
        _view.SetDraggingIndex(index);

        _ghost = new DragGhostWindow(_icons[index].Large, 64);
        _ghost.Show();
        UpdateItemDrag(cur);
    }

    private void UpdateItemDrag(POINT cur)
    {
        _ghost?.MoveTo(cur.X, cur.Y, _dpi);

        var local = ToLocal(cur);
        var inside = _view.IsInsideGlass(local);
        _view.SetDropIndex(inside ? _view.SlotFromPoint(local) : -1);
        _ghost?.SetRemoveMode(!inside);
    }

    private void EndItemDrag(POINT cur)
    {
        var local = ToLocal(cur);
        var inside = _view.IsInsideGlass(local);
        var slot = inside ? _view.SlotFromPoint(local) : -1;
        var from = _dragItem;

        FinishItemDrag();

        if (from < 0) return;
        if (!inside) _manager.RemoveItem(this, from);
        else if (slot >= 0 && slot != from) _manager.MoveItem(this, from, slot);
    }

    private void CancelItemDrag() => FinishItemDrag();

    private void FinishItemDrag()
    {
        _view.SetDraggingIndex(-1);
        _view.SetDropIndex(-1);
        CloseGhost();
        _dragItem = -1;
    }

    private void CloseGhost()
    {
        if (_ghost is null) return;
        try
        {
            _ghost.Close();
        }
        catch
        {
            // 窗口已关闭
        }

        _ghost = null;
    }

    private Point ToLocal(POINT screen) =>
        new((screen.X - _windowRect.X) * 96.0 / _dpi, (screen.Y - _windowRect.Y) * 96.0 / _dpi);

    // ------------------------------------------------------------------ 从桌面拖入

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        Log.Info("DragEnter");
        OnDragOver(sender, e);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;

        try
        {
            var paths = TryGetFiles(e);
            if (paths is null || paths.Length == 0) return;

            var p = e.GetPosition(_view);
            if (!_view.IsInsideGlass(p)) return;

            var acceptable = paths.Any(FolderManager.IsAcceptable);
            if (!acceptable) return;

            // 只返回 Copy：资源管理器既不会移动原文件，也不会在桌面新建快捷方式
            e.Effects = DragDropEffects.Copy;
            _view.SetDropIndex(_view.IsExpandedInteractive ? _view.SlotFromPoint(p) : -1);
        }
        catch (Exception ex)
        {
            // 拖放回调里的异常会被 WPF 吞掉且不会进入 DispatcherUnhandledException，
            // 必须自己记录，否则拖拽会被静默取消
            Log.Error("DragOver 处理失败", ex);
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        _view.SetDropIndex(-1);

        try
        {
            var paths = TryGetFiles(e);
            if (paths is null || paths.Length == 0)
            {
                Log.Warn("Drop：没有文件数据");
                return;
            }

            var p = e.GetPosition(_view);
            if (!_view.IsInsideGlass(p))
            {
                Log.Warn($"Drop：落点不在玻璃内 {p}");
                return;
            }

            var slot = _view.IsExpandedInteractive ? _view.SlotFromPoint(p) : -1;
            _manager.AddItems(this, paths, slot);
        }
        catch (Exception ex)
        {
            Log.Error("处理拖入失败", ex);
        }
    }

    private static string[]? TryGetFiles(DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            return e.Data.GetData(DataFormats.FileDrop) as string[];
        }
        catch
        {
            return null;
        }
    }
}
