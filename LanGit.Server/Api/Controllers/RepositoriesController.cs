using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 仓库管理接口。读操作要求成员关系，管理操作要求管理员。
/// </summary>
[ApiController]
[Route("api/repos")]
[Authorize]
public sealed class RepositoriesController : ControllerBase
{
    private readonly RepositoryService _repos;
    private readonly CurrentUserService _current;

    /// <summary>创建仓库控制器。</summary>
    public RepositoriesController(RepositoryService repos, CurrentUserService current)
    {
        _repos = repos;
        _current = current;
    }

    /// <summary>列出当前用户可见的仓库。</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<RepositoryDto>>> List(CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _repos.ListVisibleAsync(
                user,
                cancellationToken,
                includeDeleting: false)
            .ConfigureAwait(false));
    }

    /// <summary>仓库详情与克隆信息。</summary>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<RepositoryDto>> Get(int id, CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _repos.GetAsync(user, id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// 创建仓库。管理员可建任意仓库；开发者建仓用于把本地已有仓库发布到服务端，
    /// 是否放行由服务端配置 config.json 的 AllowDeveloperCreateRepository 决定。
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<RepositoryDto>> Create(
        [FromBody] CreateRepositoryRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        var repo = await _repos.CreateAsync(actor, request, cancellationToken).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { id = repo.Id }, repo);
    }

    /// <summary>删除仓库（移入回收目录）。</summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _repos.DeleteAsync(admin, id, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>立即执行仓库维护。</summary>
    [HttpPost("{id:int}/maintenance")]
    public async Task<IActionResult> Maintenance(int id, CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _repos.MaintenanceAsync(admin, id, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>成员列表。</summary>
    [HttpGet("{id:int}/members")]
    public async Task<ActionResult<IReadOnlyList<RepoMemberDto>>> Members(
        int id,
        CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _repos.GetMembersAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>设置成员级别。</summary>
    [HttpPut("{id:int}/members/{userId:int}")]
    public async Task<IActionResult> SetMember(
        int id,
        int userId,
        [FromBody] SetMemberRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _repos.SetMemberAsync(admin, id, userId, request, cancellationToken)
            .ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>移除成员。</summary>
    [HttpDelete("{id:int}/members/{userId:int}")]
    public async Task<IActionResult> RemoveMember(
        int id,
        int userId,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _repos.RemoveMemberAsync(admin, id, userId, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>保护分支列表。</summary>
    [HttpGet("{id:int}/protection")]
    public async Task<ActionResult<IReadOnlyList<ProtectedBranchDto>>> Protection(
        int id,
        CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _repos.GetProtectionAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>覆盖保护分支列表。</summary>
    [HttpPut("{id:int}/protection")]
    public async Task<IActionResult> SetProtection(
        int id,
        [FromBody] List<ProtectedBranchDto> items,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _repos.SetProtectionAsync(admin, id, items, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
