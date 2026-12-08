using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 审计查询接口，要求管理员权限。
/// </summary>
[ApiController]
[Route("api/audit")]
[Authorize]
public sealed class AuditController : ControllerBase
{
    private readonly AuditService _audit;
    private readonly CurrentUserService _current;

    /// <summary>创建审计控制器。</summary>
    public AuditController(AuditService audit, CurrentUserService current)
    {
        _audit = audit;
        _current = current;
    }

    /// <summary>按仓库、用户、结果与时间范围分页查询审计。</summary>
    [HttpGet]
    public async Task<ActionResult<PagedResult<AuditEntryDto>>> Query(
        [FromQuery] int? repoId = null,
        [FromQuery] int? userId = null,
        [FromQuery] string? result = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = LanGitConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        var data = await _audit.QueryAsync(
                repoId,
                userId,
                result,
                from?.ToUniversalTime(),
                to?.ToUniversalTime(),
                page,
                pageSize,
                cancellationToken)
            .ConfigureAwait(false);
        return Ok(data);
    }
}
