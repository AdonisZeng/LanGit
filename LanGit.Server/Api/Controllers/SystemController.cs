using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 系统信息与健康检查。系统信息供所有登录用户判断客户端版本，
/// 健康检查仅管理员可见。
/// </summary>
[ApiController]
[Route("api/system")]
[Authorize]
public sealed class SystemController : ControllerBase
{
    private readonly AuthService _auth;
    private readonly SystemService _system;
    private readonly CurrentUserService _current;

    /// <summary>创建系统控制器。</summary>
    public SystemController(
        AuthService auth,
        SystemService system,
        CurrentUserService current)
    {
        _auth = auth;
        _system = system;
        _current = current;
    }

    /// <summary>返回版本、API 版本、SSH 端口与账户。</summary>
    [HttpGet("info")]
    public ActionResult<SystemInfoDto> Info()
    {
        return Ok(_auth.BuildSystemInfo());
    }

    /// <summary>执行健康检查。</summary>
    [HttpGet("health")]
    public async Task<ActionResult<HealthDto>> Health(CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _system.GetHealthAsync(cancellationToken).ConfigureAwait(false));
    }
}
