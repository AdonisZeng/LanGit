using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Services;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>
/// 仪表盘：API/SSH 状态、仓库与用户统计、今日推送、最近审计与日志尾部。
/// </summary>
public partial class DashboardPage : System.Windows.Controls.UserControl, IRefreshablePage
{
    /// <summary>创建仪表盘页面。</summary>
    public DashboardPage()
    {
        InitializeComponent();
    }

    /// <summary>加载仪表盘数据。</summary>
    public async Task RefreshAsync()
    {
        try
        {
            await App.WithScopeAsync(async services =>
            {
                var system = services.GetRequiredService<SystemService>();
                var health = await system.GetHealthAsync().ConfigureAwait(true);

                ApiValueText.Text = App.IsApiRunning ? "运行中" : "已停止";
                SshValueText.Text = health.SshdRunning ? "运行中" : "未运行";
                RepoValueText.Text = (await services.GetRequiredService<RepositoryService>()
                        .CountAsync().ConfigureAwait(true))
                    .ToString(CultureInfo.InvariantCulture);
                UserValueText.Text = (await services.GetRequiredService<UserService>()
                        .CountAsync().ConfigureAwait(true))
                    .ToString(CultureInfo.InvariantCulture);
                PushValueText.Text = (await services.GetRequiredService<AuditService>()
                        .CountPushesSinceAsync(DateTime.UtcNow.Date).ConfigureAwait(true))
                    .ToString(CultureInfo.InvariantCulture);
                DiskValueText.Text = health.DiskFreeBytes > 0
                    ? FormatBytes(health.DiskFreeBytes)
                    : "未知";

                var healthText = health.Detail ?? string.Empty;
                if (!health.DatabaseWritable)
                {
                    healthText += "；数据库不可写";
                }

                if (!health.AgentPresent)
                {
                    healthText += "；Agent 缺失";
                }

                if (!health.HooksComplete)
                {
                    healthText += "；hooks 不完整";
                }

                HealthText.Text = string.IsNullOrWhiteSpace(healthText) ? "全部正常。" : healthText;

                RecentAuditGrid.ItemsSource = await services.GetRequiredService<AuditService>()
                    .RecentAsync(10)
                    .ConfigureAwait(true);
            }).ConfigureAwait(true);

            LogTailBox.Text = await Task.Run(ReadLogTail).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "刷新仪表盘失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>刷新按钮。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    /// <summary>打开日志目录。</summary>
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.Settings.Paths.LogsDir);
            Process.Start("explorer.exe", App.Settings.Paths.LogsDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>读取当天日志的最后 80 行。</summary>
    private static string ReadLogTail()
    {
        try
        {
            var path = Path.Combine(
                App.Settings.Paths.LogsDir,
                $"server-{DateTime.Now:yyyyMMdd}.log");
            if (!File.Exists(path))
            {
                return "今日暂无日志。";
            }

            var lines = File.ReadLines(path).TakeLast(80);
            return string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            return "读取日志失败：" + ex.Message;
        }
    }

    /// <summary>把字节数格式化为可读文本。</summary>
    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.0} {units[unit]}";
    }
}
