using LanGit.Core.Constants;
using Microsoft.Data.Sqlite;

namespace LanGit.Core.Data;

/// <summary>Agent 读取的最小用户行。</summary>
public sealed record UserRow(int Id, string UserName, string DisplayName, string Role, bool IsEnabled);

/// <summary>公钥与所属用户的联合行，供 ssh-shell 一次查询完成身份校验。</summary>
public sealed record KeyWithUserRow(
    int KeyId,
    int UserId,
    bool KeyActive,
    string? RevokedAt,
    string UserName,
    string DisplayName,
    string Role,
    bool UserEnabled);

/// <summary>仓库行。State 为字符串，避免 Agent 引用 EF 模型。</summary>
public sealed record RepositoryRow(
    int Id,
    string Name,
    string? Description,
    string DefaultBranch,
    string State,
    string DiskPath);

/// <summary>保护分支行。</summary>
public sealed record ProtectedBranchRow(string Pattern, bool BlockDirectPush, bool BlockForcePush);

/// <summary>
/// 待写入审计的载荷。属性可为空以兼容管理操作与 spool 补录。
/// </summary>
public sealed class NewAuditEntry
{
    /// <summary>发生时间（UTC 规范文本）。</summary>
    public string OccurredAt { get; init; } = LanTime.NowText();

    /// <summary>一次推送共享的 GUID；管理操作为空。</summary>
    public string? PushId { get; init; }

    /// <summary>操作名：receive-pack / upload-pack / 管理操作。</summary>
    public string? Operation { get; init; }

    /// <summary>动作类型。</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>结果。</summary>
    public string Result { get; init; } = string.Empty;

    /// <summary>公钥主键。</summary>
    public int? KeyId { get; init; }

    /// <summary>用户主键。</summary>
    public int? UserId { get; init; }

    /// <summary>用户登录名快照。</summary>
    public string? UserName { get; init; }

    /// <summary>仓库主键。</summary>
    public int? RepositoryId { get; init; }

    /// <summary>仓库名快照。</summary>
    public string? RepositoryName { get; init; }

    /// <summary>引用名。</summary>
    public string? RefName { get; init; }

    /// <summary>旧 SHA。</summary>
    public string? OldSha { get; init; }

    /// <summary>新 SHA。</summary>
    public string? NewSha { get; init; }

    /// <summary>拒绝原因。</summary>
    public string? Reason { get; init; }

    /// <summary>客户端地址。</summary>
    public string? ClientIp { get; init; }
}

/// <summary>
/// Agent 使用的轻量 SQLite 访问层。
/// 只做直接 SQL，不引入 EF Core，以降低每次推送的启动开销。
/// 表名集中定义在 <see cref="LanTables"/>，由集成测试校验与 EF 模型一致。
/// </summary>
public sealed class LanDatabase
{
    private readonly string _connectionString;

    /// <summary>创建访问器；数据库文件不存在时打开会得到空库，查询随即失败。</summary>
    public LanDatabase(string dbPath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            DefaultTimeout = 5,
            Pooling = true,
        }.ToString();
    }

    /// <summary>打开一个短连接。</summary>
    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <summary>按主键查询公钥并联合用户信息。</summary>
    public async Task<KeyWithUserRow?> FindKeyWithUserAsync(
        int keyId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT k.Id, k.UserId, k.IsActive, k.RevokedAt,
                   u.UserName, u.DisplayName, u.Role, u.IsEnabled
            FROM {LanTables.SshKeys} k
            JOIN {LanTables.Users} u ON u.Id = k.UserId
            WHERE k.Id = $id
            """;
        command.Parameters.AddWithValue("$id", keyId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new KeyWithUserRow(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt64(2) != 0,
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetInt64(7) != 0);
    }

    /// <summary>按主键查询用户。</summary>
    public async Task<UserRow?> FindUserAsync(int userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, UserName, DisplayName, Role, IsEnabled
            FROM {LanTables.Users}
            WHERE Id = $id
            """;
        command.Parameters.AddWithValue("$id", userId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new UserRow(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4) != 0);
    }

    /// <summary>按名称查询仓库（大小写不敏感）。</summary>
    public async Task<RepositoryRow?> FindRepositoryByNameAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Name, Description, DefaultBranch, State, DiskPath
            FROM {LanTables.Repositories}
            WHERE Name = $name COLLATE NOCASE
            """;
        command.Parameters.AddWithValue("$name", name);
        return await ReadRepositoryAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按主键查询仓库。</summary>
    public async Task<RepositoryRow?> FindRepositoryByIdAsync(
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Name, Description, DefaultBranch, State, DiskPath
            FROM {LanTables.Repositories}
            WHERE Id = $id
            """;
        command.Parameters.AddWithValue("$id", repositoryId);
        return await ReadRepositoryAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按磁盘路径查询仓库，用于 hooks 在缺少环境变量时兜底识别仓库。</summary>
    public async Task<RepositoryRow?> FindRepositoryByDiskPathAsync(
        string diskPath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Name, Description, DefaultBranch, State, DiskPath
            FROM {LanTables.Repositories}
            WHERE DiskPath = $path COLLATE NOCASE
            """;
        command.Parameters.AddWithValue("$path", Path.GetFullPath(diskPath));
        return await ReadRepositoryAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>查询成员级别；非成员返回 null。</summary>
    public async Task<string?> FindMemberAccessAsync(
        int repositoryId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Access FROM {LanTables.RepoMembers}
            WHERE RepositoryId = $repoId AND UserId = $userId
            """;
        command.Parameters.AddWithValue("$repoId", repositoryId);
        command.Parameters.AddWithValue("$userId", userId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    /// <summary>查询仓库的保护分支列表。</summary>
    public async Task<IReadOnlyList<ProtectedBranchRow>> GetProtectedBranchesAsync(
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        var result = new List<ProtectedBranchRow>();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Pattern, BlockDirectPush, BlockForcePush
            FROM {LanTables.ProtectedBranches}
            WHERE RepositoryId = $repoId
            """;
        command.Parameters.AddWithValue("$repoId", repositoryId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ProtectedBranchRow(
                reader.GetString(0),
                reader.GetInt64(1) != 0,
                reader.GetInt64(2) != 0));
        }

        return result;
    }

    /// <summary>
    /// 写入审计。ignoreDuplicate 为 true 时使用 INSERT OR IGNORE，
    /// 依赖 (PushId, RefName) 唯一部分索引完成 spool 补录去重。
    /// </summary>
    public async Task InsertAuditAsync(
        NewAuditEntry entry,
        bool ignoreDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            {(ignoreDuplicate ? "INSERT OR IGNORE" : "INSERT")} INTO {LanTables.AuditEntries}
                (OccurredAt, PushId, Operation, Action, Result, KeyId, UserId, UserName,
                 RepositoryId, RepositoryName, RefName, OldSha, NewSha, Reason, ClientIp)
            VALUES
                ($occurredAt, $pushId, $operation, $action, $result, $keyId, $userId, $userName,
                 $repoId, $repoName, $refName, $oldSha, $newSha, $reason, $clientIp)
            """;
        command.Parameters.AddWithValue("$occurredAt", entry.OccurredAt);
        command.Parameters.AddWithValue("$pushId", (object?)entry.PushId ?? DBNull.Value);
        command.Parameters.AddWithValue("$operation", (object?)entry.Operation ?? DBNull.Value);
        command.Parameters.AddWithValue("$action", entry.Action);
        command.Parameters.AddWithValue("$result", entry.Result);
        command.Parameters.AddWithValue("$keyId", (object?)entry.KeyId ?? DBNull.Value);
        command.Parameters.AddWithValue("$userId", (object?)entry.UserId ?? DBNull.Value);
        command.Parameters.AddWithValue("$userName", (object?)entry.UserName ?? DBNull.Value);
        command.Parameters.AddWithValue("$repoId", (object?)entry.RepositoryId ?? DBNull.Value);
        command.Parameters.AddWithValue("$repoName", (object?)entry.RepositoryName ?? DBNull.Value);
        command.Parameters.AddWithValue("$refName", (object?)entry.RefName ?? DBNull.Value);
        command.Parameters.AddWithValue("$oldSha", (object?)entry.OldSha ?? DBNull.Value);
        command.Parameters.AddWithValue("$newSha", (object?)entry.NewSha ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", (object?)entry.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$clientIp", (object?)entry.ClientIp ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>尽力更新公钥最近使用时间；失败不得影响正在进行的 Git 会话。</summary>
    public async Task TryTouchKeyAsync(int keyId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var command = connection.CreateCommand();
            command.CommandText = $"UPDATE {LanTables.SshKeys} SET LastUsedAt = $now WHERE Id = $id";
            command.Parameters.AddWithValue("$now", LanTime.NowText());
            command.Parameters.AddWithValue("$id", keyId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 审计/统计属性可丢，不能因此拒绝本次 Git 传输。
        }
    }

    private static async Task<RepositoryRow?> ReadRepositoryAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RepositoryRow(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5));
    }
}
