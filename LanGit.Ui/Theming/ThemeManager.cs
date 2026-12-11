using System.Windows;
using System.Windows.Media;

namespace LanGit.Ui.Theming;

/// <summary>
/// 主题切换。整体替换调色板字典（而不是改写已有画笔），
/// 让所有 DynamicResource 引用重新解析；这样即使画笔被 WPF 冻结也能正确换色。
/// </summary>
public static class ThemeManager
{
    private const string PaletteMarker = "Palette";

    /// <summary>当前主题。</summary>
    public static AppTheme Current { get; private set; } = AppTheme.Dark;

    /// <summary>主题发生变化后触发；用于同步标题栏、切换按钮图标等。</summary>
    public static event EventHandler<AppTheme>? ThemeChanged;

    /// <summary>解析配置中的主题名，无法识别时按深色处理。</summary>
    public static AppTheme Parse(string? value)
    {
        return string.Equals(value, nameof(AppTheme.Light), StringComparison.OrdinalIgnoreCase)
            ? AppTheme.Light
            : AppTheme.Dark;
    }

    /// <summary>取主题名，用于写入配置。</summary>
    public static string Name(AppTheme mode)
        => mode == AppTheme.Light ? nameof(AppTheme.Light) : nameof(AppTheme.Dark);

    /// <summary>按配置名应用主题。</summary>
    public static void Apply(string? name) => Apply(Parse(name));

    /// <summary>应用指定主题。</summary>
    public static void Apply(AppTheme mode)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        if (FindPalette(app.Resources) is not { } found)
        {
            return;
        }

        // 找到承载调色板的字典及其父级，整体换成新实例。
        var replacement = BuildPalette(mode == AppTheme.Light ? ThemeColors.Light : ThemeColors.Dark);
        var owner = found.Owner;
        var index = owner.MergedDictionaries.IndexOf(found.Palette);
        if (index >= 0)
        {
            owner.MergedDictionaries[index] = replacement;
        }

        Current = mode;
        ThemeChanged?.Invoke(null, mode);
    }

    /// <summary>按给定颜色表构造一支新的调色板字典。</summary>
    private static ResourceDictionary BuildPalette(IReadOnlyDictionary<string, Color> colors)
    {
        var palette = new ResourceDictionary { [PaletteMarker] = "1" };
        foreach (var pair in colors)
        {
            palette[pair.Key] = new SolidColorBrush(pair.Value);
        }

        palette["AccentGradient"] = new LinearGradientBrush(
            colors["Accent"], colors["Purple"], new Point(0, 0), new Point(1, 1));
        palette["HeroGradient"] = new LinearGradientBrush(
            colors["HeroStart"], colors["HeroEnd"], new Point(0, 0), new Point(1, 1));
        return palette;
    }

    /// <summary>定位调色板字典及其直接父字典。</summary>
    private static (ResourceDictionary Palette, ResourceDictionary Owner)? FindPalette(ResourceDictionary root)
    {
        foreach (var merged in root.MergedDictionaries)
        {
            if (merged.Contains(PaletteMarker))
            {
                return (merged, root);
            }

            if (FindPalette(merged) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
