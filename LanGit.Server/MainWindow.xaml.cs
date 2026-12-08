using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Views;

namespace LanGit.Server;

/// <summary>
/// 管理主窗口。左侧导航切换页面；关闭窗口只隐藏到托盘。
/// </summary>
public partial class MainWindow : Window
{
    private readonly Dictionary<string, System.Windows.Controls.UserControl> _pages = new(StringComparer.Ordinal);

    /// <summary>创建主窗口。</summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>刷新顶栏 API 状态文本。</summary>
    public void RefreshApiStatus()
    {
        ApiStatusText.Text = App.IsApiRunning ? "API：运行中" : "API：已停止";
        ApiStatusText.Foreground = App.IsApiRunning
            ? System.Windows.Media.Brushes.LightGreen
            : System.Windows.Media.Brushes.Orange;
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

    /// <summary>按标签创建或复用页面。</summary>
    private async Task NavigateAsync(string tag)
    {
        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "repos" => new RepositoriesPage(),
                "users" => new UsersPage(),
                "audit" => new AuditPage(),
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
