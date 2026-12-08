using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 用户管理接口，全部要求管理员权限。
/// </summary>
[ApiController]
[Route("api/users")]
[Authorize]
public sealed class UsersController : ControllerBase
{
    private readonly UserService _users;
    private readonly SshKeyService _keys;
    private readonly CurrentUserService _current;

    /// <summary>创建用户控制器。</summary>
    public UsersController(UserService users, SshKeyService keys, CurrentUserService current)
    {
        _users = users;
        _keys = keys;
        _current = current;
    }

    /// <summary>分页列出用户。</summary>
    [HttpGet]
    public async Task<ActionResult<PagedResult<UserDto>>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = LanGitConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _users.ListAsync(page, pageSize, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>创建用户。</summary>
    [HttpPost]
    public async Task<ActionResult<UserDto>> Create(
        [FromBody] CreateUserRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        var user = await _users.CreateAsync(admin, request, cancellationToken).ConfigureAwait(false);
        return Ok(user);
    }

    /// <summary>修改用户资料、角色与启停状态。</summary>
    [HttpPut("{id:int}")]
    public async Task<ActionResult<UserDto>> Update(
        int id,
        [FromBody] UpdateUserRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _users.UpdateAsync(admin, id, request, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>重置用户密码为临时密码。</summary>
    [HttpPost("{id:int}/reset-password")]
    public async Task<ActionResult<ResetPasswordResult>> ResetPassword(
        int id,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _users.ResetPasswordAsync(admin, id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>查看指定用户的公钥（包括已吊销）。</summary>
    [HttpGet("{id:int}/keys")]
    public async Task<ActionResult<IReadOnlyList<SshKeyDto>>> Keys(
        int id,
        CancellationToken cancellationToken)
    {
        await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        return Ok(await _keys.GetKeysForAdminAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>管理员软吊销公钥。</summary>
    [HttpDelete("{id:int}/keys/{keyId:int}")]
    public async Task<IActionResult> RevokeKey(
        int id,
        int keyId,
        CancellationToken cancellationToken)
    {
        var admin = await _current.GetAdminAsync(cancellationToken).ConfigureAwait(false);
        await _keys.AdminRevokeAsync(admin, id, keyId, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
