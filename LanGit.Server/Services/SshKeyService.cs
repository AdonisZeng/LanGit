using System.Diagnostics;
using System.Globalization;
using System.Text;
using LanGit.Core.Constants;
using LanGit.Core.Paths;
using LanGit.Core.Security;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 公钥业务：解析、指纹、软删除规则与 authorized_keys 全量重建。
/// 只有同时满足用户启用且公钥启用的行才会出现在 authorized_keys 中。
/// </summary>
public sealed class SshKeyService
{
    /// <summary>进程内重建锁，避免“公钥变更”与“用户停用”并发时互相覆盖。</summary>
    private static readonly SemaphoreSlim RebuildGate = new(1, 1);

    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly AuditService _audit;
    private readonly LanPaths _paths;

    /// <summary>创建公钥服务。</summary>
    public SshKeyService(AppDbContext db, SettingsService settings, AuditService audit)
    {
        _db = db;
        _settings = settings;
        _audit = audit;
        _paths = settings.Paths;
    }

    /// <summary>查询用户自己的公钥；管理员吊销的行对用户不可见。</summary>
    public async Task<IReadOnlyList<SshKeyDto>> GetOwnKeysAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        var keys = await _db.SshKeys
            .AsNoTracking()
            .Where(x => x.UserId == userId
                        && (x.RevokedBy == null || x.RevokedBy != "Admin"))
            .OrderByDescending(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return keys.Select(ToDto).ToList();
    }

    /// <summary>管理员查看指定用户的全部公钥，包括已吊销行。</summary>
    public async Task<IReadOnlyList<SshKeyDto>> GetKeysForAdminAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        var keys = await _db.SshKeys
            .AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return keys.Select(ToDto).ToList();
    }

    /// <summary>
    /// 上传公钥。指纹重复、被管理员吊销、达到上限都会被拒绝；
    /// 用户自删的行允许通过重新上传复活。
    /// </summary>
    public async Task<SshKeyDto> AddOwnKeyAsync(
        User user,
        AddSshKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!SshPublicKeyParser.TryParse(request.PublicKey, out var parsed, out var parseError))
        {
            throw new ApiException(400, ApiErrorCodes.KeyInvalid, parseError!);
        }

        var title = string.IsNullOrWhiteSpace(request.Title) ? "未命名密钥" : request.Title.Trim();
        if (title.Length > 64)
        {
            throw ApiException.Validation("公钥标题最长 64 个字符。");
        }

        var existing = await _db.SshKeys
            .FirstOrDefaultAsync(x => x.Fingerprint == parsed.Fingerprint, cancellationToken)
            .ConfigureAwait(false);

        SshKey row;
        if (existing is not null)
        {
            if (existing.IsActive && existing.RevokedAt is null)
            {
                throw new ApiException(409, ApiErrorCodes.KeyDuplicate, "该公钥已经启用。");
            }

            if (string.Equals(existing.RevokedBy, "Admin", StringComparison.Ordinal))
            {
                throw new ApiException(409, ApiErrorCodes.KeyRevoked, "该公钥曾被管理员吊销，不能再次使用。");
            }

            if (existing.UserId != user.Id)
            {
                // 指纹全局唯一，不允许通过自删行把别人的公钥转移到自己名下。
                throw new ApiException(409, ApiErrorCodes.KeyDuplicate, "该公钥已被其他账号使用。");
            }

            var otherActive = await _db.SshKeys
                .CountAsync(x => x.UserId == user.Id && x.IsActive && x.Id != existing.Id, cancellationToken)
                .ConfigureAwait(false);
            if (otherActive >= LanGitConstants.MaxActiveKeysPerUser)
            {
                throw new ApiException(
                    409,
                    ApiErrorCodes.KeyLimitReached,
                    $"每个用户最多启用 {LanGitConstants.MaxActiveKeysPerUser} 把公钥，请先删除旧公钥。");
            }

            row = existing;
        }
        else
        {
            var activeCount = await _db.SshKeys
                .CountAsync(x => x.UserId == user.Id && x.IsActive, cancellationToken)
                .ConfigureAwait(false);
            if (activeCount >= LanGitConstants.MaxActiveKeysPerUser)
            {
                throw new ApiException(
                    409,
                    ApiErrorCodes.KeyLimitReached,
                    $"每个用户最多启用 {LanGitConstants.MaxActiveKeysPerUser} 把公钥，请先删除旧公钥。");
            }

            row = new SshKey
            {
                UserId = user.Id,
                PublicKey = parsed.Normalized,
                Fingerprint = parsed.Fingerprint,
                CreatedAt = LanTime.NowText(),
            };
            _db.SshKeys.Add(row);
        }

        row.Title = title;
        row.PublicKey = parsed.Normalized;
        row.IsActive = true;
        row.RevokedAt = null;
        row.RevokedBy = null;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await RebuildAuthorizedKeysAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 授权文件未更新时不能把启用状态留在数据库里，避免界面与 SSH 行为不一致。
            row.IsActive = false;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return ToDto(row);
    }

    /// <summary>用户删除自己的公钥：软删除，允许日后重传。</summary>
    public async Task DeleteOwnKeyAsync(User user, int keyId, CancellationToken cancellationToken = default)
    {
        var key = await _db.SshKeys
            .FirstOrDefaultAsync(x => x.Id == keyId && x.UserId == user.Id, cancellationToken)
            .ConfigureAwait(false);
        if (key is null || string.Equals(key.RevokedBy, "Admin", StringComparison.Ordinal))
        {
            throw ApiException.NotFound(ApiErrorCodes.KeyNotFound, "公钥不存在。");
        }

        if (!key.IsActive && key.RevokedAt is not null)
        {
            return;
        }

        var previousActive = key.IsActive;
        var previousRevokedAt = key.RevokedAt;
        var previousRevokedBy = key.RevokedBy;
        key.IsActive = false;
        key.RevokedAt = LanTime.NowText();
        key.RevokedBy = "Self";
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await RebuildAuthorizedKeysAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            key.IsActive = previousActive;
            key.RevokedAt = previousRevokedAt;
            key.RevokedBy = previousRevokedBy;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>管理员软吊销公钥；指纹永久占位，禁止用户复活。</summary>
    public async Task AdminRevokeAsync(
        User actor,
        int userId,
        int keyId,
        CancellationToken cancellationToken = default)
    {
        var key = await _db.SshKeys
            .FirstOrDefaultAsync(x => x.Id == keyId && x.UserId == userId, cancellationToken)
            .ConfigureAwait(false);
        if (key is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.KeyNotFound, "公钥不存在。");
        }

        if (!key.IsActive && string.Equals(key.RevokedBy, "Admin", StringComparison.Ordinal))
        {
            return;
        }

        var previousActive = key.IsActive;
        var previousRevokedAt = key.RevokedAt;
        var previousRevokedBy = key.RevokedBy;
        key.IsActive = false;
        key.RevokedAt = LanTime.NowText();
        key.RevokedBy = "Admin";
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await RebuildAuthorizedKeysAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            key.IsActive = previousActive;
            key.RevokedAt = previousRevokedAt;
            key.RevokedBy = previousRevokedBy;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var target = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            .ConfigureAwait(false);
        await _audit.WriteAsync(
                AuditAction.KeyRevoke,
                AuditResult.Success,
                actor,
                repository: null,
                reason: $"吊销用户 {target?.UserName ?? userId.ToString(CultureInfo.InvariantCulture)} 的公钥 {keyId}",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 全量重建 authorized_keys：只输出启用用户 + 启用公钥，原子替换，
    /// 并尽力收紧 ACL（lanssh 只读）。
    /// </summary>
    public async Task RebuildAuthorizedKeysAsync(CancellationToken cancellationToken = default)
    {
        await RebuildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rows = await (
                    from key in _db.SshKeys.AsNoTracking()
                    join user in _db.Users.AsNoTracking() on key.UserId equals user.Id
                    where key.IsActive && key.RevokedAt == null && user.IsEnabled
                    orderby key.Id
                    select new { key.Id, key.PublicKey })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var builder = new StringBuilder();
            var shellPath = _paths.SshShellCmdPath;
            foreach (var row in rows)
            {
                builder.Append("command=\"")
                    .Append(shellPath)
                    .Append(' ')
                    .Append(row.Id.ToString(CultureInfo.InvariantCulture))
                    .Append("\",no-port-forwarding,no-agent-forwarding,no-pty ")
                    .Append(row.PublicKey)
                    .Append(" lanssh-key-")
                    .Append(row.Id.ToString(CultureInfo.InvariantCulture))
                    .AppendLine();
            }

            var sshUser = _settings.Config.SshUser;
            var target = _paths.GetAuthorizedKeysPath(sshUser);
            var directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);

            var temp = target + ".tmp";
            await File.WriteAllTextAsync(
                    temp,
                    builder.ToString(),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            ApplyAuthorizedKeysAcl(directory, target);
            _settings.Logger.Info($"authorized_keys 已重建，共 {rows.Count} 把启用公钥，路径：{target}。");
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            _settings.Logger.Error("重建 authorized_keys 失败：" + ex.Message);
            throw new ApiException(
                500,
                ApiErrorCodes.InternalError,
                "写入 authorized_keys 失败：" + ex.Message);
        }
        finally
        {
            RebuildGate.Release();
        }
    }

    /// <summary>把实体映射为 DTO。</summary>
    private static SshKeyDto ToDto(SshKey key)
    {
        return new SshKeyDto(
            key.Id,
            key.Title,
            key.PublicKey,
            key.Fingerprint,
            key.IsActive,
            key.RevokedAt,
            key.RevokedBy,
            key.LastUsedAt,
            key.CreatedAt);
    }

    /// <summary>
    /// 设置 authorized_keys 的属主与 ACL。StrictModes 要求文件属主可被 sshd 接受，
    /// 因此属主设为 lanssh，同时仅授予读取权限，禁止该账户追加公钥绕过强制命令。
    /// </summary>
    private void ApplyAuthorizedKeysAcl(string directory, string file)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var user = _settings.Config.SshUser;
        try
        {
            // 先设属主再收紧 ACL：/inheritance:r 之后父目录的属主继承不再生效，
            // 顺序颠倒会让文件属主停留在管理员身上，sshd StrictModes 可能拒绝该公钥。
            RunIcacls(file, "/setowner", user);
            RunIcacls(directory, "/inheritance:r", "/grant:r", "*S-1-5-32-544:(OI)(CI)F",
                "*S-1-5-18:(OI)(CI)F", user + ":(OI)(CI)RX");
            RunIcacls(file, "/inheritance:r", "/grant:r", "*S-1-5-32-544:F",
                "*S-1-5-18:F", user + ":R");
        }
        catch (Exception ex)
        {
            _settings.Logger.Error("设置 authorized_keys ACL 失败：" + ex.Message);
            throw;
        }
    }

    private static void RunIcacls(string path, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "icacls.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(path);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        process?.WaitForExit(5000);
    }
}
