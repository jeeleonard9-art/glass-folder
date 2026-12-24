using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using GlassFolder.Controls;
using GlassFolder.Interop;
using GlassFolder.Models;
using GlassFolder.Services;
using GlassFolder.Windows;

namespace GlassFolder.Diagnostics;

/// <summary>命令行参数取值。</summary>
internal static class Args
{
    public static string? Value(List<string> args, string name)
    {
        var index = args.IndexOf(name);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }
}

/// <summary>
/// 离线渲染预览：不创建任何桌面窗口，直接把玻璃面板渲染成 PNG 并叠到桌面图上，
/// 用于在没有可见桌面的环境下检查视觉（玻璃质感、圆角、阴影、图标裁切、排版）。
/// 用法：GlassFolder.exe --preview --out &lt;目录&gt; [--backdrop &lt;桌面图&gt;]
/// </summary>
public static class PreviewRenderer
{
    public static int Run(List<string> args)
    {
        var outDir = Args.Value(args, "--out") ?? Path.Combine(Directory.GetCurrentDirectory(), "preview");
        Directory.CreateDirectory(outDir);
        Log.Init(Path.Combine(outDir, "preview.log"));

        try
        {
            var desktop = LoadDesktop(Args.Value(args, "--backdrop"), out var bounds);
            var backdrop = new BackdropService();
            backdrop.CaptureFromImage(desktop, bounds);

            var items = CollectItems();
            var icons = items.Select(i => IconService.Get(i.Path, i.Name)).ToList();
            Log.Info($"预览条目 {items.Count} 个；桌面图 {desktop.PixelWidth}x{desktop.PixelHeight}");
            DumpIcons(outDir, items, icons);

            foreach (var light in new[] { true, false })
            {
                var palette = light ? ThemePalette.Light : ThemePalette.Dark;
                var tag = light ? "light" : "dark";

                RenderFolder(Path.Combine(outDir, $"01_collapsed_{tag}.png"), desktop, bounds, backdrop, palette,
                    MakeFolder("常用", items.Take(9).ToList()), icons.Take(9).ToList(), false, -1, -1, -1);

                RenderFolder(Path.Combine(outDir, $"02_expanded_{tag}.png"), desktop, bounds, backdrop, palette,
                    MakeFolder("常用", items), icons, true, -1, -1, -1);

                RenderFolder(Path.Combine(outDir, $"03_empty_{tag}.png"), desktop, bounds, backdrop, palette,
                    MakeFolder("新文件夹", new List<AppItem>()), new List<IconInfo>(), true, -1, -1, -1);
            }

            var lightPalette = ThemePalette.Light;
            RenderFolder(Path.Combine(outDir, "04_hover_drag_light.png"), desktop, bounds, backdrop, lightPalette,
                MakeFolder("常用", items), icons, true, hover: 2, drop: -1, dragging: 5);

            foreach (var size in new[] { 0, 1, 2 })
            {
                var folder = MakeFolder("尺寸", items.Take(9).ToList());
                folder.Size = size;
                RenderFolder(Path.Combine(outDir, $"05_size{size}_light.png"), desktop, bounds, backdrop, lightPalette,
                    folder, icons.Take(9).ToList(), false, -1, -1, -1);
            }

            RenderMenu(Path.Combine(outDir, "06_menu_light.png"), desktop, bounds, backdrop, lightPalette);
            RenderMenu(Path.Combine(outDir, "06_menu_dark.png"), desktop, bounds, backdrop, ThemePalette.Dark);
            RenderRename(Path.Combine(outDir, "07_rename_light.png"), desktop, bounds, backdrop, lightPalette);
            RenderGhost(Path.Combine(outDir, "08_ghost_light.png"), desktop, bounds, icons.FirstOrDefault());

            Log.Info("预览完成");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("预览失败", ex);
            return 1;
        }
    }

    private static void DumpIcons(string outDir, List<AppItem> items, List<IconInfo> icons)
    {
        var dir = Path.Combine(outDir, "icons");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < items.Count && i < icons.Count; i++)
        {
            Log.Info($"  [{i}] {items[i].Name} rounded={icons[i].Rounded} {items[i].Path}");
            SavePng(icons[i].Large, Path.Combine(dir, $"{i:00}_{Safe(items[i].Name)}_160.png"));
            SavePng(icons[i].Small, Path.Combine(dir, $"{i:00}_{Safe(items[i].Name)}_48.png"));
        }
    }

    private static string Safe(string name)
    {
        var chars = name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static void SavePng(BitmapSource src, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static FolderModel MakeFolder(string name, List<AppItem> items) =>
        new() { Name = name, Size = 1, Items = items };

    private static void RenderFolder(string path, BitmapSource desktop, Rect bounds, BackdropService backdrop,
        ThemePalette palette, FolderModel folder, List<IconInfo> icons, bool expanded, int hover, int drop, int dragging)
    {
        var view = new FolderView { InstantTransitions = true };
        view.Bind(folder, icons, palette);

        var glass = expanded
            ? new Rect(180, 120, view.ExpandedWidthDip, view.ExpandedHeightDip)
            : new Rect(180, 120, view.SizeDip, view.SizeDip);

        var layout = GlassMath.LayoutFor(view.SizeDip, view.ExpandedWidthDip, view.ExpandedHeightDip,
            glass, expanded ? 1 : 0, 96);
        view.SetLayout(layout);
        view.SetBackdrop(backdrop.Snapshot, bounds, glass.TopLeft, 96);

        if (dragging >= 0) view.SetDraggingIndex(dragging);
        if (hover >= 0) view.SetHover(hover);
        if (drop >= 0) view.SetDropIndex(drop);

        var windowRect = GlassMath.WindowRectFor(glass, layout.Margin, FolderView.LabelDip, 96);
        Composite(view, new Size(windowRect.Width, windowRect.Height), desktop, windowRect, path);
    }

    private static void RenderMenu(string path, BitmapSource desktop, Rect bounds, BackdropService backdrop,
        ThemePalette palette)
    {
        var entries = new List<MenuEntry>
        {
            MenuEntry.Item("新建文件夹", () => { }),
            MenuEntry.Item("重命名…", () => { }),
            MenuEntry.Separator(),
            MenuEntry.Segment("大小", new[] { "小", "中", "大" }, 1, _ => { }),
            MenuEntry.Separator(),
            MenuEntry.Item("删除文件夹", () => { }, danger: true)
        };

        var view = new MenuView();
        view.Build(entries, palette);

        var windowRect = new Rect(200, 140, view.Width, view.Height);
        view.Surface.SetBackdrop(backdrop.Snapshot, bounds,
            new Point(windowRect.X + MenuView.MarginDip, windowRect.Y + MenuView.MarginDip), 96);

        Composite(view, new Size(view.Width, view.Height), desktop, windowRect, path);
    }

    private static void RenderRename(string path, BitmapSource desktop, Rect bounds, BackdropService backdrop,
        ThemePalette palette)
    {
        var view = new RenameView();
        view.SetPalette(palette);
        view.Box.Text = "常用";

        var windowRect = new Rect(200, 160, view.Width, view.Height);
        view.Surface.SetBackdrop(backdrop.Snapshot, bounds,
            new Point(windowRect.X + RenameView.MarginDip, windowRect.Y + RenameView.MarginDip), 96);

        Composite(view, new Size(view.Width, view.Height), desktop, windowRect, path);
    }

    private static void RenderGhost(string path, BitmapSource desktop, Rect bounds, IconInfo? icon)
    {
        if (icon is null) return;

        var root = new Grid { Width = 96, Height = 96 };
        root.Children.Add(new Image
        {
            Source = icon.Large,
            Width = 64,
            Height = 64,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.45 }
        });
        root.Children.Add(new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0xE5, 0x3D, 0x2F)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Child = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });

        Composite(root, new Size(96, 96), desktop, new Rect(240, 200, 96, 96), path);
    }

    /// <summary>把元素渲染成位图，再叠到桌面图对应位置上输出 PNG。</summary>
    private static void Composite(FrameworkElement element, Size size, BitmapSource desktop, Rect windowRect,
        string path)
    {
        var w = (int)Math.Ceiling(size.Width);
        var h = (int)Math.Ceiling(size.Height);

        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();

        var layer = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        layer.Render(element);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(desktop,
                new Rect(-windowRect.X, -windowRect.Y, desktop.PixelWidth, desktop.PixelHeight));
            dc.DrawImage(layer, new Rect(0, 0, w, h));
        }

        var final = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        final.Render(visual);
        final.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(final));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Log.Info($"写出 {Path.GetFileName(path)} ({w}x{h})");
    }

    private static BitmapSource LoadDesktop(string? path, out Rect bounds)
    {
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(Path.GetFullPath(path));
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.EndInit();
            img.Freeze();
            bounds = new Rect(0, 0, img.PixelWidth, img.PixelHeight);
            return img;
        }

        var captured = BackdropService.CaptureScreen(out bounds);
        if (captured is not null && !IsMostlyBlack(captured)) return captured;

        Log.Warn("屏幕快照不可用（会话可能已锁屏），改用合成桌面图");
        bounds = new Rect(0, 0, 1600, 1000);
        return SyntheticDesktop(1600, 1000);
    }

    private static bool IsMostlyBlack(BitmapSource src)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        var stride = w * 4;
        var buf = new byte[stride * h];
        src.CopyPixels(Int32Rect.Empty, buf, stride, 0);

        long sum = 0;
        var samples = 0;
        for (var y = 0; y < h; y += Math.Max(1, h / 40))
        for (var x = 0; x < w; x += Math.Max(1, w / 40))
        {
            var o = y * stride + x * 4;
            sum += buf[o] + buf[o + 1] + buf[o + 2];
            samples++;
        }

        return samples == 0 || sum / (double)(samples * 3) < 6;
    }

    /// <summary>兜底：画一张有渐变与色块的桌面图，便于检查玻璃质感。</summary>
    private static BitmapSource SyntheticDesktop(int w, int h)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0x1D, 0x6F, 0x8C), 0.0),
                    new GradientStop(Color.FromRgb(0x2E, 0x9E, 0x6B), 0.45),
                    new GradientStop(Color.FromRgb(0xE8, 0xA5, 0x4B), 1.0)
                }
            };
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            var blobs = new (double X, double Y, double R, Color C)[]
            {
                (w * 0.75, h * 0.25, 220, Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                (w * 0.25, h * 0.75, 260, Color.FromArgb(0x66, 0x10, 0x30, 0x60)),
                (w * 0.55, h * 0.65, 160, Color.FromArgb(0x55, 0xFF, 0xD0, 0x60))
            };
            foreach (var b in blobs)
                dc.DrawEllipse(new SolidColorBrush(b.C), null, new Point(b.X, b.Y), b.R, b.R);

            for (var i = 0; i < 14; i++)
            {
                var x = 40 + (i % 7) * 96;
                var y = 40 + (i / 7) * 110;
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(0xCC, (byte)(60 + i * 13), (byte)(120 - i * 5), (byte)(200 - i * 9))),
                    null, new Rect(x, y, 56, 56), 12, 12);
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>收集真实图标：桌面快捷方式优先，再用系统程序补足，便于检查各类图标形态。</summary>
    private static List<AppItem> CollectItems()
    {
        var list = new List<AppItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path)
        {
            try
            {
                if (!File.Exists(path) || !seen.Add(path)) return;
                list.Add(new AppItem { Path = path, Name = FolderManager.DisplayName(path) });
            }
            catch
            {
                // 忽略
            }
        }

        foreach (var dir in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                 })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.lnk").Take(12)) Add(file);
        }

        foreach (var name in new[]
                 {
                     "notepad.exe", "mspaint.exe", "cmd.exe", "taskmgr.exe", "regedit.exe",
                     "explorer.exe", "control.exe", "mmc.exe", "calc.exe", "write.exe"
                 })
        {
            Add(Path.Combine(Environment.SystemDirectory, name));
        }

        return list.Take(12).ToList();
    }
}

/// <summary>
/// 逻辑自检：配置读写、图标提取、背景快照、几何计算、扩展名白名单。
/// 结果写入 &lt;out&gt;/selftest.txt，不依赖可见桌面。
/// </summary>
public static class SelfTest
{
    public static int Run(List<string> args)
    {
        var outDir = Args.Value(args, "--out") ?? Path.Combine(Directory.GetCurrentDirectory(), "selftest");
        Directory.CreateDirectory(outDir);
        Log.Init(Path.Combine(outDir, "selftest.log"));

        var report = new StringBuilder();
        var failures = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            report.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : " :: " + detail)}");
            if (!ok) failures++;
        }

        try
        {
            // 1) 配置读写往返
            var configPath = Path.Combine(outDir, "selftest-config.json");
            if (File.Exists(configPath)) File.Delete(configPath);
            var store = new ConfigStore(configPath);
            var config = new AppConfig
            {
                Theme = "dark",
                Folders =
                {
                    new FolderModel
                    {
                        Name = "测试",
                        X = 120,
                        Y = 240,
                        Size = 2,
                        Items = { new AppItem { Path = @"C:\x\a.lnk", Name = "A" } }
                    }
                }
            };
            store.Save(config);
            var back = store.Load();
            Check("配置往返",
                back is not null && back.Theme == "dark" && back.Folders.Count == 1 &&
                back.Folders[0].Name == "测试" && back.Folders[0].X == 120 && back.Folders[0].Size == 2 &&
                back.Folders[0].Items.Count == 1 && back.Folders[0].Items[0].Path == @"C:\x\a.lnk");
            Check("原子写入无残留临时文件", !File.Exists(configPath + ".tmp"));
            Check("HideOnDrop / HiddenByUs 往返",
                back is not null && back.HideOnDrop);

            var flagged = new AppConfig
            {
                HideOnDrop = false,
                Folders =
                {
                    new FolderModel
                    {
                        Name = "隐藏",
                        Items = { new AppItem { Path = @"C:\x\b.lnk", Name = "B", HiddenByUs = true } }
                    }
                }
            };
            store.Save(flagged);
            var flaggedBack = store.Load();
            Check("HiddenByUs 往返",
                flaggedBack is not null && !flaggedBack.HideOnDrop &&
                flaggedBack.Folders[0].Items[0].HiddenByUs);

            File.WriteAllText(configPath, "{ this is not json");
            var corrupt = store.Load();
            Check("损坏配置不抛异常", corrupt is null && store.LastLoadFailed);
            Check("损坏配置已备份", File.Exists(configPath + ".corrupt"));

            File.WriteAllText(configPath, """{ "theme": "dark", "folders": null }""");
            var nullFolders = store.Load();
            Check("folders 为 null 时归一化",
                nullFolders is not null && nullFolders.Folders is not null && nullFolders.Folders.Count == 0);

            // 2) 扩展名白名单
            Check("接受 .lnk/.url/.exe/.ico",
                FolderManager.IsAcceptable("a.lnk") && FolderManager.IsAcceptable("a.URL") &&
                FolderManager.IsAcceptable("a.exe") && FolderManager.IsAcceptable("a.ico"));
            Check("拒绝其他类型",
                !FolderManager.IsAcceptable("a.txt") && !FolderManager.IsAcceptable("a.png") &&
                !FolderManager.IsAcceptable(""));

            // 3) 图标提取
            var samples = new List<string>();
            foreach (var dir in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                     })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                samples.AddRange(Directory.EnumerateFiles(dir, "*.lnk").Take(6));
            }

            samples.Add(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            samples.Add(Path.Combine(Environment.SystemDirectory, "mspaint.exe"));

            var iconDir = Path.Combine(outDir, "icons");
            Directory.CreateDirectory(iconDir);
            var iconOk = 0;
            foreach (var sample in samples.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var name = FolderManager.DisplayName(sample);
                    var info = IconService.Get(sample, name);
                    if (info.Large.PixelWidth > 0 && info.Small.PixelWidth > 0) iconOk++;
                    report.AppendLine($"       icon {name}: {info.Large.PixelWidth}x{info.Large.PixelHeight} " +
                                      $"small={info.Small.PixelWidth} rounded={info.Rounded}");
                    SavePng(info.Large, Path.Combine(iconDir, Sanitize(name) + ".png"));
                }
                catch (Exception ex)
                {
                    report.AppendLine($"       icon 失败 {sample}: {ex.Message}");
                }
            }

            Check($"图标提取（{iconOk}/{samples.Distinct(StringComparer.OrdinalIgnoreCase).Count()}）", iconOk > 0);

            // 4) 背景快照
            var backdrop = new BackdropService();
            backdrop.CaptureDesktop();
            Check("背景快照", backdrop.Snapshot is not null,
                backdrop.Snapshot is null
                    ? "快照为空（会话可能已锁屏）"
                    : $"{backdrop.Snapshot.PixelWidth}x{backdrop.Snapshot.PixelHeight} 虚拟桌面 {backdrop.VirtualBounds}");

            // 5) 几何
            var collapsed = GlassMath.LayoutFor(108, 438, 274, new Rect(100, 100, 108, 108), 0, 96);
            Check("折叠布局", Math.Abs(collapsed.GlassW - 108) < 0.01 &&
                              Math.Abs(collapsed.CollapsedScale - 1) < 0.01 &&
                              collapsed.ExpandedOpacity <= 0.01);
            var expanded = GlassMath.LayoutFor(108, 438, 274, new Rect(100, 100, 438, 274), 1, 96);
            Check("展开布局", Math.Abs(expanded.ExpandedScale - 1) < 0.01 &&
                             Math.Abs(expanded.Radius - GlassMath.PanelRadius) < 0.01 &&
                             expanded.CollapsedOpacity <= 0.01);
            var mid = GlassMath.LayoutFor(108, 438, 274, new Rect(100, 100, 273, 191), 0.5, 96);
            Check("过渡布局", mid.ExpandedScale > 0.4 && mid.ExpandedScale < 0.7 &&
                             mid.CollapsedOpacity < 0.2 && mid.ExpandedOpacity > 0.1);
            var win = GlassMath.WindowRectFor(new Rect(100, 100, 108, 108), GlassMath.MarginCollapsed,
                FolderView.LabelDip, 96);
            Check("窗口矩形", Math.Abs(win.X - (100 - GlassMath.MarginCollapsed)) < 1 &&
                             Math.Abs(win.Height - (108 + 2 * GlassMath.MarginCollapsed + FolderView.LabelDip)) < 1,
                win.ToString());
            Check("DPI 换算", GlassMath.ToPx(108, 144) == 162 && GlassMath.ToPx(108, 96) == 108);
            Check("夹取范围", GlassMath.ClampToRange(5, 10, 20) == 10 &&
                              GlassMath.ClampToRange(25, 10, 20) == 20 &&
                              GlassMath.ClampToRange(7, 20, 10) == 15);

            // 6) 主题
            var theme = new ThemeService();
            theme.SetMode(Models.GlassTheme.Light);
            Check("主题浅色", theme.Palette.IsLight);
            theme.SetMode(Models.GlassTheme.Dark);
            Check("主题深色", !theme.Palette.IsLight);
        }
        catch (Exception ex)
        {
            report.AppendLine($"[FAIL] 自检异常 :: {ex}");
            failures++;
        }

        report.AppendLine(failures == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({failures})");
        var reportPath = Path.Combine(outDir, "selftest.txt");
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
        Log.Info($"自检结果写入 {reportPath}");
        return failures == 0 ? 0 : 1;
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static void SavePng(BitmapSource src, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}


/// <summary>
/// 层级诊断：枚举顶层窗口（按 Z 序，从上到下），打印本程序窗口与桌面窗口的相对位置。
/// 用于确认「文件夹贴在桌面之上、所有普通窗口之下」这一要求是否成立。
/// 用法：GlassFolder.exe --probe [--out &lt;文件&gt;]
/// </summary>
public static class Probe
{
    public static int Run(List<string> args)
    {
        var sb = new StringBuilder();
        var shell = NativeMethods.GetShellWindow();
        sb.AppendLine($"桌面窗口 (GetShellWindow) = 0x{shell.ToInt64():X}");

        var pids = new HashSet<uint>(
            Process.GetProcessesByName("GlassFolder").Select(p => (uint)p.Id));
        sb.AppendLine($"运行中的 GlassFolder 进程: {string.Join(", ", pids)}");

        var index = 0;
        var shellIndex = -1;
        var ours = new List<string>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            var isShell = hwnd == shell;
            var isOurs = pids.Contains(pid);

            if (isShell) shellIndex = index;
            if (isOurs || isShell)
            {
                var cls = new StringBuilder(256);
                NativeMethods.GetClassName(hwnd, cls, cls.Capacity);
                var title = new StringBuilder(256);
                NativeMethods.GetWindowText(hwnd, title, title.Capacity);
                NativeMethods.GetWindowRect(hwnd, out var rc);
                var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);

                var line =
                    $"[{index}] hwnd=0x{hwnd.ToInt64():X} pid={pid} {(isShell ? "桌面" : "本程序")} " +
                    $"class={cls} ex=0x{ex.ToInt64():X} rect=({rc.Left},{rc.Top}) {rc.Width}x{rc.Height} " +
                    $"visible={NativeMethods.IsWindowVisible(hwnd)} title=\"{title}\"";
                if (isOurs) ours.Add(line);
                sb.AppendLine(line);
            }

            index++;
            return true;
        }, IntPtr.Zero);

        sb.AppendLine($"顶层窗口总数: {index}；桌面窗口位于第 {shellIndex} 位（0 = 最顶层）");
        sb.AppendLine($"本程序窗口数: {ours.Count}");
        foreach (var line in ours) sb.AppendLine("  " + line);

        var text = sb.ToString();
        var outPath = Args.Value(args, "--out");
        if (!string.IsNullOrEmpty(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, text, new UTF8Encoding(false));
        }
        else
        {
            Console.Write(text);
        }

        return 0;
    }
}


/// <summary>
/// 图标恢复：把本程序隐藏过的桌面快捷方式还原为可见。
/// 既可以在程序运行时用（托盘菜单），也可以脱离主程序单独执行：
///   GlassFolder.exe --restore          立即还原所有被隐藏的图标
///   GlassFolder.exe --watchdog <pid>   等待指定进程退出后还原（由主程序自动启动）
/// </summary>
public static class Recovery
{
    public static int Restore(List<string> args)
    {
        var store = new ConfigStore();
        try
        {
            Log.Init(Path.Combine(Path.GetDirectoryName(store.FilePath) ?? ".", "glassfolder.log"));
        }
        catch
        {
            // 日志不可用不影响还原
        }

        var config = store.Load();
        if (config is null)
        {
            Log.Info(store.LastLoadFailed ? "恢复：配置文件损坏，无法还原" : "恢复：没有找到配置文件");
            return 0;
        }

        FolderManager.RestoreHiddenAttributes(config);
        return 0;
    }

    public static int Watchdog(List<string> args)
    {
        var index = args.IndexOf("--watchdog");
        if (index < 0 || index + 1 >= args.Count) return 1;
        if (!int.TryParse(args[index + 1], out var pid)) return 1;

        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(); // 主进程被强杀也会返回
        }
        catch
        {
            // 主进程已经不在了，直接还原
        }

        // 用户可能已经重新打开了 Glass Folder；此时再还原会把新实例刚收纳的图标露出来
        if (IsMainInstanceRunning())
        {
            try
            {
                var store = new ConfigStore();
                Log.Init(Path.Combine(Path.GetDirectoryName(store.FilePath) ?? ".", "glassfolder.log"));
                Log.Info("看门狗：检测到新的主实例，跳过还原");
            }
            catch
            {
                // 日志失败不影响跳过还原
            }

            return 0;
        }

        return Restore(args);
    }

    private static bool IsMainInstanceRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(Program.SingleInstanceMutex, out var mutex))
                return false;
            mutex.Dispose();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
