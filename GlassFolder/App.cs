using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using GlassFolder.Services;
using GlassFolder.Windows;
using Forms = System.Windows.Forms;

namespace GlassFolder;

public static class Program
{
    /// <summary>主实例互斥量。看门狗用它判断「主程序是否已经重新启动」，避免把新实例刚藏起来的图标又还原掉。</summary>
    public const string SingleInstanceMutex = "GlassFolder.SingleInstance.9f2c";

    [STAThread]
    public static int Main(string[] args)
    {
        var list = args.ToList();

        // 诊断与恢复模式：不创建任何桌面窗口
        if (list.Contains("--preview")) return Diagnostics.PreviewRenderer.Run(list);
        if (list.Contains("--selftest")) return Diagnostics.SelfTest.Run(list);
        if (list.Contains("--probe")) return Diagnostics.Probe.Run(list);
        if (list.Contains("--watchdog")) return Diagnostics.Recovery.Watchdog(list);
        if (list.Contains("--restore")) return Diagnostics.Recovery.Restore(list);

        using var mutex = new Mutex(true, SingleInstanceMutex, out var created);
        if (!created) return 0; // 已在运行

        var app = new App();
        return app.Run();
    }
}

/// <summary>应用入口：常驻托盘，不显示主窗口。</summary>
public sealed class App : System.Windows.Application
{
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;
    private FolderManager? _manager;
    private readonly List<(Forms.ToolStripMenuItem Item, Models.GlassTheme Mode)> _themeItems = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Forms.Application.EnableVisualStyles();

        // 注销/关机时同样要先还原图标
        SessionEnding += (_, _) =>
        {
            try
            {
                _manager?.Shutdown();
            }
            catch (Exception ex)
            {
                Log.Error("会话结束时还原失败", ex);
            }
        };

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("未处理异常", args.Exception);
            args.Handled = true;
        };

        var store = new ConfigStore();
        var logPath = Path.Combine(Path.GetDirectoryName(store.FilePath) ?? ".", "glassfolder.log");
        Log.Init(logPath);
        Log.Info($"Glass Folder 启动，配置：{store.FilePath}");

        _manager = new FolderManager(store);
        _manager.Start();
        Log.Info($"已载入 {_manager.FolderCount} 个文件夹");

        StartWatchdog();
        SetupTray();
    }

    /// <summary>
    /// 启动看门狗进程：主进程无论是被强杀还是崩溃退出，看门狗都会把被隐藏的桌面图标还原。
    /// 这是「关闭程序后图标不会消失」的最后一道保险。
    /// </summary>
    private void StartWatchdog()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            var args = $"--watchdog {Environment.ProcessId}";
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                var dll = System.Reflection.Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(dll)) return;
                args = $"\"{dll}\" {args}";
            }

            Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"看门狗启动失败：{ex.Message}");
        }
    }

    private void SetupTray()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };

        var create = new Forms.ToolStripMenuItem("新建文件夹");
        create.Click += (_, _) => _manager?.CreateFolder();

        var collapse = new Forms.ToolStripMenuItem("收起全部");
        collapse.Click += (_, _) => _manager?.CollapseAll();

        var theme = new Forms.ToolStripMenuItem("外观");
        AddThemeItem(theme, "跟随系统", Models.GlassTheme.Auto);
        AddThemeItem(theme, "浅色", Models.GlassTheme.Light);
        AddThemeItem(theme, "深色", Models.GlassTheme.Dark);
        theme.DropDownOpening += (_, _) => RefreshThemeChecks();

        var hide = new Forms.ToolStripMenuItem("拖入时隐藏桌面原图标");
        hide.Checked = _manager?.HideOnDrop ?? true;
        hide.Click += (_, _) =>
        {
            if (_manager is null) return;
            _manager.SetHideOnDrop(!_manager.HideOnDrop);
            hide.Checked = _manager.HideOnDrop;
        };

        var restore = new Forms.ToolStripMenuItem("恢复所有被隐藏的桌面图标");
        restore.Click += (_, _) => _manager?.RestoreAllHidden();

        var refresh = new Forms.ToolStripMenuItem("刷新玻璃背景");
        refresh.Click += (_, _) => _manager?.RefreshBackdrop();

        var quit = new Forms.ToolStripMenuItem("退出");
        quit.Click += (_, _) =>
        {
            // 先还原图标并保存，再让 WPF 关闭窗口（否则窗口先关会丢掉配置）
            try
            {
                _manager?.Shutdown();
            }
            catch (Exception ex)
            {
                Log.Error("退出时还原失败", ex);
            }

            Shutdown();
        };

        menu.Items.Add(create);
        menu.Items.Add(collapse);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(theme);
        menu.Items.Add(hide);
        menu.Items.Add(restore);
        menu.Items.Add(refresh);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(quit);

        _trayIcon = LoadIcon();
        _tray = new Forms.NotifyIcon
        {
            Visible = true,
            Text = "Glass Folder",
            ContextMenuStrip = menu,
            Icon = _trayIcon
        };
        _tray.DoubleClick += (_, _) => _manager?.CreateFolder();

        if (_manager?.FirstRun == true)
        {
            _tray.ShowBalloonTip(5000, "Glass Folder",
                "已创建第一个玻璃文件夹：把桌面快捷方式拖进去即可收纳。右键文件夹或本图标可新建、重命名、删除。",
                Forms.ToolTipIcon.Info);
        }
    }

    private void AddThemeItem(Forms.ToolStripMenuItem parent, string text, Models.GlassTheme mode)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => _manager?.Theme.SetMode(mode);
        parent.DropDownItems.Add(item);
        _themeItems.Add((item, mode));
    }

    private void RefreshThemeChecks()
    {
        var current = _manager?.Theme.Mode ?? Models.GlassTheme.Auto;
        foreach (var (item, mode) in _themeItems) item.Checked = mode == current;
    }

    private static Icon LoadIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            // 用 `dotnet GlassFolder.dll` 启动时 ProcessPath 是 dotnet.exe，不能拿它的图标当托盘图标
            if (!string.IsNullOrEmpty(path) &&
                !string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                var icon = Icon.ExtractAssociatedIcon(path);
                if (icon is not null) return icon;
            }
        }
        catch
        {
            // 用系统默认图标
        }

        return SystemIcons.Application;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _manager?.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Error("退出时保存失败", ex);
        }

        _tray?.Dispose();
        if (_trayIcon is not null && !ReferenceEquals(_trayIcon, SystemIcons.Application))
        {
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Log.Info("Glass Folder 退出");
        base.OnExit(e);
    }
}
