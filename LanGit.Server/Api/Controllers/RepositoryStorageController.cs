using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>仓库存储位置请求。</summary>
public sealed record RepositoryStorageRequest(string Root, bool MoveExisting = true);

/// <summary>
/// 仓库存储位置管理。仅管理员可读写：改错路径会让全部仓库不可访问。
/// </summary>
[ApiController]
[Route("api/system/repository-storage")]
[Authorize]
public sealed class RepositoryStorageController : ControllerBase
{
    private readonly RepositoryStorageService _storage;
    private readonly CurrentUserService _current;

    /// <summary>创建存储位置控制器。</summary>
    public RepositoryStorageController(RepositoryStorageService storage, CurrentUserService current)
    {
        _storage = storage;
        _current = current;
    }

    /// <summary>读取当前存储位置与待迁移仓库。</summary>
    [HttpGet]
    public async Task<ActionResult> Get(CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _storage.BuildStatusAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>探测目标位置是否可用，不修改任何配置。</summary>
    [HttpGet("check")]
    public async Task<ActionResult<StorageCheckDto>> Check([FromQuery] string root, CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _storage.ProbeAsync(root, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>切换存储位置；MoveExisting 为 true 时把已有仓库一并搬过去。</summary>
    [HttpPut]
    public async Task<ActionResult<StorageMigrationResultDto>> Put(
        [FromBody] RepositoryStorageRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        var result = await _storage
            .MigrateAsync(admin, request.Root, request.MoveExisting, cancellationToken)
            .ConfigureAwait(false);
        return Ok(result);
    }

    /// <summary>把还没搬完的仓库继续搬到当前存储位置。</summary>
    [HttpPost("retry")]
    public async Task<ActionResult> Retry(CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        var moved = await _storage.RetryPendingAsync(cancellationToken).ConfigureAwait(false);
        if (moved > 0)
        {
            await _storage.WriteMigrationAuditAsync(
                    admin,
                    _storage.CurrentRoot,
                    moved,
                    0,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var status = await _storage.BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { moved, status });
    }
}
