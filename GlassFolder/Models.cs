using System.Text.Json.Serialization;

namespace GlassFolder.Models;

/// <summary>文件夹内的一个条目：只保存快捷方式引用路径与显示名，绝不触碰原文件。</summary>
public sealed class AppItem
{
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>该快捷方式是否被本程序设为隐藏（用于在移除时精确还原）。</summary>
    public bool HiddenByUs { get; set; }
}

/// <summary>一个玻璃文件夹。X/Y 为折叠态玻璃方块左上角的虚拟桌面物理像素坐标。</summary>
public sealed class FolderModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "文件夹";
    public int X { get; set; }
    public int Y { get; set; }

    /// <summary>0 = 小, 1 = 中, 2 = 大</summary>
    public int Size { get; set; } = 1;

    public List<AppItem> Items { get; set; } = new();
}

/// <summary>整体配置，序列化为 JSON。</summary>
public sealed class AppConfig
{
    public int Version { get; set; } = 1;

    /// <summary>auto / light / dark</summary>
    public string Theme { get; set; } = "auto";

    /// <summary>把桌面快捷方式拖入文件夹时，是否把它从桌面上隐藏（只改隐藏属性，不动文件）。</summary>
    public bool HideOnDrop { get; set; } = true;

    public List<FolderModel> Folders { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GlassTheme
{
    Auto,
    Light,
    Dark
}
