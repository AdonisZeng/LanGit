using System.Windows;
using LanGit.Studio.Services;

namespace LanGit.Studio;

/// <summary>
/// Studio 客户端入口。加载本地配置后显示主窗口；会话恢复由主窗口处理。
/// </summary>
public partial class App : Application
{
    /// <summary>本地配置服务。</summary>
    public static StudioConfigService ConfigService { get; private set; } = null!;

    /// <summary>启动客户端。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ConfigService = new StudioConfigService();
        ConfigService.Load();

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
