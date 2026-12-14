using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 系统健康与运行状态检查，供仪表盘与 /api/system/health 共用。
/// </summary>
public sealed class SystemService
{
    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly HookService _hooks;
    private readonly SshConfigService _sshConfig;

    /// <summary>创建系统服务。</summary>
    public SystemService(
        AppDbContext db,
        SettingsService settings,
        HookService hooks,
        SshConfigService sshConfig)
    {
        _db = db;
        _settings = settings;
        _hooks = hooks;
        _sshConfig = sshConfig;
    }

    /// <summary>执行一次健康检查。</summary>
    public async Task<HealthDto> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var databaseWritable = true;
        try
        {
            await _db.Database.ExecuteSqlRawAsync("PRAGMA quick_check;", cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            databaseWritable = false;
        }

        var agentPresent = Infrastructure.AgentLocator.FindExecutable() is not null;

        var hooksComplete = true;
        try
        {
            var ids = await _db.Repositories
                .AsNoTracking()
                .Select(x => x.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            hooksComplete = ids.All(_hooks.Verify);
        }
        catch
        {
            hooksComplete = false;
        }

        var (sshdRunning, sshDetail) = await _sshConfig.GetSshdStatusAsync(cancellationToken)
            .ConfigureAwait(false);
        var sshAccountPresent = await _sshConfig.IsLocalUserPresentAsync(
                _settings.Config.SshUser,
                cancellationToken)
            .ConfigureAwait(false);
        var (sshKeysReady, sshKeysDetail) = sshAccountPresent
            ? _sshConfig.CheckSshKeyReadiness(_settings.Config.SshUser)
            : (false, string.Empty);

        // 磁盘余量按仓库实际落盘位置统计：仓库根目录可能已被迁移到其他磁盘，
        // 只看 %ProgramData% 所在卷会给出误导性的结论。
        long freeBytes = 0;
        try
        {
            var root = Path.GetPathRoot(_settings.Paths.ReposDir);
            if (!string.IsNullOrWhiteSpace(root))
            {
                freeBytes = new DriveInfo(root).AvailableFreeSpace;
            }
        }
        catch
        {
            // 磁盘信息不可用时保持 0，界面会显示未知。
        }

        var details = new List<string>();
        if (!databaseWritable)
        {
            details.Add("数据库不可写");
        }

        if (!agentPresent)
        {
            details.Add("未找到 LanGit.Agent.exe");
        }

        if (!hooksComplete)
        {
            details.Add("存在缺失的 hooks");
        }

        details.Add(sshDetail);
        if (sshdRunning && !sshAccountPresent)
        {
            details.Add($"SSH 账户 {_settings.Config.SshUser} 不存在，客户端无法克隆或推送");
        }

        if (sshdRunning && sshAccountPresent && !sshKeysReady)
        {
            details.Add(sshKeysDetail);
        }

        return new HealthDto(
            databaseWritable,
            agentPresent,
            hooksComplete,
            sshdRunning,
            freeBytes,
            string.Join("；", details),
            sshAccountPresent,
            sshKeysReady);
    }
}
