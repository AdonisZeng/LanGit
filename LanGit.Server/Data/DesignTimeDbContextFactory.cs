using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LanGit.Server.Data;

/// <summary>
/// 设计时上下文工厂，供 dotnet-ef 生成迁移使用。
/// 运行期连接串由 SettingsService 提供，不读取该文件。
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    /// <summary>创建仅用于迁移生成的设计时上下文。</summary>
    public AppDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=lanssh-design.db")
            .Options;
        return new AppDbContext(options);
    }
}
