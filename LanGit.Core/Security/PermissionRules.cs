using LanGit.Shared;

namespace LanGit.Core.Security;

/// <summary>
/// 角色与成员级别的纯函数判定。Server 与 Agent 必须复用同一套规则，
/// 避免 REST 层与 SSH 层出现权限口径差异。
/// </summary>
public static class PermissionRules
{
    /// <summary>判断角色文本是否为管理员。</summary>
    public static bool IsAdmin(string? role)
    {
        return string.Equals(role, nameof(UserRole.Admin), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判断成员级别文本是否有效。</summary>
    public static bool IsValidAccess(string? access)
    {
        return Enum.TryParse<RepoAccess>(access, ignoreCase: true, out _);
    }

    /// <summary>成员级别排序值；非成员返回 0。</summary>
    public static int AccessRank(string? access)
    {
        return Enum.TryParse<RepoAccess>(access, ignoreCase: true, out var parsed) ? (int)parsed : 0;
    }

    /// <summary>克隆/拉取：Admin 或任意成员级别。</summary>
    public static bool CanRead(string? role, string? access)
    {
        return IsAdmin(role) || AccessRank(access) >= (int)RepoAccess.Read;
    }

    /// <summary>推送普通分支：Admin 或 Write/Maintainer。</summary>
    public static bool CanWrite(string? role, string? access)
    {
        return IsAdmin(role) || AccessRank(access) >= (int)RepoAccess.Write;
    }

    /// <summary>向已存在的保护分支推送快进合并：Admin 或 Maintainer。</summary>
    public static bool CanPushProtectedFastForward(string? role, string? access)
    {
        return IsAdmin(role) || AccessRank(access) >= (int)RepoAccess.Maintainer;
    }

    /// <summary>强推或删除保护分支：仅 Admin。</summary>
    public static bool CanForcePushProtected(string? role)
    {
        return IsAdmin(role);
    }

    /// <summary>创建尚不存在的保护分支：Admin 或 Maintainer。</summary>
    public static bool CanCreateProtectedBranch(string? role, string? access)
    {
        return IsAdmin(role) || AccessRank(access) >= (int)RepoAccess.Maintainer;
    }

    /// <summary>仓库管理操作：仅 Admin。</summary>
    public static bool CanManageRepository(string? role)
    {
        return IsAdmin(role);
    }

    /// <summary>
    /// 新建仓库（含客户端“发布本地仓库”）。
    /// Admin 始终允许；Developer 由服务端开关决定；ReadOnly 一律拒绝——
    /// 否则只读账号可以靠建仓把自己写成该仓库的 Maintainer，绕开成员级别上限。
    /// </summary>
    public static bool CanCreateRepository(string? role, bool allowDeveloperCreateRepository)
    {
        if (IsAdmin(role))
        {
            return true;
        }

        if (string.Equals(role, nameof(UserRole.Developer), StringComparison.OrdinalIgnoreCase))
        {
            return allowDeveloperCreateRepository;
        }

        return false;
    }

    /// <summary>
    /// ReadOnly 全局角色只能被授予 Read 成员级别；返回错误文本表示不允许。
    /// </summary>
    public static string? ValidateMemberGrant(string? role, string? access)
    {
        if (!IsValidAccess(access))
        {
            return "成员级别必须是 Read、Write 或 Maintainer。";
        }

        if (string.Equals(role, nameof(UserRole.ReadOnly), StringComparison.OrdinalIgnoreCase)
            && AccessRank(access) > (int)RepoAccess.Read)
        {
            return "只读用户只能被授予 Read 成员级别。";
        }

        return null;
    }
}
