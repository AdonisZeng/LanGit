namespace LanGit.Server.Infrastructure;

/// <summary>
/// 目录搬运。Windows 的 Directory.Move 只能在同卷内重命名，而仓库存储位置可以改到其他磁盘，
/// 仓库进回收站也可能跨卷，因此这里统一提供“同卷改名、跨卷复制+删源”的实现。
/// </summary>
public static class DirectoryMover
{
    /// <summary>
    /// 把 <paramref name="source"/> 搬到 <paramref name="target"/>。
    /// 跨卷时先复制到同卷的 &lt;target&gt;.moving 再改名，复制中途失败不会在目标位置留下半个仓库。
    /// 返回一条可供日志使用的警告（源目录残留），没有警告时返回 null。
    /// </summary>
    public static string? Move(string source, string target)
    {
        try
        {
            Directory.Move(source, target);
            return null;
        }
        catch (IOException) when (!Directory.Exists(target))
        {
            // 跨卷或跨设备：退化为复制 + 删源。
        }

        var staging = target + ".moving";
        TryDelete(staging);
        try
        {
            CopyDirectory(source, staging);
            Directory.Move(staging, target);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }

        try
        {
            Directory.Delete(source, recursive: true);
            return null;
        }
        catch (Exception ex)
        {
            // 源目录删不掉不影响结果：调用方已经把记录指向新位置，源目录只是残留。
            return $"已复制到 {target}，但源目录 {source} 未能删除：{ex.Message}";
        }
    }

    /// <summary>递归复制目录并保留文件时间戳。</summary>
    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 残留目录留给人工清理。
        }
    }
}
