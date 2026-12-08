using System.Text.Json;
using LanGit.Core.Data;
using LanGit.Core.Paths;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LanGit.Server.Data;

/// <summary>
/// 数据库初始化与启动期修复。
/// 有迁移时执行迁移；尚无迁移的开发阶段回退到 EnsureCreated，保证可运行。
/// </summary>
public static class DbInitializer
{
    /// <summary>创建连接字符串，统一 busy timeout。</summary>
    public static string BuildConnectionString(string dbPath)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            DefaultTimeout = 5,
            Pooling = true,
        }.ToString();
    }

    /// <summary>确保数据库已创建并处于 WAL 模式。</summary>
    public static async Task EnsureDatabaseAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var migrations = db.Database.GetMigrations().ToList();
        if (migrations.Count > 0)
        {
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 启动期状态修复：把上次维护被中断遗留的 Maintaining 复位为 Active。
    /// Deleting 保持不变，继续等待清理。
    /// </summary>
    public static async Task ResetInterruptedMaintenanceAsync(
        AppDbContext db,
        CancellationToken cancellationToken = default)
    {
        await db.Database.ExecuteSqlRawAsync(
                "UPDATE Repositories SET State = 'Active' WHERE State = 'Maintaining';",
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 把 spool 中的审计补录进数据库。正常路径由 Agent 即时入库，
    /// 本方法只处理故障期间遗留的文件，按 (PushId, RefName) 去重。
    /// </summary>
    public static async Task<int> IngestSpoolAsync(
        AppDbContext db,
        string spoolDir,
        string dbPath,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(spoolDir))
        {
            return 0;
        }

        var database = new LanDatabase(dbPath);
        var imported = 0;
        foreach (var file in Directory.EnumerateFiles(spoolDir, "*.jsonl"))
        {
            string[] lines;
            try
            {
                lines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log($"读取 spool 文件失败 {Path.GetFileName(file)}：{ex.Message}");
                continue;
            }

            var success = true;
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var entry = JsonSerializer.Deserialize<NewAuditEntry>(line, LanJson.Options);
                    if (entry is null)
                    {
                        continue;
                    }

                    var duplicate = entry.PushId is not null
                                    && entry.RefName is not null
                                    && await db.AuditEntries.AnyAsync(
                                            x => x.PushId == entry.PushId && x.RefName == entry.RefName,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                    if (duplicate)
                    {
                        continue;
                    }

                    await database.InsertAuditAsync(entry, ignoreDuplicate: true, cancellationToken)
                        .ConfigureAwait(false);
                    imported++;
                }
                catch (Exception ex)
                {
                    success = false;
                    log($"补录 spool 行失败 {Path.GetFileName(file)}：{ex.Message}");
                    break;
                }
            }

            if (success)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex)
                {
                    log($"删除 spool 文件失败 {file}：{ex.Message}");
                }
            }
        }

        return imported;
    }
}
