using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LanGit.Core.Paths;
using LanGit.Server.Views;
using LanGit.Shared.Diagnostics;
using LanGit.Ui.Theming;

namespace LanGit.Server;

/// <summary>
/// 管理主窗口。左侧导航切换页面；关闭窗口只隐藏到托盘。
/// </summary>
public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _pages = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, (string Title, string Subtitle)> PageMeta = new(StringComparer.Ordinal)
    {
        ["dashboard"] = ("仪表盘", "服务端运行概览与最近审计"),
        ["repos"] = ("仓库", "创建、维护与保护分支"),
        ["users"] = ("用户", "账号、角色与 SSH 公钥"),
        ["audit"] = ("审计", "推送与管理操作记录"),
        ["guide"] = ("客户端接入", "把服务器地址与密钥配置发给同事"),
        ["settings"] = ("设置", "网络、路径、安全与程序更新"),
    };

    /// <summary>创建主窗口。</summary>
    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => TitleBarTheme.Apply(this);
        ThemeManager.ThemeChanged += (_, _) => TitleBarTheme.Apply(this);
    }

    /// <summary>刷新顶栏 API 状态文本。</summary>
    public void RefreshApiStatus()
    {
        ApiStatusText.Text = App.IsApiRunning ? "API：运行中" : "API：已停止";
        var brush = App.IsApiRunning
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("Warning");
        ApiStatusText.Foreground = brush;
        ApiStatusDot.Fill = brush;
    }

    /// <summary>窗口加载后默认进入仪表盘。</summary>
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshApiStatus();
        NavList.SelectedIndex = 0;
        await NavigateAsync("dashboard");
    }

    /// <summary>导航选择变化。</summary>
    private async void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            await NavigateAsync(tag);
        }
    }

    /// <summary>切换到指定标签页；供仪表盘等页面做跳转。</summary>
    public async Task ShowPageAsync(string tag)
    {
        if (NavList.Items.OfType<ListBoxItem>().FirstOrDefault(x => (x.Tag as string) == tag) is not { } match)
        {
            return;
        }

        if (ReferenceEquals(NavList.SelectedItem, match))
        {
            await NavigateAsync(tag);
        }
        else
        {
            // 赋值会触发 Nav_SelectionChanged，由它完成导航。
            NavList.SelectedItem = match;
        }
    }

    /// <summary>按标签创建或复用页面。</summary>
    private async Task NavigateAsync(string tag)
    {
        if (PageMeta.TryGetValue(tag, out var meta))
        {
            PageTitleText.Text = meta.Title;
            PageSubtitleText.Text = meta.Subtitle;
        }

        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "repos" => new RepositoriesPage(),
                "users" => new UsersPage(),
                "audit" => new AuditPage(),
                "guide" => new ClientGuidePage(),
                "settings" => new SettingsPage(),
                _ => new DashboardPage(),
            };
            _pages[tag] = page;
        }

        PageHost.Content = page;
        if (page is IRefreshablePage refreshable)
        {
            try
            {
                await refreshable.RefreshAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "加载页面失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    /// <summary>深浅色切换：立即生效并写回 config.json。</summary>
    private async void ThemeToggle_Changed(object? sender, AppTheme mode)
    {
        try
        {
            App.Settings.Config.Theme = ThemeManager.Name(mode);
            await App.Settings.SaveConfigAsync();
            TitleBarTheme.Apply(this);
            AppLog.Info("管理界面主题切换为 " + ThemeManager.Name(mode) + "。");
        }
        catch (Exception ex)
        {
            AppLog.Warn("保存主题设置失败：" + ex.Message);
        }
    }

    /// <summary>打开数据目录。</summary>
    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = new LanPaths();
            Directory.CreateDirectory(paths.DataDir);
            Process.Start("explorer.exe", paths.DataDir);
        }
        catch (Exception ex)
        {
            AppLog.Warn("打开数据目录失败：" + ex.Message);
        }
    }

    /// <summary>重启 API 按钮。</summary>
    private async void RestartApi_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await App.ToggleApiAsync();
            RefreshApiStatus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>关闭窗口改为隐藏，真正退出走托盘菜单。</summary>
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (App.IsExiting)
        {
            return;
        }

        e.Cancel = true;
        Hide();
    }
}
