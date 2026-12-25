using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using LanGit.Core.Constants;
using LanGit.Core.Paths;
using LanGit.Core.Security;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 仓库业务：创建、删除状态机、维护锁、成员与保护分支。
/// 建仓顺序为 git init → 安装 hooks → 提交数据库事务，避免“可见但无保护”的中间态。
/// </summary>
public sealed partial class RepositoryService
{
    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly AuditService _audit;
    private readonly HookService _hooks;
    private readonly LanPaths _paths;

    /// <summary>创建仓库服务。</summary>
    public RepositoryService(
        AppDbContext db,
        SettingsService settings,
        AuditService audit,
        HookService hooks)
    {
        _db = db;
        _settings = settings;
        _audit = audit;
        _hooks = hooks;
        _paths = settings.Paths;
    }

    /// <summary>列出当前用户可见的仓库；Admin 可见全部。</summary>
    public async Task<IReadOnlyList<RepositoryDto>> ListVisibleAsync(
        User user,
        CancellationToken cancellationToken = default,
        bool includeDeleting = true)
    {
        if (PermissionRules.IsAdmin(user.Role))
        {
            var query = _db.Repositories
                .AsNoTracking()
                .AsQueryable();
            if (!includeDeleting)
            {
                query = query.Where(x => x.State != nameof(RepositoryState.Deleting));
            }

            var all = await query
                .OrderBy(x => x.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return all.Select(x => ToDto(x, null)).ToList();
        }

        var memberRows = await (
                from repo in _db.Repositories.AsNoTracking()
                join member in _db.RepoMembers.AsNoTracking()
                    on repo.Id equals member.RepositoryId
                where member.UserId == user.Id
                      && (includeDeleting || repo.State != nameof(RepositoryState.Deleting))
                orderby repo.Name
                select new { Repo = repo, member.Access })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return memberRows
            .Select(row => ToDto(row.Repo, row.Access))
            .ToList();
    }

    /// <summary>获取仓库详情；非成员返回 perm.denied。</summary>
    public async Task<RepositoryDto> GetAsync(
        User user,
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        var repository = await _db.Repositories
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == repositoryId, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.RepoNotFound, "仓库不存在。");
        }

        if (PermissionRules.IsAdmin(user.Role))
        {
            return ToDto(repository, null);
        }

        var access = await _db.RepoMembers
            .AsNoTracking()
            .Where(x => x.RepositoryId == repositoryId && x.UserId == user.Id)
            .Select(x => x.Access)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!PermissionRules.CanRead(user.Role, access))
        {
            throw ApiException.Forbidden(ApiErrorCodes.PermDenied, "你无权访问该仓库。");
        }

        return ToDto(repository, access);
    }

    /// <summary>
    /// 新建仓库，并把发起者设为该仓库的 Maintainer。
    /// 管理员建仓不受限制；开发者建仓用于把本地已有仓库发布到服务端，
    /// 授予 Maintainer 是必需的——空仓库首推只能推默认分支，Write 级别推不上去。
    /// 是否允许开发者建仓由 <see cref="LanServerConfig.AllowDeveloperCreateRepository"/> 决定；
    /// 只读账号不参与建仓，否则它能借建仓把自己提升为 Maintainer。
    /// </summary>
    public async Task<RepositoryDto> CreateAsync(
        User actor,
        CreateRepositoryRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!PermissionRules.CanCreateRepository(actor.Role, _settings.Config.AllowDeveloperCreateRepository))
        {
            throw ApiException.Forbidden(
                ApiErrorCodes.RepoCreateForbidden,
                string.Equals(actor.Role, nameof(UserRole.ReadOnly), StringComparison.OrdinalIgnoreCase)
                    ? "只读账号不能新建仓库。"
                    : "当前服务器只允许管理员新建仓库，请联系管理员。");
        }

        if (!RepoName.TryNormalize(request.Name, out var name, out var nameError))
        {
            throw new ApiException(400, ApiErrorCodes.RepoInvalidName, nameError!);
        }

        var defaultBranch = string.IsNullOrWhiteSpace(request.DefaultBranch)
            ? LanGitConstants.DefaultBranch
            : request.DefaultBranch.Trim();
        if (!IsValidBranchName(defaultBranch))
        {
            throw ApiException.Validation("默认分支名不合法。");
        }

        var exists = await _db.Repositories
            .AnyAsync(x => x.Name == name, cancellationToken)
            .ConfigureAwait(false);
        if (exists)
        {
            throw ApiException.Conflict(ApiErrorCodes.RepoNameTaken, "仓库名已存在。");
        }

        var gitPath = _settings.ResolveGitPath();
        if (string.IsNullOrWhiteSpace(gitPath))
        {
            throw new ApiException(
                500,
                ApiErrorCodes.InternalError,
                "未找到 git.exe，请安装 Git for Windows 2.35.2 或更高版本。");
        }

        var diskPath = RepoName.BuildRepoPath(_paths.ReposDir, name);

        // 存储位置可迁移：旧位置可能还留着尚未搬走的同名裸仓库，必须一并拦住，
        // 否则会出现两份同名仓库、SSH 按名字解析到其中之一的分裂状态。
        foreach (var root in _paths.RepoRoots)
        {
            var candidate = RepoName.BuildRepoPath(root, name);
            if (Directory.Exists(candidate))
            {
                throw ApiException.Conflict(
                    ApiErrorCodes.RepoNameTaken,
                    string.Equals(root, _paths.ReposDir, StringComparison.OrdinalIgnoreCase)
                        ? "仓库目录已存在。"
                        : "仓库目录已存在于旧存储位置：" + candidate + "，请先完成存储迁移。");
            }
        }

        Directory.CreateDirectory(_paths.ReposDir);
        var initResult = await Infrastructure.ShellRunner.RunAsync(
                gitPath,
                new[] { "init", "--bare", "-b", defaultBranch, diskPath },
                30000,
                cancellationToken)
            .ConfigureAwait(false);
        if (initResult.ExitCode != 0)
        {
            TryDeleteDirectory(diskPath);
            throw new ApiException(
                500,
                ApiErrorCodes.InternalError,
                "git init 失败：" + initResult.Output);
        }

        await using var transaction = await _db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var repository = new Repository
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            DefaultBranch = defaultBranch,
            State = nameof(RepositoryState.Active),
            DiskPath = diskPath,
            CreatedAt = LanTime.NowText(),
            CreatedByUserId = actor.Id,
        };

        try
        {
            _db.Repositories.Add(repository);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _db.ProtectedBranches.Add(new ProtectedBranch
            {
                RepositoryId = repository.Id,
                Pattern = defaultBranch,
                BlockDirectPush = true,
                BlockForcePush = true,
            });
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // hooks 必须在事务提交前落盘：提交后仓库才对 SSH 可见。
            await _hooks.InstallAsync(repository.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            TryDeleteDirectory(diskPath);
            TryDeleteDirectory(_hooks.GetHookDirectory(repository.Id));
            throw;
        }

        _db.Entry(repository).State = EntityState.Detached;

        // 管理员无需成员关系即可访问全部仓库，只有开发者需要显式授权。
        if (!PermissionRules.IsAdmin(actor.Role))
        {
            await GrantOwnerAccessAsync(repository.Id, actor, cancellationToken).ConfigureAwait(false);
        }

        await _audit.WriteAsync(
                AuditAction.RepoCreate,
                AuditResult.Success,
                actor,
                repository,
                reason: $"创建仓库 {repository.Name}，默认分支 {defaultBranch}",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ToDto(repository, null);
    }

    /// <summary>
    /// 删除仓库：置 Deleting → 等待独占锁 → 移入回收站 → 删除数据库记录。
    /// 锁等待超时保持 Deleting 并返回 repo.deleting。
    /// </summary>
    public async Task DeleteAsync(
        User actor,
        int repositoryId,
        CancellationToken cancellationToken = default,
        TimeSpan? lockTimeout = null)
    {
        var repository = await _db.Repositories
            .FirstOrDefaultAsync(x => x.Id == repositoryId, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.RepoNotFound, "仓库不存在。");
        }

        var wasDeleting = string.Equals(
            repository.State,
            nameof(RepositoryState.Deleting),
            StringComparison.Ordinal);
        if (!wasDeleting)
        {
            repository.State = nameof(RepositoryState.Deleting);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var exclusive = await AcquireExclusiveLockAsync(
                repository.Id,
                lockTimeout ?? TimeSpan.FromSeconds(60),
                cancellationToken)
            .ConfigureAwait(false);
        if (exclusive is null)
        {
            throw ApiException.Conflict(
                ApiErrorCodes.RepoDeleting,
                "仍有进行中的 Git 会话，仓库将在稍后删除。");
        }

        // 另一个并发的删除请求可能已经完成并删掉数据库行，避免重复搬运/重复审计。
        if (!await _db.Repositories
                .AnyAsync(x => x.Id == repositoryId, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        Directory.CreateDirectory(_paths.TrashDir);
        var trashTarget = Path.Combine(
            _paths.TrashDir,
            repository.Name + "-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".git");

        try
        {
            if (Directory.Exists(repository.DiskPath))
            {
                // 仓库可能已在别的磁盘上，回收目录与它未必同卷，必须走跨卷安全搬运。
                var warning = Infrastructure.DirectoryMover.Move(repository.DiskPath, trashTarget);
                if (warning is not null)
                {
                    _settings.Logger.Warn(warning);
                }
            }
        }
        catch (Exception ex)
        {
            if (!wasDeleting)
            {
                repository.State = nameof(RepositoryState.Active);
                await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw new ApiException(
                500,
                ApiErrorCodes.InternalError,
                "移动仓库到回收目录失败：" + ex.Message);
        }

        _db.ProtectedBranches.RemoveRange(
            _db.ProtectedBranches.Where(x => x.RepositoryId == repositoryId));
        _db.RepoMembers.RemoveRange(
            _db.RepoMembers.Where(x => x.RepositoryId == repositoryId));
        _db.Repositories.Remove(repository);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        TryDeleteDirectory(_hooks.GetHookDirectory(repositoryId));

        try
        {
            await _audit.WriteAsync(
                    AuditAction.RepoDelete,
                    AuditResult.Success,
                    actor,
                    repository,
                    reason: "删除仓库 " + repository.Name,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 仓库已经搬走且数据库行已删除，审计失败不能再把删除报成失败。
            _settings.Logger.Warn($"仓库 {repository.Name} 已删除，但写审计失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 维护仓库：置 Maintaining → 独占锁等待在途会话 → git gc → 恢复 Active。
    /// 失败时务必回滚状态，避免仓库永久不可写。
    /// </summary>
    public async Task MaintenanceAsync(
        User actor,
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        var repository = await _db.Repositories
            .FirstOrDefaultAsync(x => x.Id == repositoryId, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.RepoNotFound, "仓库不存在。");
        }

        var previousState = repository.State;
        repository.State = nameof(RepositoryState.Maintaining);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await using var exclusive = await AcquireExclusiveLockAsync(
                repositoryId,
                TimeSpan.FromSeconds(30),
                cancellationToken)
            .ConfigureAwait(false);
        if (exclusive is null)
        {
            repository.State = previousState;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw ApiException.Conflict(ApiErrorCodes.RepoLocked, "仓库仍有进行中的会话，请稍后重试。");
        }

        var gitPath = _settings.ResolveGitPath();
        var diskPath = ResolveDiskPath(repository);
        try
        {
            var result = await Infrastructure.ShellRunner.RunAsync(
                    gitPath,
                    new[] { "-C", diskPath, "gc", "--prune=now" },
                    300000,
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(result.Output);
            }

            repository.State = nameof(RepositoryState.Active);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _settings.Logger.Info($"仓库 {repository.Name} 维护完成。");
        }
        catch (Exception ex)
        {
            repository.State = nameof(RepositoryState.Active);
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            _settings.Logger.Error($"仓库 {repository.Name} 维护失败：{ex.Message}");
            throw new ApiException(
                500,
                ApiErrorCodes.InternalError,
                "仓库维护失败：" + ex.Message);
        }
    }

    /// <summary>查询成员列表。</summary>
    public async Task<IReadOnlyList<RepoMemberDto>> GetMembersAsync(
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        await EnsureRepositoryExistsAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        return await (
                from member in _db.RepoMembers.AsNoTracking()
                join user in _db.Users.AsNoTracking() on member.UserId equals user.Id
                where member.RepositoryId == repositoryId
                orderby user.UserName
                select new RepoMemberDto(user.Id, user.UserName, user.DisplayName, member.Access))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>设置成员级别；ReadOnly 用户只能被授予 Read。</summary>
    public async Task SetMemberAsync(
        User actor,
        int repositoryId,
        int userId,
        SetMemberRequest request,
        CancellationToken cancellationToken = default)
    {
        var repository = await EnsureRepositoryExistsAsync(repositoryId, cancellationToken)
            .ConfigureAwait(false);
        var user = await _db.Users
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.UserNotFound, "用户不存在。");
        }

        var grantError = PermissionRules.ValidateMemberGrant(user.Role, request.Access);
        if (grantError is not null)
        {
            throw ApiException.Validation(grantError);
        }

        if (!RoleText.TryParseAccess(request.Access, out var access))
        {
            throw ApiException.Validation("成员级别不合法。");
        }

        var member = await _db.RepoMembers
            .FirstOrDefaultAsync(
                x => x.RepositoryId == repositoryId && x.UserId == userId,
                cancellationToken)
            .ConfigureAwait(false);
        if (member is null)
        {
            _db.RepoMembers.Add(new RepoMember
            {
                RepositoryId = repositoryId,
                UserId = userId,
                Access = access.ToString(),
                CreatedAt = LanTime.NowText(),
            });
        }
        else
        {
            member.Access = access.ToString();
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
                AuditAction.MemberChange,
                AuditResult.Success,
                actor,
                repository,
                reason: $"用户 {user.UserName} 的成员级别设为 {access}",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>移除成员。</summary>
    public async Task RemoveMemberAsync(
        User actor,
        int repositoryId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var repository = await EnsureRepositoryExistsAsync(repositoryId, cancellationToken)
            .ConfigureAwait(false);
        var member = await _db.RepoMembers
            .FirstOrDefaultAsync(
                x => x.RepositoryId == repositoryId && x.UserId == userId,
                cancellationToken)
            .ConfigureAwait(false);
        if (member is null)
        {
            return;
        }

        _db.RepoMembers.Remove(member);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
                AuditAction.MemberChange,
                AuditResult.Success,
                actor,
                repository,
                reason: $"移除成员用户 {userId}",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>查询保护分支。</summary>
    public async Task<IReadOnlyList<ProtectedBranchDto>> GetProtectionAsync(
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        await EnsureRepositoryExistsAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        return await _db.ProtectedBranches
            .AsNoTracking()
            .Where(x => x.RepositoryId == repositoryId)
            .OrderBy(x => x.Id)
            .Select(x => new ProtectedBranchDto(x.Pattern, x.BlockDirectPush, x.BlockForcePush))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>覆盖保护分支列表。</summary>
    public async Task SetProtectionAsync(
        User actor,
        int repositoryId,
        IReadOnlyList<ProtectedBranchDto> items,
        CancellationToken cancellationToken = default)
    {
        var repository = await EnsureRepositoryExistsAsync(repositoryId, cancellationToken)
            .ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Pattern) || !IsValidBranchName(item.Pattern.Trim()))
            {
                throw ApiException.Validation($"保护分支名不合法：{item.Pattern}");
            }

            if (!seen.Add(item.Pattern.Trim()))
            {
                throw ApiException.Validation($"保护分支重复：{item.Pattern}");
            }
        }

        var existing = await _db.ProtectedBranches
            .Where(x => x.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        _db.ProtectedBranches.RemoveRange(existing);
        foreach (var item in items)
        {
            _db.ProtectedBranches.Add(new ProtectedBranch
            {
                RepositoryId = repositoryId,
                Pattern = item.Pattern.Trim(),
                BlockDirectPush = item.BlockDirectPush,
                BlockForcePush = item.BlockForcePush,
            });
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
                AuditAction.ProtectionChange,
                AuditResult.Success,
                actor,
                repository,
                reason: "保护分支：" + string.Join(", ", items.Select(x => x.Pattern)),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>刷新仓库大小与最后提交时间缓存。</summary>
    public async Task RefreshStatsAsync(
        int? repositoryId = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.Repositories.AsQueryable();
        if (repositoryId is not null)
        {
            query = query.Where(x => x.Id == repositoryId);
        }

        var repositories = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        var gitPath = _settings.ResolveGitPath();
        foreach (var repository in repositories)
        {
            try
            {
                var diskPath = ResolveDiskPath(repository);
                var size = await Task.Run(() => CalculateDirectorySize(diskPath), cancellationToken)
                    .ConfigureAwait(false);
                repository.SizeBytes = size;

                if (!string.IsNullOrWhiteSpace(gitPath))
                {
                    var result = await Infrastructure.ShellRunner.RunAsync(
                            gitPath,
                            new[] { "-C", diskPath, "log", "-1", "--format=%cI", "--all" },
                            15000,
                            cancellationToken)
                        .ConfigureAwait(false);
                    repository.LastCommitAt = result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output)
                        ? result.Output
                        : null;
                }
            }
            catch (Exception ex)
            {
                _settings.Logger.Warn($"刷新仓库 {repository.Name} 统计失败：{ex.Message}");
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 把建仓发起者设为该仓库的 Maintainer。空仓库首推必须是默认分支，
    /// 而 Write 级别只能推默认分支之外的分支会被拒绝，因此发布者至少要是 Maintainer。
    /// 授予前过一遍 <see cref="PermissionRules.ValidateMemberGrant"/>：角色不允许 Maintainer 时
    /// 降级为 Read，保证“角色上限”这条不变式在服务端始终成立，而不只依赖入口处的拦截。
    /// </summary>
    private async Task GrantOwnerAccessAsync(
        int repositoryId,
        User actor,
        CancellationToken cancellationToken)
    {
        var access = PermissionRules.ValidateMemberGrant(actor.Role, LanGitConstants.PublishOwnerAccess) is null
            ? LanGitConstants.PublishOwnerAccess
            : nameof(RepoAccess.Read);

        var existing = await _db.RepoMembers
            .FirstOrDefaultAsync(
                x => x.RepositoryId == repositoryId && x.UserId == actor.Id,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            _db.RepoMembers.Add(new RepoMember
            {
                RepositoryId = repositoryId,
                UserId = actor.Id,
                Access = access,
                CreatedAt = LanTime.NowText(),
            });
        }
        else
        {
            existing.Access = access;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仓库数量统计。</summary>
    public Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        return _db.Repositories.CountAsync(cancellationToken);
    }

    /// <summary>返回全部仓库主键，供 hooks 巡检使用。</summary>
    public Task<List<int>> GetAllIdsAsync(CancellationToken cancellationToken = default)
    {
        return _db.Repositories.AsNoTracking().Select(x => x.Id).ToListAsync(cancellationToken);
    }

    /// <summary>返回停留在 Deleting 状态的仓库主键，供后台任务继续清理。</summary>
    public Task<List<int>> GetPendingDeletionIdsAsync(CancellationToken cancellationToken = default)
    {
        return _db.Repositories
            .AsNoTracking()
            .Where(x => x.State == nameof(RepositoryState.Deleting))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>构造客户端看到的仓库 DTO。</summary>
    private RepositoryDto ToDto(Repository repository, string? access)
    {
        var host = Environment.MachineName;
        var cloneUrl =
            $"ssh://{_settings.Config.SshUser}@{host}:{_settings.Config.SshPort}/{repository.Name}.git";
        return new RepositoryDto(
            repository.Id,
            repository.Name,
            repository.Description,
            repository.DefaultBranch,
            repository.State,
            access,
            cloneUrl,
            repository.SizeBytes,
            repository.LastCommitAt,
            repository.CreatedAt,
            repository.DiskPath);
    }

    private async Task<Repository> EnsureRepositoryExistsAsync(
        int repositoryId,
        CancellationToken cancellationToken)
    {
        var repository = await _db.Repositories
            .FirstOrDefaultAsync(x => x.Id == repositoryId, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            throw ApiException.NotFound(ApiErrorCodes.RepoNotFound, "仓库不存在。");
        }

        return repository;
    }

    /// <summary>
    /// 以独占方式打开会话锁，等待在途 Agent 会话结束。
    /// 返回 null 表示超时；调用方必须继续维持 Deleting/Maintaining 状态。
    /// </summary>
    private Task<FileStream?> AcquireExclusiveLockAsync(
        int repositoryId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        return RepositoryLock.TryAcquireExclusiveAsync(_paths.LocksDir, repositoryId, timeout, cancellationToken);
    }

    /// <summary>
    /// 取仓库的真实落盘目录：优先用库里的 DiskPath，为空时回退到当前仓库根目录 + 仓库名。
    /// 存储位置可迁移，任何拼接都要以 DiskPath 为准，不能假定它一定在当前根目录下。
    /// </summary>
    private string ResolveDiskPath(Repository repository)
    {
        return string.IsNullOrWhiteSpace(repository.DiskPath)
            ? RepoName.BuildRepoPath(_paths.ReposDir, repository.Name)
            : repository.DiskPath;
    }

    private static long CalculateDirectorySize(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch
            {
                // 统计是估算值，个别文件被占用时忽略。
            }
        }

        return total;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 清理失败留给管理员手动处理。
        }
    }

    /// <summary>一期保护规则按精确分支名处理，仅做基础白名单校验。</summary>
    private static bool IsValidBranchName(string name)
    {
        return BranchNameRegex().IsMatch(name)
               && !name.Contains("..", StringComparison.Ordinal)
               && !name.EndsWith('/')
               && !name.EndsWith('.');
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._/-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex BranchNameRegex();
}
