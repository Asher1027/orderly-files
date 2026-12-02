using System.IO.Pipes;
using System.Text.Json;
using Guixu.Core;

namespace Guixu.Ipc;

/// <summary>
/// 后台服务的管道服务端。它持有唯一的操作引擎；界面进程的所有改动请求都从这里进入。
/// 请求分三类：握手与退出、全局搜索、文件操作（op.* 与 recycle.*，改动磁盘的一次只执行一个）。
/// </summary>
public sealed class AgentServer(Organizer organizer, string pipeName, string version, int recovered, IndexHost? index = null, OperationEngine? operations = null,
    Favorites? favorites = null, FileTags? tags = null, Registry? registry = null, TabSession? tabs = null)
{
    private readonly CancellationTokenSource _stop = new();
    // 改动磁盘的请求一次只执行一个：多个界面窗口同时操作同一批文件时不会互相踩到。
    private readonly SemaphoreSlim _mutation = new(1, 1);

    public string PipeName { get; } = pipeName;

    public void Stop() => _stop.Cancel();

    /// <summary>在改动磁盘的请求之间插空执行（例如定时的回收区到期转出），不和它们同时进行。</summary>
    public T Exclusive<T>(Func<T> work)
    {
        _mutation.Wait();
        try
        {
            return work();
        }
        finally
        {
            _mutation.Release();
        }
    }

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
                _ when request.Method.StartsWith("places.", StringComparison.Ordinal) => HandlePlaces(request),
                _ when request.Method.StartsWith("tags.", StringComparison.Ordinal) => HandleTags(request),
                _ when request.Method.StartsWith("organize.", StringComparison.Ordinal) => HandleOrganize(request),
                _ when request.Method.StartsWith("session.", StringComparison.Ordinal) => HandleSession(request),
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

    private IpcMessage HandlePlaces(IpcMessage request)
    {
        if (favorites is null)
            return request.Fail("后台服务没有启用收藏夹。");
        var args = request.Payload?.Deserialize(IpcJson.Default.PlaceRequest) ?? new PlaceRequest();
        string Path() => string.IsNullOrWhiteSpace(args.Path) ? throw new GuixuException("没有给出文件夹。") : args.Path;
        switch (request.Method)
        {
            case PlaceMethods.List:
                break;
            case PlaceMethods.Pin:
                favorites.Pin(Path(), args.Index);
                break;
            case PlaceMethods.Unpin:
                favorites.Unpin(Path());
                break;
            case PlaceMethods.Move:
                favorites.Move(Path(), args.Index ?? throw new GuixuException("没有给出新位置。"));
                break;
            case PlaceMethods.Relocate:
                favorites.Relocate(Path(), args.NewPath ?? throw new GuixuException("没有给出新的文件夹。"));
                break;
            default:
                return request.Fail($"未知请求：{request.Method}");
        }
        return request.Reply(IpcJson.Element(new PlacesReply
        {
            Items = [.. favorites.List().Select(view => new PlaceDto { Path = view.Path, Missing = view.Missing, Moved = view.Moved })],
            Initialized = favorites.Initialized,
        }, IpcJson.Default.PlacesReply));
    }

    private IpcMessage HandleTags(IpcMessage request)
    {
        if (tags is null)
            return request.Fail("后台服务没有启用标签。");
        var args = request.Payload?.Deserialize(IpcJson.Default.TagRequest) ?? new TagRequest();
        switch (request.Method)
        {
            case TagMethods.Summary:
                return ReplySummary();
            case TagMethods.InFolder:
                if (string.IsNullOrWhiteSpace(args.Path))
                    throw new GuixuException("没有给出文件夹。");
                return request.Reply(IpcJson.Element(new FolderTagsReply { Items = tags.InFolder(args.Path) }, IpcJson.Default.FolderTagsReply));
            case TagMethods.For:
                return request.Reply(IpcJson.Element(new FolderTagsReply { Items = tags.For(args.Paths ?? []) }, IpcJson.Default.FolderTagsReply));
            case TagMethods.Items:
                if (string.IsNullOrWhiteSpace(args.Tag))
                    throw new GuixuException("没有给出标签名。");
                return request.Reply(IpcJson.Element(new TagItemsReply
                {
                    Items = [.. tags.Items(args.Tag).Select(item => new TaggedItemDto { Path = item.Path, Folder = item.Folder, Missing = item.Missing, Tags = item.Tags })],
                }, IpcJson.Default.TagItemsReply));
            case TagMethods.Change:
                if (args.Paths is not { Count: > 0 })
                    throw new GuixuException("没有给出要打标签的项目。");
                tags.Change(args.Paths, args.Add ?? [], args.Remove ?? []);
                return ReplySummary();
            case TagMethods.Rename:
                if (string.IsNullOrWhiteSpace(args.From) || string.IsNullOrWhiteSpace(args.To))
                    throw new GuixuException("没有给出原标签名或新标签名。");
                tags.RenameTag(args.From, args.To);
                return ReplySummary();
            case TagMethods.Delete:
                if (string.IsNullOrWhiteSpace(args.Tag))
                    throw new GuixuException("没有给出要删除的标签。");
                tags.DeleteTag(args.Tag);
                return ReplySummary();
            default:
                return request.Fail($"未知请求：{request.Method}");
        }

        IpcMessage ReplySummary() => request.Reply(IpcJson.Element(new TagSummaryReply
        {
            Tags = [.. tags.Summary().Select(pair => new TagCountDto { Tag = pair.Tag, Count = pair.Count })],
        }, IpcJson.Default.TagSummaryReply));
    }

    private IpcMessage HandleOrganize(IpcMessage request)
    {
        if (operations is null)
            return request.Fail("后台服务没有启用文件操作。");
        switch (request.Method)
        {
            case OrganizeMethods.Libraries:
                return ReplyLibraries();
            case OrganizeMethods.CreateLibrary:
                if (registry is null)
                    return request.Fail("后台服务没有启用托管库清单。");
                var create = request.Payload?.Deserialize(IpcJson.Default.CreateLibraryRequest) ?? new CreateLibraryRequest();
                var path = string.IsNullOrWhiteSpace(create.Path) ? throw new GuixuException("没有给出目标文件夹。") : create.Path.Trim();
                var name = string.IsNullOrWhiteSpace(create.Name) ? Path.GetFileName(path.TrimEnd('\\')) : create.Name.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    throw new GuixuException("请给托管库起一个名称。");
                var standard = string.IsNullOrWhiteSpace(create.Standard) ? Standards.FileType : create.Standard;
                List<Rule> rules;
                if (!string.IsNullOrWhiteSpace(create.Template) && ManagedRules.Templates.TryGetValue(create.Template, out var template))
                {
                    standard = Standards.Combined;
                    rules = [.. template.Select(rule => rule.Clone())];
                }
                else
                {
                    rules = ManagedRules.Preset(standard);
                }
                registry.Save(new Profile
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Name = name,
                    Path = path,
                    Standard = standard,
                    Rules = rules,
                    Fallback = "其他",
                });
                return ReplyLibraries();
            case OrganizeMethods.Preview:
                var preview = request.Payload?.Deserialize(IpcJson.Default.OrganizePreviewRequest) ?? new OrganizePreviewRequest();
                var plan = BuildPlan(preview);
                return request.Reply(IpcJson.Element(new OrganizePreviewReply
                {
                    Root = plan.Root,
                    Rows = [.. plan.Rows.Select(row => new OrganizeRowDto
                    {
                        Source = row.Source,
                        Target = row.Target,
                        RelativeTarget = Path.GetRelativePath(plan.Root, row.Target),
                        Size = row.Size,
                        Reason = row.Reason,
                        Conflict = row.Conflict is "无" ? null : row.Conflict,
                        Signature = row.Signature,
                    })],
                    Skipped = [.. plan.SkippedItems.Select(item => new SkippedDto { Source = item.Source, Reason = item.Reason })],
                }, IpcJson.Default.OrganizePreviewReply));
            case OrganizeMethods.Apply:
                var apply = request.Payload?.Deserialize(IpcJson.Default.OrganizeApplyRequest) ?? new OrganizeApplyRequest();
                if (string.IsNullOrWhiteSpace(apply.Root))
                    throw new GuixuException("没有给出整理目标根目录。");
                if (apply.Rows.Count == 0)
                    throw new GuixuException("没有选中需要整理的文件。");
                var confirmed = new OrganizePlan
                {
                    Root = apply.Root,
                    Rows = [.. apply.Rows.Select(row => new PlanRow
                    {
                        Source = row.Source, Target = row.Target, Signature = row.Signature, Size = row.Size, Reason = row.Reason, Conflict = row.Conflict,
                    })],
                };
                _mutation.Wait();
                try
                {
                    var done = operations.Organize(confirmed);
                    return request.Reply(IpcJson.Element(ReplyFor(operations, done), IpcJson.Default.OpReply));
                }
                finally
                {
                    _mutation.Release();
                }
            default:
                return request.Fail($"未知请求：{request.Method}");
        }

        IpcMessage ReplyLibraries() => request.Reply(IpcJson.Element(new LibrariesReply
        {
            Libraries = [.. (registry?.Profiles ?? []).Select(profile => new LibraryDto
            {
                Id = profile.Id, Name = profile.Name, Path = profile.Path, Standard = profile.Standard, Fallback = profile.Fallback, Rules = profile.Rules.Count,
            })],
        }, IpcJson.Default.LibrariesReply));

        OrganizePlan BuildPlan(OrganizePreviewRequest args)
        {
            if (args.Kind == "in_place")
            {
                if (string.IsNullOrWhiteSpace(args.Folder))
                    throw new GuixuException("没有给出要整理的文件夹。");
                return InPlacePlanner.Plan(args.Folder, args.Mode ?? "type", args.Extensions ?? "");
            }
            var sources = args.Paths is { Count: > 0 } ? args.Paths : !string.IsNullOrWhiteSpace(args.Folder) ? [args.Folder] : throw new GuixuException("没有给出要整理的文件或文件夹。");
            Profile profile;
            if (args.Kind == "library")
            {
                profile = registry?.Profiles.FirstOrDefault(item => item.Id == args.ProfileId)
                    ?? throw new GuixuException("找不到指定的托管库。");
            }
            else
            {
                var destination = string.IsNullOrWhiteSpace(args.Destination) ? throw new GuixuException("没有给出目标文件夹。") : args.Destination;
                Directory.CreateDirectory(destination);
                var standard = string.IsNullOrWhiteSpace(args.Standard) ? Standards.FileType : args.Standard;
                List<Rule> rules;
                if (standard == Standards.Month)
                {
                    // 临时按月份整理到目标文件夹：把待整理文件的修改月份都纳入规则，避免落入“其他”。
                    var months = new SortedSet<string>();
                    foreach (var source in sources)
                    {
                        if (File.Exists(source))
                            months.Add(File.GetLastWriteTime(source).ToString("yyyy-MM"));
                        else if (Directory.Exists(source))
                        {
                            var options = new EnumerationOptions { RecurseSubdirectories = args.Recursive, IgnoreInaccessible = true };
                            foreach (var file in Directory.EnumerateFiles(source, "*", options))
                                months.Add(File.GetLastWriteTime(file).ToString("yyyy-MM"));
                        }
                    }
                    rules = months.Count > 0 ? [.. months.Select(month => new Rule { Name = month, Match = month })] : ManagedRules.Preset(standard);
                }
                else
                {
                    rules = ManagedRules.Preset(standard);
                }
                profile = new Profile { Id = "adhoc", Name = Path.GetFileName(destination.TrimEnd('\\')), Path = destination, Standard = standard, Rules = rules, Fallback = "其他" };
            }
            return ManagedRules.ImportPlan(profile, sources, args.Recursive, args.Extensions ?? "", args.PreserveTree);
        }
    }

    private IpcMessage HandleSession(IpcMessage request)
    {
        if (tabs is null)
            return request.Fail("后台服务没有启用标签页记录。");
        switch (request.Method)
        {
            case SessionMethods.TabsGet:
                var loaded = tabs.Load();
                return request.Reply(IpcJson.Element(new TabStateDto
                {
                    Active = loaded.Active,
                    Tabs = [.. loaded.Tabs.Select(tab => new TabEntryDto { Folder = tab.Folder, Query = tab.Query, Tag = tab.Tag })],
                }, IpcJson.Default.TabStateDto));
            case SessionMethods.TabsSave:
                var state = request.Payload?.Deserialize(IpcJson.Default.TabStateDto) ?? new TabStateDto();
                tabs.Save(new TabState
                {
                    Active = state.Active,
                    Tabs = [.. state.Tabs.Select(tab => new TabEntry { Folder = tab.Folder, Query = tab.Query, Tag = tab.Tag })],
                });
                return request.Reply();
            default:
                return request.Fail($"未知请求：{request.Method}");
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
