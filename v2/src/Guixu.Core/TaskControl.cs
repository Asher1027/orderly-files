namespace Guixu.Core;

/// <summary>协作式的暂停与取消：引擎在处理每个文件前检查一次。</summary>
public sealed class TaskControl
{
    private readonly ManualResetEventSlim _running = new(true);
    private volatile bool _cancelled;

    public bool Cancelled => _cancelled;
    public bool Paused => !_running.IsSet && !_cancelled;

    public void Pause() => _running.Reset();
    public void Resume() => _running.Set();

    public void Cancel()
    {
        _cancelled = true;
        _running.Set();
    }

    public void Checkpoint()
    {
        _running.Wait();
        if (_cancelled)
            throw new TaskCancelledException();
    }
}

/// <summary>数据目录的进程锁。进程退出时由操作系统释放。</summary>
public sealed class ProcessLock : IDisposable
{
    private FileStream? _stream;

    public ProcessLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            if (stream.Length == 0)
            {
                stream.WriteByte((byte)'0');
                stream.Flush();
            }
            stream.Lock(0, 1);
        }
        catch (IOException exception)
        {
            stream.Dispose();
            throw new GuixuException("归序正在使用这个数据目录，请切换到已打开的窗口。" + $" ({exception.Message})");
        }
        _stream = stream;
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
