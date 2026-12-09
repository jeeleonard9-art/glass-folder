using System.Windows.Media;
using GlassFolder.Models;
using Microsoft.Win32;

namespace GlassFolder.Services;

/// <summary>一套玻璃配色。浅色/深色各一套，整体克制：白/黑着色 + 一条渐变描边 + 顶部高光。</summary>
public sealed class ThemePalette
{
    public bool IsLight { get; init; }

    public Color TintTop { get; init; }
    public Color TintBottom { get; init; }
    public Color RimStart { get; init; }
    public Color RimEnd { get; init; }
    public Color Highlight { get; init; }
    public Color Shadow { get; init; }
    public Color Hover { get; init; }
    public Color Text { get; init; }
    public Color TextSubtle { get; init; }
    public Color LabelText { get; init; }
    public Color LabelGlow { get; init; }
    public Color LabelPlate { get; init; }

    public static ThemePalette Light { get; } = new()
    {
        IsLight = true,
        TintTop = Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF),      // 白 30%
        TintBottom = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF),   // 白 19%
        RimStart = Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF),
        RimEnd = Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF),
        Highlight = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF),
        Shadow = Color.FromArgb(0x48, 0x00, 0x00, 0x00),
        Hover = Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF),
        Text = Color.FromArgb(0xF0, 0x1C, 0x1C, 0x1E),
        TextSubtle = Color.FromArgb(0x99, 0x3A, 0x3A, 0x3C),
        LabelText = Color.FromArgb(0xF0, 0x1E, 0x1E, 0x1E),
        LabelGlow = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
        LabelPlate = Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF)   // 白 71%
    };

    public static ThemePalette Dark { get; } = new()
    {
        IsLight = false,
        TintTop = Color.FromArgb(0x70, 0x2B, 0x2D, 0x33),      // 深灰 44%
        TintBottom = Color.FromArgb(0x58, 0x18, 0x19, 0x1D),   // 更深 35%
        RimStart = Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF),
        RimEnd = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
        Highlight = Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF),
        Shadow = Color.FromArgb(0x78, 0x00, 0x00, 0x00),
        Hover = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF),
        Text = Color.FromArgb(0xF2, 0xF5, 0xF5, 0xF7),
        TextSubtle = Color.FromArgb(0x99, 0xEB, 0xEB, 0xF5),
        LabelText = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF),
        LabelGlow = Color.FromArgb(0xB0, 0x00, 0x00, 0x00),
        LabelPlate = Color.FromArgb(0xA6, 0x1C, 0x1D, 0x21)   // 深灰 65%
    };
}

/// <summary>跟随系统浅色/深色（AppsUseLightTheme），也允许用户手动固定。</summary>
public sealed class ThemeService
{
    private const string PersonalizeKey =
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public GlassTheme Mode { get; private set; } = GlassTheme.Auto;
    public ThemePalette Palette { get; private set; } = ThemePalette.Dark;
    public bool IsLight => Palette.IsLight;

    public event Action? Changed;

    public void SetMode(GlassTheme mode)
    {
        Mode = mode;
        Refresh();
    }

    public void Refresh()
    {
        var light = Mode switch
        {
            GlassTheme.Light => true,
            GlassTheme.Dark => false,
            _ => ReadSystemLight()
        };

        var palette = light ? ThemePalette.Light : ThemePalette.Dark;
        if (palette.IsLight == Palette.IsLight) return;

        Palette = palette;
        Changed?.Invoke();
    }

    private static bool ReadSystemLight()
    {
        try
        {
            var value = Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 1);
            return value is int i ? i != 0 : true;
        }
        catch
        {
            return true;
        }
    }

    public static GlassTheme Parse(string? text) => text?.ToLowerInvariant() switch
    {
        "light" => GlassTheme.Light,
        "dark" => GlassTheme.Dark,
        _ => GlassTheme.Auto
    };

    public static string ToText(GlassTheme theme) => theme switch
    {
        GlassTheme.Light => "light",
        GlassTheme.Dark => "dark",
        _ => "auto"
    };
}
