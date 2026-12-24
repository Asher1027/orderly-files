using System.Runtime.InteropServices;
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
        Roots = Index.Roots(),
        Count = Index.Count,
        MemoryBytes = Index.MemoryBytes,
        Scanning = Scanning,
        LastScanned = Index.LastScannedUnix(),
        Error = LastError,
    };

    /// <summary>把操作引擎刚完成的路径变化即时反映到全局索引，并把整理/移动后的文件记为“最近整理过”优先排序。</summary>
    public void SyncTask(TaskRecord record, bool undone)
    {
        try
        {
            var changes = new List<IndexChange>();
            var markRecent = new List<string>();
            foreach (var item in record.Items)
            {
                if (!undone && item.Status == OpStatus.Done)
                {
                    switch (item.Op)
                    {
                        case OpKind.Move or OpKind.Rename when item.Source.Length > 0 && item.Target.Length > 0:
                            changes.Add(new IndexChange(IndexChangeKind.Rename, item.Source, item.Target));
                            markRecent.Add(item.Target);
                            break;
                        case OpKind.Copy or OpKind.NewFile or OpKind.NewFolder or OpKind.Restore when item.Target.Length > 0:
                            changes.Add(new IndexChange(IndexChangeKind.Upsert, item.Target));
                            markRecent.Add(item.Target);
                            break;
                        case OpKind.Delete or OpKind.Purge or OpKind.SystemBin when item.Source.Length > 0:
                            changes.Add(new IndexChange(IndexChangeKind.Delete, item.Source));
                            break;
                    }
                }
                else if (undone && item.Status == ItemStatus.Undone)
                {
                    if (item.Source.Length > 0 && Files.Exists(item.Source))
                        changes.Add(new IndexChange(IndexChangeKind.Upsert, item.Source));
                    if (item.Target.Length > 0 && !Files.Exists(item.Target))
                        changes.Add(new IndexChange(IndexChangeKind.Delete, item.Target));
                }
            }
            if (changes.Count > 0)
                Index.Apply(changes);
            foreach (var target in markRecent.Take(50))
                Index.MarkUsed(target);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
        }
    }

    /// <summary>
    /// 首次尚未配置索引范围时，登记默认的用户文件夹、托管库和收藏夹，并在电脑空闲时后台完成首次全量扫描。
    /// </summary>
    public void EnsureDefaultRoots(IEnumerable<string> candidates, CancellationToken cancellation = default)
    {
        var resolved = candidates
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => Paths.Resolve(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToList();
        var kept = new List<string>();
        foreach (var path in resolved)
        {
            if (kept.Any(parent => Paths.Same(path, parent) || Paths.IsRelativeTo(path, parent)))
                continue;
            kept.Add(path);
            Index.AddRoot(path);
        }
        if (kept.Count == 0)
            return;
        _watcher.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                // 等待电脑短暂空闲（键鼠无输入 >= 3 秒，或最多等 20 秒后以低优先级开始），避免开机瞬间抢磁盘。
                for (var waited = 0; waited < 20 && !cancellation.IsCancellationRequested; waited++)
                {
                    if (IdleMilliseconds() >= 3000)
                        break;
                    await Task.Delay(1000, cancellation);
                }
                if (!cancellation.IsCancellationRequested)
                    await Rescan(null);
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellation);
    }

    private static uint IdleMilliseconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Time) : 5000;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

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
