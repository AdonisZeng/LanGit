using System.Security.Principal;
using System.Windows;
using LanGit.Core.Paths;
using LanGit.Server.Data;
using LanGit.Server.Infrastructure;
using LanGit.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Views;

/// <summary>
/// 首次配置向导。环境检查只做诊断，配置动作幂等，可重复执行修复差异。
/// </summary>
public partial class FirstRunWindow : Window
{
    private readonly SettingsService _settings;

    /// <summary>创建向导窗口。</summary>
    public FirstRunWindow(SettingsService settings)
    {
        _settings = settings;
        InitializeComponent();
        ApiPortBox.Text = settings.Config.ApiPort.ToString();
        ApiBindBox.Text = settings.Config.ApiBindPortOrFallback();
        SshPortBox.Text = settings.Config.SshPort.ToString();
        SshUserBox.Text = settings.Config.SshUser;
        GitPathBox.Text = settings.Config.GitPath;
        ApiPortBox.TextChanged += (_, _) => RefreshClientHint();
        ApiBindBox.TextChanged += (_, _) => RefreshClientHint();
        AdminNameBox.TextChanged += (_, _) => RefreshClientHint();
        RefreshClientHint();
    }

    /// <summary>按当前端口与网卡刷新“客户端要怎么连”一栏。</summary>
    private void RefreshClientHint()
    {
        var port = int.TryParse(ApiPortBox.Text.Trim(), out var parsed) ? parsed : _settings.Config.ApiPort;
        var addresses = ClientGuideBuilder.LanAddresses();
        var machine = Environment.MachineName;
        var primary = ClientGuideBuilder.PrimaryAddress(addresses, machine);

        ClientAddressBox.Text = $"{primary}:{port}";
        LanAddressCombo.ItemsSource = addresses.Count == 0
            ? new[] { $"{machine}:{port}（未检测到局域网网卡）" }
            : addresses.Select(x => $"{x}:{port}").ToArray();
        LanAddressCombo.SelectedIndex = 0;

        var adminName = AdminNameBox.Text.Trim();
        ClientUserNameBox.Text = adminName.Length == 0
            ? "（即第 3 步填写的管理员登录名）"
            : adminName + "；密码使用第 3 步填写的密码。";

        ClientAddressBox.Text = ClientGuideBuilder.IsLocalOnly(ApiBindBox.Text)
            ? ClientAddressBox.Text + "（绑定地址只监听本机，别的电脑连不上，请改为 0.0.0.0）"
            : ClientAddressBox.Text;
    }

    /// <summary>执行环境检查并展示结果。</summary>
    private async void CheckEnvironment_Click(object sender, RoutedEventArgs e)
    {
        EnvironmentText.Text = "检查中...";
        var messages = new List<string>();
        messages.Add(IsElevated() ? "管理员权限：通过" : "管理员权限：未提升（必须右键以管理员身份运行）");

        var gitPath = GitLocator.Find(GitPathBox.Text.Trim());
        if (string.IsNullOrWhiteSpace(gitPath))
        {
            messages.Add("Git：未找到（需安装 Git for Windows 2.35.2+）");
        }
        else
        {
            GitPathBox.Text = gitPath;
            messages.Add("Git：" + gitPath + "（" + (GitLocator.GetVersion(gitPath) ?? "版本读取失败") + "）");
        }

        var sshd = await ShellRunner.RunAsync("sc.exe", new[] { "query", "sshd" }, 10000)
            .ConfigureAwait(true);
        messages.Add(sshd.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)
            ? "sshd：正在运行"
            : "sshd：未运行（需安装并启动 OpenSSH Server）");

        var capability = await ShellRunner.RunPowerShellAsync(
                "Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -ExpandProperty State",
                20000)
            .ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(capability.Output))
        {
            messages.Add("OpenSSH Server 能力状态：" + capability.Output);
        }

        EnvironmentText.Text = string.Join(Environment.NewLine, messages);
    }

    /// <summary>保存配置、初始化数据库、创建管理员并按需应用 SSH 配置。</summary>
    private async void Finish_Click(object sender, RoutedEventArgs e)
    {
        FinishButton.IsEnabled = false;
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

            _settings.Config.ApiPort = apiPort;
            _settings.Config.ApiBindAddress = bind;
            _settings.Config.SshPort = sshPort;
            _settings.Config.SshUser = sshUser;
            var gitPath = GitLocator.Find(GitPathBox.Text.Trim());
            _settings.Config.GitPath = gitPath ?? GitPathBox.Text.Trim();
            await _settings.SaveConfigAsync().ConfigureAwait(true);

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(_settings.Paths.DbPath))
                .Options;
            await using var db = new AppDbContext(options);
            await DbInitializer.EnsureDatabaseAsync(db).ConfigureAwait(true);

            var audit = new AuditService(db);
            var users = new UserService(db, _settings, audit);
            var existingUsers = await users.CountAsync().ConfigureAwait(true);
            if (existingUsers == 0)
            {
                var userName = AdminNameBox.Text.Trim();
                var password = AdminPasswordBox.Password;
                if (password != AdminPasswordConfirmBox.Password)
                {
                    throw new InvalidOperationException("两次输入的密码不一致。");
                }

                await users.CreateInitialAdminAsync(
                        userName,
                        AdminDisplayBox.Text.Trim(),
                        AdminEmailBox.Text.Trim(),
                        password)
                    .ConfigureAwait(true);
                StatusText.Text = "管理员账号已创建。";
                ClientUserNameBox.Text = userName + "；密码使用第 3 步填写的密码。";
            }
            else
            {
                StatusText.Text = "数据库已有用户，跳过管理员创建。";
            }

            _settings.Config.Configured = true;
            await _settings.SaveConfigAsync().ConfigureAwait(true);

            var primary = ClientGuideBuilder.PrimaryAddress(
                ClientGuideBuilder.LanAddresses(),
                Environment.MachineName);
            var summary = new List<string>
            {
                "基础配置已保存。",
                "客户端登录页填写：服务器地址 " + primary + ":" + apiPort
                + "，用户名 " + AdminNameBox.Text.Trim() + "，密码为刚才设置的密码。",
                "克隆地址示例：ssh://" + _settings.Config.SshUser + "@" + primary + ":"
                + _settings.Config.SshPort + "/<仓库名>.git",
                "完成向导后可在服务器主界面“客户端接入”页查看完整检查清单，并复制可直接转发的说明。",
            };
            if (ApplySshCheckBox.IsChecked == true)
            {
                StatusText.Text = "正在应用 SSH 配置，请稍候...";
                var keys = new SshKeyService(db, _settings, audit);
                var sshConfig = new SshConfigService(_settings, keys);
                var result = await sshConfig.ApplyAsync().ConfigureAwait(true);
                summary.AddRange(result.Messages);
                summary.Add(result.Success ? "SSH 配置全部成功。" : "SSH 配置存在失败项，可在“设置”页重新应用。");
            }

            MessageBox.Show(
                string.Join(Environment.NewLine, summary),
                "首次配置完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _settings.Logger.Error("首次配置失败：" + ex);
            StatusText.Text = "配置失败：" + ex.Message;
            MessageBox.Show(ex.Message, "配置失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            FinishButton.IsEnabled = true;
        }
    }

    /// <summary>取消向导，应用随后退出。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>检查当前进程是否具有管理员权限。</summary>
    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>配置显示的兼容扩展，避免界面直接处理空绑定地址。</summary>
internal static class ServerConfigUiExtensions
{
    /// <summary>返回绑定地址；为空时给默认值。</summary>
    public static string ApiBindPortOrFallback(this LanServerConfig config)
    {
        return string.IsNullOrWhiteSpace(config.ApiBindAddress) ? "0.0.0.0" : config.ApiBindAddress;
    }
}
