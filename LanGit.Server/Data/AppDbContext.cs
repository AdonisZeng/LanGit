using LanGit.Core.Constants;
using Microsoft.EntityFrameworkCore;

namespace LanGit.Server.Data;

/// <summary>
/// 服务端 EF Core 上下文。表名、大小写排序规则与唯一索引在此集中定义，
/// Agent 的轻量 SQL 依赖同一套物理结构。
/// </summary>
public sealed class AppDbContext : DbContext
{
    /// <summary>使用外部传入的选项创建上下文。</summary>
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    /// <summary>用户集合。</summary>
    public DbSet<User> Users => Set<User>();

    /// <summary>公钥集合。</summary>
    public DbSet<SshKey> SshKeys => Set<SshKey>();

    /// <summary>仓库集合。</summary>
    public DbSet<Repository> Repositories => Set<Repository>();

    /// <summary>成员集合。</summary>
    public DbSet<RepoMember> RepoMembers => Set<RepoMember>();

    /// <summary>保护分支集合。</summary>
    public DbSet<ProtectedBranch> ProtectedBranches => Set<ProtectedBranch>();

    /// <summary>审计集合。</summary>
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    /// <summary>设置集合。</summary>
    public DbSet<Setting> Settings => Set<Setting>();

    /// <summary>配置物理表结构。SQLite 的 NOCASE 排序规则直接绑定到列上。</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(builder =>
        {
            builder.ToTable(LanTables.Users);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.UserName).IsRequired().UseCollation("NOCASE");
            builder.HasIndex(x => x.UserName).IsUnique();
            builder.Property(x => x.DisplayName).IsRequired();
            builder.Property(x => x.Role).IsRequired();
            builder.Property(x => x.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<SshKey>(builder =>
        {
            builder.ToTable(LanTables.SshKeys);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Title).IsRequired();
            builder.Property(x => x.PublicKey).IsRequired();
            builder.Property(x => x.Fingerprint).IsRequired();
            builder.HasIndex(x => x.Fingerprint).IsUnique();
            builder.HasIndex(x => x.UserId);
            builder.Property(x => x.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<Repository>(builder =>
        {
            builder.ToTable(LanTables.Repositories);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Name).IsRequired().UseCollation("NOCASE");
            builder.HasIndex(x => x.Name).IsUnique();
            builder.Property(x => x.DefaultBranch).IsRequired();
            builder.Property(x => x.State).IsRequired();
            builder.Property(x => x.DiskPath).IsRequired();
            builder.Property(x => x.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<RepoMember>(builder =>
        {
            builder.ToTable(LanTables.RepoMembers);
            builder.HasKey(x => x.Id);
            builder.HasIndex(x => new { x.RepositoryId, x.UserId }).IsUnique();
            builder.Property(x => x.Access).IsRequired();
            builder.Property(x => x.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<ProtectedBranch>(builder =>
        {
            builder.ToTable(LanTables.ProtectedBranches);
            builder.HasKey(x => x.Id);
            builder.HasIndex(x => new { x.RepositoryId, x.Pattern }).IsUnique();
            builder.Property(x => x.Pattern).IsRequired();
        });

        modelBuilder.Entity<AuditEntry>(builder =>
        {
            builder.ToTable(LanTables.AuditEntries);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.OccurredAt).IsRequired();
            builder.Property(x => x.Action).IsRequired();
            builder.Property(x => x.Result).IsRequired();
            builder.HasIndex(x => new { x.RepositoryId, x.OccurredAt });
            builder.HasIndex(x => new { x.UserId, x.OccurredAt });
            builder.HasIndex(x => new { x.Result, x.OccurredAt });
            builder.HasIndex(x => new { x.PushId, x.RefName })
                .IsUnique()
                .HasFilter("\"PushId\" IS NOT NULL");
        });

        modelBuilder.Entity<Setting>(builder =>
        {
            builder.ToTable(LanTables.Settings);
            builder.HasKey(x => x.Key);
            builder.Property(x => x.Value).IsRequired();
        });
    }
}
