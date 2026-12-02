using Guixu.Core;

namespace Guixu.Ipc;

/// <summary>
/// 后台服务里的全局搜索：持有索引和变更监听，扫描放在后台线程上做，不阻塞管道请求。
/// 界面进程不直接碰索引库，搜索和范围管理都经管道请求到这里。
/// </summary>
public sealed class IndexHost : IDisposable
{
    private readonly IndexWatcher _watcher;
    private int _scanning;

    public SearchIndex Index { get; }
    public string? LastError { get; private set; }
    public bool Scanning => Volatile.Read(ref _scanning) > 0;

    /// <param name="catalog">托管库索引；给出后全局搜索支持 #标签 筛选。</param>
    /// <param name="tags">2.0 标签库；给出后所有文件夹里的标签都参与 #标签 筛选。</param>
    public IndexHost(string databasePath, TimeSpan? notificationDelay = null, Catalog? catalog = null, FileTags? tags = null)
    {
        Index = new SearchIndex(databasePath);
        if (catalog is not null || tags is not null)
        {
            Index.TagPaths = tag =>
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (tags is not null)
                    paths.UnionWith(tags.PathsWithTag(tag));
                if (catalog is not null)
                    paths.UnionWith(catalog.PathsWithTag(tag));
                return paths;
            };
        }
        _watcher = new IndexWatcher(Index, notificationDelay);
    }

    /// <summary>装载上次留下的索引并开始监听。启动时调用一次；不重新扫描磁盘。</summary>
    public void Start()
    {
        Index.Load();
        // 装载时的临时内存同样立即归还。
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _watcher.Start();
    }

    public IndexStatus Status() => new()
    {
        Roots = Index.Roots(), Count = Index.Count, MemoryBytes = Index.MemoryBytes, Scanning = Scanning, Error = LastError,
    };

    public Task AddRoot(string path)
    {
        Index.AddRoot(path);
        // 先开始监听再扫描：扫描期间发生的变化由通知补上，不会漏。
        _watcher.Start();
        return Rescan(Paths.Resolve(path));
    }

    public void RemoveRoot(string path)
    {
        Index.RemoveRoot(path);
        _watcher.Start();
    }

    /// <summary>在后台扫描一个范围（null 为全部）。返回的任务在扫描结束时完成。</summary>
    public Task Rescan(string? root)
    {
        Interlocked.Increment(ref _scanning);
        return Task.Run(() =>
        {
            try
            {
                Index.Scan(root);
                LastError = null;
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                LastError = Errors.Text(exception);
            }
            finally
            {
                Interlocked.Decrement(ref _scanning);
                // 扫描会临时用掉几十 MB（目录项、数据库写入）。后台服务常驻，扫完立刻把这部分还给系统。
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
        });
    }

    public void Dispose() => _watcher.Dispose();
}
