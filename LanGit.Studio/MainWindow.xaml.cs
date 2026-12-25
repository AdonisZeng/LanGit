using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LanGit.Shared;
using LanGit.Shared.Diagnostics;
using LanGit.Shared.Updates;
using LanGit.Studio.Services;
using LanGit.Studio.Views;

namespace LanGit.Studio;

/// <summary>
/// 主窗口壳。负责登录态切换、DPAPI 会话持久化与深色标题栏。
/// </summary>
public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    /// <summary>创建主窗口。</summary>
    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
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
                if (SemanticVersion.TryParse(system.MinClientVersion, out var minimum)
                    && AppVersion.Parsed < minimum)
                {
                    api.Dispose();
                    App.ConfigService.ClearSession();
                    ShowLogin($"当前客户端版本 {AppVersion.Current} 低于服务器要求的 {system.MinClientVersion}，"
                              + $"请打开 {UpdateConstants.ReleasesPageUrl} 下载最新客户端。");
                    return;
                }

                // 自动恢复时顺手续期，避免 12 小时硬过期；旧版服务端没有 refresh 接口时忽略。
                try
                {
                    var refreshed = await api.RefreshAsync();
                    user = refreshed.User;
                    system = refreshed.System;
                    App.ConfigService.SaveSession(new SessionData
                    {
                        ServerUrl = api.ServerUrl,
                        UserName = user.UserName,
                        Token = api.Token ?? string.Empty,
                    });
                }
                catch (ApiClientException ex) when (ex.StatusCode == 404)
                {
                    AppLog.Debug("服务端未提供会话续期接口，沿用当前会话。");
                }

                await TryEnsureKeyAsync(api);
                ShowWorkspace(new LoginContext(api, user, system));
                return;
            }
            catch (ApiClientException ex) when (ex.Code == ApiErrorCodes.ClientVersionTooLow)
            {
                AppLog.Warn("客户端版本过低：" + ex.Message);
                api.Dispose();
                App.ConfigService.ClearSession();
                ShowLogin(ex.Message + " 请打开 " + UpdateConstants.ReleasesPageUrl + " 下载最新客户端。");
                return;
            }
            catch (ApiClientException ex) when (ex.StatusCode is 401 or 403)
            {
                AppLog.Info("会话已失效（HTTP " + ex.StatusCode + "），清除本地会话。");
                api.Dispose();
                App.ConfigService.ClearSession();
            }
            catch (Exception ex)
            {
                AppLog.Warn("自动恢复会话失败：" + ex.Message);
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
        catch (Exception ex)
        {
            // 密钥问题会在克隆/推送时给出明确错误，此处不打断会话恢复。
            AppLog.Warn("恢复会话时准备 SSH 密钥失败：" + ex.Message);
        }
    }

    /// <summary>使用 DWM 深色模式让系统标题栏与深色主题一致。</summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var enabled = 1;
            // Windows 10 1903+ 与 Windows 11 均支持；失败时退回系统默认标题栏。
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch (Exception ex)
        {
            AppLog.Debug("设置深色标题栏失败：" + ex.Message);
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr window,
        int attribute,
        ref int value,
        int size);
}

/// <summary>登录成功后的运行上下文。</summary>
public sealed record LoginContext(ApiClient Api, UserDto User, SystemInfoDto System);
