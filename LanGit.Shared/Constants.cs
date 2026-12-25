using LanGit.Shared.Updates;

namespace LanGit.Shared;

/// <summary>
/// 跨进程共享的常量。修改默认端口、版本号或上限时必须同步客户端与服务端。
/// </summary>
public static class LanGitConstants
{
    /// <summary>服务端版本号，取入口程序集版本，发布时由 -Version 注入。</summary>
    public static string ServerVersion => AppVersion.Current;

    /// <summary>客户端允许的最低版本，低于该版本的服务端会阻断登录。</summary>
    public const string MinClientVersion = "0.1.0";

    /// <summary>REST API 主版本，仅在破坏性变更时递增。</summary>
    public const int ApiVersion = 1;

    /// <summary>API 默认端口。</summary>
    public const int DefaultApiPort = 5100;

    /// <summary>SSH 默认端口。</summary>
    public const int DefaultSshPort = 22;

    /// <summary>SSH 专用账户名。</summary>
    public const string DefaultSshUser = "lanssh";

    /// <summary>仓库默认分支。</summary>
    public const string DefaultBranch = "main";

    /// <summary>客户端识别 GitHub 远端时匹配的站点主机名。</summary>
    public const string GitHubHost = "github.com";

    /// <summary>客户端在服务端建仓时，发起者自动获得的成员级别。</summary>
    public const string PublishOwnerAccess = "Maintainer";

    /// <summary>每个用户最多允许的启用公钥数量。</summary>
    public const int MaxActiveKeysPerUser = 10;

    /// <summary>分页默认大小。</summary>
    public const int DefaultPageSize = 20;

    /// <summary>分页上限，超过按上限截断。</summary>
    public const int MaxPageSize = 100;

    /// <summary>JWT 有效期（小时）。</summary>
    public const int JwtLifetimeHours = 12;

    /// <summary>登录失败限流窗口（分钟）。</summary>
    public const int LoginRateWindowMinutes = 5;

    /// <summary>单 IP 在窗口内允许的失败次数。</summary>
    public const int LoginRateMaxFailures = 20;

    /// <summary>审计 spool 扫描间隔（秒）。</summary>
    public const int AuditSpoolScanSeconds = 60;

    /// <summary>仓库统计刷新间隔（分钟）。</summary>
    public const int StatsRefreshMinutes = 10;

    /// <summary>程序运行日志保留天数；exe 同级 logs 中超过该天数的 .txt 会在启动时清理。</summary>
    public const int LogRetentionDays = 7;

    /// <summary>回收站保留天数。</summary>
    public const int TrashRetentionDays = 30;

    /// <summary>Agent 单日日志上限（字节）。</summary>
    public const long AgentLogMaxBytes = 10L * 1024 * 1024;
}

/// <summary>
/// 稳定的 API 错误码。客户端依赖这些字符串做分支，禁止在服务端随意修改。
/// </summary>
public static class ApiErrorCodes
{
    /// <summary>用户名或密码错误。</summary>
    public const string AuthInvalidCredentials = "auth.invalid_credentials";

    /// <summary>失败次数过多，已被限流。</summary>
    public const string AuthLockedOut = "auth.locked_out";

    /// <summary>Token 过期或失效。</summary>
    public const string AuthTokenExpired = "auth.token_expired";

    /// <summary>客户端版本低于服务端要求的最低版本。</summary>
    public const string ClientVersionTooLow = "client.version_too_low";

    /// <summary>角色不足。</summary>
    public const string AuthForbidden = "auth.forbidden";

    /// <summary>用户已停用。</summary>
    public const string UserDisabled = "user.disabled";

    /// <summary>必须先修改临时密码。</summary>
    public const string UserMustChangePassword = "user.must_change_password";

    /// <summary>用户不存在。</summary>
    public const string UserNotFound = "user.not_found";

    /// <summary>登录名已存在。</summary>
    public const string UserNameTaken = "user.name_taken";

    /// <summary>不能停用或降级最后一个启用的管理员。</summary>
    public const string UserLastAdmin = "user.last_admin";

    /// <summary>仓库不存在。</summary>
    public const string RepoNotFound = "repo.not_found";

    /// <summary>仓库名已存在。</summary>
    public const string RepoNameTaken = "repo.name_taken";

    /// <summary>仓库名不合法。</summary>
    public const string RepoInvalidName = "repo.invalid_name";

    /// <summary>仓库维护中。</summary>
    public const string RepoLocked = "repo.locked";

    /// <summary>仓库正在删除。</summary>
    public const string RepoDeleting = "repo.deleting";

    /// <summary>当前角色不能新建仓库。</summary>
    public const string RepoCreateForbidden = "repo.create_forbidden";

    /// <summary>仓库存储位置不合法。与已有目录嵌套、与当前根目录相同等。</summary>
    public const string RepoStorageInvalid = "repo.storage_invalid";

    /// <summary>仓库存储位置不可用：创建失败或不可写。</summary>
    public const string RepoStorageUnavailable = "repo.storage_unavailable";

    /// <summary>无仓库访问权限。</summary>
    public const string PermDenied = "perm.denied";

    /// <summary>只读成员尝试写操作。</summary>
    public const string PermReadOnly = "perm.read_only";

    /// <summary>公钥格式错误。</summary>
    public const string KeyInvalid = "key.invalid";

    /// <summary>公钥已启用。</summary>
    public const string KeyDuplicate = "key.duplicate";

    /// <summary>公钥曾被管理员吊销。</summary>
    public const string KeyRevoked = "key.revoked";

    /// <summary>启用公钥达到上限。</summary>
    public const string KeyLimitReached = "key.limit_reached";

    /// <summary>公钥不存在。</summary>
    public const string KeyNotFound = "key.not_found";

    /// <summary>参数校验失败。</summary>
    public const string ValidationFailed = "validation.failed";

    /// <summary>未预期错误。</summary>
    public const string InternalError = "internal.error";
}
