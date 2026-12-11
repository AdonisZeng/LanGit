using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Services;
using LanGit.Shared.Diagnostics;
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
                SshValueText.Text = health.SshdRunning
                    ? (health.SshAccountPresent ? "运行中" : "账户缺失")
                    : "未运行";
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

                if (!health.SshAccountPresent)
                {
                    healthText += "；SSH 账户缺失，客户端无法克隆或推送，请在设置页重新应用 SSH 配置";
                }

                if (!string.IsNullOrWhiteSpace(AppLog.Directory))
                {
                    healthText += "；日志目录：" + AppLog.Directory;
                }

                HealthText.Text = string.IsNullOrWhiteSpace(healthText) ? "全部正常。" : healthText;

                RecentAuditGrid.ItemsSource = await services.GetRequiredService<AuditService>()
                    .RecentAsync(10)
                    .ConfigureAwait(true);
            }).ConfigureAwait(true);

            UpdateClientAddress();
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

    /// <summary>打开日志目录（exe 同级的 logs）。</summary>
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = string.IsNullOrWhiteSpace(AppLog.Directory)
                ? App.Settings.Paths.LogsDir
                : AppLog.Directory;
            Directory.CreateDirectory(directory);
            Process.Start("explorer.exe", directory);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>刷新“客户端怎么连”里展示的服务器地址。</summary>
    private void UpdateClientAddress()
    {
        var config = App.Settings.Config;
        var machine = Environment.MachineName;
        var primary = ClientGuideBuilder.PrimaryAddress(
            ClientGuideBuilder.LanAddresses(),
            machine);
        ClientAddressBox.Text = $"{primary}:{config.ApiPort}";
    }

    /// <summary>复制服务器地址给客户端使用。</summary>
    private void CopyClientAddress_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ClientAddressBox.Text);
            HealthText.Text = "服务器地址已复制：" + ClientAddressBox.Text;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "复制失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>跳到客户端接入指引页。</summary>
    private async void OpenGuide_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window)
        {
            await window.ShowPageAsync("guide");
        }
    }

    /// <summary>读取本次启动日志文件的最后 80 行。</summary>
    private static string ReadLogTail()
    {
        try
        {
            var path = AppLog.CurrentFile;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return "本次运行暂无日志。";
            }

            var lines = File.ReadLines(path).TakeLast(80);
            return "日志文件：" + path + Environment.NewLine + string.Join(Environment.NewLine, lines);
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
