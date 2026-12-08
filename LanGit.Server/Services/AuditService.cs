using LanGit.Core.Constants;
using LanGit.Server.Data;
using LanGit.Shared;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Services;

/// <summary>
/// 审计写入与查询。管理操作与 Agent 推送共用同一张表，
/// 名称字段全部保存快照，避免改名或删除后失真。
/// </summary>
public sealed class AuditService
{
    private readonly AppDbContext _db;

    /// <summary>创建审计服务。</summary>
    public AuditService(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>记录管理操作审计。</summary>
    public async Task WriteAsync(
        AuditAction action,
        AuditResult result,
        User? actor,
        Repository? repository = null,
        string? operation = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        _db.AuditEntries.Add(new AuditEntry
        {
            OccurredAt = LanTime.NowText(),
            PushId = null,
            Operation = operation ?? action.ToString(),
            Action = action.ToString(),
            Result = result.ToString(),
            KeyId = null,
            UserId = actor?.Id,
            UserName = actor?.UserName,
            RepositoryId = repository?.Id,
            RepositoryName = repository?.Name,
            Reason = reason,
        });
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按条件分页查询审计，按时间倒序。</summary>
    public async Task<PagedResult<AuditEntryDto>> QueryAsync(
        int? repositoryId,
        int? userId,
        string? result,
        DateTime? fromUtc,
        DateTime? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, LanGitConstants.MaxPageSize);

        var query = _db.AuditEntries.AsNoTracking().AsQueryable();
        if (repositoryId is not null)
        {
            query = query.Where(x => x.RepositoryId == repositoryId);
        }

        if (userId is not null)
        {
            query = query.Where(x => x.UserId == userId);
        }

        if (!string.IsNullOrWhiteSpace(result))
        {
            query = query.Where(x => x.Result == result);
        }

        if (fromUtc is not null)
        {
            var fromText = LanTime.ToText(fromUtc.Value);
            query = query.Where(x => string.Compare(x.OccurredAt, fromText) >= 0);
        }

        if (toUtc is not null)
        {
            var toText = LanTime.ToText(toUtc.Value);
            query = query.Where(x => string.Compare(x.OccurredAt, toText) <= 0);
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new PagedResult<AuditEntryDto>(
            items.Select(ToDto).ToList(),
            page,
            pageSize,
            total);
    }

    /// <summary>统计某日推送次数，按 PushId 去重，管理操作不计入。</summary>
    public async Task<int> CountPushesSinceAsync(DateTime fromUtc, CancellationToken cancellationToken = default)
    {
        var fromText = LanTime.ToText(fromUtc);
        return await _db.AuditEntries
            .AsNoTracking()
            .Where(x => x.Action == nameof(AuditAction.Push)
                        && x.PushId != null
                        && string.Compare(x.OccurredAt, fromText) >= 0)
            .Select(x => x.PushId)
            .Distinct()
            .CountAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>查询最近若干条审计，供仪表盘展示。</summary>
    public async Task<IReadOnlyList<AuditEntryDto>> RecentAsync(
        int count,
        CancellationToken cancellationToken = default)
    {
        var items = await _db.AuditEntries
            .AsNoTracking()
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(count, 1, 100))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return items.Select(ToDto).ToList();
    }

    /// <summary>实体到 DTO 的映射。</summary>
    public static AuditEntryDto ToDto(AuditEntry entry)
    {
        return new AuditEntryDto(
            entry.Id,
            entry.OccurredAt,
            entry.PushId,
            entry.Operation,
            entry.Action,
            entry.Result,
            entry.KeyId,
            entry.UserId,
            entry.UserName,
            entry.RepositoryId,
            entry.RepositoryName,
            entry.RefName,
            entry.OldSha,
            entry.NewSha,
            entry.Reason,
            entry.ClientIp);
    }
}
