using System.Diagnostics;
using LanGit.Core.Paths;
using LanGit.Server.Api;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>一个已入库仓库当前落盘位置的快照。</summary>
public sealed record StorageLocationDto(int RepositoryId, string Name, string DiskPath, long? SizeBytes);

/// <summary>仓库存储位置的可用性探测结果。</summary>
public sealed record StorageCheckDto(
    string CurrentRoot,
    string Target,
    int RepositoryCount,
    int PendingCount,
    bool SourceExists,
    bool SourceWritable,
    long TargetFreeBytes,
    bool TargetWritable,
    string? Detail);

/// <summary>单个仓库的迁移结果。</summary>
public sealed record StorageMigrationItemDto(int RepositoryId, string Name, string Source, string Target, bool Moved, string? Error);

/// <summary>整体迁移结果。Success 为 false 表示还有仓库留在原位置，它们仍被 Agent 放行。</summary>
public sealed record StorageMigrationResultDto(
    bool Success,
    string Target,
    int Moved,
    int Preserved,
    IReadOnlyList<StorageMigrationItemDto> Items,
    IReadOnlyList<string> Messages);

/// <summary>
/// 仓库存储位置管理：改根目录、把已有裸仓库搬到新位置、把新位置同步给 Agent 与 ACL。
/// 设计要点：
/// 1) 逻辑库与物理位置解耦，仓库以数据库中的 DiskPath 为准，改根目录本身不搬数据；
/// 2) 迁移逐个仓库加会话锁后 Directory.Move，失败就留在原处，绝不半搬；
/// 3) 只要还有仓库在旧位置，旧根目录继续写进 agent.json，避免 Agent 误判越界；
/// 4) 崩溃恢复只做“按名字找回”：DiskPath 不存在但新根目录下有同名裸仓库时直接改指向。
/// </summary>
public sealed class RepositoryStorageService
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private readonly AppDbContext _db;
    private readonly SettingsService _settings;
    private readonly AuditService _audit;
    private readonly LanPaths _paths;

    /// <summary>创建存储管理服务。</summary>
    public RepositoryStorageService(AppDbContext db, SettingsService settings, AuditService audit)
    {
        _db = db;
        _settings = settings;
        _audit = audit;
        _paths = settings.Paths;
    }

    /// <summary>默认（历史）仓库根目录。</summary>
    public string DefaultRoot => _paths.DefaultReposDir;

    /// <summary>当前仓库根目录。</summary>
    public string CurrentRoot => _paths.ReposDir;

    /// <summary>仍在使用的旧仓库根目录。</summary>
    public IReadOnlyList<string> LegacyRoots => _paths.LegacyReposRoots;

    /// <summary>列出全部仓库的落盘位置。</summary>
    public async Task<IReadOnlyList<StorageLocationDto>> ListLocationsAsync(CancellationToken cancellationToken = default)
    {
        return await _db.Repositories
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new StorageLocationDto(x.Id, x.Name, x.DiskPath, x.SizeBytes))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>列出不在当前根目录下的仓库，它们需要迁移才能完全搬到新位置。</summary>
    public async Task<IReadOnlyList<StorageLocationDto>> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        var rows = await ListLocationsAsync(cancellationToken).ConfigureAwait(false);
        return rows.Where(x => !IsUnder(_paths.ReposDir, x.DiskPath)).ToList();
    }

    /// <summary>界面与 API 共用的存储位置概览。</summary>
    public async Task<object> BuildStatusAsync(CancellationToken cancellationToken = default)
    {
        var pending = await GetPendingAsync(cancellationToken).ConfigureAwait(false);
        return new
        {
            root = CurrentRoot,
            defaultRoot = DefaultRoot,
            legacyRoots = LegacyRoots,
            pendingCount = pending.Count,
            pending = pending.Select(x => new { x.RepositoryId, x.Name, x.DiskPath }).ToList(),
        };
    }

    /// <summary>记录一次存储迁移审计，供界面与 API 共用。</summary>
    public Task WriteMigrationAuditAsync(
        User? actor,
        string target,
        int moved,
        int preserved,
        CancellationToken cancellationToken = default)
    {
        return WriteAuditAsync(actor, target, moved, preserved, cancellationToken);
    }

    /// <summary>检查目标目录：非空、与当前根目录不同、不与任何已有仓库目录互相嵌套。</summary>
    public async Task<(bool Ok, string? Error)> ValidateTargetAsync(string target, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return (false, "仓库存储位置不能为空。");
        }

        string full;
        try
        {
            full = Path.GetFullPath(target.Trim());
        }
        catch (Exception ex)
        {
            return (false, "路径不合法：" + ex.Message);
        }

        if (string.Equals(Trim(full), Trim(_paths.ReposDir), StringComparison.OrdinalIgnoreCase))
        {
            return (false, "目标位置与当前仓库存储位置相同。");
        }

        if (IsUnder(full, _paths.ReposDir) || IsUnder(_paths.ReposDir, full))
        {
            return (false, "目标位置不能与当前仓库存储位置互相嵌套。");
        }

        var existing = await _db.Repositories
            .AsNoTracking()
            .Select(x => x.DiskPath)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var diskPath in existing)
        {
            if (IsUnder(full, diskPath) || IsUnder(diskPath, full))
            {
                return (false, "目标位置与已有仓库目录互相嵌套：" + diskPath);
            }
        }

        return (true, null);
    }

    /// <summary>探测目标位置：可写性、可用空间，以及还有多少仓库需要搬。</summary>
    public async Task<StorageCheckDto> ProbeAsync(string target, CancellationToken cancellationToken = default)
    {
        var root = _paths.ReposDir;
        var count = await _db.Repositories.CountAsync(cancellationToken).ConfigureAwait(false);
        var pending = (await GetPendingAsync(cancellationToken).ConfigureAwait(false)).Count;
        var sourceExists = Directory.Exists(root);
        var sourceWritable = sourceExists && IsWritable(root);

        long freeBytes = 0;
        var targetWritable = false;
        string? detail = null;
        try
        {
            var full = string.IsNullOrWhiteSpace(target) ? root : Path.GetFullPath(target.Trim());
            Directory.CreateDirectory(full);
            targetWritable = IsWritable(full);
            var volume = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(volume))
            {
                freeBytes = new DriveInfo(volume).AvailableFreeSpace;
            }
        }
        catch (Exception ex)
        {
            detail = "目标位置不可用：" + ex.Message;
        }

        if (!sourceExists)
        {
            detail = Append(detail, "当前仓库目录不存在：" + root);
        }

        if (pending > 0)
        {
            detail = Append(detail, $"有 {pending} 个仓库不在当前位置，可执行迁移把它们搬过去。");
        }

        return new StorageCheckDto(
            root, target, count, pending, sourceExists, sourceWritable, freeBytes, targetWritable, detail);
    }

    /// <summary>
    /// 把仓库根目录切到目标位置，并（可选）把已有仓库逐个搬过去。
    /// 单个仓库失败不会中断整体：搬成功的改 DiskPath，搬不动的留在原处，旧目录继续对 Agent 放行。
    /// </summary>
    public async Task<StorageMigrationResultDto> MigrateAsync(
        User? actor,
        string target,
        bool moveExisting,
        CancellationToken cancellationToken = default)
    {
        var (ok, error) = await ValidateTargetAsync(target, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            throw new ApiException(400, ApiErrorCodes.RepoStorageInvalid, error!);
        }

        var fullTarget = Path.GetFullPath(target.Trim());
        try
        {
            Directory.CreateDirectory(fullTarget);
            EnsureWritable(fullTarget);
        }
        catch (Exception ex)
        {
            throw new ApiException(
                400,
                ApiErrorCodes.RepoStorageUnavailable,
                "目标位置不可写：" + ex.Message);
        }

        var previousRoot = _paths.ReposDir;
        var items = moveExisting
            ? await MoveRepositoriesAsync(fullTarget, cancellationToken).ConfigureAwait(false)
            : new List<StorageMigrationItemDto>();

        var messages = new List<string>();
        var moved = items.Count(x => x.Moved);
        var preserved = items.Count(x => !x.Moved);

        await ApplyRootAsync(fullTarget, previousRoot, messages, cancellationToken).ConfigureAwait(false);

        var remaining = await GetPendingAsync(cancellationToken).ConfigureAwait(false);
        messages.Insert(0, preserved == 0
            ? $"仓库存储位置已切换为 {fullTarget}。"
            : $"仓库存储位置已切换为 {fullTarget}，{preserved} 个仓库留在原位置，Agent 仍允许访问这些旧目录。");
        if (remaining.Count > 0)
        {
            messages.Add($"仍有 {remaining.Count} 个仓库不在当前位置，可稍后再次迁移补齐。");
        }

        await WriteAuditAsync(actor, fullTarget, moved, preserved, cancellationToken).ConfigureAwait(false);
        _settings.Logger.Info(string.Join("；", messages));
        return new StorageMigrationResultDto(preserved == 0, fullTarget, moved, preserved, items, messages);
    }

    /// <summary>
    /// 继续把还没搬到当前根目录的仓库搬完。供后台任务与界面“继续迁移”共用，失败只记录不抛出。
    /// </summary>
    public async Task<int> RetryPendingAsync(CancellationToken cancellationToken = default)
    {
        var pending = await GetPendingAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return 0;
        }

        var root = _paths.ReposDir;
        var items = await MoveRepositoriesAsync(root, cancellationToken).ConfigureAwait(false);
        var messages = new List<string>();
        await ApplyRootAsync(root, root, messages, cancellationToken).ConfigureAwait(false);
        var moved = items.Count(x => x.Moved);
        if (moved > 0)
        {
            _settings.Logger.Info($"已把 {moved} 个仓库补搬到 {root}。");
        }

        return moved;
    }

    /// <summary>
    /// 崩溃恢复：DiskPath 指向的目录不存在、但当前根目录下有同名裸仓库时，直接把记录指回它。
    /// 迁移中途断电时会出现“目录已搬、数据库没来得及改”的状态，靠这一步自愈。
    /// </summary>
    public async Task<int> RepairMissingPathsAsync(CancellationToken cancellationToken = default)
    {
        var repositories = await _db.Repositories.ToListAsync(cancellationToken).ConfigureAwait(false);
        var repaired = 0;
        foreach (var repository in repositories)
        {
            if (string.IsNullOrWhiteSpace(repository.DiskPath) || Directory.Exists(repository.DiskPath))
            {
                continue;
            }

            var candidate = RepoName.BuildRepoPath(_paths.ReposDir, repository.Name);
            if (string.Equals(Trim(candidate), Trim(repository.DiskPath), StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(candidate))
            {
                continue;
            }

            _settings.Logger.Warn(
                $"仓库 {repository.Name} 的目录已不在 {repository.DiskPath}，按同名目录重新指向 {candidate}。");
            repository.DiskPath = candidate;
            repaired++;
        }

        if (repaired > 0)
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return repaired;
    }

    /// <summary>逐个仓库迁移：加独占锁 → 移动目录 → 更新 DiskPath。</summary>
    private async Task<List<StorageMigrationItemDto>> MoveRepositoriesAsync(string targetRoot, CancellationToken cancellationToken)
    {
        var items = new List<StorageMigrationItemDto>();
        var repositories = await _db.Repositories
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var repository in repositories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(repository.State, nameof(RepositoryState.Deleting), StringComparison.Ordinal))
            {
                items.Add(Skip(repository, targetRoot, "仓库正在删除，跳过。"));
                continue;
            }

            if (IsUnder(targetRoot, repository.DiskPath))
            {
                continue;
            }

            var targetPath = RepoName.BuildRepoPath(targetRoot, repository.Name);
            if (!Directory.Exists(repository.DiskPath))
            {
                items.Add(Skip(repository, targetRoot, "源目录不存在，记录保持原样。"));
                continue;
            }

            if (Directory.Exists(targetPath))
            {
                items.Add(Skip(repository, targetRoot, "目标位置已有同名目录，未覆盖。"));
                continue;
            }

            // 独占锁成功才说明没有在途的 clone/push；此时搬目录不会破坏正在进行的会话。
            await using var exclusive = await RepositoryLock.TryAcquireExclusiveAsync(
                    _paths.LocksDir, repository.Id, LockTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (exclusive is null)
            {
                items.Add(Skip(repository, targetRoot, "仍有进行中的 Git 会话，稍后可重试。"));
                continue;
            }

            var source = repository.DiskPath;
            try
            {
                Directory.CreateDirectory(targetRoot);
                var warning = Infrastructure.DirectoryMover.Move(source, targetPath);
                if (warning is not null)
                {
                    _settings.Logger.Warn(warning);
                }

                repository.DiskPath = targetPath;
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _settings.Logger.Info($"仓库 {repository.Name} 已迁移到 {targetPath}。");
                items.Add(new StorageMigrationItemDto(repository.Id, repository.Name, source, targetPath, true, null));
            }
            catch (Exception ex)
            {
                _settings.Logger.Error($"仓库 {repository.Name} 迁移失败：{ex.Message}");
                items.Add(new StorageMigrationItemDto(
                    repository.Id, repository.Name, source, targetPath, false, ex.Message));
            }
        }

        return items;
    }

    /// <summary>
    /// 把新根目录写入 config.json、agent.json 与 ACL，并把仍被占用或未搬完的旧目录登记为遗留根目录。
    /// 这是“Agent 不会把旧位置仓库误判为越界”的唯一保证点。
    /// </summary>
    private async Task ApplyRootAsync(
        string target,
        string previousRoot,
        List<string> messages,
        CancellationToken cancellationToken)
    {
        // 旧根目录不累加，每次按磁盘现状重算：
        // 全部搬完后旧目录自然消失，不会留下越权的写入落点。
        var legacy = new List<string>();
        if (!string.Equals(Trim(previousRoot), Trim(target), StringComparison.OrdinalIgnoreCase)
            && HasRepositories(previousRoot))
        {
            legacy.Add(previousRoot);
        }

        var locations = await ListLocationsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var location in locations)
        {
            if (IsUnder(target, location.DiskPath))
            {
                continue;
            }

            // 没搬走的仓库必须让 Agent 继续放行：登记仓库目录与其上级目录，
            // 前者用于按 DiskPath 精确匹配，后者兼容 Agent 用 GIT_DIR 反查仓库的场景。
            legacy.Add(location.DiskPath);
            var parent = Path.GetDirectoryName(location.DiskPath);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                legacy.Add(parent);
            }
        }

        _paths.SetReposRoot(target, legacy);
        _settings.Config.ReposRoot = target;
        _settings.Config.LegacyReposRoots = _paths.LegacyReposRoots.ToList();
        await _settings.SaveConfigAsync(cancellationToken).ConfigureAwait(false);
        messages.Add("config.json 已更新仓库存储位置。");

        try
        {
            var agentConfig = AgentConfig.FromPaths(_paths, _settings.ResolveGitPath(), _settings.Config.SshUser);
            agentConfig.Save(_paths.AgentConfigPath);
            messages.Add("agent.json 已更新，SSH 会话按新位置放行。");
        }
        catch (Exception ex)
        {
            messages.Add("警告：写入 agent.json 失败，请在设置页重新应用 SSH 配置：" + ex.Message);
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                GrantSshUserModify(target, _settings.Config.SshUser, messages);
            }
            catch (Exception ex)
            {
                messages.Add("警告：设置 ACL 失败，请在设置页重新应用 SSH 配置：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// 用 icacls 增量授权：保留继承，只追加 SSH 账户的修改权限，与默认位置 &lt;根目录&gt;\repos 的授权一致。
    /// </summary>
    private void GrantSshUserModify(string directory, string userName, List<string> messages)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        var startInfo = new ProcessStartInfo
        {
            FileName = "icacls.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(directory);
        startInfo.ArgumentList.Add("/grant");
        startInfo.ArgumentList.Add(userName + ":(OI)(CI)M");

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("无法启动 icacls.exe。");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(8000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已退出。
            }

            throw new InvalidOperationException("icacls 超时（8 秒）：" + directory);
        }

        if (process.ExitCode != 0)
        {
            var output = (outputTask.GetAwaiter().GetResult() + errorTask.GetAwaiter().GetResult()).Trim();
            throw new InvalidOperationException($"icacls 失败（退出码 {process.ExitCode}）：{output}");
        }

        messages.Add($"新位置已授予 {userName} 修改权限：{directory}");
    }

    private async Task WriteAuditAsync(
        User? actor,
        string target,
        int moved,
        int preserved,
        CancellationToken cancellationToken)
    {
        if (actor is null)
        {
            return;
        }

        await _audit.WriteAsync(
                AuditAction.RepoStorageMigrate,
                preserved == 0 ? AuditResult.Success : AuditResult.Rejected,
                actor,
                reason: preserved == 0
                    ? $"仓库存储位置切换为 {target}，已迁移 {moved} 个仓库"
                    : $"仓库存储位置切换为 {target}，已迁移 {moved} 个，{preserved} 个保留原位置",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>目录下是否还留有裸仓库；用于判断旧根目录是否仍需放行。</summary>
    private static bool HasRepositories(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                   && Directory.EnumerateDirectories(directory, "*.git").Any();
        }
        catch
        {
            return false;
        }
    }

    private static StorageMigrationItemDto Skip(Repository repository, string targetRoot, string reason)
    {
        return new StorageMigrationItemDto(
            repository.Id,
            repository.Name,
            repository.DiskPath,
            Path.Combine(targetRoot, repository.Name + ".git"),
            false,
            reason);
    }

    private static bool IsUnder(string root, string path)
    {
        return !string.IsNullOrWhiteSpace(root)
               && !string.IsNullOrWhiteSpace(path)
               && RepoName.IsUnderRoot(root, path);
    }

    private static string Trim(string path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string Append(string? detail, string message)
    {
        return detail is null ? message : detail + "；" + message;
    }

    private static void EnsureWritable(string directory)
    {
        Directory.CreateDirectory(directory);
        var probe = Path.Combine(directory, ".lansgit-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(probe, "LanGit");
        }
        finally
        {
            try
            {
                File.Delete(probe);
            }
            catch
            {
                // 探测文件删不掉不影响结论。
            }
        }
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            EnsureWritable(directory);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
