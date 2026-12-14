using System.Windows.Media;

namespace LanGit.Ui.Theming;

/// <summary>界面配色模式。</summary>
public enum AppTheme
{
    /// <summary>深色（默认）。</summary>
    Dark,

    /// <summary>浅色。</summary>
    Light,
}

/// <summary>
/// 主题调色板。每个键对应 Palette.xaml 中的一个未冻结画笔；
/// 切换主题时直接改写画笔的 Color，已引用同一画笔的样式会立即重绘。
/// </summary>
public static class ThemeColors
{
    /// <summary>深色调色板。</summary>
    public static readonly IReadOnlyDictionary<string, Color> Dark = Build(
        bgRoot: "0B0F19", bgSurface: "111725", bgElevated: "171F30", bgHover: "1D2740", bgActive: "243052",
        rowDivider: "1A2233", borderSoft: "232C40", borderStrong: "303C58", borderHover: "3C4C6E",
        accent: "5B8CFF", accentHover: "7AA2FF", accentPressed: "4577E8", accentSoft: "1B2949", onAccent: "FFFFFF",
        textPrimary: "E7ECF6", textSecondary: "9AA6BF", textMuted: "66718B",
        success: "3DD68C", warning: "F5B544", danger: "F2707D", dangerSoft: "2A1620", dangerBorder: "4A2431",
        info: "57B6F7", purple: "A78BFA", warningSoft: "2A1F0E",
        diffAddedBg: "132A20", diffAddedBorder: "1E4A33", diffRemovedBg: "2C171C", diffRemovedBorder: "4A2431",
        scrollThumb: "3A4763", scrollThumbHover: "4E5E80", heroStart: "101830", heroEnd: "0B0F19");

    /// <summary>浅色调色板。键与深色一一对应。</summary>
    public static readonly IReadOnlyDictionary<string, Color> Light = Build(
        bgRoot: "F4F6FB", bgSurface: "FFFFFF", bgElevated: "FFFFFF", bgHover: "EDF1F9", bgActive: "E1E8F6",
        rowDivider: "EDF1F9", borderSoft: "E2E8F2", borderStrong: "CBD5E6", borderHover: "A9B8D4",
        accent: "3B6FF5", accentHover: "2F5FE0", accentPressed: "2350C8", accentSoft: "E8EFFF", onAccent: "FFFFFF",
        textPrimary: "101728", textSecondary: "3C475C", textMuted: "5A6478",
        success: "16A34A", warning: "B45309", danger: "DC2626", dangerSoft: "FDECEC", dangerBorder: "F6C9C9",
        info: "0D7FD6", purple: "7C3AED", warningSoft: "FEF6E7",
        diffAddedBg: "E6F7EC", diffAddedBorder: "B7E4C7", diffRemovedBg: "FDECEC", diffRemovedBorder: "F6C9C9",
        scrollThumb: "C7D1E3", scrollThumbHover: "A9B8D4", heroStart: "FFFFFF", heroEnd: "EEF2FB");

    private static IReadOnlyDictionary<string, Color> Build(
        string bgRoot, string bgSurface, string bgElevated, string bgHover, string bgActive,
        string rowDivider, string borderSoft, string borderStrong, string borderHover,
        string accent, string accentHover, string accentPressed, string accentSoft, string onAccent,
        string textPrimary, string textSecondary, string textMuted,
        string success, string warning, string danger, string dangerSoft, string dangerBorder,
        string info, string purple, string warningSoft,
        string diffAddedBg, string diffAddedBorder, string diffRemovedBg, string diffRemovedBorder,
        string scrollThumb, string scrollThumbHover, string heroStart, string heroEnd)
    {
        return new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["BgRoot"] = Hex(bgRoot),
            ["BgSurface"] = Hex(bgSurface),
            ["BgElevated"] = Hex(bgElevated),
            ["BgHover"] = Hex(bgHover),
            ["BgActive"] = Hex(bgActive),
            ["RowDivider"] = Hex(rowDivider),
            ["BorderSoft"] = Hex(borderSoft),
            ["BorderStrong"] = Hex(borderStrong),
            ["BorderHover"] = Hex(borderHover),
            ["Accent"] = Hex(accent),
            ["AccentHover"] = Hex(accentHover),
            ["AccentPressed"] = Hex(accentPressed),
            ["AccentSoft"] = Hex(accentSoft),
            ["OnAccent"] = Hex(onAccent),
            ["TextPrimary"] = Hex(textPrimary),
            ["TextSecondary"] = Hex(textSecondary),
            ["TextMuted"] = Hex(textMuted),
            ["Success"] = Hex(success),
            ["Warning"] = Hex(warning),
            ["Danger"] = Hex(danger),
            ["DangerSoft"] = Hex(dangerSoft),
            ["DangerBorder"] = Hex(dangerBorder),
            ["Info"] = Hex(info),
            ["Purple"] = Hex(purple),
            ["WarningSoft"] = Hex(warningSoft),
            ["DiffAddedBg"] = Hex(diffAddedBg),
            ["DiffAddedBorder"] = Hex(diffAddedBorder),
            ["DiffRemovedBg"] = Hex(diffRemovedBg),
            ["DiffRemovedBorder"] = Hex(diffRemovedBorder),
            ["ScrollThumb"] = Hex(scrollThumb),
            ["ScrollThumbHover"] = Hex(scrollThumbHover),
            ["HeroStart"] = Hex(heroStart),
            ["HeroEnd"] = Hex(heroEnd),
        };
    }

    /// <summary>把 6 位十六进制文本解析为 Color。</summary>
    private static Color Hex(string value)
    {
        return (Color)ColorConverter.ConvertFromString("#" + value);
    }
}
