namespace LanGit.Shared;

/// <summary>
/// 登录请求。ClientVersion 用于服务端判断是否低于最低客户端版本。
/// </summary>
public sealed record LoginRequest(string UserName, string Password, string? ClientVersion);

/// <summary>
/// 修改密码请求。重复密码校验由客户端完成，服务端只校验当前密码与新密码强度。
/// </summary>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>
/// 用户信息。不包含密码哈希、TokenVersion 等敏感字段。
/// </summary>
public sealed record UserDto(
    int Id,
    string UserName,
    string DisplayName,
    string? Email,
    string Role,
    bool IsEnabled,
    bool MustChangePassword,
    string CreatedAt,
    string? LastLoginAt);

/// <summary>
/// 登录成功响应。system 字段携带客户端需要的服务器能力信息。
/// </summary>
public sealed record LoginResponse(string Token, UserDto User, SystemInfoDto System);

/// <summary>
/// 创建用户请求。
/// </summary>
public sealed record CreateUserRequest(
    string UserName,
    string DisplayName,
    string? Email,
    string Role,
    string Password);

/// <summary>
/// 修改用户请求。登录名一期不可修改。
/// </summary>
public sealed record UpdateUserRequest(
    string DisplayName,
    string? Email,
    string Role,
    bool IsEnabled);

/// <summary>
/// 重置密码结果。临时密码只在此响应中出现一次。
/// </summary>
public sealed record ResetPasswordResult(string TemporaryPassword);

/// <summary>
/// SSH 公钥信息。指纹由服务端计算，客户端不得自行提交指纹。
/// </summary>
public sealed record SshKeyDto(
    int Id,
    string Title,
    string PublicKey,
    string Fingerprint,
    bool IsActive,
    string? RevokedAt,
    string? RevokedBy,
    string? LastUsedAt,
    string CreatedAt);

/// <summary>
/// 上传公钥请求。
/// </summary>
public sealed record AddSshKeyRequest(string Title, string PublicKey);

/// <summary>
/// 仓库信息。MyAccess 为当前用户在该仓库的成员级别，Admin 为 null 时仍可访问。
/// </summary>
public sealed record RepositoryDto(
    int Id,
    string Name,
    string? Description,
    string DefaultBranch,
    string State,
    string? MyAccess,
    string CloneUrl,
    long? SizeBytes,
    string? LastCommitAt,
    string CreatedAt,
    string? DiskPath = null);

/// <summary>
/// 创建仓库请求。
/// </summary>
public sealed record CreateRepositoryRequest(string Name, string? Description, string? DefaultBranch);

/// <summary>
/// 仓库成员信息。
/// </summary>
public sealed record RepoMemberDto(int UserId, string UserName, string DisplayName, string Access);

/// <summary>
/// 设置成员级别请求。
/// </summary>
public sealed record SetMemberRequest(string Access);

/// <summary>
/// 保护分支配置。一期 Pattern 为精确分支名。
/// </summary>
public sealed record ProtectedBranchDto(string Pattern, bool BlockDirectPush, bool BlockForcePush);

/// <summary>
/// 审计条目。为便于客户端展示，同时返回用户与仓库的名称快照。
/// </summary>
public sealed record AuditEntryDto(
    long Id,
    string OccurredAt,
    string? PushId,
    string? Operation,
    string Action,
    string Result,
    int? KeyId,
    int? UserId,
    string? UserName,
    int? RepositoryId,
    string? RepositoryName,
    string? RefName,
    string? OldSha,
    string? NewSha,
    string? Reason,
    string? ClientIp);

/// <summary>
/// 统一分页响应。
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

/// <summary>
/// 系统信息。登录响应的 system 字段与 /api/system/info 复用该结构。
/// </summary>
public sealed record SystemInfoDto(
    string ServerVersion,
    int ApiVersion,
    string MinClientVersion,
    int SshPort,
    string SshUser,
    bool SshConfigured = true,
    string? LogDirectory = null,
    bool AllowDeveloperCreateRepository = true);

/// <summary>
/// 健康检查结果。供管理端仪表盘与 /api/system/health 共用。
/// SshKeysReady 表示 authorized_keys 确实落在 sshd 会读取的位置，
/// 与 SshAccountPresent 是两件事：账户在、公钥写错地方时登录仍然会失败。
/// </summary>
public sealed record HealthDto(
    bool DatabaseWritable,
    bool AgentPresent,
    bool HooksComplete,
    bool SshdRunning,
    long DiskFreeBytes,
    string? Detail,
    bool SshAccountPresent = true,
    bool SshKeysReady = true);

/// <summary>
/// ProblemDetails 的扩展载荷，用于在 HTTP 错误中携带稳定错误码。
/// </summary>
public sealed record ApiProblem(string Code, string Message, string? Detail = null);
