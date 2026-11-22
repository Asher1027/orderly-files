using System.Collections.Concurrent;

namespace Guixu.Core;

/// <summary>
/// 用系统的目录变更通知让全局索引保持最新：空闲时不扫描磁盘，有变化才被唤醒。
/// 通知先进队列，攒够一小段时间再合成一批写入。通知缓冲区溢出时（短时间内变化太多）
/// 改为把那个根目录重新扫描一遍。
/// </summary>
public sealed class IndexWatcher : IDisposable
{
    private readonly SearchIndex _index;
    private readonly TimeSpan _delay;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentQueue<IndexChange> _pending = new();
    private readonly ConcurrentQueue<string> _rescan = new();
    private readonly Timer _timer;
    private readonly Lock _flushing = new();

    /// <summary>成功写入索引的通知条数，诊断和测试用。</summary>
    public long Applied { get; private set; }

    /// <summary>因缓冲区溢出而触发的重新扫描次数。</summary>
    public int Rescans { get; private set; }

    public IndexWatcher(SearchIndex index, TimeSpan? delay = null)
    {
        _index = index;
        _delay = delay ?? TimeSpan.FromMilliseconds(500);
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>开始监听索引当前的全部根目录。根目录有增减后重新调用。</summary>
    public void Start()
    {
        Stop();
        foreach (var root in _index.Roots().Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Created += (_, e) => Queue(new IndexChange(IndexChangeKind.Upsert, e.FullPath));
            watcher.Changed += (_, e) => Queue(new IndexChange(IndexChangeKind.Upsert, e.FullPath));
            watcher.Deleted += (_, e) => Queue(new IndexChange(IndexChangeKind.Delete, e.FullPath));
            watcher.Renamed += (_, e) => Queue(new IndexChange(IndexChangeKind.Rename, e.OldFullPath, e.FullPath));
            watcher.Error += (_, _) =>
            {
                _rescan.Enqueue(root);
                _timer.Change(_delay, Timeout.InfiniteTimeSpan);
            };
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
    }

    public void Stop()
    {
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
    }

    /// <summary>立即把队列里的通知写入索引。平时由定时器调用。</summary>
    public void Flush()
    {
        lock (_flushing)
        {
            if (_disposed)
                return;
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (_rescan.TryDequeue(out var root))
                roots.Add(root);
            foreach (var root in roots)
            {
                _index.Scan(root);
                Rescans++;
            }
            var batch = new List<IndexChange>();
            while (_pending.TryDequeue(out var change))
            {
                // 同一个文件连续写入会来一串“已更改”，相邻的重复只留一条。
                if (batch.Count == 0 || batch[^1] != change)
                    batch.Add(change);
            }
            if (batch.Count == 0)
                return;
            _index.Apply(batch);
            Applied += batch.Count;
        }
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
        // 等正在进行的那次写入结束，之后不再碰索引库：调用方接着就可能关闭或删除它。
        using var finished = new ManualResetEvent(false);
        if (_timer.Dispose(finished))
            finished.WaitOne(TimeSpan.FromSeconds(10));
        lock (_flushing)
        {
        }
    }

    private volatile bool _disposed;

    private void Queue(IndexChange change)
    {
        _pending.Enqueue(change);
        _timer.Change(_delay, Timeout.InfiniteTimeSpan);
    }
}
