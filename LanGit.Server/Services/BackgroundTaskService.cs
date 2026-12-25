using LanGit.Core.Constants;
using LanGit.Core.Paths;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Server.Infrastructure;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LanGit.Server.Services;

/// <summary>
/// 后台任务：审计 spool 补录、统计刷新、hooks 巡检与日常清理。
/// 所有任务独立捕获异常，任何失败都不得让后台循环退出。
/// </summary>
public sealed class BackgroundTaskService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SettingsService _settings;
    private readonly FileLogger _logger;

    /// <summary>创建后台任务服务。</summary>
    public BackgroundTaskService(
        IServiceScopeFactory scopeFactory,
        SettingsService settings,
        FileLogger logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>后台循环。启动时先补录与巡检，之后每分钟扫描 spool。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunStartupTasksAsync(stoppingToken).ConfigureAwait(false);
        // 删除重试放到独立循环，避免等待仓库独占锁阻塞审计补录与 hooks 巡检。
        await Task.WhenAll(
            RunMainLoopAsync(stoppingToken),
            RunDeletionRetryLoopAsync(stoppingToken))
            .ConfigureAwait(false);
    }

    /// <summary>主后台循环：spool 补录、hooks 巡检、统计刷新与日志/回收站清理。</summary>
    private async Task RunMainLoopAsync(CancellationToken stoppingToken)
    {
        var lastStats = DateTime.UtcNow;
        var lastHooks = DateTime.UtcNow;
        var lastCleanupDate = DateTime.Today;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(LanGitConstants.AuditSpoolScanSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var imported = await DbInitializer.IngestSpoolAsync(
                        db,
                        _settings.Paths.SpoolDir,
                        _settings.Paths.DbPath,
                        _logger.Warn,
                        stoppingToken)
                    .ConfigureAwait(false);
                if (imported > 0)
                {
                    _logger.Info($"从 spool 补录 {imported} 条审计。");
                }

                if ((DateTime.UtcNow - lastHooks).TotalMinutes >= 10)
                {
                    lastHooks = DateTime.UtcNow;
                    var repositoryService = scope.ServiceProvider.GetRequiredService<RepositoryService>();
                    var hooks = scope.ServiceProvider.GetRequiredService<HookService>();
                    foreach (var id in await repositoryService.GetAllIdsAsync(stoppingToken).ConfigureAwait(false))
                    {
                        await hooks.EnsureAsync(id, stoppingToken).ConfigureAwait(false);
                    }
                }

                if ((DateTime.UtcNow - lastStats).TotalMinutes >= LanGitConstants.StatsRefreshMinutes)
                {
                    lastStats = DateTime.UtcNow;
                    var repositoryService = scope.ServiceProvider.GetRequiredService<RepositoryService>();
                    await repositoryService.RefreshStatsAsync(cancellationToken: stoppingToken)
                        .ConfigureAwait(false);
                }

                if (DateTime.Today != lastCleanupDate)
                {
                    lastCleanupDate = DateTime.Today;
                    _logger.CleanupOldLogs(LanGitConstants.LogRetentionDays);
                    CleanupTrash();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error("后台任务失败：" + ex);
            }
        }
    }

    /// <summary>独立的待删除仓库重试循环，每分钟探测一次，不与主循环争用锁等待时间。</summary>
    private async Task RunDeletionRetryLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RetryPendingDeletionsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error("待删除仓库重试任务失败：" + ex);
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>启动期补录 spool 并修复 hooks，避免管理界面尚未打开时长时间不一致。</summary>
    private async Task RunStartupTasksAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await DbInitializer.IngestSpoolAsync(
                    db,
                    _settings.Paths.SpoolDir,
                    _settings.Paths.DbPath,
                    _logger.Warn,
                    stoppingToken)
                .ConfigureAwait(false);

            // 仓库存储迁移可能在上次退出时被打断：先按名字把错位的 DiskPath 修回来，
            // 再把没搬完的仓库搬到当前根目录。任何失败都只记日志，不阻断服务启动。
            var storage = scope.ServiceProvider.GetRequiredService<RepositoryStorageService>();
            var repaired = await storage.RepairMissingPathsAsync(stoppingToken).ConfigureAwait(false);
            if (repaired > 0)
            {
                _logger.Warn($"已按同名目录修复 {repaired} 个仓库的落盘路径。");
            }

            var moved = await storage.RetryPendingAsync(stoppingToken).ConfigureAwait(false);
            if (moved > 0)
            {
                _logger.Info($"启动时补搬 {moved} 个仓库到当前存储位置。");
            }

            var repositoryService = scope.ServiceProvider.GetRequiredService<RepositoryService>();
            var hooks = scope.ServiceProvider.GetRequiredService<HookService>();
            foreach (var id in await repositoryService.GetAllIdsAsync(stoppingToken).ConfigureAwait(false))
            {
                await hooks.EnsureAsync(id, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("启动后台任务失败：" + ex);
        }
    }

    /// <summary>重试所有停在 Deleting 状态的仓库删除；每个仓库使用独立作用域。</summary>
    private async Task RetryPendingDeletionsAsync(CancellationToken stoppingToken)
    {
        List<int> ids;
        User? admin;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repositories = scope.ServiceProvider.GetRequiredService<RepositoryService>();
            ids = await repositories.GetPendingDeletionIdsAsync(stoppingToken).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return;
            }

            admin = await scope.ServiceProvider.GetRequiredService<UserService>()
                .FindFirstEnabledAdminAsync(stoppingToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("查询待删除仓库失败：" + ex.Message);
            return;
        }

        if (admin is null)
        {
            _logger.Warn("存在待删除仓库，但没有启用的管理员可用于记录审计，稍后重试。");
            return;
        }

        foreach (var id in ids)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var repositories = scope.ServiceProvider.GetRequiredService<RepositoryService>();
                await repositories.DeleteAsync(
                        admin,
                        id,
                        stoppingToken,
                        TimeSpan.FromMilliseconds(500))
                    .ConfigureAwait(false);
                _logger.Info($"已重试完成仓库删除：{id}。");
            }
            catch (ApiException ex) when (ex.Code == ApiErrorCodes.RepoDeleting)
            {
                _logger.Info($"仓库 {id} 仍有进行中的 Git 会话，稍后重试删除。");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn($"重试删除仓库 {id} 失败：{ex.Message}");
            }
        }
    }

    /// <summary>删除回收目录中超过保留期的仓库。</summary>
    private void CleanupTrash()
    {
        try
        {
            var trash = _settings.Paths.TrashDir;
            if (!Directory.Exists(trash))
            {
                return;
            }

            var threshold = DateTime.Now.AddDays(-LanGitConstants.TrashRetentionDays);
            foreach (var directory in Directory.EnumerateDirectories(trash))
            {
                if (Directory.GetLastWriteTime(directory) < threshold)
                {
                    Directory.Delete(directory, recursive: true);
                    _logger.Info("已清理回收目录：" + directory);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("清理回收目录失败：" + ex.Message);
        }
    }
}
