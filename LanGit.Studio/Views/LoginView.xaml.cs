using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            MessageText.Text = message;
        }
    }

    /// <summary>登录成功事件。</summary>
    public event EventHandler<LoginContext>? LoggedIn;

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
        MessageText.Text = string.Empty;
        ApiClient? api = null;
        LoginButton.IsEnabled = false;
        try
        {
            var address = ServerBox.Text.Trim();
            var userName = UserNameBox.Text.Trim();
            var password = PasswordBox.Password;
            if (address.Length == 0 || userName.Length == 0 || password.Length == 0)
            {
                MessageText.Text = "请填写服务器地址、用户名与密码。";
                return;
            }

            api = new ApiClient(address);
            var response = await api.LoginAsync(userName, password);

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

            var context = new LoginContext(api, response.User, response.System);
            api = null; // 所有权移交给主窗口。
            LoggedIn?.Invoke(this, context);
        }
        catch (ApiClientException ex)
        {
            MessageText.Text = ex.Message.Contains("版本过低", StringComparison.Ordinal)
                ? ex.Message + " 请打开 " + UpdateConstants.ReleasesPageUrl + " 手动下载最新版。"
                : ex.Message;
        }
        catch (UriFormatException)
        {
            MessageText.Text = "服务器地址格式不正确。";
        }
        catch (Exception ex)
        {
            MessageText.Text = "登录失败：" + ex.Message;
        }
        finally
        {
            api?.Dispose();
            LoginButton.IsEnabled = true;
        }
    }
}
