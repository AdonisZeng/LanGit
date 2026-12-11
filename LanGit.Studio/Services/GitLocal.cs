using System.Text;
using LibGit2Sharp;

namespace LanGit.Studio.Services;

/// <summary>工作区变更行。Code 为 A/M/D/R/! 单字符标记，Name 与 Folder 供两行式展示使用。</summary>
public sealed record ChangeRow(string Path, string State, bool Staged, string Code, string Name, string Folder);

/// <summary>历史提交行（不持有 Repository 引用）。</summary>
public sealed record CommitRow(string Sha, string ShortSha, string Message, string Author, string When, string Initials);

/// <summary>本地分支行。</summary>
public sealed record BranchRow(string Name, bool IsCurrent, int? Ahead, int? Behind);

/// <summary>提交详情。</summary>
public sealed record CommitDetail(string Sha, string Message, string Author, string When, string Diff);

/// <summary>
/// 基于 LibGit2Sharp 的本地仓库操作。每次调用独立打开/释放仓库，
/// 所有网络操作由 <see cref="GitCli"/> 负责。
/// </summary>
public static class GitLocal
{
    /// <summary>判断路径是否为合法 Git 仓库。</summary>
    public static bool IsValid(string path)
    {
        try
        {
            return Repository.IsValid(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取工作区状态。</summary>
    public static IReadOnlyList<ChangeRow> GetChanges(string path)
    {
        using var repo = new Repository(path);
        var status = repo.RetrieveStatus(new StatusOptions
        {
            IncludeIgnored = false,
            RecurseUntrackedDirs = true,
            Show = StatusShowOption.IndexAndWorkDir,
        });

        var rows = new List<ChangeRow>();
        foreach (var entry in status)
        {
            if (entry.State == FileStatus.Unaltered)
            {
                continue;
            }

            var staged = (entry.State & (FileStatus.NewInIndex
                                         | FileStatus.ModifiedInIndex
                                         | FileStatus.DeletedFromIndex
                                         | FileStatus.RenamedInIndex
                                         | FileStatus.TypeChangeInIndex)) != 0;
            var name = System.IO.Path.GetFileName(entry.FilePath);
            var folder = System.IO.Path.GetDirectoryName(entry.FilePath)?.Replace('\\', '/') ?? string.Empty;
            rows.Add(new ChangeRow(entry.FilePath, Describe(entry.State), staged, CodeFor(entry.State), name, folder));
        }

        return rows;
    }

    /// <summary>暂存指定路径。</summary>
    public static void Stage(string path, IEnumerable<string> files)
    {
        using var repo = new Repository(path);
        Commands.Stage(repo, files);
    }

    /// <summary>取消暂存指定路径。</summary>
    public static void Unstage(string path, IEnumerable<string> files)
    {
        using var repo = new Repository(path);
        Commands.Unstage(repo, files);
    }

    /// <summary>提交暂存区。</summary>
    public static void Commit(string path, string message, string authorName, string authorEmail)
    {
        using var repo = new Repository(path);
        var signature = new Signature(authorName, authorEmail, DateTimeOffset.Now);
        repo.Commit(message, signature, signature);
    }

    /// <summary>读取最近提交历史。</summary>
    public static IReadOnlyList<CommitRow> GetHistory(string path, int limit = 200)
    {
        using var repo = new Repository(path);
        if (repo.Head.Tip is null)
        {
            return Array.Empty<CommitRow>();
        }

        return repo.Commits
            .QueryBy(new CommitFilter
            {
                IncludeReachableFrom = repo.Head,
                SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
            })
            .Take(limit)
            .Select(commit => new CommitRow(
                commit.Sha,
                commit.Sha[..8],
                commit.MessageShort,
                commit.Author.Name,
                commit.Author.When.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                InitialsOf(commit.Author.Name)))
            .ToList();
    }

    /// <summary>读取提交详情与相对父提交的差异。</summary>
    public static CommitDetail GetCommitDetail(string path, string sha)
    {
        using var repo = new Repository(path);
        var commit = repo.Lookup<Commit>(sha)
                     ?? throw new InvalidOperationException("提交不存在。");
        var parentTree = commit.Parents.FirstOrDefault()?.Tree;
        var patch = repo.Diff.Compare<Patch>(parentTree, commit.Tree);

        var builder = new StringBuilder();
        foreach (var change in patch)
        {
            builder.Append("=== ").Append(change.Path).Append(" (").Append(change.Status).AppendLine(") ===");
            builder.AppendLine(change.Patch);
        }

        var diff = builder.ToString();
        if (diff.Length > 30000)
        {
            diff = diff[..30000] + Environment.NewLine + "...（差异过长，已截断）";
        }

        return new CommitDetail(
            commit.Sha,
            commit.Message,
            commit.Author.Name + " <" + commit.Author.Email + ">",
            commit.Author.When.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            diff);
    }

    /// <summary>读取本地分支及领先/落后计数。</summary>
    public static IReadOnlyList<BranchRow> GetBranches(string path)
    {
        using var repo = new Repository(path);
        return repo.Branches
            .Where(branch => !branch.IsRemote)
            .Select(branch => new BranchRow(
                branch.FriendlyName,
                branch.IsCurrentRepositoryHead,
                branch.TrackingDetails?.AheadBy,
                branch.TrackingDetails?.BehindBy))
            .OrderByDescending(x => x.IsCurrent)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>当前分支名；分离头指针时返回短 SHA。</summary>
    public static string GetCurrentBranch(string path)
    {
        using var repo = new Repository(path);
        return repo.Info.IsHeadDetached
            ? repo.Head.Tip?.Sha[..8] ?? "(空仓库)"
            : repo.Head.FriendlyName;
    }

    /// <summary>工作区是否存在未提交变更。</summary>
    public static bool IsDirty(string path)
    {
        using var repo = new Repository(path);
        return repo.RetrieveStatus(new StatusOptions()).IsDirty;
    }

    /// <summary>当前 HEAD SHA。</summary>
    public static string? GetHeadSha(string path)
    {
        using var repo = new Repository(path);
        return repo.Head.Tip?.Sha;
    }

    /// <summary>冲突文件列表。</summary>
    public static IReadOnlyList<string> GetConflicts(string path)
    {
        using var repo = new Repository(path);
        return repo.RetrieveStatus(new StatusOptions())
            .Where(entry => (entry.State & FileStatus.Conflicted) != 0)
            .Select(entry => entry.FilePath)
            .ToList();
    }

    /// <summary>切换到已有分支；工作区脏时拒绝。</summary>
    public static void CheckoutBranch(string path, string branchName)
    {
        using var repo = new Repository(path);
        if (repo.RetrieveStatus(new StatusOptions()).IsDirty)
        {
            throw new InvalidOperationException("工作区有未提交变更，请先提交或丢弃后再切换分支。");
        }

        var branch = repo.Branches
                         .FirstOrDefault(x => !x.IsRemote && x.FriendlyName == branchName)
                     ?? throw new InvalidOperationException("分支不存在：" + branchName);
        Commands.Checkout(repo, branch);
    }

    /// <summary>新建并切换到分支。</summary>
    public static void CreateAndCheckoutBranch(string path, string branchName)
    {
        using var repo = new Repository(path);
        if (repo.RetrieveStatus(new StatusOptions()).IsDirty)
        {
            throw new InvalidOperationException("工作区有未提交变更，请先提交或丢弃后再新建分支。");
        }

        if (repo.Branches.Any(x => !x.IsRemote && x.FriendlyName == branchName))
        {
            throw new InvalidOperationException("分支已存在：" + branchName);
        }

        var branch = repo.CreateBranch(branchName);
        Commands.Checkout(repo, branch);
    }

    /// <summary>丢弃全部未提交变更（硬重置到当前 HEAD）。</summary>
    public static void DiscardAllChanges(string path)
    {
        using var repo = new Repository(path);
        if (repo.Head.Tip is null)
        {
            return;
        }

        repo.Reset(ResetMode.Hard, repo.Head.Tip);
    }

    /// <summary>中止合并：硬重置到拉取前的提交。仅在工作区干净起点可用。</summary>
    public static void AbortMerge(string path, string prePullSha)
    {
        using var repo = new Repository(path);
        var commit = repo.Lookup<Commit>(prePullSha)
                     ?? throw new InvalidOperationException("拉取前的提交不存在。");
        repo.Reset(ResetMode.Hard, commit);
    }

    /// <summary>丢弃指定文件的未暂存改动。</summary>
    public static void DiscardFiles(string path, IEnumerable<string> files)
    {
        using var repo = new Repository(path);
        var list = files.ToList();
        if (list.Count == 0 || repo.Head.Tip is null)
        {
            return;
        }

        var status = repo.RetrieveStatus(new StatusOptions());
        var untracked = new List<string>();
        var tracked = new List<string>();
        foreach (var file in list)
        {
            var entry = status.FirstOrDefault(x => string.Equals(x.FilePath, file, StringComparison.Ordinal));
            if (entry is null)
            {
                continue;
            }

            if ((entry.State & FileStatus.NewInWorkdir) != 0)
            {
                untracked.Add(file);
            }
            else
            {
                tracked.Add(file);
            }
        }

        foreach (var file in untracked)
        {
            var full = System.IO.Path.Combine(repo.Info.WorkingDirectory, file);
            if (File.Exists(full))
            {
                File.Delete(full);
            }
        }

        if (tracked.Count > 0)
        {
            repo.CheckoutPaths(
                repo.Head.Tip.Sha,
                tracked,
                new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
        }
    }

    /// <summary>取作者名首字作为头像占位。</summary>
    private static string InitialsOf(string name)
    {
        var text = (name ?? string.Empty).Trim();
        return text.Length == 0 ? "?" : text[..1].ToUpperInvariant();
    }

    /// <summary>把文件状态位折算为单字符标记。</summary>
    private static string CodeFor(FileStatus status)
    {
        if ((status & FileStatus.Conflicted) != 0)
        {
            return "!";
        }

        if ((status & (FileStatus.NewInIndex | FileStatus.NewInWorkdir)) != 0)
        {
            return "A";
        }

        if ((status & (FileStatus.DeletedFromIndex | FileStatus.DeletedFromWorkdir)) != 0)
        {
            return "D";
        }

        if ((status & (FileStatus.RenamedInIndex | FileStatus.RenamedInWorkdir)) != 0)
        {
            return "R";
        }

        if ((status & (FileStatus.ModifiedInIndex | FileStatus.ModifiedInWorkdir
                       | FileStatus.TypeChangeInIndex | FileStatus.TypeChangeInWorkdir)) != 0)
        {
            return "M";
        }

        return "?";
    }

    /// <summary>把文件状态位翻译为中文描述。</summary>
    private static string Describe(FileStatus status)
    {
        if ((status & FileStatus.Conflicted) != 0)
        {
            return "冲突";
        }

        var parts = new List<string>();
        if ((status & (FileStatus.NewInIndex | FileStatus.NewInWorkdir)) != 0)
        {
            parts.Add("新增");
        }

        if ((status & (FileStatus.ModifiedInIndex | FileStatus.ModifiedInWorkdir)) != 0)
        {
            parts.Add("修改");
        }

        if ((status & (FileStatus.DeletedFromIndex | FileStatus.DeletedFromWorkdir)) != 0)
        {
            parts.Add("删除");
        }

        if ((status & (FileStatus.RenamedInIndex | FileStatus.RenamedInWorkdir)) != 0)
        {
            parts.Add("重命名");
        }

        if ((status & (FileStatus.TypeChangeInIndex | FileStatus.TypeChangeInWorkdir)) != 0)
        {
            parts.Add("类型变更");
        }

        return parts.Count == 0 ? status.ToString() : string.Join(" / ", parts);
    }
}
