using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LanGit.Server.Api.Controllers;

/// <summary>
/// 当前用户自己的 SSH 公钥管理。吊销采用软删除，允许自删后重传。
/// </summary>
[ApiController]
[Route("api/me/keys")]
[Authorize]
public sealed class MeKeysController : ControllerBase
{
    private readonly SshKeyService _keys;
    private readonly CurrentUserService _current;

    /// <summary>创建公钥控制器。</summary>
    public MeKeysController(SshKeyService keys, CurrentUserService current)
    {
        _keys = keys;
        _current = current;
    }

    /// <summary>列出自己的公钥。</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SshKeyDto>>> List(CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        var keys = await _keys.GetOwnKeysAsync(user.Id, cancellationToken).ConfigureAwait(false);
        return Ok(keys);
    }

    /// <summary>上传公钥。</summary>
    [HttpPost]
    public async Task<ActionResult<SshKeyDto>> Add(
        [FromBody] AddSshKeyRequest request,
        CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        var key = await _keys.AddOwnKeyAsync(user, request, cancellationToken).ConfigureAwait(false);
        return Ok(key);
    }

    /// <summary>删除自己的公钥（软删除）。</summary>
    [HttpDelete("{keyId:int}")]
    public async Task<IActionResult> Delete(int keyId, CancellationToken cancellationToken)
    {
        var user = await _current.GetRequiredAsync(cancellationToken).ConfigureAwait(false);
        await _keys.DeleteOwnKeyAsync(user, keyId, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
