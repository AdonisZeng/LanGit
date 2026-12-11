using System.Windows;
using System.Windows.Threading;
using LanGit.Core.Paths;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Server.Views;
using LanGit.Shared.Diagnostics;
using LanGit.Ui.Theming;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WinForms = System.Windows.Forms;

namespace LanGit.Server;

/// <summary>
/// 服务端应用入口。负责加载配置、初始化数据库、托管 Kestrel、托盘与主窗口。
/// 管理界面直接调用服务层，不经过 HTTP。
/// </summary>
public partial class App : System.Windows.Application
{
    private WebApplication? _api;
    private WinForms.NotifyIcon? _tray;
    private DispatcherTimer? _statusTimer;

    /// <summary>全局配置与凭据入口。</summary>
    public static SettingsService Settings { get; private set; } = null!;

    /// <summary>进程内 DI 容器，由 Kestrel 宿主提供。</summary>
    public static IServiceProvider? Services { get; private set; }

    /// <summary>API 当前是否处于运行状态。</summary>
    public static bool IsApiRunning { get; private set; }

    /// <summary>是否正在真正退出；关闭主窗口只隐藏到托盘。</summary>
    public static bool IsExiting { get; private set; }

    /// <summary>启动流程。</summary>
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 日志必须在任何服务之前就绪：exe 同级 logs 下每次启动新建一个 .txt，
        // 并清理超过保留期的历史文件。这样启动早期异常也有据可查。
        AppLog.Initialize("server");
        AppLog.Info("Server 启动流程开始。");
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            var paths = new LanPaths();
            Settings = new SettingsService(paths);
            await Settings.LoadAsync().ConfigureAwait(true);
            paths.EnsureDirectories();

            // 主题必须在任何窗口创建前应用，避免首帧闪一下默认配色。
            ThemeManager.Apply(Settings.Config.Theme);
            AppLog.Info("配置已加载：API " + Settings.Config.ApiBindAddress + ":" + Settings.Config.ApiPort
                        + "，SSH 端口 " + Settings.Config.SshPort + "，SSH 账户 " + Settings.Config.SshUser + "。");

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(paths.DbPath))
                .Options;
            await using (var db = new AppDbContext(options))
            {
                await DbInitializer.EnsureDatabaseAsync(db).ConfigureAwait(true);
                await DbInitializer.ResetInterruptedMaintenanceAsync(db).ConfigureAwait(true);
            }

            if (!Settings.IsConfigured)
            {
                var wizard = new FirstRunWindow(Settings);
                if (wizard.ShowDialog() != true)
                {
                    Shutdown();
                    return;
                }
            }

            try
            {
                _api = ApiHost.Build(Settings);
                Services = _api.Services;
                await _api.StartAsync().ConfigureAwait(true);
                IsApiRunning = true;
                Settings.Logger.Info("REST API 已启动。");
                AppLog.Info("REST API 已启动。");
            }
            catch (Exception ex)
            {
                Settings.Logger.Error("启动 REST API 失败：" + ex);
                AppLog.Error("启动 REST API 失败。", ex);
                MessageBox.Show(
                    "REST API 启动失败：" + ex.Message
                    + "\n可在“设置”页修改端口后重启程序。",
                    "LanGit",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                if (Services is null)
                {
                    Shutdown();
                    return;
                }
            }

            SetupTray();
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            AppLog.Info("主窗口已显示，日志文件：" + AppLog.CurrentFile);

            if (!string.IsNullOrWhiteSpace(Settings.SecurityNotice))
            {
                MessageBox.Show(Settings.SecurityNotice, "凭据已重置", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("LanGit 启动失败。", ex);
            MessageBox.Show(
                "LanGit 启动失败：" + ex.Message,
                "LanGit",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 创建一个 DI 作用域执行数据库相关操作。WPF 页面不能直接持有 scoped 服务。
    /// </summary>
    public static async Task WithScopeAsync(Func<IServiceProvider, Task> action)
    {
        if (Services is null)
        {
            throw new InvalidOperationException("服务尚未初始化。");
        }

        using var scope = Services.CreateScope();
        await action(scope.ServiceProvider).ConfigureAwait(true);
    }

    /// <summary>带返回值的 scope 访问。</summary>
    public static async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        if (Services is null)
        {
            throw new InvalidOperationException("服务尚未初始化。");
        }

        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider).ConfigureAwait(true);
    }

    /// <summary>启动或停止 API。停止后 SSH 推送仍由 sshd + Agent 独立工作。</summary>
    public static async Task ToggleApiAsync()
    {
        var app = (App)Current;
        if (IsApiRunning)
        {
            await app.StopApiAsync().ConfigureAwait(true);
            return;
        }

        try
        {
            if (app._api is null)
            {
                app._api = ApiHost.Build(Settings);
                Services = app._api.Services;
            }

            await app._api.StartAsync().ConfigureAwait(true);
            IsApiRunning = true;
            Settings.Logger.Info("REST API 已启动。");
        }
        catch (Exception ex)
        {
            Settings.Logger.Error("启动 REST API 失败：" + ex);
            AppLog.Error("启动 REST API 失败。", ex);
            MessageBox.Show("启动 API 失败：" + ex.Message, "LanGit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>请求退出应用。</summary>
    public static void RequestExit()
    {
        IsExiting = true;
        ((App)Current).Shutdown();
    }

    /// <summary>停止并释放 API。</summary>
    private async Task StopApiAsync()
    {
        if (_api is null)
        {
            IsApiRunning = false;
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _api.StopAsync(timeout.Token).ConfigureAwait(true);
            await _api.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Settings.Logger.Warn("停止 REST API 时出错：" + ex.Message);
        }
        finally
        {
            _api = null;
            IsApiRunning = false;
        }
    }

    /// <summary>创建托盘图标与菜单。</summary>
    private void SetupTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "LanGit 服务器",
            Visible = true,
        };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开主界面", null, (_, _) => ShowMainWindow());
        menu.Items.Add("启动/停止 API", null, async (_, _) =>
        {
            await ToggleApiAsync();
            ShowMainWindow();
        });
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => RequestExit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowMainWindow();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statusTimer.Tick += (_, _) => (MainWindow as MainWindow)?.RefreshApiStatus();
        _statusTimer.Start();
    }

    /// <summary>
    /// 从嵌入资源加载托盘图标；资源缺失时退回系统默认图标，保证托盘仍可用。
    /// </summary>
    private static System.Drawing.Icon LoadTrayIcon()
    {
        // 使用 pack URI 读取 Resource 项，交由系统按 DPI 从多尺寸中选择，
        // 避免直接从 exe 提取固定 32x32 后在 125%/150% 缩放下发虚。
        var resource = GetResourceStream(new Uri("pack://application:,,,/Assets/LanGit.ico"));
        if (resource?.Stream is null)
        {
            return System.Drawing.SystemIcons.Application;
        }

        // Icon 内部持有该流并延迟解码，因此这里不能释放，也不能用 using 包裹。
        return new System.Drawing.Icon(resource.Stream);
    }

    /// <summary>显示并激活主窗口。</summary>
    private void ShowMainWindow()
    {
        if (MainWindow is null)
        {
            return;
        }

        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized)
        {
            MainWindow.WindowState = WindowState.Normal;
        }

        MainWindow.Activate();
    }

    /// <summary>UI 线程未处理异常：写日志并提示，不直接崩溃。</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Settings.Logger.Error("UI 未处理异常：" + e.Exception);
            AppLog.Error("UI 未处理异常。", e.Exception);
        }
        catch
        {
            // 日志失败时仍然提示用户。
        }

        MessageBox.Show(
            "发生未处理异常：" + e.Exception.Message + "\n详情已写入日志。",
            "LanGit",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>退出时释放托盘与 API。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        _statusTimer?.Stop();
        _tray?.Dispose();
        try
        {
            if (_api is not null)
            {
                Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _api.StopAsync(timeout.Token).ConfigureAwait(false);
                    await _api.DisposeAsync().ConfigureAwait(false);
                }).Wait(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // 退出阶段不再处理异常。
        }

        AppLog.Info("Server 正在退出。");
        base.OnExit(e);
    }

    /// <summary>非托管域未处理异常：只能记录，进程随后终止。</summary>
    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        AppLog.Error(
            "进程级未处理异常（即将终止=" + e.IsTerminating + "）。",
            e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
    }

    /// <summary>未观察到的 Task 异常：记录但不再抛出。</summary>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("未观察到的 Task 异常。", e.Exception);
        e.SetObserved();
    }
}
