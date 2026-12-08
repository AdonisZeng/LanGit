namespace LanGit.Server.Data;

/// <summary>
/// 用户表实体。密码哈希与 JWT 密钥不在此表，见 secrets.dat。
/// </summary>
public sealed class User
{
    /// <summary>主键。</summary>
    public int Id { get; set; }

    /// <summary>登录名；唯一且大小写不敏感，一期不允许修改。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>显示名。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>邮箱，可空。</summary>
    public string? Email { get; set; }

    /// <summary>全局角色：Admin / Developer / ReadOnly。</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>是否启用；停用后不可登录、不可推送。</summary>
    public bool IsEnabled { get; set; }

    /// <summary>是否必须修改密码。</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Token 版本，改密、改角色、停用时自增。</summary>
    public int TokenVersion { get; set; }

    /// <summary>创建时间（UTC 规范文本）。</summary>
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>最近登录时间。</summary>
    public string? LastLoginAt { get; set; }
}

/// <summary>
/// SSH 公钥表实体。公钥吊销采用软删除，指纹永久占位。
/// </summary>
public sealed class SshKey
{
    /// <summary>主键，同时写入 authorized_keys 的 keyId。</summary>
    public int Id { get; set; }

    /// <summary>所属用户。</summary>
    public int UserId { get; set; }

    /// <summary>公钥标题，例如“办公室台式机”。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>规范化后的“类型 base64”公钥。</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>SHA256 指纹，唯一。</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>是否启用。</summary>
    public bool IsActive { get; set; }

    /// <summary>吊销时间；非空即视为已吊销。</summary>
    public string? RevokedAt { get; set; }

    /// <summary>吊销者：Self / Admin。</summary>
    public string? RevokedBy { get; set; }

    /// <summary>最近一次成功使用时间。</summary>
    public string? LastUsedAt { get; set; }

    /// <summary>创建时间。</summary>
    public string CreatedAt { get; set; } = string.Empty;
}

/// <summary>
/// 仓库表实体。State 控制维护与删除期间的访问语义。
/// </summary>
public sealed class Repository
{
    /// <summary>主键。</summary>
    public int Id { get; set; }

    /// <summary>仓库名；唯一且大小写不敏感。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>描述。</summary>
    public string? Description { get; set; }

    /// <summary>默认分支，默认 main。</summary>
    public string DefaultBranch { get; set; } = "main";

    /// <summary>生命周期状态。</summary>
    public string State { get; set; } = "Active";

    /// <summary>裸仓库绝对路径。</summary>
    public string DiskPath { get; set; } = string.Empty;

    /// <summary>缓存的仓库大小（字节）。</summary>
    public long? SizeBytes { get; set; }

    /// <summary>缓存的最后提交时间。</summary>
    public string? LastCommitAt { get; set; }

    /// <summary>创建时间。</summary>
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>创建者用户主键。</summary>
    public int CreatedByUserId { get; set; }
}

/// <summary>
/// 仓库成员表实体。(RepositoryId, UserId) 唯一。
/// </summary>
public sealed class RepoMember
{
    /// <summary>主键。</summary>
    public int Id { get; set; }

    /// <summary>仓库主键。</summary>
    public int RepositoryId { get; set; }

    /// <summary>用户主键。</summary>
    public int UserId { get; set; }

    /// <summary>成员级别：Read / Write / Maintainer。</summary>
    public string Access { get; set; } = string.Empty;

    /// <summary>创建时间。</summary>
    public string CreatedAt { get; set; } = string.Empty;
}

/// <summary>
/// 保护分支表实体。一期 Pattern 为精确分支名。
/// </summary>
public sealed class ProtectedBranch
{
    /// <summary>主键。</summary>
    public int Id { get; set; }

    /// <summary>仓库主键。</summary>
    public int RepositoryId { get; set; }

    /// <summary>精确分支名。</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>是否禁止普通成员直推。</summary>
    public bool BlockDirectPush { get; set; } = true;

    /// <summary>是否禁止强推。</summary>
    public bool BlockForcePush { get; set; } = true;
}

/// <summary>
/// 审计表实体。用户与仓库名称保存快照，避免改名或删除后失真。
/// </summary>
public sealed class AuditEntry
{
    /// <summary>主键。</summary>
    public long Id { get; set; }

    /// <summary>发生时间（UTC 规范文本）。</summary>
    public string OccurredAt { get; set; } = string.Empty;

    /// <summary>一次推送共享的 GUID；管理操作可空。</summary>
    public string? PushId { get; set; }

    /// <summary>操作名。</summary>
    public string? Operation { get; set; }

    /// <summary>动作。</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>结果。</summary>
    public string Result { get; set; } = string.Empty;

    /// <summary>公钥主键。</summary>
    public int? KeyId { get; set; }

    /// <summary>用户主键。</summary>
    public int? UserId { get; set; }

    /// <summary>用户登录名快照。</summary>
    public string? UserName { get; set; }

    /// <summary>仓库主键。</summary>
    public int? RepositoryId { get; set; }

    /// <summary>仓库名快照。</summary>
    public string? RepositoryName { get; set; }

    /// <summary>引用名。</summary>
    public string? RefName { get; set; }

    /// <summary>旧 SHA。</summary>
    public string? OldSha { get; set; }

    /// <summary>新 SHA。</summary>
    public string? NewSha { get; set; }

    /// <summary>拒绝原因。</summary>
    public string? Reason { get; set; }

    /// <summary>客户端地址。</summary>
    public string? ClientIp { get; set; }
}

/// <summary>
/// 非敏感设置表实体。
/// </summary>
public sealed class Setting
{
    /// <summary>设置键。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>设置值。</summary>
    public string Value { get; set; } = string.Empty;
}
