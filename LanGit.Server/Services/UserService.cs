using System.Globalization;
using System.Text.RegularExpressions;
using LanGit.Core.Constants;
using LanGit.Core.Security;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 用户业务：创建、启停、角色修改、重置密码与最后管理员保护。
/// 密码哈希存放在 secrets.dat，主库只保存身份与状态。
/// </summary>
public sealed partial class UserService
{
    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly AuditService _audit;

    /// <summary>创建用户服务。</summary>
    public UserService(AppDbContext db, SettingsService settings, AuditService audit)
    {
        _db = db;
        _settings = settings;
        _audit = audit;
    }

    /// <summary>分页查询用户。</summary>
    public async Task<PagedResult<UserDto>> ListAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, LanGitConstants.MaxPageSize);
        var query = _db.Users.AsNoTracking();
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query
            .OrderBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return new PagedResult<UserDto>(items.Select(ToDto).ToList(), page, pageSize, total);
    }

    /// <summary>按主键查询用户实体。</summary>
    public Task<User?> FindAsync(int userId, CancellationToken cancellationToken = default)
    {
        return _db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
    }

    /// <summary>查询第一个启用的管理员；管理界面用它作为操作审计主体。</summary>
    public Task<User?> FindFirstEnabledAdminAsync(CancellationToken cancellationToken = default)
    {
        return _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Role == nameof(UserRole.Admin) && x.IsEnabled,
                cancellationToken);
    }

    /// <summary>创建用户。先写密码哈希，主库失败时回滚哈希。</summary>
    public async Task<UserDto> CreateAsync(
        User? actor,
        CreateUserRequest request,
        CancellationToken cancellationToken = default)
    {
        var userName = (request.UserName ?? string.Empty).Trim();
        if (!UserNameRegex().IsMatch(userName))
        {
            throw ApiException.Validation("登录名需为 3-32 位字母、数字、点、下划线或连字符，且以字母或数字开头。");
        }

        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Trim().Length > 64)
        {
            throw ApiException.Validation("显示名不能为空且最长 64 个字符。");
        }

        if (!RoleText.TryParse(request.Role, out var role))
        {
            throw ApiException.Validation("角色必须是 Admin、Developer 或 ReadOnly。");
        }

        var strengthError = PasswordHasher.ValidateStrength(request.Password);
        if (strengthError is not null)
        {
            throw ApiException.Validation(strengthError);
        }

        var taken = await _db.Users
            .AnyAsync(x => x.UserName == userName, cancellationToken)
            .ConfigureAwait(false);
        if (taken)
        {
            throw ApiException.Conflict(ApiErrorCodes.UserNameTaken, "登录名已存在。");
        }

        var hash = PasswordHasher.Hash(request.Password);
        await _settings.Secrets
            .SetPasswordHashAsync(userName, hash, cancellationToken)
            .ConfigureAwait(false);

        var user = new User
        {
            UserName = userName,
            DisplayName = request.DisplayName.Trim(),
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
            Role = role.ToString(),
            IsEnabled = true,
            MustChangePassword = true,
            TokenVersion = 0,
            CreatedAt = LanTime.NowText(),
        };

        try
        {
            _db.Users.Add(user);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await _settings.Secrets
                .RemovePasswordHashAsync(userName, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        await _audit.WriteAsync(
                AuditAction.UserCreate,
                AuditResult.Success,
                actor,
                reason: "创建用户 " + userName,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ToDto(user);
    }

    /// <summary>修改显示名、邮箱、角色、启停状态；禁止移除最后一个启用的管理员。</summary>
    public async Task<UserDto> UpdateAsync(
        User actor,
        int userId,
        UpdateUserRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.UserNotFound, "用户不存在。");
        }

        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Trim().Length > 64)
        {
            throw ApiException.Validation("显示名不能为空且最长 64 个字符。");
        }

        if (!RoleText.TryParse(request.Role, out var newRole))
        {
            throw ApiException.Validation("角色必须是 Admin、Developer 或 ReadOnly。");
        }

        var losingAdmin = RoleText.IsAdmin(user.Role)
                          && user.IsEnabled
                          && (!RoleText.IsAdmin(newRole.ToString()) || !request.IsEnabled);
        if (losingAdmin)
        {
            var adminCount = await _db.Users
                .CountAsync(x => x.Role == nameof(UserRole.Admin) && x.IsEnabled, cancellationToken)
                .ConfigureAwait(false);
            if (adminCount <= 1)
            {
                throw ApiException.Conflict(
                    ApiErrorCodes.UserLastAdmin,
                    "不能停用或降级最后一个启用的管理员。");
            }
        }

        var roleChanged = !string.Equals(user.Role, newRole.ToString(), StringComparison.Ordinal);
        var enabledChanged = user.IsEnabled != request.IsEnabled;
        user.DisplayName = request.DisplayName.Trim();
        user.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
        user.Role = newRole.ToString();
        user.IsEnabled = request.IsEnabled;

        if (roleChanged || enabledChanged)
        {
            // 角色或启用状态变化必须让旧 Token 立即失效。
            user.TokenVersion++;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
                AuditAction.UserUpdate,
                AuditResult.Success,
                actor,
                reason: $"更新用户 {user.UserName}，角色 {user.Role}，启用 {user.IsEnabled}",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ToDto(user);
    }

    /// <summary>重置密码为临时密码，并要求下次登录修改。</summary>
    public async Task<ResetPasswordResult> ResetPasswordAsync(
        User actor,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.UserNotFound, "用户不存在。");
        }

        var temporary = PasswordHasher.GenerateTemporaryPassword();
        var newHash = PasswordHasher.Hash(temporary);
        _settings.Secrets.TryGetPasswordHash(user.UserName, out var oldHash);
        await _settings.Secrets
            .SetPasswordHashAsync(user.UserName, newHash, cancellationToken)
            .ConfigureAwait(false);

        user.MustChangePassword = true;
        user.TokenVersion++;
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!string.IsNullOrEmpty(oldHash))
            {
                await _settings.Secrets
                    .SetPasswordHashAsync(user.UserName, oldHash, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }

        await _audit.WriteAsync(
                AuditAction.PasswordReset,
                AuditResult.Success,
                actor,
                reason: "重置用户 " + user.UserName + " 的密码",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new ResetPasswordResult(temporary);
    }

    /// <summary>首次配置创建管理员；不要求修改密码。</summary>
    public async Task<UserDto> CreateInitialAdminAsync(
        string userName,
        string displayName,
        string? email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = userName.Trim();
        if (!UserNameRegex().IsMatch(normalizedName))
        {
            throw ApiException.Validation("登录名需为 3-32 位字母、数字、点、下划线或连字符。");
        }

        var strengthError = PasswordHasher.ValidateStrength(password);
        if (strengthError is not null)
        {
            throw ApiException.Validation(strengthError);
        }

        var taken = await _db.Users.AnyAsync(cancellationToken).ConfigureAwait(false);
        if (taken)
        {
            throw ApiException.Conflict(ApiErrorCodes.UserNameTaken, "数据库中已存在用户。");
        }

        var hash = PasswordHasher.Hash(password);
        await _settings.Secrets
            .SetPasswordHashAsync(normalizedName, hash, cancellationToken)
            .ConfigureAwait(false);

        var user = new User
        {
            UserName = normalizedName,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? normalizedName : displayName.Trim(),
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            Role = nameof(UserRole.Admin),
            IsEnabled = true,
            MustChangePassword = false,
            TokenVersion = 0,
            CreatedAt = LanTime.NowText(),
        };

        try
        {
            _db.Users.Add(user);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await _settings.Secrets
                .RemovePasswordHashAsync(normalizedName, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        await _audit.WriteAsync(
                AuditAction.UserCreate,
                AuditResult.Success,
                actor: null,
                reason: "首次配置创建管理员 " + normalizedName,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ToDto(user);
    }

    /// <summary>用户数统计。</summary>
    public Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        return _db.Users.CountAsync(cancellationToken);
    }

    /// <summary>启用管理员数量，用于首配置与保护判断。</summary>
    public Task<int> CountEnabledAdminsAsync(CancellationToken cancellationToken = default)
    {
        return _db.Users.CountAsync(
            x => x.Role == nameof(UserRole.Admin) && x.IsEnabled,
            cancellationToken);
    }

    /// <summary>实体到 DTO 的映射。</summary>
    public static UserDto ToDto(User user)
    {
        return new UserDto(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.Email,
            user.Role,
            user.IsEnabled,
            user.MustChangePassword,
            user.CreatedAt,
            user.LastLoginAt);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{2,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserNameRegex();
}
