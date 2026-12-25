using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using LanGit.Core.Constants;
using LanGit.Core.Security;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace LanGit.Server.Services;

/// <summary>
/// 认证服务：密码校验、登录限流、JWT 签发与改密。
/// 错误码对“用户不存在 / 密码错误 / 已停用”保持一致，避免账号枚举。
/// </summary>
public sealed class AuthService
{
    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly object _sync = new();
    private readonly Dictionary<string, List<DateTime>> _ipFailures =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Count, DateTime NextAllowedAt)> _accountBackoff =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建认证服务。</summary>
    public AuthService(AppDbContext db, SettingsService settings)
    {
        _db = db;
        _settings = settings;
    }

    /// <summary>登录并签发 JWT。</summary>
    public async Task<LoginResponse> LoginAsync(
        LoginRequest request,
        string clientIp,
        CancellationToken cancellationToken = default)
    {
        var userName = (request.UserName ?? string.Empty).Trim();
        if (userName.Length == 0 || string.IsNullOrEmpty(request.Password))
        {
            throw new ApiException(401, ApiErrorCodes.AuthInvalidCredentials, "用户名或密码错误。");
        }

        ValidateClientVersion(request.ClientVersion);
        CheckIpRateLimit(clientIp);
        CheckAccountBackoff(userName);

        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.UserName == userName, cancellationToken)
            .ConfigureAwait(false);

        string? hash = null;
        var hashKnown = user is not null
                        && _settings.Secrets.TryGetPasswordHash(user.UserName, out hash);
        var valid = hashKnown && PasswordHasher.Verify(request.Password, hash);
        if (user is null || !valid || !user.IsEnabled)
        {
            RegisterFailure(userName, clientIp);
            throw new ApiException(401, ApiErrorCodes.AuthInvalidCredentials, "用户名或密码错误。");
        }

        ClearFailures(userName, clientIp);
        user.LastLoginAt = LanTime.NowText();
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var token = IssueToken(user);
        return new LoginResponse(token, UserService.ToDto(user), BuildSystemInfo());
    }

    /// <summary>当前 Token 有效时签发续期 Token；不增加 TokenVersion，不影响其他已登录会话。</summary>
    public async Task<LoginResponse> RefreshAsync(
        User current,
        CancellationToken cancellationToken = default)
    {
        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.Id == current.Id, cancellationToken)
            .ConfigureAwait(false);
        if (user is null || !user.IsEnabled || user.TokenVersion != current.TokenVersion)
        {
            throw new ApiException(401, ApiErrorCodes.AuthTokenExpired, "登录已失效，请重新登录。");
        }

        return new LoginResponse(IssueToken(user), UserService.ToDto(user), BuildSystemInfo());
    }

    /// <summary>修改自己的密码，返回携带新 Token 的登录响应。</summary>
    public async Task<LoginResponse> ChangePasswordAsync(
        User current,
        ChangePasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.Id == current.Id, cancellationToken)
            .ConfigureAwait(false);
        if (user is null || !user.IsEnabled)
        {
            throw new ApiException(401, ApiErrorCodes.AuthTokenExpired, "登录已失效，请重新登录。");
        }

        if (!_settings.Secrets.TryGetPasswordHash(user.UserName, out var currentHash)
            || !PasswordHasher.Verify(request.CurrentPassword ?? string.Empty, currentHash))
        {
            throw new ApiException(401, ApiErrorCodes.AuthInvalidCredentials, "当前密码不正确。");
        }

        var strengthError = PasswordHasher.ValidateStrength(request.NewPassword);
        if (strengthError is not null)
        {
            throw ApiException.Validation(strengthError);
        }

        var newHash = PasswordHasher.Hash(request.NewPassword);
        await _settings.Secrets
            .SetPasswordHashAsync(user.UserName, newHash, cancellationToken)
            .ConfigureAwait(false);

        var oldHash = currentHash;
        user.MustChangePassword = false;
        user.TokenVersion++;
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await _settings.Secrets
                .SetPasswordHashAsync(user.UserName, oldHash, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        var token = IssueToken(user);
        return new LoginResponse(token, UserService.ToDto(user), BuildSystemInfo());
    }

    /// <summary>构造系统信息。SshConfigured 为 false 时客户端应提示管理员重新应用 SSH 配置。</summary>
    public SystemInfoDto BuildSystemInfo()
    {
        return new SystemInfoDto(
            LanGitConstants.ServerVersion,
            LanGitConstants.ApiVersion,
            LanGitConstants.MinClientVersion,
            _settings.Config.SshPort,
            _settings.Config.SshUser,
            _settings.Config.SshConfigured,
            LanGit.Shared.Diagnostics.AppLog.Directory,
            _settings.Config.AllowDeveloperCreateRepository);
    }

    /// <summary>签发 HS256 JWT，包含 sub、name、role 与 ver。</summary>
    private string IssueToken(User user)
    {
        var key = new SymmetricSecurityKey(_settings.Secrets.GetJwtKeyBytes());
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var now = DateTime.UtcNow;
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim("name", user.UserName),
            new Claim("role", user.Role),
            new Claim("ver", user.TokenVersion.ToString()),
        };
        var token = new JwtSecurityToken(
            claims: claims,
            notBefore: now,
            expires: now.AddHours(LanGitConstants.JwtLifetimeHours),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>客户端版本低于服务端下限时阻断登录。</summary>
    private static void ValidateClientVersion(string? clientVersion)
    {
        if (string.IsNullOrWhiteSpace(clientVersion))
        {
            return;
        }

        var normalized = clientVersion.Split('-')[0].Trim();
        if (Version.TryParse(normalized, out var client)
            && Version.TryParse(LanGitConstants.MinClientVersion, out var minimum)
            && client < minimum)
        {
            throw new ApiException(
                400,
                ApiErrorCodes.ClientVersionTooLow,
                $"客户端版本过低，请升级到 {LanGitConstants.MinClientVersion} 或更高版本。");
        }
    }

    /// <summary>单 IP 滑动窗口限流：5 分钟内 20 次失败即 429。</summary>
    private void CheckIpRateLimit(string clientIp)
    {
        lock (_sync)
        {
            if (!_ipFailures.TryGetValue(clientIp, out var failures))
            {
                return;
            }

            var threshold = DateTime.UtcNow.AddMinutes(-LanGitConstants.LoginRateWindowMinutes);
            failures.RemoveAll(x => x < threshold);
            if (failures.Count >= LanGitConstants.LoginRateMaxFailures)
            {
                throw new ApiException(
                    429,
                    ApiErrorCodes.AuthLockedOut,
                    "登录失败次数过多，请稍后再试。");
            }
        }
    }

    /// <summary>单账号指数退避：1s、2s、4s、8s，上限 10s。</summary>
    private void CheckAccountBackoff(string userName)
    {
        var key = SecretsStore.NormalizeUserName(userName);
        lock (_sync)
        {
            if (_accountBackoff.TryGetValue(key, out var state)
                && state.NextAllowedAt > DateTime.UtcNow)
            {
                throw new ApiException(
                    429,
                    ApiErrorCodes.AuthLockedOut,
                    "登录尝试过于频繁，请稍后再试。");
            }
        }
    }

    /// <summary>记录失败并推进账号退避。</summary>
    private void RegisterFailure(string userName, string clientIp)
    {
        var key = SecretsStore.NormalizeUserName(userName);
        lock (_sync)
        {
            if (!_ipFailures.TryGetValue(clientIp, out var failures))
            {
                failures = new List<DateTime>();
                _ipFailures[clientIp] = failures;
            }

            failures.Add(DateTime.UtcNow);

            var count = _accountBackoff.TryGetValue(key, out var state) ? state.Count + 1 : 1;
            var delaySeconds = Math.Min(10, Math.Pow(2, Math.Min(count - 1, 4)));
            _accountBackoff[key] = (count, DateTime.UtcNow.AddSeconds(delaySeconds));
        }
    }

    /// <summary>登录成功后清除该账号与 IP 的失败状态。</summary>
    private void ClearFailures(string userName, string clientIp)
    {
        var key = SecretsStore.NormalizeUserName(userName);
        lock (_sync)
        {
            _accountBackoff.Remove(key);
            _ipFailures.Remove(clientIp);
        }
    }
}
