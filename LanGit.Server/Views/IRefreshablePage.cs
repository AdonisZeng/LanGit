namespace LanGit.Server.Views;

/// <summary>
/// 可刷新页面契约。主窗口在每次导航时调用，页面自行决定加载哪些数据。
/// </summary>
public interface IRefreshablePage
{
    /// <summary>异步刷新页面数据。</summary>
    Task RefreshAsync();
}
