using System.Windows;
using System.Windows.Threading;
using LanGit.Shared.Diagnostics;
using LanGit.Studio.Services;
using LanGit.Ui.Theming;

namespace LanGit.Studio;

/// <summary>
/// Studio 客户端入口。加载本地配置后显示主窗口；会话恢复由主窗口处理。
/// 日志落在 exe 同级的 logs 目录：每次启动一个新 .txt 文件，超过保留期自动清理。
/// </summary>
public partial class App : Application
{
    /// <summary>本地配置服务。</summary>
    public static StudioConfigService ConfigService { get; private set; } = null!;

    /// <summary>启动客户端。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 先初始化日志，保证后续配置加载、登录与 Git 操作的异常都有落盘记录。
        AppLog.Initialize("studio");
        AppLog.Info("Studio 启动流程开始。");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            ConfigService = new StudioConfigService();
            ConfigService.Load();

            // 主题必须在创建任何窗口之前应用，避免首帧闪一下默认配色。
            ThemeManager.Apply(ConfigService.Config.Theme);
            AppLog.Info("客户端配置已加载：服务器 " + Describe(ConfigService.Config.ServerUrl)
                        + "，用户 " + Describe(ConfigService.Config.UserName)
                        + "，主题 " + ThemeManager.Name(ThemeManager.Current) + "。");

            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            AppLog.Info("主窗口已显示，日志文件：" + AppLog.CurrentFile);
        }
        catch (Exception ex)
        {
            AppLog.Error("Studio 启动失败。", ex);
            MessageBox.Show(
                "LanGit 客户端启动失败：" + ex.Message + "\n详情已写入日志：" + AppLog.CurrentFile,
                "LanGit",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>退出时写入结束标记。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("Studio 正在退出，退出码 " + e.ApplicationExitCode + "。");
        base.OnExit(e);
    }

    /// <summary>UI 线程未处理异常：记录并提示，不直接崩溃。</summary>
    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("UI 未处理异常。", e.Exception);
        MessageBox.Show(
            "发生未处理异常：" + e.Exception.Message + "\n详情已写入日志：" + AppLog.CurrentFile,
            "LanGit",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>非托管域未处理异常：只能记录，进程随后终止。</summary>
    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        AppLog.Error(
            "进程级未处理异常（即将终止=" + e.IsTerminating + "）。",
            e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
    }

    /// <summary>未观察到的 Task 异常：记录后标记已观察。</summary>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("未观察到的 Task 异常。", e.Exception);
        e.SetObserved();
    }

    /// <summary>把可能为空的配置项渲染为可读文本。</summary>
    private static string Describe(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "(未设置)" : value;
    }
}
