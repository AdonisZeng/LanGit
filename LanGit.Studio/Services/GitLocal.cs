using System.Text;
using LibGit2Sharp;

namespace LanGit.Studio.Services;

/// <summary>工作区变更行。Code 为 A/M/D/R/! 单字符标记，Name 与 Folder 供两行式展示使用。</summary>
public sealed record ChangeRow(string Path, string State, bool Staged, string Code, string Name, string Folder);

/// <summary>历史提交行（不持有 Repository 引用）。</summary>
public sealed record CommitRow(string Sha, string ShortSha, string Message, string Author, string When, string Initials);

/// <summary>本地分支行。</summary>
public sealed record BranchRow(string Name, bool IsCurrent, int? Ahead, int? Behind);

/// <summary>提交信息头（文件列表与差异分开取，界面按需加载）。</summary>
public sealed record CommitInfo(string Sha, string ShortSha, string Message, string Author, string AuthorEmail, string When);

/// <summary>提交涉及的一个文件：Status 为 A/M/D/R 单字符，Added/Removed 为增删行统计。</summary>
public sealed record CommitFileChange(string Path, string Status, string StatusText, int Added, int Removed);

/// <summary>文件的纯文本差异（不含作者与提交信息）。</summary>
public sealed record CommitFileDiff(string Path, string Status, string Patch, bool Truncated, string? Error);

/// <summary>差异中的一行：Kind 为 +（新增）、-（删除）、@（片区头）或空格（上下文）。</summary>
public sealed record DiffLineRow(string Kind, string Sign, string OldLineNo, string NewLineNo, string Text, bool IsAdded, bool IsRemoved)
{
    /// <summary>
    /// 单列行号：新增与上下文取新文件行号，删除取旧文件行号，
    /// 片区头与“无换行符”提示不显示行号。
    /// </summary>
    public string LineNo => string.IsNullOrEmpty(NewLineNo) ? OldLineNo : NewLineNo;
}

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

    /// <summary>读取提交信息头（不含差异）。</summary>
    public static CommitInfo GetCommitInfo(string path, string sha)
    {
        using var repo = new Repository(path);
        var commit = repo.Lookup<Commit>(sha)
                     ?? throw new InvalidOperationException("提交不存在。");
        return new CommitInfo(
            commit.Sha,
            commit.Sha[..8],
            commit.Message,
            Sanitize(commit.Author.Name),
            Sanitize(commit.Author.Email),
            Sanitize(commit.Author.When.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")));
    }

    /// <summary>读取提交涉及的文件清单（相对第一个父提交）。</summary>
    public static IReadOnlyList<CommitFileChange> GetCommitFiles(string path, string sha)
    {
        using var repo = new Repository(path);
        var commit = repo.Lookup<Commit>(sha)
                     ?? throw new InvalidOperationException("提交不存在。");
        var parentTree = commit.Parents.FirstOrDefault()?.Tree;
        var patch = repo.Diff.Compare<Patch>(parentTree, commit.Tree);

        var rows = new List<CommitFileChange>();
        foreach (var change in patch)
        {
            var status = DescribeChangeStatus(change.Status);
            rows.Add(new CommitFileChange(
                Sanitize(change.Path),
                status,
                DescribeChangeText(change.Status),
                change.LinesAdded,
                change.LinesDeleted));
        }

        return rows;
    }

    /// <summary>读取单个文件在该提交中相对父提交的文本差异。</summary>
    public static CommitFileDiff GetFileDiff(string path, string sha, string filePath)
    {
        using var repo = new Repository(path);
        var commit = repo.Lookup<Commit>(sha)
                     ?? throw new InvalidOperationException("提交不存在。");
        var parentTree = commit.Parents.FirstOrDefault()?.Tree;
        var patch = repo.Diff.Compare<Patch>(parentTree, commit.Tree, new[] { filePath });

        var change = patch.FirstOrDefault(c => string.Equals(c.Path, filePath, StringComparison.Ordinal));
        if (change is null)
        {
            return new CommitFileDiff(Sanitize(filePath), "?", string.Empty, false, "没有找到该文件的差异。");
        }

        var text = Sanitize(change.Patch);
        var truncated = text.Length > 200000;
        if (truncated)
        {
            text = text[..200000] + Environment.NewLine + "…（差异过长，此处只显示前 200000 个字符）";
        }

        return new CommitFileDiff(Sanitize(change.Path), DescribeChangeStatus(change.Status), text, truncated, null);
    }

    /// <summary>把补丁文本拆成按行的高亮行。</summary>
    public static IReadOnlyList<DiffLineRow> ParseDiffLines(string? patch)
    {
        if (string.IsNullOrEmpty(patch))
        {
            return Array.Empty<DiffLineRow>();
        }

        var rows = new List<DiffLineRow>(512);
        int oldNo = 0;
        int newNo = 0;
        var inHunk = false;
        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
                ParseHunkHeader(line, ref oldNo, ref newNo);
                rows.Add(new DiffLineRow("@", string.Empty, string.Empty, string.Empty, line, false, false));
                continue;
            }

            // “diff --git / index / --- / +++” 等文件头只描述文件本身，不进入逐行视图。
            if (!inHunk || line.Length == 0)
            {
                continue;
            }

            var kind = line[0];
            var text = line.Length > 1 ? line[1..] : string.Empty;
            switch (kind)
            {
                case '+':
                    rows.Add(new DiffLineRow("+", "+", string.Empty, newNo.ToString(), text, true, false));
                    newNo++;
                    break;
                case '-':
                    rows.Add(new DiffLineRow("-", "-", oldNo.ToString(), string.Empty, text, false, true));
                    oldNo++;
                    break;
                case ' ':
                    rows.Add(new DiffLineRow(" ", " ", oldNo.ToString(), newNo.ToString(), text, false, false));
                    oldNo++;
                    newNo++;
                    break;
                case '\\':
                    rows.Add(new DiffLineRow(" ", " ", string.Empty, string.Empty, line, false, false));
                    break;
                default:
                    rows.Add(new DiffLineRow(" ", " ", string.Empty, string.Empty, line, false, false));
                    break;
            }
        }

        return rows;
    }

    /// <summary>去掉差异文本里可能出现的非可见字符，避免界面渲染异常。</summary>
    private static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Replace("\u001b", string.Empty).Replace("\0", string.Empty);
    }

    /// <summary>解析 @@ -a,b +c,d @@ 头，得到两侧行号起点。</summary>
    private static void ParseHunkHeader(string line, ref int oldNo, ref int newNo)
    {
        var minus = line.IndexOf('-', StringComparison.Ordinal);
        var plus = line.IndexOf('+', StringComparison.Ordinal);
        if (minus < 0 || plus < 0)
        {
            return;
        }

        var oldText = line[(minus + 1)..plus].Trim();
        var newText = line[(plus + 1)..].Trim();
        var space = newText.IndexOf(' ', StringComparison.Ordinal);
        if (space >= 0)
        {
            newText = newText[..space];
        }

        oldNo = ParseRangeStart(oldText);
        newNo = ParseRangeStart(newText);
    }

    /// <summary>从 “起点,长度” 中取出起点行号。</summary>
    private static int ParseRangeStart(string text)
    {
        var comma = text.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0)
        {
            text = text[..comma];
        }

        return int.TryParse(text, out var value) ? value : 0;
    }

    /// <summary>把补丁状态折叠为单字符标记。</summary>
    private static string DescribeChangeStatus(ChangeKind kind)
    {
        return kind switch
        {
            ChangeKind.Added => "A",
            ChangeKind.Deleted => "D",
            ChangeKind.Modified => "M",
            ChangeKind.Renamed => "R",
            ChangeKind.Copied => "C",
            _ => "M",
        };
    }

    /// <summary>把补丁状态翻译为中文描述。</summary>
    private static string DescribeChangeText(ChangeKind kind)
    {
        return kind switch
        {
            ChangeKind.Added => "新增",
            ChangeKind.Deleted => "删除",
            ChangeKind.Modified => "修改",
            ChangeKind.Renamed => "重命名",
            ChangeKind.Copied => "复制",
            ChangeKind.Unmodified => "未修改",
            ChangeKind.TypeChanged => "类型变更",
            _ => kind.ToString(),
        };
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

    /// <summary>新增远端；同名远端已存在时抛异常，调用方应先查重。</summary>
    public static void AddRemote(string path, string remoteName, string url)
    {
        using var repo = new Repository(path);
        repo.Network.Remotes.Add(remoteName, url);
    }

    /// <summary>改写已有远端的 URL。</summary>
    public static void SetRemoteUrl(string path, string remoteName, string url)
    {
        using var repo = new Repository(path);
        repo.Network.Remotes.Update(remoteName, remote => remote.Url = url);
    }

    /// <summary>把指定分支的上游设为 remoteName/branchName，不产生任何网络操作。</summary>
    public static void SetUpstream(string path, string branchName, string remoteName)
    {
        using var repo = new Repository(path);
        var branch = repo.Branches[branchName]
                     ?? throw new InvalidOperationException("分支不存在：" + branchName);
        repo.Branches.Update(
            branch,
            updater => updater.TrackedBranch = "refs/remotes/" + remoteName + "/" + branchName);
    }

    /// <summary>读取指定远端的 URL；远端不存在时返回 null。</summary>
    public static string? GetRemoteUrl(string path, string remoteName)
    {
        using var repo = new Repository(path);
        return repo.Network.Remotes
            .FirstOrDefault(x => string.Equals(x.Name, remoteName, StringComparison.OrdinalIgnoreCase))
            ?.Url;
    }

    /// <summary>当前分支跟踪的远端名；没有上游时返回 null。</summary>
    public static string? GetUpstreamRemoteName(string path)
    {
        using var repo = new Repository(path);
        return repo.Head.TrackedBranch?.RemoteName;
    }

    /// <summary>本地分支名列表（不含远端跟踪分支）。</summary>
    public static IReadOnlyList<string> GetLocalBranchNames(string path)
    {
        using var repo = new Repository(path);
        return repo.Branches
            .Where(branch => !branch.IsRemote)
            .Select(branch => branch.FriendlyName)
            .ToList();
    }

    /// <summary>仓库是否已有提交；空仓库无法推送任何分支。</summary>
    public static bool HasCommits(string path)
    {
        using var repo = new Repository(path);
        return repo.Head.Tip is not null;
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
