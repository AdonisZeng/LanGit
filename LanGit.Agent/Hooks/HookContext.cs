using System.Globalization;
using LanGit.Agent.Infrastructure;
using LanGit.Core.Constants;
using LanGit.Core.Data;
using LanGit.Core.Paths;
using LanGit.Shared;

namespace LanGit.Agent.Hooks;

/// <summary>
/// hooks 的公共身份上下文。pre-receive 用它重新查库，
/// 确认环境变量线索对应的用户、公钥、仓库与权限仍然有效。
/// </summary>
internal sealed class HookContext
{
    /// <summary>Agent 配置。</summary>
    public required AgentConfig Config { get; init; }

    /// <summary>轻量数据库访问器。</summary>
    public required LanDatabase Database { get; init; }

    /// <summary>目标仓库。</summary>
    public required RepositoryRow Repository { get; init; }

    /// <summary>当前用户；本机维护时为空。</summary>
    public UserRow? User { get; init; }

    /// <summary>本次使用的公钥主键。</summary>
    public int? KeyId { get; init; }

    /// <summary>成员级别；Admin 或系统维护时可能为空。</summary>
    public string? Access { get; init; }

    /// <summary>客户端地址。</summary>
    public string? ClientIp { get; init; }

    /// <summary>是否为本机管理员维护（无 LAN_GIT_USER_ID 但持有提升令牌）。</summary>
    public bool IsSystem { get; init; }

    /// <summary>
    /// 从环境变量与数据库重建身份上下文。失败时返回错误文本。
    /// </summary>
    public static async Task<(HookContext? Context, string? Error)> ResolveAsync(AgentConfig config)
    {
        var db = new LanDatabase(config.DbPath);
        var clientIp = Environment.GetEnvironmentVariable(LanEnv.Client);

        RepositoryRow? repository;
        try
        {
            repository = await ResolveRepositoryAsync(config, db).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AgentLog.Error("hooks 查询仓库失败：" + ex.Message);
            return (null, "服务器数据库不可用，推送已被拒绝。");
        }

        if (repository is null)
        {
            return (null, "无法识别目标仓库，推送已被拒绝。");
        }

        if (!string.Equals(repository.State, nameof(RepositoryState.Active), StringComparison.OrdinalIgnoreCase))
        {
            return (null, repository.State == nameof(RepositoryState.Deleting)
                ? "仓库正在删除，推送已被拒绝。"
                : "仓库维护中，推送已被拒绝。");
        }

        var userIdText = Environment.GetEnvironmentVariable(LanEnv.UserId);
        if (string.IsNullOrWhiteSpace(userIdText))
        {
            // 没有身份线索时，只有本机提升进程可视为维护操作。
            if (!IsElevated())
            {
                return (null, "缺少身份信息，推送已被拒绝。");
            }

            return (new HookContext
            {
                Config = config,
                Database = db,
                Repository = repository,
                ClientIp = clientIp,
                IsSystem = true,
            }, null);
        }

        if (!int.TryParse(userIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
        {
            return (null, "身份信息不合法，推送已被拒绝。");
        }

        var keyIdText = Environment.GetEnvironmentVariable(LanEnv.KeyId);
        if (!int.TryParse(keyIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keyId))
        {
            return (null, "缺少公钥信息，推送已被拒绝。");
        }

        try
        {
            var user = await db.FindUserAsync(userId).ConfigureAwait(false);
            if (user is null || !user.IsEnabled)
            {
                return (null, "账号不存在或已停用，推送已被拒绝。");
            }

            var key = await db.FindKeyWithUserAsync(keyId).ConfigureAwait(false);
            if (key is null || key.UserId != userId || !key.KeyActive || key.RevokedAt is not null)
            {
                return (null, "公钥无效或已被吊销，推送已被拒绝。");
            }

            var access = await db.FindMemberAccessAsync(repository.Id, userId).ConfigureAwait(false);
            return (new HookContext
            {
                Config = config,
                Database = db,
                Repository = repository,
                User = user,
                KeyId = keyId,
                Access = access,
                ClientIp = clientIp,
            }, null);
        }
        catch (Exception ex)
        {
            AgentLog.Error("hooks 身份重查失败：" + ex);
            return (null, "服务器数据库不可用，推送已被拒绝。");
        }
    }

    /// <summary>
    /// 优先使用 LAN_GIT_REPO_ID，其次使用 GIT_DIR 定位仓库。
    /// GIT_DIR 必须位于配置的仓库根目录下，防止伪造路径。
    /// </summary>
    private static async Task<RepositoryRow?> ResolveRepositoryAsync(AgentConfig config, LanDatabase db)
    {
        var repoIdText = Environment.GetEnvironmentVariable(LanEnv.RepoId);
        if (int.TryParse(repoIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var repoId))
        {
            var byId = await db.FindRepositoryByIdAsync(repoId).ConfigureAwait(false);
            if (byId is not null)
            {
                return byId;
            }
        }

        var gitDir = Environment.GetEnvironmentVariable("GIT_DIR");
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return null;
        }

        var fullGitDir = Path.GetFullPath(gitDir);
        // 仓库存储位置可迁移，旧位置与新位置可能同时存在仓库，必须按根目录集合校验。
        if (!RepoName.IsUnderAnyRoot(config.GetRepoRoots(), fullGitDir))
        {
            AgentLog.Warn($"GIT_DIR 越界：{fullGitDir}");
            return null;
        }

        var byPath = await db.FindRepositoryByDiskPathAsync(fullGitDir).ConfigureAwait(false);
        if (byPath is not null)
        {
            return byPath;
        }

        var name = Path.GetFileNameWithoutExtension(fullGitDir);
        return RepoName.TryNormalize(name, out var normalized, out _)
            ? await db.FindRepositoryByNameAsync(normalized).ConfigureAwait(false)
            : null;
    }

    /// <summary>判断当前进程是否持有提升后的管理员令牌（仅 Windows 有效）。</summary>
    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
