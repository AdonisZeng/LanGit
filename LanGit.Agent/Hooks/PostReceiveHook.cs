using System.Globalization;
using System.Text.RegularExpressions;
using LanGit.Agent.Infrastructure;
using LanGit.Core.Constants;
using LanGit.Core.Data;
using LanGit.Core.Paths;
using LanGit.Shared;

namespace LanGit.Agent.Hooks;

/// <summary>
/// 推送成功后的审计钩子。先写 spool 再写数据库，任何异常都不得影响已完成的推送，
/// 因此始终返回 0。
/// </summary>
internal sealed partial class PostReceiveHook
{
    /// <summary>执行成功审计，始终返回 0。</summary>
    public async Task<int> RunAsync()
    {
        AgentConfig? config = null;
        try
        {
            config = AgentConfig.Load(new LanPaths());
            AgentLog.Initialize(config.LogDirectory);

            var updates = await ReadUpdatesAsync().ConfigureAwait(false);
            if (updates.Count == 0)
            {
                return 0;
            }

            // 身份/仓库解析失败不影响审计落盘：环境变量中仍有可用于展示的快照。
            HookContext? context = null;
            try
            {
                var (resolved, _) = await HookContext.ResolveAsync(config).ConfigureAwait(false);
                context = resolved;
            }
            catch (Exception ex)
            {
                AgentLog.Warn("post-receive 解析上下文失败：" + ex.Message);
            }

            var pushId = Guid.NewGuid().ToString("N");
            var entries = updates.Select(u => AuditSpool.CreatePushEntry(
                    pushId,
                    context,
                    nameof(AuditAction.Push),
                    nameof(AuditResult.Success),
                    u.RefName,
                    u.OldSha,
                    u.NewSha,
                    reason: null))
                .ToList();

            // 先写 spool：即使随后数据库写入失败，也不会丢失成功审计。
            var spoolPath = AuditSpool.Write(config, pushId, entries);
            var db = new LanDatabase(config.DbPath);
            foreach (var entry in entries)
            {
                await db.InsertAuditAsync(entry, ignoreDuplicate: true).ConfigureAwait(false);
            }

            if (spoolPath is not null && File.Exists(spoolPath))
            {
                File.Delete(spoolPath);
            }

            AgentLog.Info($"推送 {pushId} 成功审计已写入，共 {entries.Count} 个 ref。");
        }
        catch (Exception ex)
        {
            AgentLog.Error("post-receive 审计失败：" + ex);
            if (config is not null)
            {
                AgentLog.Warn("审计已保留在 spool 中，等待 Server 补录。");
            }
        }

        return 0;
    }

    /// <summary>读取标准输入中的 old new ref 行，忽略无法解析的行。</summary>
    private static async Task<List<RefUpdate>> ReadUpdatesAsync()
    {
        var updates = new List<RefUpdate>();
        while (true)
        {
            var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3
                || !ShaRegex().IsMatch(parts[0])
                || !ShaRegex().IsMatch(parts[1]))
            {
                continue;
            }

            updates.Add(new RefUpdate(
                parts[0].ToLowerInvariant(),
                parts[1].ToLowerInvariant(),
                parts[2]));
        }

        return updates;
    }

    /// <summary>单条 ref 更新。</summary>
    private sealed record RefUpdate(string OldSha, string NewSha, string RefName);

    [GeneratedRegex("^[0-9a-fA-F]{40}$|^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShaRegex();
}
