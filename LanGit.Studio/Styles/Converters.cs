using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace LanGit.Studio.Styles;

/// <summary>
/// 把变更标记（A/M/D/R/!）翻译为语义色。
/// 画笔从应用资源按名解析，因此深色/浅色切换后会自动取到新颜色。
/// </summary>
public sealed class StatusBrushConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value as string) switch
        {
            "A" => "Success",
            "M" => "Warning",
            "D" => "Danger",
            "R" => "Purple",
            "!" => "Info",
            _ => "TextSecondary",
        };

        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>布尔转可见性，true 显示。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>反向转换。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility v && v == Visibility.Visible;
}

/// <summary>仓库状态转中文提示；Active 不显示文字。</summary>
public sealed class RepoStateTextConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return (value as string) switch
        {
            "Active" => string.Empty,
            "Maintaining" => "维护中",
            "Deleting" => "删除中",
            _ => value?.ToString() ?? string.Empty,
        };
    }

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>非 Active 仓库状态显示提示。</summary>
public sealed class RepoStateVisibilityConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var state = value as string;
        return !string.IsNullOrWhiteSpace(state)
               && !string.Equals(state, "Active", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
