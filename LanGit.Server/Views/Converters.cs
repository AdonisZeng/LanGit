using System.Globalization;
using System.Windows.Data;
using LanGit.Core.Constants;

namespace LanGit.Server.Views;

/// <summary>把数据库中的 UTC 时间文本转换为本地时间显示。</summary>
public sealed class UtcToLocalConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string text && LanTime.TryParse(text, out var utc))
        {
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", culture);
        }

        return value?.ToString() ?? string.Empty;
    }

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>把字节数转为便于阅读的近似大小。</summary>
public sealed class BytesToSizeConverter : IValueConverter
{
    /// <summary>转换。</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not long bytes)
        {
            return "-";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"约 {size:0.0} {units[unit]}";
    }

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
