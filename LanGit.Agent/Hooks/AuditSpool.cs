using System.Globalization;
using System.Text;
using System.Text.Json;
using LanGit.Agent.Infrastructure;
using LanGit.Core.Data;
using LanGit.Core.Paths;

namespace LanGit.Agent.Hooks;

/// <summary>
/// 审计 spool 写入器。Agent 在数据库不可用时把审计落到 JSONL，
/// 由 Server 后台扫描补录；同一 PushId 的所有条目写入同一文件。
/// </summary>
internal static class AuditSpool
{
    /// <summary>
    /// 把条目追加写入 spool 文件。返回文件路径；失败返回 null，绝不抛出。
    /// </summary>
    public static string? Write(AgentConfig config, string pushId, IReadOnlyList<NewAuditEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(config.SpoolRoot);
            var filePath = Path.Combine(config.SpoolRoot, pushId + ".jsonl");
            var builder = new StringBuilder();
            foreach (var entry in entries)
            {
                builder.AppendLine(JsonSerializer.Serialize(entry, LanJson.Options));
            }

            using var stream = new FileStream(
                filePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(builder.ToString());
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return filePath;
        }
        catch (Exception ex)
        {
            AgentLog.Error("写入审计 spool 失败：" + ex);
            return null;
        }
    }

    /// <summary>
    /// 创建推送相关字段的审计载荷工厂，统一填充时间、推送 ID 与身份快照。
    /// </summary>
    public static NewAuditEntry CreatePushEntry(
        string pushId,
        HookContext? context,
        string action,
        string result,
        string refName,
        string oldSha,
        string newSha,
        string? reason)
    {
        var userId = context?.User?.Id
                     ?? ParseInt(Environment.GetEnvironmentVariable(
                         Core.Constants.LanEnv.UserId));
        var userName = context?.User?.UserName
                       ?? Environment.GetEnvironmentVariable(Core.Constants.LanEnv.UserName);
        var keyId = context?.KeyId
                    ?? ParseInt(Environment.GetEnvironmentVariable(
                        Core.Constants.LanEnv.KeyId));
        var repoId = context?.Repository.Id
                     ?? ParseInt(Environment.GetEnvironmentVariable(
                         Core.Constants.LanEnv.RepoId));
        var repoName = context?.Repository.Name
                       ?? Environment.GetEnvironmentVariable(Core.Constants.LanEnv.RepoName);

        return new NewAuditEntry
        {
            PushId = pushId,
            Operation = "receive-pack",
            Action = action,
            Result = result,
            KeyId = keyId,
            UserId = userId,
            UserName = userName ?? (context?.IsSystem == true ? "system" : null),
            RepositoryId = repoId,
            RepositoryName = repoName,
            RefName = refName,
            OldSha = oldSha,
            NewSha = newSha,
            Reason = reason,
            ClientIp = context?.ClientIp
                       ?? Environment.GetEnvironmentVariable(Core.Constants.LanEnv.Client),
        };
    }

    /// <summary>解析可空整数环境变量。</summary>
    private static int? ParseInt(string? text)
    {
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
