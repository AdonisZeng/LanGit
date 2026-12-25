using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LanGit.Shared.Diagnostics;
using LanGit.Shared.Updates;
using LanGit.Studio.Services;

namespace LanGit.Studio.Views;

/// <summary>
/// 登录页。登录成功后强制改密（如需）、准备 SSH 密钥并抛出登录上下文。
/// </summary>
public partial class LoginView : UserControl
{
    private readonly StudioConfigService _configService;

    /// <summary>创建登录页。</summary>
    public LoginView(StudioConfigService configService, string? message)
    {
        _configService = configService;
        InitializeComponent();
        ServerBox.Text = configService.Config.ServerUrl;
        UserNameBox.Text = configService.Config.UserName;
        if (!string.IsNullOrWhiteSpace(message))
        {
            ShowError(message);
        }
    }

    /// <summary>登录成功事件。</summary>
    public event EventHandler<LoginContext>? LoggedIn;

    /// <summary>显示错误提示条。</summary>
    private void ShowError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            MessageText.Text = string.Empty;
            return;
        }

        MessageText.Text = text;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    /// <summary>在密码框回车直接登录。</summary>
    private void Password_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Login_Click(sender, e);
        }
    }

    /// <summary>执行登录流程。</summary>
    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        ApiClient? api = null;
        LoginButton.IsEnabled = false;
        try
        {
            var address = ServerBox.Text.Trim();
            var userName = UserNameBox.Text.Trim();
            var password = PasswordBox.Password;
            if (address.Length == 0 || userName.Length == 0 || password.Length == 0)
            {
                ShowError("请填写服务器地址、用户名与密码。");
                return;
            }

            AppLog.Info("尝试登录：服务器 " + address + "，用户 " + userName + "。");
            api = new ApiClient(address);
            var response = await api.LoginAsync(userName, password);
            AppLog.Info("登录成功：用户 " + response.User.UserName + "，角色 " + response.User.Role + "。");

            if (response.User.MustChangePassword)
            {
                var dialog = new ChangePasswordWindow(api, forced: true)
                {
                    Owner = Window.GetWindow(this),
                };
                if (dialog.ShowDialog() != true || dialog.Response is null)
                {
                    api.Dispose();
                    return;
                }

                response = dialog.Response;
            }

            if (GitCli.ResolveGit(_configService.Config.GitPath) is null)
            {
                MessageBox.Show(
                    "未找到 git.exe（客户端安装包应内置 MinGit）。"
                    + "\n克隆、拉取与推送会失败，请重新安装客户端或在“设置”中指定 git.exe 路径。",
                    "缺少 Git 运行环境",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            try
            {
                var config = _configService.Config;
                SshKeyManager.EnsureKeyPair(config.SshPrivateKeyPath, config.SshPublicKeyPath);
                await SshKeyManager.EnsureUploadedAsync(
                    api,
                    config.SshPublicKeyPath,
                    Environment.MachineName);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "登录成功，但 SSH 密钥准备失败：" + ex.Message
                    + "\n后续克隆或推送可能失败，请在设置中检查密钥路径。",
                    "SSH 密钥",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            _configService.Config.ServerUrl = api.ServerUrl;
            _configService.Config.UserName = response.User.UserName;
            _configService.Save();

            if (!response.System.SshConfigured)
            {
                // SSH 通道未就绪时 REST 功能正常，但克隆/推送一定失败，必须当场提示而不是等用户踩坑。
                AppLog.Warn("服务端 SSH 配置未就绪：克隆与推送会失败。");
                MessageBox.Show(
                    "登录成功，但服务端 SSH 配置未就绪（本地账户或 sshd 配置有失败项）。"
                    + "\nREST 功能可用，克隆与推送会失败；请联系管理员在服务器“设置”页重新应用 SSH 配置。",
                    "SSH 通道未就绪",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            var context = new LoginContext(api, response.User, response.System);
            api = null; // 所有权移交给主窗口。
            LoggedIn?.Invoke(this, context);
        }
        catch (ApiClientException ex)
        {
            AppLog.Warn("登录失败（HTTP " + ex.StatusCode + "，" + ex.Code + "）：" + ex.Message);
            ShowError(ex.Message.Contains("版本过低", StringComparison.Ordinal)
                ? ex.Message + " 请打开 " + UpdateConstants.ReleasesPageUrl + " 手动下载最新版。"
                : ex.Message);
        }
        catch (UriFormatException)
        {
            AppLog.Warn("登录失败：服务器地址格式不正确。");
            ShowError("服务器地址格式不正确。");
        }
        catch (Exception ex)
        {
            AppLog.Error("登录失败。", ex);
            ShowError("登录失败：" + ex.Message);
        }
        finally
        {
            api?.Dispose();
            LoginButton.IsEnabled = true;
        }
    }

    /// <summary>在登录页直接检查 GitHub Release，避免登录后才发现版本落后。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        try
        {
            var result = await GitHubUpdateService.CheckAsync(UpdateTarget.Client);
            ShowError(result.IsUpdateAvailable
                ? $"发现新版本 {result.LatestVersion}（当前 {result.CurrentVersion}）。"
                  + $"请从 {result.ReleasePageUrl} 下载客户端安装包。"
                : $"当前已是最新版本（{result.CurrentVersion}）。");
        }
        catch (Exception ex)
        {
            ShowError("检查更新失败：" + ex.Message);
        }
    }
}
