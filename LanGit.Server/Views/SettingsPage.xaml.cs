using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using WinForms = System.Windows.Forms;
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
        AllowDeveloperCreateCheck.IsChecked = config.AllowDeveloperCreateRepository;
        LogDirectoryText.Text = string.IsNullOrWhiteSpace(AppLog.Directory)
            ? "日志目录尚未初始化。"
            : "当前日志文件：" + AppLog.CurrentFile;
        ClientAddressBox.Text = ClientGuideBuilder.PrimaryAddress(
            ClientGuideBuilder.LanAddresses(),
            Environment.MachineName) + ":" + config.ApiPort;
        ReposRootBox.Text = App.Settings.Paths.ReposDir;
        _ = RefreshStorageStatusAsync();
    }

    /// <summary>
    /// 刷新存储位置概览：当前根目录、待迁移仓库与仍被放行的旧目录。
    /// </summary>
    /// <param name="keepExisting">
    /// 为 true 时把概览追加到已有文本之前，而不是覆盖它。
    /// 迁移刚结束时 <see cref="StorageStatusText"/> 里是逐仓库的成败原因，这类信息不能一闪而过。
    /// </param>
    private async Task RefreshStorageStatusAsync(bool keepExisting = false)
    {
        try
        {
            // API 未启动（端口被占用等）时 Services 为空，这里不能抛异常打断页面加载。
            if (App.Services is null)
            {
                if (!keepExisting)
                {
                    StorageStatusText.Text = "服务尚未初始化，暂时无法读取存储位置。";
                }

                return;
            }

            using var scope = App.Services.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<RepositoryStorageService>();
            var pending = await storage.GetPendingAsync().ConfigureAwait(true);
            var text = $"当前根目录：{storage.CurrentRoot}；待迁移仓库：{pending.Count} 个。";
            if (storage.LegacyRoots.Count > 0)
            {
                text += Environment.NewLine + "仍被放行的旧目录：" + string.Join("；", storage.LegacyRoots);
            }

            StorageStatusText.Text = keepExisting && StorageStatusText.Text.Length > 0
                ? text + Environment.NewLine + StorageStatusText.Text
                : text;
        }
        catch (Exception ex)
        {
            if (!keepExisting)
            {
                StorageStatusText.Text = "读取存储位置失败：" + ex.Message;
            }
        }
    }

    /// <summary>选择新的仓库根目录。</summary>
    private void BrowseStorage_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "选择裸仓库的存放目录（建议使用独立数据盘）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (Directory.Exists(ReposRootBox.Text))
        {
            dialog.SelectedPath = ReposRootBox.Text;
        }

        if (dialog.ShowDialog() == WinForms.DialogResult.OK)
        {
            ReposRootBox.Text = dialog.SelectedPath;
        }
    }

    /// <summary>检查目标位置：可写性、可用空间与待迁移数量，不修改任何配置。</summary>
    private async void CheckStorage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var scope = App.Services!.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<RepositoryStorageService>();
            var check = await storage.ProbeAsync(ReposRootBox.Text.Trim()).ConfigureAwait(true);
            var lines = new List<string>
            {
                "当前根目录：" + check.CurrentRoot,
                "目标位置：" + check.Target,
                check.TargetWritable ? "目标位置可写：是" : "目标位置可写：否",
                "目标磁盘可用空间：" + FormatBytes(check.TargetFreeBytes),
                "仓库总数：" + check.RepositoryCount + "，待迁移：" + check.PendingCount,
            };
            if (!check.SourceExists)
            {
                lines.Add("当前根目录不存在，历史仓库可能已被手工搬走。");
            }

            if (!string.IsNullOrWhiteSpace(check.Detail))
            {
                lines.Add(check.Detail);
            }

            StorageStatusText.Text = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            StorageStatusText.Text = "检查失败：" + ex.Message;
        }
    }

    /// <summary>把仓库根目录切到输入框中的位置，并把已有仓库搬过去。</summary>
    private async void MigrateStorage_Click(object sender, RoutedEventArgs e)
    {
        var target = ReposRootBox.Text.Trim();
        if (MessageBox.Show(
                "将把仓库存储位置切换到：" + target + Environment.NewLine
                + "已有裸仓库会逐个搬到新位置；有在途 Git 会话的仓库最多等待 30 秒，超时则保留在原位置。是否继续？",
                "迁移仓库存储位置",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            StorageStatusText.Text = "正在迁移，请勿关闭程序...";
            // 跨卷迁移是大文件复制，放到线程池执行，避免界面假死。
            var result = await App.WithScopeAsync(async services =>
            {
                var storage = services.GetRequiredService<RepositoryStorageService>();
                var admin = await services.GetRequiredService<UserService>()
                                .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                            ?? throw new InvalidOperationException("未找到启用的管理员。");
                return await Task.Run(() => storage.MigrateAsync(admin, target, moveExisting: true))
                    .ConfigureAwait(true);
            }).ConfigureAwait(true);

            var lines = new List<string>(result.Messages)
            {
                $"已迁移 {result.Moved} 个，保留原位置 {result.Preserved} 个。",
            };
            foreach (var item in result.Items.Where(x => !x.Moved))
            {
                lines.Add($"· {item.Name}：{item.Error}");
            }

            StorageStatusText.Text = string.Join(Environment.NewLine, lines);
            ReposRootBox.Text = result.Target;

            // 概览追加在结果之前，保留逐仓库的失败原因。
            await RefreshStorageStatusAsync(keepExisting: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StorageStatusText.Text = "迁移失败：" + ex.Message;
            MessageBox.Show(ex.Message, "迁移失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>把上次没搬完的仓库继续搬到当前根目录。</summary>
    private async void RetryStorage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var moved = await App.WithScopeAsync(async services =>
                await services.GetRequiredService<RepositoryStorageService>()
                    .RetryPendingAsync().ConfigureAwait(true)).ConfigureAwait(true);
            StorageStatusText.Text = moved == 0
                ? "没有待迁移的仓库。"
                : $"已补搬 {moved} 个仓库到当前存储位置。";
            await RefreshStorageStatusAsync(keepExisting: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StorageStatusText.Text = "继续迁移失败：" + ex.Message;
        }
    }

    /// <summary>把字节数格式化为便于阅读的单位。</summary>
    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? bytes + " B" : $"{size:0.0} {units[unit]}";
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
            var oldApiPort = config.ApiPort;
            var oldSshPort = config.SshPort;
            config.ApiPort = apiPort;
            config.ApiBindAddress = bind;
            config.SshPort = sshPort;
            config.SshUser = sshUser;
            config.GitPath = GitPathBox.Text.Trim();
            config.AllowDeveloperCreateRepository = AllowDeveloperCreateCheck.IsChecked == true;
            await App.Settings.SaveConfigAsync().ConfigureAwait(true);
            var portNote = string.Empty;
            if (apiPort != oldApiPort || sshPort != oldSshPort)
            {
                try
                {
                    await App.WithScopeAsync(async services =>
                        await services.GetRequiredService<SshConfigService>()
                            .EnsureFirewallAsync().ConfigureAwait(true)).ConfigureAwait(true);
                    portNote = "防火墙规则已按新端口更新。";
                }
                catch (Exception ex)
                {
                    portNote = "防火墙规则更新失败：" + ex.Message;
                }
            }

            StatusText.Text = "配置已保存。API 端口/绑定地址的修改需要重启程序生效。"
                              + (sshPort != oldSshPort
                                  ? "SSH 端口已改变，请点击“应用 SSH 配置”写入 sshd 并重启服务。"
                                  : string.Empty)
                              + (portNote.Length > 0 ? " " + portNote : string.Empty);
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
            var result = await GitHubUpdateService.CheckAsync(UpdateTarget.Server);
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
