using System.IO.Pipes;
using System.Text.Json;
using Guixu.Core;

namespace Guixu.Ipc;

/// <summary>
/// 后台服务的管道服务端。它持有唯一的操作引擎；界面进程的所有改动请求都从这里进入。
/// 请求分三类：握手与退出、全局搜索、文件操作（op.* 与 recycle.*，改动磁盘的一次只执行一个）。
/// </summary>
public sealed class AgentServer(Organizer organizer, string pipeName, string version, int recovered, IndexHost? index = null, OperationEngine? operations = null)
{
    private readonly CancellationTokenSource _stop = new();
    // 改动磁盘的请求一次只执行一个：多个界面窗口同时操作同一批文件时不会互相踩到。
    private readonly SemaphoreSlim _mutation = new(1, 1);

    public string PipeName { get; } = pipeName;

    public void Stop() => _stop.Cancel();

    /// <summary>接受连接直到收到退出请求。每个连接独立处理，互不阻塞。</summary>
    public async Task RunAsync(CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token);
        var connections = new List<Task>();
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(linked.Token);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
                connections.Add(ServeAsync(pipe, linked.Token));
                connections.RemoveAll(task => task.IsCompleted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        await Task.WhenAll(connections);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellation)
    {
        await using (pipe)
        {
            try
            {
                while (await Framing.ReadAsync(pipe, cancellation) is { } request)
                {
                    await Framing.WriteAsync(pipe, Handle(request), cancellation);
                    if (request.Method == Methods.Shutdown)
                    {
                        Stop();
                        return;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidDataException or JsonException)
            {
                // 对端断开或发来无法解析的数据：只结束这一条连接。
            }
        }
    }

    public IpcMessage Handle(IpcMessage request)
    {
        if (request.Version != IpcMessage.ProtocolVersion)
            return request.Fail($"协议版本不一致：后台服务为 {IpcMessage.ProtocolVersion}，界面为 {request.Version}。请重启归序。");
        try
        {
            return request.Method switch
            {
                Methods.Ping => request.Reply(IpcJson.Element(new PingReply
                {
                    Protocol = IpcMessage.ProtocolVersion, Version = version, ProcessId = Environment.ProcessId, Recovered = recovered,
                }, IpcJson.Default.PingReply)),
                Methods.HistoryList => request.Reply(IpcJson.Element(organizer.History().Select(record => new TaskSummary
                {
                    Id = record.Id, Time = record.Time, Root = record.Root,
                    Status = record.Status ?? Organizer.TaskStatus(record), Items = record.Items.Count,
                }).ToList(), IpcJson.Default.ListTaskSummary)),
                Methods.Shutdown => request.Reply(),
                Methods.Search or Methods.SearchUsed or Methods.IndexStatus or Methods.IndexAddRoot or Methods.IndexRemoveRoot or Methods.IndexRescan
                    => HandleIndex(request),
                _ when request.Method.StartsWith("op.", StringComparison.Ordinal) || request.Method.StartsWith("recycle.", StringComparison.Ordinal)
                    => HandleOperation(request),
                _ => request.Fail($"未知请求：{request.Method}"),
            };
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            return request.Fail(Errors.Text(exception));
        }
        catch (JsonException)
        {
            return request.Fail("请求内容格式无效。");
        }
    }

    private IpcMessage HandleOperation(IpcMessage request)
    {
        if (operations is null)
            return request.Fail("后台服务没有启用文件操作。");
        var args = request.Payload?.Deserialize(IpcJson.Default.OpRequest) ?? new OpRequest();
        List<string> Paths() => args.Paths is { Count: > 0 } paths ? paths : throw new GuixuException("没有给出要处理的文件。");
        string Required(string? value, string what) => string.IsNullOrWhiteSpace(value) ? throw new GuixuException($"没有给出{what}。") : value;
        var collision = args.Collision == "skip" ? Collision.Skip : Collision.KeepBoth;

        switch (request.Method)
        {
            case OpMethods.History:
                return request.Reply(IpcJson.Element(operations.History().Take(200).Select(record => new OpHistoryEntry
                {
                    TaskId = record.Id, Time = record.Time, Kind = record.Kind ?? "", Status = record.Status ?? "",
                    Message = OpSummary.Describe(record), Undoable = operations.CanUndo(record),
                }).ToList(), IpcJson.Default.ListOpHistoryEntry));
            case OpMethods.RecycleList:
                return request.Reply(IpcJson.Element(new RecycleReply
                {
                    Entries = [.. operations.Recycle.List(args.Text).Select(entry => new RecycleEntryDto
                    {
                        Id = entry.Id, Name = entry.Name, Original = entry.OriginalPath, Folder = entry.Folder, Size = entry.Size, Deleted = entry.Deleted,
                    })],
                    TotalSize = operations.Recycle.TotalSize,
                }, IpcJson.Default.RecycleReply));
        }
        if (!OpMethods.IsMutation(request.Method))
            return request.Fail($"未知请求：{request.Method}");

        _mutation.Wait();
        try
        {
            if (request.Method == OpMethods.Undo)
            {
                var record = args.TaskId is null
                    ? operations.History().FirstOrDefault(operations.CanUndo) ?? throw new GuixuException("没有可以撤销的操作。")
                    : operations.Find(args.TaskId) ?? throw new GuixuException("找不到这条操作记录。");
                var result = operations.Undo(record);
                var reply = ReplyFor(operations, record);
                reply.Message = result.Errors.Count == 0
                    ? $"已撤销{OpKind.Label(record.Kind)}"
                    : $"已撤销 {result.Restored} 项；{result.Errors.Count} 项保留：{result.Errors[0]}";
                return request.Reply(IpcJson.Element(reply, IpcJson.Default.OpReply));
            }
            var done = request.Method switch
            {
                OpMethods.NewFolder => operations.NewFolder(Required(args.Parent, "所在文件夹"), args.Name),
                OpMethods.NewFile => operations.NewFile(Required(args.Parent, "所在文件夹"), Required(args.Name, "文件名")),
                OpMethods.Rename => operations.Rename(Required(args.Path, "要重命名的项目"), Required(args.Name, "新名称")),
                OpMethods.Move => operations.Move(Paths(), Required(args.Destination, "目标文件夹"), collision),
                OpMethods.Copy => operations.Copy(Paths(), Required(args.Destination, "目标文件夹"), collision),
                OpMethods.Delete => operations.Delete(Paths()),
                OpMethods.Purge => operations.Purge(Paths()),
                OpMethods.RecycleRestore => operations.Restore(args.Ids is { Count: > 0 } ids ? ids : throw new GuixuException("没有给出要恢复的项目。")),
                _ => operations.PurgeRecycled(args.Ids is { Count: > 0 } purge ? purge : [.. operations.Recycle.List().Select(entry => entry.Id)]),
            };
            return request.Reply(IpcJson.Element(ReplyFor(operations, done), IpcJson.Default.OpReply));
        }
        finally
        {
            _mutation.Release();
        }
    }

    private static OpReply ReplyFor(OperationEngine operations, TaskRecord record) => new()
    {
        TaskId = record.Id, Kind = record.Kind ?? "", Status = record.Status ?? "", Message = OpSummary.Describe(record),
        Undoable = operations.CanUndo(record),
        Items = [.. record.Items.Select(item => new OpItemDto
        {
            Op = item.Op ?? "", Source = item.Source, Target = item.Target, Status = item.Status, Error = item.Error.Length > 0 ? item.Error : null,
        })],
    };

    private IpcMessage HandleIndex(IpcMessage request)
    {
        if (index is null)
            return request.Fail("后台服务没有启用全局搜索。");
        string? RequestedPath() => request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path;
        switch (request.Method)
        {
            case Methods.Search:
                var search = request.Payload?.Deserialize(IpcJson.Default.SearchRequest) ?? new SearchRequest();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var page = index.Index.Search(search.Text, Math.Clamp(search.Limit, 1, 500));
                return request.Reply(IpcJson.Element(new SearchReply
                {
                    Hits = [.. page.Hits.Select(hit => new SearchHitDto { Path = hit.Path, Name = hit.Name, Folder = hit.IsFolder, Size = hit.Size, Mtime = hit.MtimeNs })],
                    Total = page.Total, Note = page.Note, Micros = (long)clock.Elapsed.TotalMicroseconds,
                }, IpcJson.Default.SearchReply));
            case Methods.SearchUsed:
                index.Index.MarkUsed(RequestedPath() ?? throw new GuixuException("没有给出被打开的路径。"));
                return request.Reply();
            case Methods.IndexAddRoot:
                _ = index.AddRoot(RequestedPath() ?? throw new GuixuException("没有给出要索引的文件夹。"));
                break;
            case Methods.IndexRemoveRoot:
                index.RemoveRoot(RequestedPath() ?? throw new GuixuException("没有给出要取消的文件夹。"));
                break;
            case Methods.IndexRescan:
                _ = index.Rescan(RequestedPath());
                break;
        }
        return request.Reply(IpcJson.Element(index.Status(), IpcJson.Default.IndexStatus));
    }
}

/// <summary>界面进程一侧的连接。</summary>
public sealed class AgentClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private long _nextId;

    private AgentClient(NamedPipeClientStream pipe) => _pipe = pipe;

    public static async Task<AgentClient> ConnectAsync(string pipeName, int timeoutMilliseconds = 2000, CancellationToken cancellation = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMilliseconds, cancellation);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
        return new AgentClient(pipe);
    }

    public async Task<IpcMessage> SendAsync(string method, JsonElement? payload = null, CancellationToken cancellation = default)
    {
        var request = IpcMessage.Request(Interlocked.Increment(ref _nextId), method, payload);
        await Framing.WriteAsync(_pipe, request, cancellation);
        return await Framing.ReadAsync(_pipe, cancellation) ?? throw new EndOfStreamException("后台服务已断开。");
    }

    public ValueTask DisposeAsync() => _pipe.DisposeAsync();
}
