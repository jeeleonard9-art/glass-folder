# Glass Folder

Windows 桌面玻璃收纳箱：在桌面上创建多个半透明磨砂玻璃文件夹，把桌面快捷方式拖进去做视觉分类。

- 只改变桌面的**视觉组织方式**，不移动、不复制、不删除、不重命名任何文件
- 不联网、不需要账号、不需要云服务，没有设置中心
- .NET 8 + WPF，**零第三方 NuGet 依赖**

## 目录结构

```
GlassFolder/            应用源码（入口、窗口、控件、服务、Win32 互操作、诊断工具）
  App.cs                入口、托盘、单实例、看门狗
  FolderManager.cs      文件夹与条目管理、窗口层级、图标隐藏与还原、持久化
  Controls/             GlassSurface（玻璃材质）、FolderView（折叠九宫格与展开网格）
  Windows/              文件夹窗口、玻璃右键菜单、重命名框、拖拽幽灵图标
  Services/             配置存储、图标提取与规范化、桌面快照与模糊、主题
  Interop/              Win32 声明与 Shell 图标提取
  Diagnostics.cs        --preview / --selftest / --probe / --restore / --watchdog
  README.md             完整文档：使用方法、实现要点、配置格式、已知限制
```

## 构建

需要 .NET 8 SDK。运行必须在 Windows 上；在 Linux / macOS 上可以用 `EnableWindowsTargeting` 做交叉编译检查。

```bash
cd GlassFolder

# 开发构建（依赖本机已安装的 .NET 8 桌面运行时）
dotnet build -c Release

# Linux / macOS 交叉编译（不能运行 WPF 界面）
dotnet build -c Release -p:EnableWindowsTargeting=true

# 自包含单文件便携版（无需目标机器安装运行时）
dotnet publish -c Release -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o ../dist/GlassFolder-portable
```

## 文档

完整说明见 [`GlassFolder/README.md`](GlassFolder/README.md)，包含：

- 使用方法（新建、拖入、展开、排序、拖出、重命名、大小、删除）
- 安全边界（不移动 / 不复制 / 不删除用户文件；唯一改动是被收纳快捷方式的隐藏属性）
- 关闭与重启后的图标恢复机制（正常退出还原、看门狗兜底、`--restore` 独立恢复）
- 实现要点（玻璃材质自绘、窗口层级、点击穿透、DPI 与多显示器、动画性能优化）
- 配置文件格式与已知限制
- 损坏配置会备份为 `config.json.corrupt`，不会被当成首次运行覆盖

## 仓库约定

- 构建产物（`bin/`、`obj/`、`dist/`）不入库
- 本地配置（`config.json`）与日志不入库
- 验证截图（`verification/`）含个人桌面，不入库
