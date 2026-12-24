using System.IO;
using System.Windows;
using System.Windows.Threading;
using GlassFolder.Controls;
using GlassFolder.Interop;
using GlassFolder.Models;
using GlassFolder.Services;
using GlassFolder.Windows;

namespace GlassFolder;

/// <summary>
/// 文件夹管理层：创建/删除/重命名、条目增删排序、桌面层级维护、
/// 「点击空白收起」所需的全局监听、背景快照刷新与配置保存。
/// 这里只操作内存中的引用列表与 JSON 配置，绝不移动、复制、重命名用户文件。
/// </summary>
public sealed class FolderManager : IDisposable
{
    private static readonly string[] AcceptedExtensions = { ".lnk", ".url", ".exe", ".ico" };

    private readonly ConfigStore _store;
    private readonly List<FolderWindow> _windows = new();
    private readonly MouseHook _hook = new();

    private DispatcherTimer? _bandTimer;
    private DispatcherTimer? _backdropTimer;
    private DispatcherTimer? _autosaveTimer;

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private AppConfig _config = new();
    private FolderWindow? _expanded;
    private GlassMenuWindow? _menu;
    private IntPtr _desktop;
    private bool _started;
    private bool _shutdownDone;
    private bool _dirty;

    public FolderManager(ConfigStore store)
    {
        _store = store;
        _hook.MouseUp += OnGlobalMouseUp;
    }

    public ThemeService Theme { get; } = new();

    public BackdropService Backdrop { get; } = new();

    /// <summary>本次启动是否没有找到配置文件（首次运行）。</summary>
    public bool FirstRun { get; private set; }

    public int FolderCount => _windows.Count;

    /// <summary>拖入桌面快捷方式时是否把它从桌面隐藏（只改隐藏属性，不动文件位置）。</summary>
    public bool HideOnDrop { get; private set; } = true;

    public IReadOnlyList<FolderWindow> Windows => _windows;

    // ------------------------------------------------------------------ 启动与退出

    public void Start()
    {
        if (_started) return;
        _started = true;

        _desktop = NativeMethods.GetShellWindow();

        var loaded = _store.Load();
        // 损坏的配置已经备份；不要当成首次运行去覆盖成「只有一个空文件夹」
        FirstRun = loaded is null && !_store.LastLoadFailed;
        _config = loaded ?? new AppConfig();
        ConfigStore.Normalize(_config);

        Theme.SetMode(ThemeService.Parse(_config.Theme));
        HideOnDrop = _config.HideOnDrop;
        Theme.Changed += OnThemeChanged;
        Backdrop.Changed += OnBackdropChanged;

        Backdrop.CaptureDesktop();

        foreach (var model in _config.Folders)
        {
            Sanitize(model);
            CreateWindow(model);
        }

        // 上次退出时图标已还原到桌面，这里按标记重新隐藏进文件夹
        ApplyHiddenState();

        if (FirstRun && _windows.Count == 0)
        {
            var first = CreateFolderInternal();
            first.PlayAppear();
        }
        else
        {
            foreach (var w in _windows) w.PlayAppear();
        }

        _bandTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _bandTimer.Tick += (_, _) =>
        {
            // 拖拽进行中不要动层级（可能与资源管理器的拖拽循环互相等待）
            if (IsLeftButtonDown()) return;
            ApplyBandOrder();
        };
        _bandTimer.Start();

        _backdropTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _backdropTimer.Tick += (_, _) =>
        {
            if (IsLeftButtonDown()) return;
            RefreshBackdrop();
        };
        _backdropTimer.Start();

        // 兜底自动保存：任何一次写入失败或漏保存，都会在两秒内重试
        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _autosaveTimer.Tick += (_, _) =>
        {
            if (_dirty) SaveCore();
        };
        _autosaveTimer.Start();

        ApplyBandOrder();
        Save();

        Log.Info($"已载入 {_windows.Count} 个文件夹，共 {_windows.Sum(w => w.Model.Items.Count)} 个条目");
    }

    public void Shutdown()
    {
        if (_shutdownDone) return;
        _shutdownDone = true;

        // 退出前把被我们隐藏的桌面图标全部还原：程序不在运行时，图标必须回到桌面，
        // 否则用户会以为图标丢了。标记保留在配置里，下次启动会重新隐藏进文件夹。
        // 必须按内存中的配置还原：若上次落盘失败，磁盘上可能还没有刚隐藏的条目。
        RestoreHiddenAttributes(_config);
        SaveCore();
        _hook.Dispose();
        _bandTimer?.Stop();
        _backdropTimer?.Stop();
        _autosaveTimer?.Stop();
        CloseMenu();

        foreach (var w in _windows.ToList())
        {
            try
            {
                w.Close();
            }
            catch
            {
                // 已关闭
            }
        }

        _windows.Clear();
    }

    public void Dispose() => Shutdown();

    // ------------------------------------------------------------------ 窗口注册

    public void RegisterWindow(FolderWindow window)
    {
        if (!_windows.Contains(window)) _windows.Add(window);
        ApplyBandOrder();
    }

    public void UnregisterWindow(FolderWindow window)
    {
        _windows.Remove(window);
        if (_expanded == window)
        {
            _expanded = null;
            UpdateHook();
        }
    }

    // ------------------------------------------------------------------ 文件夹增删改

    public FolderWindow CreateFolder()
    {
        var window = CreateFolderInternal();
        window.PlayAppear();
        Save();
        ApplyBandOrder();
        return window;
    }

    private FolderWindow CreateFolderInternal()
    {
        var spot = FindFreeSpot();
        var model = new FolderModel
        {
            Name = "文件夹",
            X = (int)spot.X,
            Y = (int)spot.Y,
            Size = 1
        };

        _config.Folders.Add(model);
        return CreateWindow(model);
    }

    private FolderWindow CreateWindow(FolderModel model)
    {
        var window = new FolderWindow(this, model);
        window.Show();
        return window;
    }

    public void DeleteFolder(FolderWindow window)
    {
        if (_expanded == window)
        {
            _expanded = null;
            UpdateHook();
        }

        CloseMenu();
        _windows.Remove(window);
        _config.Folders.Remove(window.Model);
        foreach (var item in window.Model.Items) RestoreToDesktop(item);
        Save();

        window.PlayDelete(() =>
        {
            try
            {
                window.Close();
            }
            catch
            {
                // 已关闭
            }
        });
    }

    public void RenameFolder(FolderWindow window, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return;
        window.Model.Name = trimmed;
        window.Rebuild();
        Save();
    }

    public void SetFolderSize(FolderWindow window, int size)
    {
        window.Model.Size = Math.Clamp(size, 0, 2);
        window.Rebuild(180);
        Save();
    }

    public void BeginRename(FolderWindow window)
    {
        var rect = window.CurrentGlassPx;
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        var dialog = new RenameWindow(window.Model.Name, Theme.Palette, Backdrop, center,
            name => RenameFolder(window, name));
        dialog.Show();
    }

    // ------------------------------------------------------------------ 条目操作（只改引用）

    public static bool IsAcceptable(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(AcceptedExtensions, ext) >= 0;
        }
        catch
        {
            return false;
        }
    }

    public static string DisplayName(string path)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return string.IsNullOrWhiteSpace(name) ? path : name;
        }
        catch
        {
            return path;
        }
    }

    public void AddItems(FolderWindow window, IEnumerable<string> paths, int slot)
    {
        var seen = new HashSet<string>(window.Model.Items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        var added = 0;

        foreach (var path in paths)
        {
            if (!IsAcceptable(path)) continue;
            if (!seen.Add(path)) continue;

            var item = new AppItem { Path = path, Name = DisplayName(path) };
            HideFromDesktop(item);
            if (slot >= 0 && slot <= window.Model.Items.Count)
            {
                window.Model.Items.Insert(slot, item);
                slot++;
            }
            else
            {
                window.Model.Items.Add(item);
            }

            added++;
        }

        if (added == 0) return;

        Log.Info($"拖入 {added} 个条目到「{window.Model.Name}」");

        // 视图重建失败也不能丢数据：先记录异常，再保证配置落库
        try
        {
            window.Rebuild(window.IsExpanded ? 180 : 0);
        }
        catch (Exception ex)
        {
            Log.Error("拖入后重建视图失败", ex);
        }

        Save();
    }

    public void RemoveItem(FolderWindow window, int index)
    {
        if (index < 0 || index >= window.Model.Items.Count) return;
        RestoreToDesktop(window.Model.Items[index]);
        window.Model.Items.RemoveAt(index);
        window.Rebuild(window.IsExpanded ? 160 : 0);
        Save();
    }

    public void MoveItem(FolderWindow window, int from, int to)
    {
        if (from < 0 || from >= window.Model.Items.Count) return;
        to = Math.Clamp(to, 0, window.Model.Items.Count - 1);
        if (from == to) return;

        var item = window.Model.Items[from];
        window.Model.Items.RemoveAt(from);
        window.Model.Items.Insert(to, item);
        window.Rebuild();
        Save();
    }

    // ------------------------------------------------------------------ 展开 / 收起 / 菜单

    public void SetExpanded(FolderWindow? window)
    {
        var previous = _expanded;
        if (previous == window)
        {
            UpdateHook();
            return;
        }

        _expanded = window;
        if (previous is not null && previous.IsExpanded) previous.Collapse();

        ApplyBandOrder();
        UpdateHook();
    }

    public void NotifyCollapsed(FolderWindow window)
    {
        if (_expanded != window) return;
        _expanded = null;
        ApplyBandOrder();
        UpdateHook();
    }

    /// <summary>把某个文件夹提到本程序窗口层级的最上面（拖动时用，避免被其他文件夹盖住）。</summary>
    public void BringToFront(FolderWindow window)
    {
        var index = _windows.IndexOf(window);
        if (index > 0)
        {
            _windows.RemoveAt(index);
            _windows.Insert(0, window);
        }

        ApplyBandOrder();
    }

    public void CollapseAll()
    {
        _expanded?.Collapse();
        CloseMenu();
    }

    public void ShowFolderMenu(FolderWindow window, Point at)
    {
        var entries = new List<MenuEntry>
        {
            MenuEntry.Item("新建文件夹", () => CreateFolder()),
            MenuEntry.Item("重命名…", () => BeginRename(window)),
            MenuEntry.Separator(),
            MenuEntry.Segment("大小", new[] { "小", "中", "大" }, window.Model.Size,
                index => SetFolderSize(window, index)),
            MenuEntry.Separator(),
            MenuEntry.Item("删除文件夹", () => DeleteFolder(window), danger: true)
        };

        OpenMenu(entries, at);
    }

    public void ShowItemMenu(FolderWindow window, int index, Point at)
    {
        var entries = new List<MenuEntry>
        {
            MenuEntry.Item("打开", () => window.Launch(index)),
            MenuEntry.Separator(),
            MenuEntry.Item("从文件夹移除", () => RemoveItem(window, index), danger: true)
        };

        OpenMenu(entries, at);
    }

    private void OpenMenu(IReadOnlyList<MenuEntry> entries, Point at)
    {
        CloseMenu();

        var menu = new GlassMenuWindow();
        menu.Prepare(entries, Theme.Palette, Backdrop, at);
        menu.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_menu, menu)) return;
            _menu = null;
            UpdateHook();
        };

        _menu = menu;
        menu.Show();
        UpdateHook();
    }

    public void CloseMenu()
    {
        var menu = _menu;
        if (menu is null) return;
        _menu = null;
        try
        {
            menu.Close();
        }
        catch
        {
            // 已关闭
        }

        UpdateHook();
    }

    private void UpdateHook()
    {
        if (_menu is not null || _expanded is not null) _hook.Install();
        else _hook.Uninstall();
    }

    private void OnGlobalMouseUp(int x, int y)
    {
        // 钩子回调里只做只读判断；所有窗口操作都投递到 UI 线程稍后执行。
        // 若在钩子回调里直接改窗口层级，可能与正在处理鼠标事件的其他进程互相等待，造成假死。
        var menu = _menu;
        if (menu is not null && menu.ScreenRect.Contains(x, y)) return;

        var expanded = _expanded;
        var closeMenu = menu is not null;
        var collapse = expanded is not null && expanded.IsExpanded && !expanded.IsPointOnGlass(x, y);
        if (!closeMenu && !collapse) return;

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (closeMenu) CloseMenu();
            if (collapse && expanded is not null && expanded.IsExpanded) expanded.Collapse();
        }));
    }

    private static bool IsLeftButtonDown() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;

    // ------------------------------------------------------------------ 层级 / 背景 / 主题 / 保存

    /// <summary>
    /// 把所有文件夹贴回桌面层：展开的那个在最上，其余按创建顺序。
    /// 做法：先按「从最上到最下」的顺序把每个窗口沉到最底，最后把桌面窗口（Progman）也压到最底，
    /// 于是我们的窗口正好落在「桌面之上、所有普通窗口之下」。
    /// 「显示桌面」会把桌面窗口顶到最前，这个校正会在 3 秒内把它恢复回来。
    /// </summary>
    public void ApplyBandOrder()
    {
        if (_desktop == IntPtr.Zero) _desktop = ResolveDesktopWindow();
        if (_desktop == IntPtr.Zero) return;

        _expanded?.LowerToBottom();
        foreach (var w in _windows)
        {
            if (!ReferenceEquals(w, _expanded)) w.LowerToBottom();
        }

        NativeMethods.SetWindowPos(_desktop, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private static IntPtr ResolveDesktopWindow()
    {
        var shell = NativeMethods.GetShellWindow();
        if (shell != IntPtr.Zero) return shell;
        return NativeMethods.FindWindow("Progman", null);
    }

    public void RefreshBackdrop()
    {
        Backdrop.CaptureDesktop(OwnHandles());
        ApplyBandOrder();
    }

    private List<IntPtr> OwnHandles() =>
        _windows.Select(w => w.Handle).Where(h => h != IntPtr.Zero).ToList();

    public void OnSystemSettingChanged(long settingId)
    {
        Theme.Refresh();
        // 0x0014 = SPI_SETDESKWALLPAPER；0 通常是主题/个性化类变更
        if (settingId is 0 or 0x0014) RefreshBackdrop();
    }

    public void OnDisplayChanged()
    {
        foreach (var w in _windows) w.RefreshGeometry();
        RefreshBackdrop();
        ApplyBandOrder();
    }

    private void OnThemeChanged()
    {
        foreach (var w in _windows) w.Rebuild();
        Save();
    }

    private void OnBackdropChanged()
    {
        foreach (var w in _windows) w.ApplyBackdrop();
    }

    public void Save()
    {
        _dirty = true;
        SaveCore();
    }

    private void SaveCore()
    {
        // 始终以 _config.Folders 为准：窗口列表会被 BringToFront 重排，
        // 且退出时 WPF 会先关窗口再触发 OnExit。增删文件夹时已同步维护 _config.Folders。
        ConfigStore.Normalize(_config);
        _config.Theme = ThemeService.ToText(Theme.Mode);
        _config.HideOnDrop = HideOnDrop;
        if (_store.Save(_config)) _dirty = false;
    }

    public void SetHideOnDrop(bool value)
    {
        HideOnDrop = value;
        if (value)
        {
            ApplyHiddenState();
        }
        else
        {
            foreach (var w in _windows)
            foreach (var item in w.Model.Items)
            {
                if (item.HiddenByUs) RestoreToDesktop(item);
            }
        }

        Save();
    }

    /// <summary>
    /// 只还原隐藏属性、保留 hiddenByUs 标记（用于退出与看门狗）。
    /// 幂等：已经可见的文件不会被改动。
    /// </summary>
    public void RestoreHiddenAttributes() => RestoreHiddenAttributes(_config);

    internal static void RestoreHiddenAttributes(AppConfig? config)
    {
        if (config is null) return;
        ConfigStore.Normalize(config);

        var restored = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in config.Folders)
        foreach (var item in folder.Items)
        {
            if (!item.HiddenByUs) continue;
            if (!seen.Add(item.Path)) continue;
            try
            {
                if (!File.Exists(item.Path)) continue;
                var attrs = File.GetAttributes(item.Path);
                if ((attrs & FileAttributes.Hidden) == 0) continue;

                File.SetAttributes(item.Path, attrs & ~FileAttributes.Hidden);
                NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW,
                    item.Path, IntPtr.Zero);
                restored++;
            }
            catch (Exception ex)
            {
                Log.Warn($"还原桌面图标失败 {item.Path}：{ex.Message}");
            }
        }

        if (restored > 0) Log.Info($"已还原 {restored} 个桌面图标");
    }

    /// <summary>
    /// 启动时把「位于桌面且在文件夹里」的条目重新设为隐藏（上次退出时已还原）。
    /// 用户事先自己隐藏的文件不会被认领：移除时也不会被我们擅自取消隐藏。
    /// </summary>
    private void ApplyHiddenState()
    {
        if (!HideOnDrop) return;

        var changed = false;
        foreach (var window in _windows)
        foreach (var item in window.Model.Items)
        {
            try
            {
                if (!File.Exists(item.Path)) continue;
                if (!IsOnDesktop(item.Path)) continue;

                var attrs = File.GetAttributes(item.Path);
                var hidden = (attrs & FileAttributes.Hidden) != 0;
                if (!hidden)
                {
                    File.SetAttributes(item.Path, attrs | FileAttributes.Hidden);
                    NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW,
                        item.Path, IntPtr.Zero);
                    Log.Info($"已重新隐藏桌面图标：{item.Path}");

                    if (!item.HiddenByUs)
                    {
                        item.HiddenByUs = true;
                        changed = true;
                    }
                }
                else if (!item.HiddenByUs && AnyHiddenByUs(item.Path, item))
                {
                    // 同一路径已在其他文件夹里被我们隐藏，共享所有权
                    item.HiddenByUs = true;
                    changed = true;
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"重新隐藏桌面图标失败 {item.Path}：{ex.Message}");
            }
        }

        if (changed) Save();
    }

    /// <summary>
    /// 把本程序隐藏过的桌面图标全部还原（托盘里的安全阀）。
    /// 同时关闭「拖入时隐藏」，否则下次启动这些图标又会被藏进文件夹。
    /// </summary>
    public void RestoreAllHidden()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in _config.Folders)
        foreach (var item in folder.Items)
        {
            if (!item.HiddenByUs) continue;
            item.HiddenByUs = false;
            paths.Add(item.Path);
        }

        var count = 0;
        foreach (var path in paths)
        {
            if (TryUnhide(path)) count++;
        }

        HideOnDrop = false;
        Log.Info($"已还原 {count} 个桌面图标，并关闭「拖入时隐藏」");
        Save();
    }

    /// <summary>把桌面快捷方式设为隐藏。只改隐藏属性，不移动、不复制、不删除、不重命名文件。</summary>
    private void HideFromDesktop(AppItem item)
    {
        if (!HideOnDrop || item.HiddenByUs) return;
        try
        {
            if (!IsOnDesktop(item.Path)) return;

            var attrs = File.GetAttributes(item.Path);
            if ((attrs & FileAttributes.Hidden) != 0)
            {
                // 已经隐藏：只有我们在别处藏过同一路径时才共享所有权；用户自己藏的不认领
                if (AnyHiddenByUs(item.Path, item)) item.HiddenByUs = true;
                return;
            }

            File.SetAttributes(item.Path, attrs | FileAttributes.Hidden);
            item.HiddenByUs = true;
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW,
                item.Path, IntPtr.Zero);
            Log.Info($"已隐藏桌面图标：{item.Path}");
        }
        catch (Exception ex)
        {
            Log.Warn($"隐藏桌面图标失败 {item.Path}：{ex.Message}");
        }
    }

    /// <summary>把本程序隐藏过的图标还原为可见。同一路径仍被其他文件夹引用时保持隐藏。</summary>
    private void RestoreToDesktop(AppItem item)
    {
        if (!item.HiddenByUs) return;
        item.HiddenByUs = false;
        if (AnyHiddenByUs(item.Path, item)) return;
        TryUnhide(item.Path);
    }

    private bool AnyHiddenByUs(string path, AppItem? except)
    {
        foreach (var folder in _config.Folders)
        foreach (var other in folder.Items)
        {
            if (ReferenceEquals(other, except)) continue;
            if (!other.HiddenByUs) continue;
            if (string.Equals(other.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool TryUnhide(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.Hidden) == 0) return false;

            File.SetAttributes(path, attrs & ~FileAttributes.Hidden);
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW,
                path, IntPtr.Zero);
            Log.Info($"已还原桌面图标：{path}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"还原桌面图标失败 {path}：{ex.Message}");
            return false;
        }
    }

    private static bool IsOnDesktop(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(dir)) return false;

            foreach (var desktop in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                     })
            {
                if (string.IsNullOrEmpty(desktop)) continue;
                if (string.Equals(dir.TrimEnd('\\'),
                        Path.GetFullPath(desktop).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ 辅助

    private static void Sanitize(FolderModel model)
    {
        var v = NativeMethods.GetVirtualScreen();
        model.Size = Math.Clamp(model.Size, 0, 2);
        if (string.IsNullOrWhiteSpace(model.Name)) model.Name = "文件夹";

        var dpi = NativeMethods.GetDpiAt(model.X + 40, model.Y + 40);
        var sizePx = GlassMath.ToPx(FolderView.SizeDips[model.Size], dpi);
        model.X = GlassMath.ClampToRange(model.X, (int)v.X, (int)(v.X + v.Width) - sizePx);
        model.Y = GlassMath.ClampToRange(model.Y, (int)v.Y, (int)(v.Y + v.Height) - sizePx);

        // 丢弃失效引用与重复项；文件本身不做任何改动
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<AppItem>();
        foreach (var item in model.Items ?? new List<AppItem>())
        {
            if (string.IsNullOrWhiteSpace(item.Path)) continue;
            if (!File.Exists(item.Path)) continue;
            if (!seen.Add(item.Path)) continue;
            if (string.IsNullOrWhiteSpace(item.Name)) item.Name = DisplayName(item.Path);
            kept.Add(item);
        }

        // 注意：不要在这里因为「文件当前不是隐藏」就清掉 hiddenByUs。
        // 退出时我们会主动还原图标，标记必须保留，下次启动才能重新隐藏进文件夹。
        model.Items = kept;
    }

    private Point FindFreeSpot()
    {
        var shell = _desktop != IntPtr.Zero ? _desktop : NativeMethods.GetShellWindow();
        var monitor = shell != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(shell, NativeMethods.MONITOR_DEFAULTTOPRIMARY)
            : NativeMethods.MonitorFromPoint(0, 0);
        var work = NativeMethods.GetWorkArea(monitor);
        var dpi = NativeMethods.GetDpiAt(work.Left + 100, work.Top + 100);

        var sizePx = GlassMath.ToPx(FolderView.SizeDips[1], dpi);
        var step = sizePx + GlassMath.ToPx(28, dpi);
        var label = GlassMath.ToPx(FolderView.LabelDip, dpi);
        var originX = work.Left + GlassMath.ToPx(30, dpi);
        var originY = work.Top + GlassMath.ToPx(30, dpi);

        var x = originX;
        var y = originY;

        for (var i = 0; i < 400; i++)
        {
            var rect = new Rect(x, y, sizePx, sizePx + label);
            var hit = _windows.Any(w =>
            {
                var r = w.CollapsedGlassPx;
                return r.IntersectsWith(rect);
            });

            if (!hit) return new Point(x, y);

            x += step;
            if (x + sizePx > work.Right - step / 2)
            {
                x = originX;
                y += step + label;
            }

            if (y + sizePx + label > work.Bottom - step)
            {
                y = originY;
            }
        }

        return new Point(originX, originY);
    }
}
