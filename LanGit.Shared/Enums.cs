namespace LanGit.Shared;

/// <summary>
/// 全局用户角色。角色值同时用于 JWT 声明与数据库存储，必须保持字面量稳定。
/// </summary>
public enum UserRole
{
    /// <summary>管理员：可管理仓库、用户、成员、保护分支与审计。</summary>
    Admin,

    /// <summary>开发者：访问被授权仓库，可管理自己的公钥。</summary>
    Developer,

    /// <summary>只读用户：仓库成员级别最多为 Read。</summary>
    ReadOnly,
}

/// <summary>
/// 仓库生命周期状态。转移由管理端驱动，并在 ssh-shell / hooks 两层强制校验。
/// </summary>
public enum RepositoryState
{
    /// <summary>正常状态，允许读写的唯一状态。</summary>
    Active,

    /// <summary>维护中，只允许 clone/pull，拒绝新推送会话。</summary>
    Maintaining,

    /// <summary>删除中，读写会话全部拒绝，等待在途会话退出后移入回收目录。</summary>
    Deleting,
}

/// <summary>
/// 仓库成员级别。数值顺序代表能力强弱，便于比较。
/// </summary>
public enum RepoAccess
{
    /// <summary>只读成员：clone / pull。</summary>
    Read = 1,

    /// <summary>可写成员：可推送普通分支。</summary>
    Write = 2,

    /// <summary>维护者：可向保护分支推送快进合并，但不可强推或删除。</summary>
    Maintainer = 3,
}

/// <summary>
/// 审计动作类型。写入数据库时使用字符串，避免数字枚举在版本间漂移。
/// </summary>
public enum AuditAction
{
    /// <summary>推送成功。</summary>
    Push,

    /// <summary>推送被拒绝。</summary>
    RejectedPush,

    /// <summary>创建仓库。</summary>
    RepoCreate,

    /// <summary>删除仓库。</summary>
    RepoDelete,

    /// <summary>成员变更。</summary>
    MemberChange,

    /// <summary>保护分支变更。</summary>
    ProtectionChange,

    /// <summary>公钥吊销。</summary>
    KeyRevoke,

    /// <summary>创建用户。</summary>
    UserCreate,

    /// <summary>修改用户。</summary>
    UserUpdate,

    /// <summary>重置密码。</summary>
    PasswordReset,

    /// <summary>迁移仓库存储位置。</summary>
    RepoStorageMigrate,
}

/// <summary>
/// 审计结果。只有成功与被拒绝两种终态，失败重试由 spool 保证最终一致。
/// </summary>
public enum AuditResult
{
    /// <summary>操作成功。</summary>
    Success,

    /// <summary>操作被拒绝。</summary>
    Rejected,
}
