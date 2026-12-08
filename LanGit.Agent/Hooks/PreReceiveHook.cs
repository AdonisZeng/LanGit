using System.Globalization;
using System.Text.RegularExpressions;
using LanGit.Agent.Infrastructure;
using LanGit.Core.Constants;
using LanGit.Core.Data;
using LanGit.Core.Paths;
using LanGit.Core.Security;
using LanGit.Shared;

namespace LanGit.Agent.Hooks;

/// <summary>
/// 推送接收前的整单原子保护。一次性读入全部 ref 更新，统一裁决；
/// 任一 ref 违规则整单拒绝，并把全部违规原因写入审计与 stderr。
/// </summary>
internal sealed partial class PreReceiveHook
{
    /// <summary>执行保护校验，返回 0 放行、1 拒绝。</summary>
    public async Task<int> RunAsync()
    {
        AgentConfig config;
        try
        {
            config = AgentConfig.Load(new LanPaths());
            AgentLog.Initialize(config.LogDirectory);
        }
        catch (Exception ex)
        {
            AgentLog.Error("pre-receive 读取 agent.json 失败：" + ex.Message);
            AgentHost.WriteError("服务器 Agent 配置缺失，推送已被拒绝。");
            return 1;
        }

        var lines = await ReadStandardInputAsync().ConfigureAwait(false);
        if (lines.Count == 0)
        {
            return 0;
        }

        var pushId = Guid.NewGuid().ToString("N");
        if (!TryParseUpdates(lines, out var updates, out var parseError))
        {
            await RejectAsync(config, pushId, null, new List<Violation>
            {
                new(string.Empty, string.Empty, string.Empty, parseError!),
            }).ConfigureAwait(false);
            return 1;
        }

        var (context, identityError) = await HookContext.ResolveAsync(config).ConfigureAwait(false);
        if (context is null)
        {
            await RejectAsync(config, pushId, null, new List<Violation>
            {
                new(string.Empty, string.Empty, string.Empty, identityError!),
            }).ConfigureAwait(false);
            return 1;
        }

        // 本机管理员在没有身份环境时视为受信的维护通道。
        if (context.IsSystem)
        {
            AgentLog.Info($"本机维护推送已放行，仓库 {context.Repository.Name}。");
            return 0;
        }

        var role = context.User!.Role;
        if (!PermissionRules.CanWrite(role, context.Access))
        {
            await RejectAsync(config, pushId, context, new List<Violation>
            {
                new(string.Empty, string.Empty, string.Empty, "你没有该仓库的写权限。"),
            }).ConfigureAwait(false);
            return 1;
        }

        var heads = updates
            .Where(u => u.RefName.StartsWith("refs/heads/", StringComparison.Ordinal))
            .ToList();

        // 标签与其它引用一期不受分支保护约束。
        if (heads.Count == 0)
        {
            return 0;
        }

        bool emptyRepository;
        try
        {
            emptyRepository = await IsRepositoryEmptyAsync(config, context.Repository).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AgentLog.Error("pre-receive 读取仓库引用失败：" + ex);
            await RejectAsync(config, pushId, context, new List<Violation>
            {
                new(string.Empty, string.Empty, string.Empty, "无法读取仓库引用，推送已被拒绝。"),
            }).ConfigureAwait(false);
            return 1;
        }

        IReadOnlyList<ProtectedBranchRow> protections;
        try
        {
            protections = await context.Database.GetProtectedBranchesAsync(context.Repository.Id)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AgentLog.Error("pre-receive 读取保护分支失败：" + ex);
            await RejectAsync(config, pushId, context, new List<Violation>
            {
                new(string.Empty, string.Empty, string.Empty, "服务器数据库不可用，推送已被拒绝。"),
            }).ConfigureAwait(false);
            return 1;
        }

        var protectionMap = protections.ToDictionary(p => p.Pattern, StringComparer.Ordinal);
        var defaultRef = "refs/heads/" + context.Repository.DefaultBranch;
        var violations = new List<Violation>();

        if (emptyRepository)
        {
            var createsDefault = heads.Any(h =>
                h.RefName == defaultRef && !IsZeroSha(h.NewSha));
            if (!createsDefault)
            {
                foreach (var head in heads)
                {
                    violations.Add(new Violation(
                        head.RefName,
                        head.OldSha,
                        head.NewSha,
                        $"空仓库首次推送必须包含默认分支 {context.Repository.DefaultBranch}。"));
                }
            }
            else if (!PermissionRules.CanPushProtectedFastForward(role, context.Access))
            {
                // Write 成员首推只允许默认分支，避免抢注其它分支。
                foreach (var head in heads)
                {
                    if (head.RefName != defaultRef)
                    {
                        violations.Add(new Violation(
                            head.RefName,
                            head.OldSha,
                            head.NewSha,
                            "普通成员首次推送只能创建默认分支。"));
                    }
                }
            }
        }

        foreach (var head in heads)
        {
            if (violations.Any(v => v.RefName == head.RefName))
            {
                continue;
            }

            var branchName = head.RefName["refs/heads/".Length..];
            var isCreate = IsZeroSha(head.OldSha);
            var isDelete = IsZeroSha(head.NewSha);
            protectionMap.TryGetValue(branchName, out var protection);

            if (isCreate && emptyRepository && head.RefName == defaultRef)
            {
                // 空仓库首推由上面的默认分支规则统一裁决，不再按“抢注保护分支”处理。
                continue;
            }

            if (protection is null)
            {
                continue;
            }

            if (isDelete)
            {
                if (!PermissionRules.CanForcePushProtected(role))
                {
                    violations.Add(new Violation(
                        head.RefName,
                        head.OldSha,
                        head.NewSha,
                        $"删除保护分支 {branchName} 需要管理员权限。"));
                }

                continue;
            }

            if (isCreate)
            {
                if (!PermissionRules.CanCreateProtectedBranch(role, context.Access))
                {
                    violations.Add(new Violation(
                        head.RefName,
                        head.OldSha,
                        head.NewSha,
                        $"保护分支 {branchName} 尚不存在，普通成员不能创建。"));
                }

                continue;
            }

            var isFastForward = await IsFastForwardAsync(
                    config,
                    context.Repository,
                    head.OldSha,
                    head.NewSha)
                .ConfigureAwait(false);
            if (isFastForward is null)
            {
                violations.Add(new Violation(
                    head.RefName,
                    head.OldSha,
                    head.NewSha,
                    $"无法判定保护分支 {branchName} 是否为快进更新。"));
                continue;
            }

            if (isFastForward.Value)
            {
                if (protection.BlockDirectPush
                    && !PermissionRules.CanPushProtectedFastForward(role, context.Access))
                {
                    violations.Add(new Violation(
                        head.RefName,
                        head.OldSha,
                        head.NewSha,
                        $"保护分支 {branchName} 只接受 Maintainer 的快进合并。"));
                }
            }
            else if (protection.BlockForcePush && !PermissionRules.CanForcePushProtected(role))
            {
                violations.Add(new Violation(
                    head.RefName,
                    head.OldSha,
                    head.NewSha,
                    $"保护分支 {branchName} 禁止强推，需要管理员权限。"));
            }
        }

        if (violations.Count > 0)
        {
            await RejectAsync(config, pushId, context, violations).ConfigureAwait(false);
            return 1;
        }

        return 0;
    }

    /// <summary>读取全部标准输入行；ref 更新为 ASCII，可直接按行解析。</summary>
    private static async Task<List<string>> ReadStandardInputAsync()
    {
        var lines = new List<string>();
        while (true)
        {
            var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                lines.Add(line.Trim());
            }
        }

        return lines;
    }

    /// <summary>解析 old new ref 三列；格式或 SHA 长度不合法即整单拒绝。</summary>
    private static bool TryParseUpdates(
        IReadOnlyList<string> lines,
        out List<RefUpdate> updates,
        out string? error)
    {
        updates = new List<RefUpdate>(lines.Count);
        error = null;

        foreach (var line in lines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                error = "无法解析 ref 更新行。";
                return false;
            }

            if (!ShaRegex().IsMatch(parts[0]) || !ShaRegex().IsMatch(parts[1]))
            {
                error = "ref 更新行中的 SHA 长度或字符不合法。";
                return false;
            }

            if (!parts[2].StartsWith("refs/", StringComparison.Ordinal))
            {
                error = "ref 名称必须以 refs/ 开头。";
                return false;
            }

            updates.Add(new RefUpdate(parts[0].ToLowerInvariant(), parts[1].ToLowerInvariant(), parts[2]));
        }

        return true;
    }

    /// <summary>判断 SHA 是否全零（兼容 SHA-1 与 SHA-256）。</summary>
    private static bool IsZeroSha(string sha)
    {
        return sha.All(c => c == '0');
    }

    /// <summary>通过 for-each-ref 判断仓库是否还没有任何分支。</summary>
    private static async Task<bool> IsRepositoryEmptyAsync(AgentConfig config, RepositoryRow repository)
    {
        var (exitCode, stdout, stderr) = await GitRunner.RunAsync(
                config.GitPath,
                repository.DiskPath,
                new[] { "for-each-ref", "--format=%(refname)", "refs/heads" },
                stripGitConfigEnvironment: true)
            .ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"git for-each-ref 失败（{exitCode}）：{stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(stdout);
    }

    /// <summary>
    /// 判断 old 是否为 new 的祖先。必须继承 quarantine 等对象目录变量，
    /// 否则看不到隔离区中尚未落库的待推对象。
    /// </summary>
    private static async Task<bool?> IsFastForwardAsync(
        AgentConfig config,
        RepositoryRow repository,
        string oldSha,
        string newSha)
    {
        var (exitCode, _, stderr) = await GitRunner.RunAsync(
                config.GitPath,
                repository.DiskPath,
                new[] { "merge-base", "--is-ancestor", oldSha, newSha },
                stripGitConfigEnvironment: true)
            .ConfigureAwait(false);

        return exitCode switch
        {
            0 => true,
            1 => false,
            _ => LogAndNull(repository, exitCode, stderr),
        };
    }

    /// <summary>记录 merge-base 异常并返回无法判定。</summary>
    private static bool? LogAndNull(RepositoryRow repository, int exitCode, string stderr)
    {
        AgentLog.Warn(
            $"仓库 {repository.Name} 的 merge-base 返回 {exitCode}：{stderr.Trim()}");
        return null;
    }

    /// <summary>
    /// 记录拒绝审计并输出到 stderr。数据库不可用时把同一批条目写入 spool，
    /// 保证拒绝原因最终可追溯。
    /// </summary>
    private static async Task RejectAsync(
        AgentConfig config,
        string pushId,
        HookContext? context,
        IReadOnlyList<Violation> violations)
    {
        var entries = violations.Select(v => AuditSpool.CreatePushEntry(
                pushId,
                context,
                nameof(AuditAction.RejectedPush),
                nameof(AuditResult.Rejected),
                v.RefName,
                v.OldSha,
                v.NewSha,
                v.Reason))
            .ToList();

        var databaseFailed = false;
        if (context is not null)
        {
            foreach (var entry in entries)
            {
                try
                {
                    await context.Database.InsertAuditAsync(entry).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AgentLog.Error("写入拒绝审计失败：" + ex.Message);
                    databaseFailed = true;
                    break;
                }
            }
        }
        else
        {
            databaseFailed = true;
        }

        if (databaseFailed)
        {
            AuditSpool.Write(config, pushId, entries);
        }

        foreach (var violation in violations)
        {
            var target = string.IsNullOrEmpty(violation.RefName)
                ? string.Empty
                : violation.RefName + "：";
            AgentHost.WriteError($"推送被拒绝：{target}{violation.Reason}");
        }

        AgentHost.WriteError("整单推送未被接受，所有 ref 均未更新。");
        AgentLog.Warn(
            $"推送 {pushId} 被拒绝，共 {violations.Count} 条违规。");
    }

    /// <summary>单条 ref 违规。</summary>
    private sealed record Violation(string RefName, string OldSha, string NewSha, string Reason);

    /// <summary>解析后的 ref 更新。</summary>
    private sealed record RefUpdate(string OldSha, string NewSha, string RefName);

    [GeneratedRegex("^[0-9a-fA-F]{40}$|^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShaRegex();
}
