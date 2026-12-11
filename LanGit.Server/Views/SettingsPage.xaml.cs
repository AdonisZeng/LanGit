using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LanGit.Core.Paths;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Shared.Diagnostics;
using LanGit.Shared.Updates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>
/// 设置页面：网络与路径、SSH 配置重应用、安全维护、开机自启与目录快捷入口。
/// </summary>
public partial class SettingsPage : System.Windows.Controls.UserControl, IRefreshablePage
{
    private UpdateCheckResult? _availableUpdate;
    private bool _updateBusy;

    /// <summary>创建设置页面。</summary>
    public SettingsPage()
    {
        InitializeComponent();
        LoadConfigToUi();
        UpdateCurrentVersionText.Text = $"当前版本：{AppVersion.Current}";
    }

    /// <summary>重新载入配置到界面。</summary>
    public Task RefreshAsync()
    {
        LoadConfigToUi();
        return Task.CompletedTask;
    }

    /// <summary>把当前配置填入控件。</summary>
    private void LoadConfigToUi()
    {
        var config = App.Settings.Config;
        ApiPortBox.Text = config.ApiPort.ToString();
        ApiBindBox.Text = config.ApiBindAddress;
        SshPortBox.Text = config.SshPort.ToString();
        SshUserBox.Text = config.SshUser;
        GitPathBox.Text = config.GitPath;
        AutoStartCheck.IsChecked = config.AutoStart;
        LogDirectoryText.Text = string.IsNullOrWhiteSpace(AppLog.Directory)
            ? "日志目录尚未初始化。"
            : "当前日志文件：" + AppLog.CurrentFile;
        ClientAddressBox.Text = ClientGuideBuilder.PrimaryAddress(
            ClientGuideBuilder.LanAddresses(),
            Environment.MachineName) + ":" + config.ApiPort;
    }

    /// <summary>复制客户端应填写的服务器地址。</summary>
    private void CopyClientAddress_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ClientAddressBox.Text);
            StatusText.Text = "服务器地址已复制：" + ClientAddressBox.Text;
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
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

    /// <summary>保存非敏感配置。</summary>
    private async void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(ApiPortBox.Text.Trim(), out var apiPort) || apiPort is < 1 or > 65535)
            {
                throw new InvalidOperationException("API 端口不合法。");
            }

            if (!int.TryParse(SshPortBox.Text.Trim(), out var sshPort) || sshPort is < 1 or > 65535)
            {
                throw new InvalidOperationException("SSH 端口不合法。");
            }

            var bind = ApiBindBox.Text.Trim();
            var sshUser = SshUserBox.Text.Trim();
            if (bind.Length == 0 || sshUser.Length == 0)
            {
                throw new InvalidOperationException("绑定地址与 SSH 账户不能为空。");
            }

            var localOnly = ClientGuideBuilder.IsLocalOnly(bind);

            var config = App.Settings.Config;
            config.ApiPort = apiPort;
            config.ApiBindAddress = bind;
            config.SshPort = sshPort;
            config.SshUser = sshUser;
            config.GitPath = GitPathBox.Text.Trim();
            await App.Settings.SaveConfigAsync().ConfigureAwait(true);
            StatusText.Text = "配置已保存。API 端口/绑定地址的修改需要重启程序生效。";
            DetailText.Text = localOnly
                ? $"当前绑定地址 {bind} 只监听本机，局域网里的客户端连不上；需要对外提供服务时请改为 0.0.0.0。"
                : string.Empty;
            ClientAddressBox.Text = ClientGuideBuilder.PrimaryAddress(
                ClientGuideBuilder.LanAddresses(),
                Environment.MachineName) + ":" + apiPort;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>重新应用 SSH 配置。</summary>
    private async void ApplySsh_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "应用 SSH 配置将重启 sshd，现有 SSH 会话会断开。是否继续？",
                "应用 SSH 配置",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            StatusText.Text = "正在应用 SSH 配置...";
            DetailText.Text = string.Empty;
            await App.WithScopeAsync(async services =>
            {
                var result = await services.GetRequiredService<SshConfigService>()
                    .ApplyAsync().ConfigureAwait(true);
                StatusText.Text = result.Success ? "SSH 配置应用成功。" : "SSH 配置存在失败项。";
                DetailText.Text = string.Join(Environment.NewLine, result.Messages);
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "应用失败：" + ex.Message;
        }
    }

    /// <summary>打开数据目录。</summary>
    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        OpenDirectory(App.Settings.Paths.DataDir);
    }

    /// <summary>打开配置目录。</summary>
    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        OpenDirectory(App.Settings.Paths.ConfigDir);
    }

    /// <summary>打开 hooks 目录。</summary>
    private void OpenHooks_Click(object sender, RoutedEventArgs e)
    {
        OpenDirectory(App.Settings.Paths.HooksDir);
    }

    /// <summary>打开日志目录（exe 同级的 logs）。</summary>
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var directory = string.IsNullOrWhiteSpace(AppLog.Directory)
            ? App.Settings.Paths.LogsDir
            : AppLog.Directory;
        OpenDirectory(directory);
    }

    /// <summary>重新生成 JWT 密钥。</summary>
    private async void RegenerateJwt_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "重新生成 JWT 密钥会让所有客户端立即退出登录。是否继续？",
                "重新生成 JWT 密钥",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await App.Settings.Secrets.RegenerateJwtKeyAsync().ConfigureAwait(true);
            StatusText.Text = "JWT 密钥已重新生成；新签发的 Token 会立即使用新密钥。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "操作失败：" + ex.Message;
        }
    }

    /// <summary>重置管理员密码：更新 secrets.dat 并让旧 Token 失效。</summary>
    private async void ResetAdminPassword_Click(object sender, RoutedEventArgs e)
    {
        var userName = ResetAdminNameBox.Text.Trim();
        var newPassword = ResetAdminPasswordBox.Password;
        var strengthError = PasswordHasher.ValidateStrength(newPassword);
        if (strengthError is not null)
        {
            MessageBox.Show(strengthError, "密码不符合要求", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (userName.Length == 0)
        {
            MessageBox.Show("请输入管理员登录名。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            await App.WithScopeAsync(async services =>
            {
                var db = services.GetRequiredService<AppDbContext>();
                var user = await db.Users
                    .FirstOrDefaultAsync(x => x.UserName == userName)
                    .ConfigureAwait(true);
                if (user is null || !LanGit.Core.Security.PermissionRules.IsAdmin(user.Role))
                {
                    throw new InvalidOperationException("未找到该管理员账号。");
                }

                var newHash = PasswordHasher.Hash(newPassword);
                App.Settings.Secrets.TryGetPasswordHash(user.UserName, out var oldHash);
                await App.Settings.Secrets
                    .SetPasswordHashAsync(user.UserName, newHash)
                    .ConfigureAwait(true);
                user.MustChangePassword = true;
                user.TokenVersion++;
                try
                {
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }
                catch
                {
                    if (!string.IsNullOrEmpty(oldHash))
                    {
                        await App.Settings.Secrets
                            .SetPasswordHashAsync(user.UserName, oldHash)
                            .ConfigureAwait(true);
                    }

                    throw;
                }

                App.Settings.Logger.Info($"已通过设置页重置管理员 {user.UserName} 的密码。");
            }).ConfigureAwait(true);

            StatusText.Text = $"管理员 {userName} 的密码已重置，下次登录必须修改。";
            ResetAdminPasswordBox.Clear();
        }
        catch (Exception ex)
        {
            StatusText.Text = "重置失败：" + ex.Message;
        }
    }

    /// <summary>应用开机自启设置。</summary>
    private async void ApplyAutoStart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = AutoStartCheck.IsChecked == true;
            await App.WithScopeAsync(async services =>
            {
                var result = await services.GetRequiredService<SshConfigService>()
                    .SetAutoStartAsync(enabled).ConfigureAwait(true);
                if (!result.Success)
                {
                    throw new InvalidOperationException(result.Message);
                }

                App.Settings.Config.AutoStart = enabled;
                await App.Settings.SaveConfigAsync().ConfigureAwait(true);
                StatusText.Text = result.Message;
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "设置自启失败：" + ex.Message;
        }
    }

    /// <summary>检查 GitHub 最新 Release。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy)
        {
            return;
        }

        _availableUpdate = null;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        OpenReleaseButton.Visibility = Visibility.Collapsed;
        SetUpdateBusy(true, "正在检查更新...");

        try
        {
            var result = await GitHubUpdateService.CheckAsync();
            UpdateCurrentVersionText.Text = $"当前版本：{result.CurrentVersion}";
            if (result.IsUpdateAvailable)
            {
                _availableUpdate = result;
                UpdateStatusText.Text =
                    $"发现新版本 {result.LatestVersion}（当前 {result.CurrentVersion}）。";
                InstallUpdateButton.Visibility = Visibility.Visible;
                OpenReleaseButton.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = $"当前已是最新版本（{result.CurrentVersion}）。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            SetUpdateBusy(false);
        }
    }

    /// <summary>下载并启动安装程序，成功后退出 Server 以便替换文件。</summary>
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is null)
        {
            return;
        }

        if (MessageBox.Show(
                "更新会退出 Server 并停止 REST API，安装完成后会自动重新启动。SSH 推送不受影响。是否继续？",
                "安装更新",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        SetUpdateBusy(true, "正在下载安装包...");
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;

        try
        {
            var progress = new Progress<UpdateProgress>(ReportDownloadProgress);
            var path = await GitHubUpdateService
                .DownloadInstallerAsync(_availableUpdate, progress);
            UpdateStatusText.Text = "安装包校验通过，正在启动安装程序...";
            GitHubUpdateService.LaunchInstaller(path, UpdateTarget.Server);
            App.Settings.Logger.Info("已启动安装程序，Server 即将退出。");
            App.RequestExit();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "更新失败：" + ex.Message;
            App.Settings.Logger.Warn("更新失败：" + ex.Message);
            SetUpdateBusy(false);
        }
    }

    /// <summary>把下载进度映射到状态文本与进度条。</summary>
    private void ReportDownloadProgress(UpdateProgress progress)
    {
        if (progress.Percent is double percent)
        {
            UpdateProgressBar.Value = percent;
        }

        UpdateStatusText.Text = progress.TotalBytes is > 0
            ? $"正在下载：{progress.ReceivedBytes / 1048576d:0.0} / {progress.TotalBytes.Value / 1048576d:0.0} MB"
            : $"已下载：{progress.ReceivedBytes / 1048576d:0.0} MB";
    }

    /// <summary>打开发布页，便于查看完整说明或手动下载。</summary>
    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = _availableUpdate?.ReleasePageUrl ?? UpdateConstants.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "打开发布页失败：" + ex.Message;
        }
    }

    /// <summary>检查或下载期间禁用更新按钮，避免重复发起。</summary>
    private void SetUpdateBusy(bool busy, string? status = null)
    {
        _updateBusy = busy;
        CheckUpdateButton.IsEnabled = !busy;
        InstallUpdateButton.IsEnabled = !busy;
        if (status is not null)
        {
            UpdateStatusText.Text = status;
        }

        if (!busy)
        {
            UpdateProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>打开目录的通用实现。</summary>
    private void OpenDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start("explorer.exe", directory);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开目录失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
