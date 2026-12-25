using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 登录、当前用户与改密接口。登录是唯一匿名接口。
/// </summary>
[ApiController]
[Route("api/auth")]
[Authorize]
public sealed class AuthController : ControllerBase
{
    private readonly AuthService _auth;
    private readonly CurrentUserService _current;

    /// <summary>创建认证控制器。</summary>
    public AuthController(AuthService auth, CurrentUserService current)
    {
        _auth = auth;
        _current = current;
    }

    /// <summary>用户名密码登录。</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> Login(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var response = await _auth.LoginAsync(request, clientIp, cancellationToken)
            .ConfigureAwait(false);
        return Ok(response);
    }

    /// <summary>返回当前用户信息。</summary>
    [HttpGet("me")]
    public async Task<ActionResult<UserDto>> Me(CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        return Ok(UserService.ToDto(user));
    }

    /// <summary>用当前有效 Token 续期，返回新的 12 小时会话。</summary>
    [HttpPost("refresh")]
    public async Task<ActionResult<LoginResponse>> Refresh(CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _auth.RefreshAsync(user, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>修改自己的密码，返回新 Token 以保持会话可用。</summary>
    [HttpPost("password")]
    public async Task<ActionResult<LoginResponse>> ChangePassword(
        [FromBody] ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        var response = await _auth.ChangePasswordAsync(user, request, cancellationToken)
            .ConfigureAwait(false);
        return Ok(response);
    }
}
