using System.Windows;
using LanGit.Shared;
using LanGit.Studio.Services;
using LanGit.Studio.Views;

namespace LanGit.Studio;

/// <summary>
/// 主窗口壳。负责登录态切换与 DPAPI 会话持久化。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>创建主窗口。</summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>加载后尝试恢复会话，失败则显示登录页。</summary>
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var session = App.ConfigService.LoadSession();
        if (session is not null)
        {
            var api = new ApiClient(session.ServerUrl) { Token = session.Token };
            try
            {
                var user = await api.GetMeAsync();
                var system = await api.GetSystemInfoAsync();
                await TryEnsureKeyAsync(api);
                ShowWorkspace(new LoginContext(api, user, system));
                return;
            }
            catch (ApiClientException ex) when (ex.StatusCode is 401 or 403)
            {
                api.Dispose();
                App.ConfigService.ClearSession();
            }
            catch
            {
                api.Dispose();
                ShowLogin("无法自动恢复会话，请重新登录。");
                return;
            }
        }

        ShowLogin(null);
    }

    /// <summary>显示登录页。</summary>
    private void ShowLogin(string? message)
    {
        var view = new LoginView(App.ConfigService, message);
        view.LoggedIn += (_, context) =>
        {
            PersistSession(context);
            ShowWorkspace(context);
        };
        RootHost.Content = view;
    }

    /// <summary>显示工作区。</summary>
    private void ShowWorkspace(LoginContext context)
    {
        var view = new WorkspaceView(context, App.ConfigService);
        view.LogoutRequested += (_, _) =>
        {
            context.Api.Dispose();
            App.ConfigService.ClearSession();
            ShowLogin("已退出登录。");
        };
        RootHost.Content = view;
    }

    /// <summary>保存服务器、用户名与加密 Token。</summary>
    private static void PersistSession(LoginContext context)
    {
        var config = App.ConfigService.Config;
        config.ServerUrl = context.Api.ServerUrl;
        config.UserName = context.User.UserName;
        App.ConfigService.Save();
        App.ConfigService.SaveSession(new SessionData
        {
            ServerUrl = context.Api.ServerUrl,
            UserName = context.User.UserName,
            Token = context.Api.Token ?? string.Empty,
        });
    }

    /// <summary>恢复会话后尽力确保公钥可用，失败不阻塞进入工作区。</summary>
    private static async Task TryEnsureKeyAsync(ApiClient api)
    {
        try
        {
            var config = App.ConfigService.Config;
            SshKeyManager.EnsureKeyPair(config.SshPrivateKeyPath, config.SshPublicKeyPath);
            await SshKeyManager.EnsureUploadedAsync(
                api,
                config.SshPublicKeyPath,
                Environment.MachineName);
        }
        catch
        {
            // 密钥问题会在克隆/推送时给出明确错误，此处不打断会话恢复。
        }
    }
}

/// <summary>登录成功后的运行上下文。</summary>
public sealed record LoginContext(ApiClient Api, UserDto User, SystemInfoDto System);
