using System.Security.Claims;
using LanGit.Server.Api;
using LanGit.Server.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 当前请求用户的解析与校验。
/// 每次请求都重新查库核对启用状态与 TokenVersion，使停用/改角色/改密立即生效。
/// </summary>
public sealed class CurrentUserService
{
    private const string ItemKey = "LanGit.CurrentUser";

    private readonly IHttpContextAccessor _http;
    private readonly AppDbContext _db;

    /// <summary>创建当前用户服务。</summary>
    public CurrentUserService(IHttpContextAccessor http, AppDbContext db)
    {
        _http = http;
        _db = db;
    }

    /// <summary>
    /// 尝试加载当前用户。返回错误码表示 Token 已失效或用户已停用。
    /// </summary>
    public async Task<(User? User, string? ErrorCode)> TryLoadAsync(
        CancellationToken cancellationToken = default)
    {
        var context = _http.HttpContext;
        if (context is null)
        {
            return (null, Shared.ApiErrorCodes.AuthTokenExpired);
        }

        if (context.Items.TryGetValue(ItemKey, out var cached) && cached is User cachedUser)
        {
            return (cachedUser, null);
        }

        var principal = context.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return (null, Shared.ApiErrorCodes.AuthTokenExpired);
        }

        var sub = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                  ?? principal.FindFirst("sub")?.Value;
        var versionText = principal.FindFirst("ver")?.Value;
        if (!int.TryParse(sub, out var userId) || !int.TryParse(versionText, out var version))
        {
            return (null, Shared.ApiErrorCodes.AuthTokenExpired);
        }

        var user = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            return (null, Shared.ApiErrorCodes.AuthTokenExpired);
        }

        if (!user.IsEnabled)
        {
            return (null, Shared.ApiErrorCodes.UserDisabled);
        }

        if (user.TokenVersion != version)
        {
            return (null, Shared.ApiErrorCodes.AuthTokenExpired);
        }

        context.Items[ItemKey] = user;
        return (user, null);
    }

    /// <summary>获取当前用户；未通过校验时抛出 401。</summary>
    public async Task<User> GetRequiredAsync(CancellationToken cancellationToken = default)
    {
        var (user, error) = await TryLoadAsync(cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            throw new ApiException(401, error ?? Shared.ApiErrorCodes.AuthTokenExpired, "登录已失效，请重新登录。");
        }

        return user;
    }

    /// <summary>获取当前用户并要求管理员角色。</summary>
    public async Task<User> GetAdminAsync(CancellationToken cancellationToken = default)
    {
        var user = await GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        if (!Core.Security.PermissionRules.IsAdmin(user.Role))
        {
            throw ApiException.Forbidden(Shared.ApiErrorCodes.AuthForbidden, "需要管理员权限。");
        }

        return user;
    }
}
