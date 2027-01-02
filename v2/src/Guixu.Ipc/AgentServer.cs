using System.IO.Pipes;
using System.Text.Json;
using Guixu.Core;

namespace Guixu.Ipc;

/// <summary>
/// 后台服务的管道服务端。它持有唯一的操作引擎；界面进程的所有改动请求都从这里进入。
/// 请求分三类：握手与退出、全局搜索、文件操作（op.* 与 recycle.*，改动磁盘的一次只执行一个）。
/// </summary>
public sealed class AgentServer
{
    private readonly Organizer organizer;
    private readonly string version;
    private readonly int recovered;
    private readonly IndexHost? index;
    private readonly OperationEngine? operations;
    private readonly Favorites? favorites;
    private readonly FileTags? tags;
    private readonly Registry? registry;
    private readonly TabSession? tabs;
    private readonly AutomationEngine? automation;
    private readonly Action<bool>? onAutoStartChanged;
    private readonly string? dataDirectory;
    private readonly Action<bool>? onBallSettingChanged;
    private readonly Func<bool>? isBallVisible;
    private readonly Action<string>? onHotkeyChanged;
    private readonly Func<(bool Registered, bool Conflict)>? hotkeyState;
    private readonly SmartFolderStore? smartFolders;
    private readonly Action<bool>? onContextMenuChanged;

    private readonly CancellationTokenSource _stop = new();
    // 改动磁盘的请求一次只执行一个：多个界面窗口同时操作同一批文件时不会互相踩到。
    private readonly SemaphoreSlim _mutation = new(1, 1);

    public string PipeName { get; }

    public AgentServer(Organizer organizer, string pipeName, string version, int recovered, IndexHost? index = null, OperationEngine? operations = null,
        Favorites? favorites = null, FileTags? tags = null, Registry? registry = null, TabSession? tabs = null,
        AutomationEngine? automation = null, Action<bool>? onAutoStartChanged = null, string? dataDirectory = null,
        Action<bool>? onBallSettingChanged = null, Func<bool>? isBallVisible = null,
        Action<string>? onHotkeyChanged = null, Func<(bool Registered, bool Conflict)>? hotkeyState = null,
        SmartFolderStore? smartFolders = null, Action<bool>? onContextMenuChanged = null)
    {
        this.organizer = organizer;
        PipeName = pipeName;
        this.version = version;
        this.recovered = recovered;
        this.index = index;
        this.operations = operations;
        this.favorites = favorites;
        this.tags = tags;
        this.registry = registry;
        this.tabs = tabs;
        this.automation = automation;
        this.onAutoStartChanged = onAutoStartChanged;
        this.dataDirectory = dataDirectory;
        this.onBallSettingChanged = onBallSettingChanged;
        this.isBallVisible = isBallVisible;
        this.onHotkeyChanged = onHotkeyChanged;
        this.hotkeyState = hotkeyState;
        this.smartFolders = smartFolders;
        this.onContextMenuChanged = onContextMenuChanged;

        if (operations is not null && index is not null)
            operations.OnTaskFinished += index.SyncTask;
    }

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
                _ when request.Method.StartsWith("automation.", StringComparison.Ordinal) => HandleAutomation(request),
                _ when request.Method.StartsWith("suggestions.", StringComparison.Ordinal) => HandleSuggestions(request),
                _ when request.Method.StartsWith("session.", StringComparison.Ordinal) => HandleSession(request),
                _ when request.Method.StartsWith("ball.", StringComparison.Ordinal) => HandleBall(request),
                _ when request.Method.StartsWith("smart.", StringComparison.Ordinal) => HandleSmart(request),
                _ when request.Method.StartsWith("tools.", StringComparison.Ordinal) => HandleTools(request),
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
                    TaskId = record.Id,
                    Time = record.Time,
                    Kind = record.Kind ?? "",
                    Origin = record.Origin,
                    Status = record.Status ?? "",
                    Message = OpSummary.Describe(record),
                    Undoable = operations.CanUndo(record),
                    Items = [.. record.Items.Take(50).Select(item => new OpItemDto
                    {
                        Op = item.Op ?? "", Source = item.Source, Target = item.Target, Status = item.Status, Error = item.Error.Length > 0 ? item.Error : null,
                    })],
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
                var result = operations.Undo(record, args.ItemIndex);
                var reply = ReplyFor(operations, record);
                reply.Message = result.Errors.Count == 0
                    ? args.ItemIndex is not null ? $"已撤销 1 项{OpKind.Label(record.Kind)}" : $"已撤销{OpKind.Label(record.Kind)}"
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
                OpMethods.Compress => operations.CompressZip(Paths(), args.Destination, args.Name),
                OpMethods.Extract => operations.ExtractZip(Required(args.Path, "压缩包"), args.Destination, args.IntoSubfolder),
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
            case OrganizeMethods.ScanFolder:
                var scanReq = request.Payload?.Deserialize(IpcJson.Default.FolderScanRequest) ?? new FolderScanRequest();
                var scanPath = string.IsNullOrWhiteSpace(scanReq.Path) ? throw new GuixuException("请先选择要扫描的文件夹。") : scanReq.Path.Trim();
                AiFolderAnalysis analysis;
                if (automation is not null)
                {
                    var aiCfg = automation.SettingsStore.Load().Ai ?? new AiDispatchConfig();
                    analysis = automation.Ai.AnalyzeFolder(scanPath, aiCfg, scanReq.Description, useAi: scanReq.UseAi != false);
                }
                else
                {
                    analysis = new AiFolderAnalysis { Snapshot = FolderStructureScanner.Scan(scanPath), UsedAi = false };
                }
                var snap = analysis.Snapshot;
                return request.Reply(IpcJson.Element(new FolderScanReply
                {
                    Path = snap.Path,
                    HasExistingCategories = snap.HasExistingCategories,
                    RootFileCount = snap.RootFileCount,
                    TotalFileCount = snap.TotalFileCount,
                    LocalSummary = snap.LocalSummary,
                    AiSummary = snap.AiSummary,
                    SuggestedDescription = snap.SuggestedDescription,
                    UsedAi = analysis.UsedAi,
                    Error = analysis.Error,
                    RootSampleFiles = snap.RootSampleFiles,
                    Subfolders = [.. snap.Subfolders.Select(s => new FolderCategoryDto
                    {
                        Name = s.Name, FileCount = s.FileCount, SampleFiles = s.SampleFiles, DominantTypes = s.DominantTypes, Summary = s.Summary,
                    })],
                }, IpcJson.Default.FolderScanReply));
            case OrganizeMethods.CreateLibrary or OrganizeMethods.SaveLibrary:
                if (registry is null)
                    return request.Fail("后台服务没有启用托管库清单。");
                var create = request.Payload?.Deserialize(IpcJson.Default.CreateLibraryRequest) ?? new CreateLibraryRequest();
                var path = string.IsNullOrWhiteSpace(create.Path) ? throw new GuixuException("没有给出目标文件夹。") : create.Path.Trim();
                var name = string.IsNullOrWhiteSpace(create.Name) ? Path.GetFileName(path.TrimEnd('\\')) : create.Name.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    throw new GuixuException("请给托管库起一个名称。");
                var existingLib = !string.IsNullOrWhiteSpace(create.Id)
                    ? registry.Profiles.FirstOrDefault(p => p.Id == create.Id)
                    : null;
                var samePath = existingLib is not null && Paths.Same(existingLib.Path, path);
                var aiDesc = string.IsNullOrWhiteSpace(create.AiDescription) ? null : create.AiDescription.Trim();
                var liveScan = Directory.Exists(path)
                    ? FolderStructureScanner.Scan(path, existingSummaries: samePath ? existingLib?.KnownSubfolders : null)
                    : null;
                var liveSubNames = liveScan?.Subfolders.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var clientSubValid = create.KnownSubfolders is { Count: > 0 }
                    && (liveSubNames is null || create.KnownSubfolders.All(s => liveSubNames.Contains(s.Name)));
                var knownSubfolders = clientSubValid
                    ? [.. create.KnownSubfolders!.Select(s => new FolderCategoryInfo
                    {
                        Name = s.Name, FileCount = s.FileCount, SampleFiles = s.SampleFiles, DominantTypes = s.DominantTypes, Summary = s.Summary,
                    })]
                    : liveScan?.Subfolders;
                var folderSummary = !string.IsNullOrWhiteSpace(create.FolderSummary) && (samePath || clientSubValid || existingLib is null)
                    ? create.FolderSummary.Trim()
                    : (samePath && !string.IsNullOrWhiteSpace(existingLib?.FolderSummary) ? existingLib.FolderSummary : liveScan?.LocalSummary);
                var preferExisting = !create.Flat && (create.PreferExistingFolders
                    ?? (liveScan?.HasExistingCategories == true || !string.IsNullOrWhiteSpace(aiDesc)));
                var standard = string.IsNullOrWhiteSpace(create.Standard) ? Standards.FileType : create.Standard;
                List<Rule> rules;
                if (create.Rules is { Count: > 0 })
                {
                    rules = [.. create.Rules.Select(r => new Rule { Name = r.Name.Trim(), Match = r.Match.Trim() })];
                }
                else if (!string.IsNullOrWhiteSpace(create.Template) && ManagedRules.Templates.TryGetValue(create.Template, out var template))
                {
                    standard = Standards.Combined;
                    rules = [.. template.Select(rule => rule.Clone())];
                }
                else if (preferExisting)
                {
                    // 优先采用用户已有分类目录或自然语言描述时，不强行灌入“文档/图片”预设规则
                    rules = [];
                }
                else
                {
                    rules = ManagedRules.Preset(standard);
                }
                var accept = string.IsNullOrWhiteSpace(create.Accept) ? null : create.Accept.Trim();
                if (accept is not null && accept is not ("*" or "全部"))
                    RuleMatcher.Parse(accept);
                registry.Save(new Profile
                {
                    Id = string.IsNullOrWhiteSpace(create.Id) ? Guid.NewGuid().ToString("N")[..12] : create.Id,
                    Name = name,
                    Path = path,
                    Standard = standard,
                    Rules = rules,
                    Fallback = string.IsNullOrWhiteSpace(create.Fallback) ? "其他" : create.Fallback.Trim(),
                    Hosting = string.IsNullOrWhiteSpace(create.Hosting) ? "index_only" : create.Hosting,
                    Accept = accept,
                    AiDescription = aiDesc,
                    FolderSummary = folderSummary,
                    KnownSubfolders = knownSubfolders,
                    PreferExistingFolders = preferExisting,
                    Flat = create.Flat,
                });
                automation?.Reload();
                return ReplyLibraries();
            case OrganizeMethods.DeleteLibrary:
                if (registry is null)
                    return request.Fail("后台服务没有启用托管库清单。");
                var removeId = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path ?? throw new GuixuException("没有给出托管库编号。");
                registry.Remove(removeId);
                automation?.Reload();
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
                        RelativeTarget = plan.Root.Length > 0 ? Path.GetRelativePath(plan.Root, row.Target) : row.Target,
                        Size = row.Size,
                        Reason = row.Reason,
                        Conflict = row.Conflict is "无" ? null : row.Conflict,
                        Signature = row.Signature,
                    })],
                    Skipped = [.. plan.SkippedItems.Select(item => new SkippedDto { Source = item.Source, Reason = item.Reason })],
                }, IpcJson.Default.OrganizePreviewReply));
            case OrganizeMethods.Apply:
                var apply = request.Payload?.Deserialize(IpcJson.Default.OrganizeApplyRequest) ?? new OrganizeApplyRequest();
                if (apply.Rows.Count == 0)
                    throw new GuixuException("没有选中需要整理的文件。");
                var confirmed = new OrganizePlan
                {
                    Root = apply.Root ?? "",
                    Rows = [.. apply.Rows.Select(row => new PlanRow
                    {
                        Source = row.Source, Target = row.Target, Signature = row.Signature, Size = row.Size, Reason = row.Reason, Conflict = row.Conflict,
                    })],
                };
                _mutation.Wait();
                try
                {
                    var done = operations.Organize(confirmed, origin: apply.Origin);
                    if (automation is not null && registry is not null)
                    {
                        foreach (var moved in done.Items.Where(i => i.Status == OpStatus.Done))
                            automation.Suggestions.ObserveHabit(moved.Source, moved.Target, registry.Profiles);
                    }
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
                Id = profile.Id,
                Name = profile.Name,
                Path = profile.Path,
                Standard = profile.Standard,
                Fallback = profile.Fallback,
                Hosting = profile.Hosting ?? "index_only",
                Accept = profile.Accept,
                AiDescription = profile.AiDescription,
                FolderSummary = profile.FolderSummary,
                PreferExistingFolders = profile.EffectivePreferExistingFolders,
                KnownSubfolders = [.. (profile.KnownSubfolders ?? []).Select(s => new FolderCategoryDto
                {
                    Name = s.Name, FileCount = s.FileCount, SampleFiles = s.SampleFiles, DominantTypes = s.DominantTypes, Summary = s.Summary,
                })],
                Flat = profile.Flat,
                Rules = profile.Rules.Count,
                RuleItems = [.. profile.Rules.Select(r => new RuleDto { Name = r.Name, Match = r.Match })],
            })],
        }, IpcJson.Default.LibrariesReply));

        OrganizePlan BuildPlan(OrganizePreviewRequest args)
        {
            if (args.Kind == "drop")
            {
                if (automation is null)
                    throw new GuixuException("后台服务没有启用分流规则。");
                return automation.PlanDropClassify(args.Paths ?? [], forDirectAuto: string.Equals(args.Mode, "direct_auto", StringComparison.OrdinalIgnoreCase));
            }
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
                if (profile.Flat || profile.EffectivePreferExistingFolders || !string.IsNullOrWhiteSpace(profile.AiDescription))
                    return BuildSmartLibraryPlan(profile, sources, args.Recursive, args.Extensions ?? "", args.PreserveTree);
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

        OrganizePlan BuildSmartLibraryPlan(Profile profile, IReadOnlyList<string> sources, bool recursive, string extensions, bool preserveTree)
        {
            var root = Paths.Resolve(profile.Path, strict: true);
            if (!Directory.Exists(root))
                throw new GuixuException("托管目标不是文件夹。");
            var allowed = ManagedRules.SplitTerms(extensions).Select(t => t.TrimStart('.')).ToHashSet();
            var skipped = new List<SkippedItem>();
            var candidates = new List<(string FilePath, string? Origin)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectDir(string dir, string originRoot)
            {
                foreach (var entry in Directory.EnumerateFiles(dir))
                {
                    if (seen.Add(entry))
                        candidates.Add((entry, originRoot));
                }
                if (recursive)
                {
                    foreach (var child in Directory.EnumerateDirectories(dir))
                    {
                        if (Path.GetFileName(child).StartsWith('.') || Files.IsLink(child))
                            skipped.Add(new SkippedItem { Source = child, Reason = "隐藏目录或目录链接，未递归" });
                        else
                            CollectDir(child, originRoot);
                    }
                }
            }

            foreach (var raw in sources)
            {
                var full = Path.GetFullPath(raw);
                if (Files.IsLink(full))
                {
                    skipped.Add(new SkippedItem { Source = full, Reason = "文件或目录链接，未处理" });
                    continue;
                }
                if (!Files.Exists(full))
                    throw new GuixuException($"路径不存在：{full}");
                if (Directory.Exists(full))
                {
                    var origin = Paths.Resolve(full, strict: true);
                    if (Paths.IsRelativeTo(origin, root) || Paths.IsRelativeTo(root, origin))
                        throw new GuixuException("批量迁移的来源和目标不能相同或互相包含。请使用原位整理或选择独立文件夹。");
                    CollectDir(origin, origin);
                }
                else if (seen.Add(full))
                {
                    candidates.Add((full, null));
                }
            }

            var valid = new List<(string Source, string? Origin)>();
            foreach (var (cand, origin) in candidates.OrderBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                var skipReason = Files.SkipReason(cand, allowed);
                if (skipReason.Length > 0)
                {
                    skipped.Add(new SkippedItem { Source = cand, Reason = skipReason });
                    continue;
                }
                valid.Add((Paths.Resolve(cand, strict: true), origin));
            }

            var settings = automation?.SettingsStore.Load() ?? new AutomationSettings();
            var decisions = DispatchPlanner.EvaluateForProfileBatch([.. valid.Select(v => v.Source)], profile, settings, "auto", automation?.Ai);
            var rows = new List<PlanRow>();
            var reserved = new HashSet<string>();
            foreach (var (source, origin) in valid)
            {
                var d = decisions[source];
                if (d.Action is "stay" or "needs_user")
                {
                    skipped.Add(new SkippedItem { Source = source, Reason = d.Reason });
                    continue;
                }
                var sourceDir = Path.GetDirectoryName(source)!;
                var destDir = d.TargetDirectory;
                if (preserveTree && origin is not null && !Paths.Same(origin, sourceDir))
                    destDir = Path.Combine(destDir, Path.GetRelativePath(origin, sourceDir));
                var name = Path.GetFileName(source);
                Paths.Validate(root, Path.Combine(destDir, name));
                if (Paths.Same(sourceDir, destDir))
                {
                    skipped.Add(new SkippedItem { Source = source, Reason = "文件已在正确分类目录中" });
                    continue;
                }
                var target = Files.FreeTarget(destDir, name, reserved, out var renamed);
                var sig = Files.Signature(source);
                rows.Add(new PlanRow
                {
                    Source = source,
                    SourceRoot = origin ?? sourceDir,
                    Target = target,
                    Signature = sig,
                    Size = sig[0],
                    Reason = d.Reason,
                    Conflict = renamed ? "重名，已编号" : "无",
                });
            }
            return new OrganizePlan { Root = root, Rows = rows, SkippedItems = skipped };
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

    private IpcMessage HandleAutomation(IpcMessage request)
    {
        if (automation is null)
            return request.Fail("后台服务没有启用自动化模块。");
        switch (request.Method)
        {
            case AutomationMethods.Status:
                return ReplyAutomation();
            case AutomationMethods.SaveSettings:
                var dto = request.Payload?.Deserialize(IpcJson.Default.AutomationSettingsDto) ?? new AutomationSettingsDto();
                var current = automation.SettingsStore.Load();
                var nextAi = current.Ai?.Clone() ?? new AiDispatchConfig();
                if (dto.Ai is { } aiDto)
                {
                    nextAi.Enabled = aiDto.Enabled;
                    nextAi.Strategy = aiDto.Strategy == "ai_first" ? "ai_first" : "hybrid";
                    nextAi.Provider = string.IsNullOrWhiteSpace(aiDto.Provider) ? "deepseek" : aiDto.Provider.Trim();
                    nextAi.ApiFormat = AiRouter.ResolveApiFormat(aiDto.ApiFormat, aiDto.BaseUrl);
                    nextAi.BaseUrl = (aiDto.BaseUrl ?? "").Trim();
                    nextAi.Model = (aiDto.Model ?? "").Trim();
                    nextAi.ReadSnippet = aiDto.ReadSnippet;
                    nextAi.ConfidenceThreshold = Math.Clamp(aiDto.ConfidenceThreshold, 0.35, 0.99);
                    nextAi.TimeoutSeconds = Math.Clamp(aiDto.TimeoutSeconds, 5, 90);
                    if (aiDto.ClearApiKey)
                    {
                        nextAi.ApiKeyProtected = null;
                        nextAi.ApiKeyHint = null;
                    }
                    else if (!string.IsNullOrWhiteSpace(aiDto.ApiKey))
                    {
                        var plain = aiDto.ApiKey.Trim();
                        nextAi.ApiKeyProtected = AiSecretStore.Protect(plain);
                        nextAi.ApiKeyHint = AiSecretStore.Mask(plain);
                    }
                }
                var updated = new AutomationSettings
                {
                    DownloadWatchEnabled = dto.DownloadWatchEnabled,
                    DownloadFolder = string.IsNullOrWhiteSpace(dto.DownloadFolder) ? null : dto.DownloadFolder.Trim(),
                    DownloadMode = dto.DownloadMode is "auto" ? "auto" : "suggest",
                    DirectDropAuto = dto.DirectDropAuto,
                    CloseToTray = dto.CloseToTray,
                    ClosePromptShown = dto.ClosePromptShown,
                    AutoStart = dto.AutoStart,
                    NotificationsEnabled = dto.NotificationsEnabled,
                    DoNotDisturb = dto.DoNotDisturb,
                    BallEnabled = dto.BallEnabled,
                    InboxFolder = string.IsNullOrWhiteSpace(dto.InboxFolder) ? null : dto.InboxFolder.Trim(),
                    SearchHotkey = string.IsNullOrWhiteSpace(dto.SearchHotkey) ? HotkeyParser.DefaultHotkey : dto.SearchHotkey.Trim(),
                    RecycleKeepDays = dto.RecycleKeepDays is 7 or 30 or 90 ? dto.RecycleKeepDays : 30,
                    ContextMenuEnabled = dto.ContextMenuEnabled,
                    PreferredTerminal = TerminalSpecs.ToKey(TerminalSpecs.ParseKind(dto.PreferredTerminal)),
                    OnboardingShown = dto.OnboardingShown,
                    IndexInitialized = current.IndexInitialized,
                    RecentLibraryIds = current.RecentLibraryIds,
                    BallPlacements = current.BallPlacements,
                    BallLastMonitor = current.BallLastMonitor,
                    PausedUntilUtc = dto.PausedUntilUtc,
                    DownloadExcluded = current.DownloadExcluded,
                    DispatchRules = [.. dto.DispatchRules.Select(r => new DispatchRule
                    {
                        Id = r.Id, Name = r.Name.Trim(), Condition = r.Condition.Trim(),
                        TargetLibraryId = string.IsNullOrWhiteSpace(r.TargetLibraryId) ? DispatchRule.InPlaceTarget : r.TargetLibraryId,
                        Action = r.Action, DelayMinutes = r.DelayMinutes, Enabled = r.Enabled,
                    })],
                    Ai = nextAi,
                };
                automation.SettingsStore.Save(updated);
                onAutoStartChanged?.Invoke(updated.AutoStart);
                onBallSettingChanged?.Invoke(updated.BallEnabled);
                onContextMenuChanged?.Invoke(updated.ContextMenuEnabled);
                if (!string.Equals(current.SearchHotkey, updated.SearchHotkey, StringComparison.OrdinalIgnoreCase))
                    onHotkeyChanged?.Invoke(updated.SearchHotkey);
                automation.Reload();
                return ReplyAutomation();
            case AutomationMethods.Pause:
                var pause = request.Payload?.Deserialize(IpcJson.Default.PauseRequest) ?? new PauseRequest();
                var s = automation.SettingsStore.Load();
                s.PausedUntilUtc = pause.Minutes == 0 ? null
                    : pause.Minutes < 0 ? "forever"
                    : DateTimeOffset.UtcNow.AddMinutes(pause.Minutes).ToString("O");
                automation.SettingsStore.Save(s);
                if (pause.Minutes == 0)
                    automation.Wake();
                return ReplyAutomation();
            case AutomationMethods.SaveWatch:
                var w = request.Payload?.Deserialize(IpcJson.Default.WatchDto) ?? new WatchDto();
                if (string.IsNullOrWhiteSpace(w.Source) || !Directory.Exists(w.Source))
                    throw new GuixuException("要监控的文件夹不存在。");
                var resolvedSource = Paths.Resolve(w.Source);
                var targetId = string.IsNullOrWhiteSpace(w.ProfileId) ? DispatchRule.AutoDispatchTarget : w.ProfileId.Trim();
                var watches = automation.WatchStore.LoadWatches();
                var existing = !string.IsNullOrWhiteSpace(w.Id)
                    ? watches.FirstOrDefault(x => x.Id == w.Id)
                    : watches.FirstOrDefault(x => Paths.Same(x.Source, resolvedSource));
                var id = existing?.Id ?? (string.IsNullOrWhiteSpace(w.Id) ? Guid.NewGuid().ToString("N")[..12] : w.Id);
                var sameSource = existing is not null && Paths.Same(existing.Source, resolvedSource);
                var config = new WatchConfig
                {
                    Id = id,
                    Source = resolvedSource,
                    ProfileId = targetId,
                    Enabled = w.Enabled,
                    NewOnly = w.NewOnly,
                    Mode = w.Mode is "suggest" ? "suggest" : "auto",
                    Baseline = w.NewOnly ? (sameSource && existing?.Baseline is not null ? existing.Baseline : WatchScanner.Baseline(resolvedSource)) : null,
                    Excluded = sameSource ? existing?.Excluded : null,
                };
                var nextWatches = watches.ToList();
                var watchIdx = nextWatches.FindIndex(x => x.Id == id);
                if (watchIdx >= 0)
                    nextWatches[watchIdx] = config;
                else
                    nextWatches.Add(config);
                automation.WatchStore.SaveWatches(nextWatches);
                automation.Reload();
                return ReplyAutomation();
            case AutomationMethods.DeleteWatch:
                var delId = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path ?? "";
                automation.WatchStore.SaveWatches([.. automation.WatchStore.LoadWatches().Where(x => x.Id != delId)]);
                automation.Reload();
                return ReplyAutomation();
            case AutomationMethods.OrganizeDownloads:
                var record = automation.OrganizeDownloadsNow();
                if (record is null)
                    return request.Reply(IpcJson.Element(new OpReply { Kind = OpKind.Organize, Status = "skipped", Message = "下载文件夹里没有需要整理的文件。" }, IpcJson.Default.OpReply));
                return request.Reply(IpcJson.Element(ReplyFor(automation.Operations, record), IpcJson.Default.OpReply));
            case AutomationMethods.OrganizeWatch:
                var watchId = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path ?? "";
                var watchRec = automation.OrganizeWatchNow(watchId);
                if (watchRec is null)
                    return request.Reply(IpcJson.Element(new OpReply { Kind = OpKind.Organize, Status = "skipped", Message = "该监控文件夹里没有命中规则的待整理文件。" }, IpcJson.Default.OpReply));
                return request.Reply(IpcJson.Element(ReplyFor(automation.Operations, watchRec), IpcJson.Default.OpReply));
            case AutomationMethods.Simulate:
                var sim = request.Payload?.Deserialize(IpcJson.Default.SimulateRequest) ?? new SimulateRequest();
                var simSettings = automation.SettingsStore.Load();
                if (!string.IsNullOrWhiteSpace(sim.Folder) && Directory.Exists(sim.Folder))
                {
                    var matchedWatch = automation.WatchStore.LoadWatches().FirstOrDefault(x => Paths.Same(x.Source, sim.Folder));
                    if (matchedWatch is not null)
                        simSettings.DownloadMode = matchedWatch.Mode == "suggest" ? "suggest" : "auto";
                }
                var rows = DispatchPlanner.Simulate(
                    sim.Folder,
                    simSettings,
                    automation.Registry.Profiles,
                    sim.ProfileId,
                    aiRouter: sim.UseAi == false ? null : automation.Ai,
                    useAi: sim.UseAi != false);
                return request.Reply(IpcJson.Element(new SimulateReply
                {
                    Rows = [.. rows.Select(r => new SimulationRowDto
                    {
                        Source = r.Source, MatchedRule = r.MatchedRule, TargetLabel = r.TargetLabel,
                        TargetPath = r.TargetPath, Action = r.Action, DelayMinutes = r.DelayMinutes, Reason = r.Reason,
                        ByAi = r.ByAi, Confidence = r.Confidence, NeedsUserInput = r.NeedsUserInput, Snippet = r.PreReadSnippet,
                    })],
                }, IpcJson.Default.SimulateReply));
            case AutomationMethods.TestAi:
                var testReq = request.Payload?.Deserialize(IpcJson.Default.AiTestRequest) ?? new AiTestRequest();
                var savedAi = automation.SettingsStore.Load().Ai ?? new AiDispatchConfig();
                var probeConfig = new AiDispatchConfig
                {
                    Enabled = true,
                    ApiFormat = string.IsNullOrWhiteSpace(testReq.ApiFormat) ? savedAi.ApiFormat : AiRouter.NormalizeApiFormat(testReq.ApiFormat),
                    BaseUrl = string.IsNullOrWhiteSpace(testReq.BaseUrl) ? savedAi.BaseUrl : testReq.BaseUrl.Trim(),
                    Model = string.IsNullOrWhiteSpace(testReq.Model) ? savedAi.Model : testReq.Model.Trim(),
                    ApiKeyProtected = savedAi.ApiKeyProtected,
                    TimeoutSeconds = testReq.TimeoutSeconds > 0 ? testReq.TimeoutSeconds : savedAi.TimeoutSeconds,
                };
                var outcome = automation.Ai.TestConnection(probeConfig, overridePlainApiKey: testReq.ApiKey);
                return request.Reply(IpcJson.Element(new AiTestReply
                {
                    Ok = outcome.Ok, LatencyMs = outcome.LatencyMs, Message = outcome.Message,
                }, IpcJson.Default.AiTestReply));
            case AutomationMethods.ImportLegacy:
                if (dataDirectory is null)
                    throw new GuixuException("后台服务没有配置数据目录。");
                var from = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path;
                var sourceDir = string.IsNullOrWhiteSpace(from) ? LegacyImport.DefaultSource : from.Trim();
                var report = LegacyImport.Run(sourceDir, dataDirectory);
                if (registry is not null)
                {
                    var reloaded = new Registry(registry.FilePath);
                    registry.Write(reloaded.Profiles);
                }
                if (tags is not null)
                    tags.ImportCatalog(new Catalog(Path.Combine(dataDirectory, "catalog.sqlite3")));
                automation.Reload();
                return request.Reply(IpcJson.Element(new LegacyImportReply
                {
                    Profiles = report.Profiles, Watches = report.Watches, Tasks = report.Tasks, Tags = report.Tags,
                }, IpcJson.Default.LegacyImportReply));
            default:
                return request.Fail($"未知请求：{request.Method}");
        }

        IpcMessage ReplyAutomation()
        {
            var settings = automation.SettingsStore.Load();
            var rules = settings.DispatchRules.Count > 0 ? settings.DispatchRules : AutomationSettings.DefaultRules(automation.Registry.Profiles);
            var legacyPath = LegacyImport.DefaultSource;
            var marker = dataDirectory is null ? null : Path.Combine(dataDirectory, LegacyImport.MarkerName);
            var legacyAvailable = (marker is null || !File.Exists(marker)) && LegacyImport.LooksLikeLegacyData(legacyPath);
            var hk = hotkeyState?.Invoke() ?? (true, false);
            return request.Reply(IpcJson.Element(new AutomationStatusReply
            {
                Settings = new AutomationSettingsDto
                {
                    DownloadWatchEnabled = settings.DownloadWatchEnabled,
                    DownloadFolder = settings.ResolvedDownloadFolder(),
                    DownloadMode = settings.DownloadMode,
                    DirectDropAuto = settings.DirectDropAuto,
                    CloseToTray = settings.CloseToTray,
                    ClosePromptShown = settings.ClosePromptShown,
                    AutoStart = settings.AutoStart,
                    NotificationsEnabled = settings.NotificationsEnabled,
                    DoNotDisturb = settings.DoNotDisturb,
                    BallEnabled = settings.BallEnabled,
                    InboxFolder = settings.ResolvedInboxFolder(),
                    SearchHotkey = settings.SearchHotkey,
                    RecycleKeepDays = settings.RecycleKeepDays is 7 or 30 or 90 ? settings.RecycleKeepDays : 30,
                    ContextMenuEnabled = settings.ContextMenuEnabled,
                    PreferredTerminal = TerminalSpecs.ToKey(TerminalSpecs.ParseKind(settings.PreferredTerminal)),
                    OnboardingShown = settings.OnboardingShown,
                    PausedUntilUtc = settings.PausedUntilUtc,
                    DispatchRules = [.. rules.Select(r => new DispatchRuleDto
                    {
                        Id = r.Id, Name = r.Name, Condition = r.Condition, TargetLibraryId = r.TargetLibraryId,
                        Action = r.Action, DelayMinutes = r.DelayMinutes, Enabled = r.Enabled,
                    })],
                    Ai = new AiConfigDto
                    {
                        Enabled = settings.Ai.Enabled,
                        Strategy = settings.Ai.Strategy,
                        Provider = settings.Ai.Provider,
                        ApiFormat = AiRouter.ResolveApiFormat(settings.Ai.ApiFormat, settings.Ai.BaseUrl),
                        BaseUrl = settings.Ai.BaseUrl,
                        Model = settings.Ai.Model,
                        HasApiKey = settings.Ai.HasApiKey,
                        ApiKeyHint = settings.Ai.ApiKeyHint,
                        ReadSnippet = settings.Ai.ReadSnippet,
                        ConfidenceThreshold = settings.Ai.ConfidenceThreshold,
                        TimeoutSeconds = settings.Ai.TimeoutSeconds,
                        LastError = automation.Ai.LastError,
                        Ready = AiRouter.IsReady(settings.Ai, out var aiNotReady),
                        NotReadyReason = aiNotReady,
                    },
                },
                PendingSuggestions = automation.Suggestions.PendingCount(),
                Paused = settings.IsPaused(DateTimeOffset.UtcNow),
                Delayed = [.. automation.DelayedFiles().Select(d => new DelayedFileDto
                {
                    Source = d.SourcePath, TargetLabel = d.TargetLabel, RemainingMinutes = d.RemainingMinutes,
                })],
                Watches = [.. automation.WatchStore.LoadWatches().Select(w => new WatchDto
                {
                    Id = w.Id, Source = w.Source, ProfileId = w.ProfileId,
                    Enabled = w.Enabled == true, NewOnly = w.NewOnly == true, Mode = w.Mode ?? "auto",
                })],
                Templates = [.. ManagedRules.Templates.Keys],
                LegacyAvailable = legacyAvailable,
                LegacyPath = legacyAvailable ? legacyPath : null,
                BallVisible = isBallVisible?.Invoke() ?? settings.BallEnabled,
                SearchHotkeyRegistered = hk.Registered,
                SearchHotkeyConflict = hk.Conflict,
                SearchHotkeyDisplay = HotkeyParser.DisplayText(settings.SearchHotkey),
            }, IpcJson.Default.AutomationStatusReply));
        }
    }

    private IpcMessage HandleSuggestions(IpcMessage request)
    {
        if (automation is null || operations is null)
            return request.Fail("后台服务没有启用建议中心。");
        var args = request.Payload?.Deserialize(IpcJson.Default.SuggestionActionRequest) ?? new SuggestionActionRequest();
        switch (request.Method)
        {
            case SuggestionMethods.List:
                return ReplySuggestions(args.Origin);
            case SuggestionMethods.Accept:
                var ids = args.Ids is { Count: > 0 } given ? given : [.. automation.Suggestions.ListPending(args.Origin).Select(i => i.Id)];
                TaskRecord record;
                _mutation.Wait();
                try
                {
                    record = automation.Suggestions.Accept(ids, operations, automation.Registry.Profiles, args.CustomDestination);
                }
                finally
                {
                    _mutation.Release();
                }
                automation.OnSuggestionsChanged?.Invoke();
                return request.Reply(IpcJson.Element(ReplyFor(operations, record), IpcJson.Default.OpReply));
            case SuggestionMethods.Ignore:
                if (args.Ids is not { Count: > 0 })
                    throw new GuixuException("没有给出要忽略的建议。");
                var ignoredPaths = automation.Suggestions.Ignore(args.Ids);
                automation.OnItemsUndone(ignoredPaths);
                automation.OnSuggestionsChanged?.Invoke();
                return ReplySuggestions(args.Origin);
            case SuggestionMethods.CreateRule:
                var settings = automation.SettingsStore.Load();
                if (settings.DispatchRules.Count == 0)
                    settings.DispatchRules = AutomationSettings.DefaultRules(automation.Registry.Profiles);
                if (!string.IsNullOrWhiteSpace(args.PatternKey))
                {
                    var habit = automation.Suggestions.TopHabit();
                    if (habit is not null && habit.PatternKey == args.PatternKey)
                    {
                        var profile = automation.Registry.Profiles.FirstOrDefault(p => p.Id == habit.LibraryId);
                        if (profile is not null && profile.Standard is Standards.Keyword or Standards.Combined)
                        {
                            var cond = profile.Standard == Standards.Combined ? $"关键词={habit.Keyword}" : habit.Keyword;
                            if (!profile.Rules.Any(r => string.Equals(r.Name, habit.Subfolder, StringComparison.OrdinalIgnoreCase)))
                            {
                                var clone = profile.Clone();
                                clone.Rules.Insert(0, new Rule { Name = habit.Subfolder, Match = cond });
                                automation.Registry.Save(clone);
                            }
                        }
                        settings.DispatchRules.Insert(0, new DispatchRule
                        {
                            Id = Guid.NewGuid().ToString("N")[..10],
                            Name = $"含“{habit.Keyword}”归入{habit.LibraryName}",
                            Condition = $"关键词={habit.Keyword}",
                            TargetLibraryId = habit.LibraryId,
                            Action = "auto",
                        });
                        automation.SettingsStore.Save(settings);
                        automation.Suggestions.DismissHabit(habit.PatternKey);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(args.Condition))
                {
                    settings.DispatchRules.Insert(0, new DispatchRule
                    {
                        Id = Guid.NewGuid().ToString("N")[..10],
                        Name = string.IsNullOrWhiteSpace(args.RuleName) ? args.Condition : args.RuleName.Trim(),
                        Condition = args.Condition.Trim(),
                        TargetLibraryId = string.IsNullOrWhiteSpace(args.TargetLibraryId) ? DispatchRule.InPlaceTarget : args.TargetLibraryId,
                        Action = "auto",
                    });
                    automation.SettingsStore.Save(settings);
                }
                automation.Reload();
                return ReplySuggestions(args.Origin);
            case SuggestionMethods.DismissHabit:
                if (!string.IsNullOrWhiteSpace(args.PatternKey))
                    automation.Suggestions.DismissHabit(args.PatternKey);
                return ReplySuggestions(args.Origin);
            default:
                return request.Fail($"未知请求：{request.Method}");
        }

        IpcMessage ReplySuggestions(string? originFilter)
        {
            var all = automation.Suggestions.ListPending();
            var counts = all.GroupBy(i => i.Origin).ToDictionary(g => g.Key, g => g.Count());
            var filtered = string.IsNullOrWhiteSpace(originFilter) ? all : [.. all.Where(i => i.Origin == originFilter)];
            var habit = automation.Suggestions.TopHabit();
            return request.Reply(IpcJson.Element(new SuggestionsReply
            {
                Items = [.. filtered.Select(i => new SuggestionDto
                {
                    Id = i.Id, Source = i.SourcePath, Origin = i.Origin, LibraryId = i.LibraryId,
                    TargetLabel = i.TargetLabel, TargetRoot = i.TargetRoot, TargetPath = i.TargetPath,
                    Size = i.Size, Reason = i.Reason, Created = i.CreatedUnix,
                    NeedsTarget = i.NeedsTarget, Snippet = i.Snippet,
                })],
                Habit = habit is null ? null : new HabitHintDto
                {
                    PatternKey = habit.PatternKey, Keyword = habit.Keyword, LibraryId = habit.LibraryId,
                    LibraryName = habit.LibraryName, Subfolder = habit.Subfolder, Count = habit.Count,
                },
                Counts = counts,
            }, IpcJson.Default.SuggestionsReply));
        }
    }

    private IpcMessage HandleBall(IpcMessage request)
    {
        if (automation is null)
            return request.Fail("后台服务没有启用自动化与悬浮球模块。");
        switch (request.Method)
        {
            case BallMethods.Status:
                return ReplyBallStatus();
            case BallMethods.Toggle:
                var s = automation.SettingsStore.Load();
                s.BallEnabled = !(isBallVisible?.Invoke() ?? s.BallEnabled);
                automation.SettingsStore.Save(s);
                onBallSettingChanged?.Invoke(s.BallEnabled);
                return ReplyBallStatus();
            case BallMethods.Drop:
                var drop = request.Payload?.Deserialize(IpcJson.Default.BallDropRequest) ?? new BallDropRequest();
                var outcome = automation.ExecuteBallDrop(drop.Paths, drop.Zone, drop.LibraryId);
                return request.Reply(IpcJson.Element(new BallDropReply
                {
                    MovedCount = outcome.MovedCount,
                    SuggestedCount = outcome.SuggestedCount,
                    SkippedCount = outcome.SkippedCount,
                    DestinationCount = outcome.DestinationCount,
                    Summary = outcome.Summary,
                    TaskId = outcome.TaskId,
                    NeedsConfirm = outcome.NeedsConfirm,
                }, IpcJson.Default.BallDropReply));
            default:
                return request.Fail($"未知请求：{request.Method}");
        }

        IpcMessage ReplyBallStatus()
        {
            var settings = automation.SettingsStore.Load();
            var libs = settings.RecentLibraries(automation.Registry.Profiles, 2);
            var recents = automation.RecentOrganizedFiles(5);
            return request.Reply(IpcJson.Element(new BallStatusReply
            {
                Visible = isBallVisible?.Invoke() ?? settings.BallEnabled,
                PendingSuggestions = automation.Suggestions.PendingCount(),
                Paused = settings.IsPaused(DateTimeOffset.UtcNow),
                InboxFolder = settings.ResolvedInboxFolder(),
                RecentLibraries = [.. libs.Select(p => new LibraryDto
                {
                    Id = p.Id, Name = p.Name, Path = p.Path, Standard = p.Standard, Fallback = p.Fallback, Hosting = p.Hosting ?? "index_only", Rules = p.Rules.Count,
                })],
                RecentFiles = [.. recents.Select(r => new RecentOrganizedDto
                {
                    Path = r.Path, Name = r.Name, FolderName = r.FolderName, TaskId = r.TaskId, Time = r.Time,
                })],
            }, IpcJson.Default.BallStatusReply));
        }
    }

    private IpcMessage HandleSmart(IpcMessage request)
    {
        if (smartFolders is null)
            return request.Fail("后台服务没有启用智能文件夹。");
        List<SmartFolder> list;
        switch (request.Method)
        {
            case SmartMethods.List:
                list = smartFolders.List();
                break;
            case SmartMethods.Save:
                var dto = request.Payload?.Deserialize(IpcJson.Default.SmartFolderDto) ?? new SmartFolderDto();
                list = smartFolders.Save(new SmartFolder
                {
                    Id = dto.Id, Name = dto.Name, Query = dto.Query, ScopeFolder = dto.ScopeFolder,
                });
                break;
            case SmartMethods.Delete:
                var id = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path ?? "";
                list = smartFolders.Delete(id);
                break;
            default:
                return request.Fail($"未知请求：{request.Method}");
        }
        return request.Reply(IpcJson.Element(new SmartFoldersReply
        {
            Items = [.. list.Select(s => new SmartFolderDto { Id = s.Id, Name = s.Name, Query = s.Query, ScopeFolder = s.ScopeFolder })],
        }, IpcJson.Default.SmartFoldersReply));
    }

    private IpcMessage HandleTools(IpcMessage request)
    {
        switch (request.Method)
        {
            case ToolMethods.BatchRenamePreview:
            {
                var req = request.Payload?.Deserialize(IpcJson.Default.BatchRenamePreviewRequest) ?? new BatchRenamePreviewRequest();
                var opts = new BatchRenameOptions
                {
                    Find = req.Find, Replace = req.Replace, UseRegex = req.UseRegex, IgnoreCase = req.IgnoreCase,
                    NumberEnabled = req.NumberEnabled, NumberPrefix = req.NumberPrefix, NumberSuffix = req.NumberSuffix,
                    StartNumber = req.StartNumber, Step = req.Step, Digits = req.Digits, NumberPosition = req.NumberPosition,
                    DateEnabled = req.DateEnabled, DateFormat = req.DateFormat, DateSource = req.DateSource, DatePosition = req.DatePosition,
                    CaseMode = req.CaseMode, IncludeExtension = req.IncludeExtension,
                };
                var rows = BatchRenamePlanner.Preview(req.Paths, opts);
                return request.Reply(IpcJson.Element(new BatchRenamePreviewReply
                {
                    Rows = [.. rows.Select(r => new BatchRenameRowDto
                    {
                        Source = r.Source, OldName = r.OldName, NewName = r.NewName, Target = r.Target,
                        Status = r.Status, Note = r.Note, Signature = r.Signature,
                    })],
                }, IpcJson.Default.BatchRenamePreviewReply));
            }
            case ToolMethods.BatchRenameApply:
            {
                if (operations is null)
                    return request.Fail("后台服务没有启用文件操作引擎。");
                var req = request.Payload?.Deserialize(IpcJson.Default.BatchRenameApplyRequest) ?? new BatchRenameApplyRequest();
                var rows = req.Rows.Select(r => new BatchRenameRow(r.Source, r.OldName, r.NewName, r.Target, r.Status, r.Note, r.Signature)).ToList();
                var record = Exclusive(() => operations.BatchRename(rows));
                return request.Reply(IpcJson.Element(ReplyFor(operations, record), IpcJson.Default.OpReply));
            }
            case ToolMethods.Duplicates:
            {
                var req = request.Payload?.Deserialize(IpcJson.Default.DuplicateScanRequest) ?? new DuplicateScanRequest();
                var result = DuplicateScanner.Scan(req.Roots, Math.Max(1, req.MinSizeBytes));
                return request.Reply(IpcJson.Element(new DuplicateScanReply
                {
                    ScannedFiles = result.ScannedFiles,
                    GroupCount = result.GroupCount,
                    DuplicateFileCount = result.DuplicateFileCount,
                    ReclaimableBytes = result.ReclaimableBytes,
                    Groups = [.. result.Groups.Select(g => new DuplicateGroupDto
                    {
                        Hash = g.Hash, Size = g.Size, ReclaimableBytes = g.ReclaimableBytes,
                        Files = [.. g.Files.Select(f => new DuplicateFileDto
                        {
                            Path = f.Path, Name = f.Name, Folder = f.Folder, Size = f.Size,
                            Modified = f.Modified.ToString("yyyy-MM-dd HH:mm"), SuggestedKeep = f.SuggestedKeep,
                        })],
                    })],
                }, IpcJson.Default.DuplicateScanReply));
            }
            case ToolMethods.Space:
            {
                var req = request.Payload?.Deserialize(IpcJson.Default.SpaceAnalyzeRequest) ?? new SpaceAnalyzeRequest();
                var dl = automation?.SettingsStore.Load().ResolvedDownloadFolder();
                var threshold = Math.Max(1, req.LargeThresholdMB) * 1024L * 1024L;
                var result = SpaceAnalyzer.Analyze(req.Folder, dl, threshold);
                static CleanupCandidateDto MapCand(CleanupCandidate c) => new()
                {
                    Path = c.Path, Name = c.Name, Folder = c.Folder, Size = c.Size,
                    Modified = c.Modified.ToString("yyyy-MM-dd"), Category = c.Category, Reason = c.Reason,
                };
                return request.Reply(IpcJson.Element(new SpaceAnalyzeReply
                {
                    Root = result.Root, TotalBytes = result.TotalBytes, FileCount = result.FileCount, FolderCount = result.FolderCount,
                    TopFolders = [.. result.TopFolders.Select(b => new SpaceBucketDto { Name = b.Name, Path = b.Path, Bytes = b.Bytes, FileCount = b.FileCount, Ratio = b.Ratio })],
                    Categories = [.. result.Categories.Select(b => new SpaceBucketDto { Name = b.Name, Path = b.Path, Bytes = b.Bytes, FileCount = b.FileCount, Ratio = b.Ratio })],
                    LargeFiles = [.. result.LargeFiles.Select(MapCand)],
                    StaleDownloads = [.. result.StaleDownloads.Select(MapCand)],
                    OldInstallers = [.. result.OldInstallers.Select(MapCand)],
                }, IpcJson.Default.SpaceAnalyzeReply));
            }
            case ToolMethods.Presets:
            {
                var list = SourcePresets.Detect(automation?.SettingsStore.Load());
                return request.Reply(IpcJson.Element(new SourcePresetsReply
                {
                    Presets = [.. list.Select(p => new SourcePresetDto { Id = p.Id, Name = p.Name, Description = p.Description, DetectedPath = p.DetectedPath })],
                }, IpcJson.Default.SourcePresetsReply));
            }
            case ToolMethods.WeeklyReport:
            {
                if (operations is null || automation is null)
                    return request.Fail("后台服务没有启用操作或自动化模块。");
                var report = WeeklyReportBuilder.Build(operations, automation.Suggestions);
                return request.Reply(IpcJson.Element(new WeeklyReportReply
                {
                    PeriodLabel = report.PeriodLabel, TotalTasks = report.TotalTasks, OrganizedFiles = report.OrganizedFiles,
                    UndoneTasks = report.UndoneTasks, PendingSuggestions = report.PendingSuggestions,
                    ByOrigin = [.. report.ByOrigin.Select(s => new WeeklyStatDto { Label = s.Label, Count = s.Count })],
                    TopDestinations = [.. report.TopDestinations.Select(s => new WeeklyStatDto { Label = s.Label, Count = s.Count })],
                }, IpcJson.Default.WeeklyReportReply));
            }
            case ToolMethods.ConfigExport:
            {
                if (registry is null || automation is null || favorites is null || smartFolders is null)
                    return request.Fail("后台服务模块未完整初始化。");
                var outPath = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path;
                if (string.IsNullOrWhiteSpace(outPath))
                    throw new GuixuException("请给出要导出的配置文件路径。");
                ConfigPortability.ExportToFile(outPath.Trim(), registry, automation, favorites, smartFolders);
                return request.Reply(IpcJson.Element(new ConfigTransferReply
                {
                    Path = Path.GetFullPath(outPath.Trim()),
                    Profiles = registry.Profiles.Count,
                    DispatchRules = automation.SettingsStore.Load().DispatchRules.Count,
                    Watches = automation.WatchStore.LoadWatches().Count,
                    Favorites = favorites.List().Count,
                    SmartFolders = smartFolders.List().Count,
                }, IpcJson.Default.ConfigTransferReply));
            }
            case ToolMethods.ConfigImport:
            {
                if (registry is null || automation is null || favorites is null || smartFolders is null)
                    return request.Fail("后台服务模块未完整初始化。");
                var inPath = request.Payload?.Deserialize(IpcJson.Default.PathRequest)?.Path;
                if (string.IsNullOrWhiteSpace(inPath))
                    throw new GuixuException("请给出要导入的配置文件路径。");
                var summary = ConfigPortability.ImportFromFile(inPath.Trim(), registry, automation, favorites, smartFolders);
                return request.Reply(IpcJson.Element(new ConfigTransferReply
                {
                    Path = Path.GetFullPath(inPath.Trim()),
                    Profiles = summary.Profiles,
                    DispatchRules = summary.DispatchRules,
                    Watches = summary.Watches,
                    Favorites = summary.Favorites,
                    SmartFolders = summary.SmartFolders,
                }, IpcJson.Default.ConfigTransferReply));
            }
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
                var page = index.Index.Search(search.Text, Math.Clamp(search.Limit, 1, 500), scopeFolder: search.ScopeFolder);
                return request.Reply(IpcJson.Element(new SearchReply
                {
                    Hits = [.. page.Hits.Select(hit => new SearchHitDto
                    {
                        Path = hit.Path, Name = hit.Name, Folder = hit.IsFolder, Size = hit.Size, Mtime = hit.MtimeNs, Recent = hit.IsRecent,
                    })],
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
