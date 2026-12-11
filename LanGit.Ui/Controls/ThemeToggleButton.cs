using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LanGit.Ui.Theming;

/// <summary>
/// 深浅色切换按钮。点击即切换主题并抛出 <see cref="Changed"/>，
/// 由应用层负责把新主题写进配置。图标随主题在太阳/月亮之间切换。
/// </summary>
public sealed class ThemeToggleButton : Button
{
    private readonly Path _icon = new();
    private string _tip = string.Empty;

    /// <summary>主题切换完成，参数为新主题。</summary>
    public event EventHandler<AppTheme>? Changed;

    /// <summary>创建切换按钮。</summary>
    public ThemeToggleButton()
    {
        SetResourceReference(StyleProperty, "ThemeToggleButton");
        Content = _icon;
        _icon.Stretch = Stretch.Uniform;
        _icon.Width = 15;
        _icon.Height = 15;
        _icon.StrokeThickness = 1.35;
        _icon.StrokeStartLineCap = PenLineCap.Round;
        _icon.StrokeEndLineCap = PenLineCap.Round;
        _icon.StrokeLineJoin = PenLineJoin.Round;

        Click += OnClick;
        ThemeManager.ThemeChanged += (_, mode) => Update(mode);
        Update(ThemeManager.Current);
    }

    private void OnClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        ThemeManager.Apply(next);
        Changed?.Invoke(this, next);
    }

    private void Update(AppTheme mode)
    {
        _icon.Data = TryFindResource(mode == AppTheme.Dark ? "IconSun" : "IconMoon") as Geometry;
        _icon.Stroke = TryFindResource("TextSecondary") as Brush;
        _tip = mode == AppTheme.Dark ? "切换到浅色模式" : "切换到深色模式";
        ToolTip = _tip;
    }
}
