using System.Globalization;

namespace LanGit.Server.Services;

/// <summary>
/// 仓库会话锁。Agent 以共享读方式持有同一文件，维护、删除与存储迁移以独占方式打开它，
/// 因此独占成功即代表该仓库没有在途的 Git 会话。
/// </summary>
public static class RepositoryLock
{
    /// <summary>
    /// 以独占方式打开指定仓库的会话锁；超时返回 null，调用方必须自行回滚状态。
    /// </summary>
    public static async Task<FileStream?> TryAcquireExclusiveAsync(
        string locksRoot,
        int repositoryId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(locksRoot);
        var lockPath = Path.Combine(
            locksRoot,
            repositoryId.ToString(CultureInfo.InvariantCulture) + ".lock");
        var deadline = DateTime.UtcNow + timeout;
        var firstAttempt = true;
        // 即使 timeout 为 0（非阻塞探测）也必须先尝试打开一次。
        while (firstAttempt || DateTime.UtcNow < deadline)
        {
            firstAttempt = false;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    break;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }
}
