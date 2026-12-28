namespace Guixu.Core;

/// <summary>延迟整理队列里的一项：例如刚下载的安装包等待 30 分钟后再归位。</summary>
public sealed record DelayedFileInfo(string SourcePath, string TargetLabel, int RemainingMinutes);

public sealed record BallDropOutcome(
    int MovedCount,
    int SuggestedCount,
    int SkippedCount,
    int DestinationCount,
    string Summary,
    string? TaskId,
    bool NeedsConfirm);

public sealed record RecentOrganizedItem(
    string Path,
    string Name,
    string FolderName,
    string TaskId,
    string Time);

/// <summary>
/// 后台自动化总控：统一监听下载文件夹、1.4.0 监测目录（watchers.json）和设为“先建议/自动整理”的托管库根目录。
/// 空闲时不扫盘，由系统变更通知唤醒稳定检查定时器；满足稳定时长且未被占用后才归位或写入建议中心。
/// 用户撤销回监测目录的文件自动加入排除清单，不再重复移走。
/// </summary>
public sealed class AutomationEngine : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<Func<TaskRecord?>, TaskRecord?> _exclusive;
    private readonly double _settleSeconds;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, (long Size, long MtimeTicks, double Since)> _observed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _attempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DelayedFileInfo> _delayed = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _timer;
    private int _dirty;
    private bool _disposed;

    public AutomationSettingsStore SettingsStore { get; }
    public WatchStore WatchStore { get; }
    public Registry Registry { get; }
    public SuggestionStore Suggestions { get; }
    public OperationEngine Operations { get; }
    public AiRouter Ai { get; }

    /// <summary>自动整理完成一批文件时触发（供后台服务发送系统通知）。</summary>
    public Action<TaskRecord, string>? OnAutoOrganized { get; set; }

    /// <summary>建议列表数量变化时触发（供托盘更新角标）。</summary>
    public Action? OnSuggestionsChanged { get; set; }

    public AutomationEngine(
        string dataDirectory,
        OperationEngine operations,
        Registry registry,
        Func<Func<TaskRecord?>, TaskRecord?>? exclusive = null,
        double settleSeconds = 4.0,
        Func<DateTimeOffset>? clock = null,
        AiRouter? aiRouter = null)
    {
        SettingsStore = new AutomationSettingsStore(Path.Combine(dataDirectory, "automation.json"));
        WatchStore = new WatchStore(Path.Combine(dataDirectory, "watchers.json"));
        Suggestions = new SuggestionStore(Path.Combine(dataDirectory, "suggestions.sqlite3"));
        Registry = registry;
        Operations = operations;
        Ai = aiRouter ?? new AiRouter();
        _exclusive = exclusive ?? (work => work());
        _settleSeconds = settleSeconds;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Operations.OnUndone = OnItemsUndone;
    }

    public List<DelayedFileInfo> DelayedFiles()
    {
        lock (_gate)
            return [.. _delayed.Values];
    }

    public void Start()
    {
        RebuildWatchers();
        Wake();
    }

    /// <summary>设置、监测目录或托管库变更后重建文件变更监听。</summary>
    public void Reload()
    {
        Ai.ClearCache();
        RebuildWatchers();
        Wake();
    }

    private void RebuildWatchers()
    {
        lock (_gate)
        {
            foreach (var old in _watchers)
                old.Dispose();
            _watchers.Clear();
            if (_disposed)
                return;

            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var settings = SettingsStore.Load();
            if (settings.DownloadWatchEnabled)
            {
                var dl = settings.ResolvedDownloadFolder();
                if (Directory.Exists(dl))
                    folders.Add(dl);
            }
            foreach (var watch in WatchStore.LoadWatches().Where(w => w.Enabled == true && Directory.Exists(w.Source)))
                folders.Add(watch.Source);
            foreach (var profile in Registry.Profiles.Where(p => p.Hosting is "suggest" or "auto" && Directory.Exists(p.Path)))
                folders.Add(profile.Path);

            foreach (var folder in folders)
            {
                try
                {
                    var watcher = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = false,
                        InternalBufferSize = 32 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                    };
                    watcher.Created += (_, _) => Wake();
                    watcher.Changed += (_, _) => Wake();
                    watcher.Renamed += (_, _) => Wake();
                    watcher.Error += (_, _) => Wake();
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>收到文件变更通知时唤醒稳定检查定时器；所有文件稳定处理完后定时器自动休眠，空闲时零轮询。</summary>
    public void Wake()
    {
        if (_disposed)
            return;
        Interlocked.Exchange(ref _dirty, 1);
        lock (_gate)
        {
            var interval = TimeSpan.FromMilliseconds(Math.Clamp(_settleSeconds * 350, 80, 1500));
            if (_timer is null)
                _timer = new Timer(_ => SafeTick(), null, interval, interval);
            else
                _timer.Change(interval, interval);
        }
    }

    private void SafeTick()
    {
        try
        {
            Tick();
        }
        catch (Exception ex) when (Errors.IsExpected(ex))
        {
            // 隔离单次扫描异常，绝不让线程池 Timer 回调未捕获异常终止后台常驻进程
        }
    }

    /// <summary>执行一次扫描与稳定检查（测试可直接调用）。返回是否还有未稳定或延迟等待中的文件。</summary>
    public bool Tick()
    {
        if (_disposed)
            return false;
        Interlocked.Exchange(ref _dirty, 0);
        var now = _clock();
        var nowSec = now.ToUnixTimeMilliseconds() / 1000.0;
        var settings = SettingsStore.Load();
        if (settings.IsPaused(now))
            return false;

        var profiles = Registry.Profiles;
        var watches = WatchStore.LoadWatches();
        var keepPolling = false;
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextDelayed = new Dictionary<string, DelayedFileInfo>(StringComparer.OrdinalIgnoreCase);
        var suggestionsAdded = false;

        // 1. 下载文件夹监测（走分流规则 + AI 语义分流）
        if (settings.DownloadWatchEnabled)
        {
            var dl = settings.ResolvedDownloadFolder();
            if (Directory.Exists(dl) && !Files.IsLink(dl))
            {
                var excluded = settings.DownloadExcluded.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var readyFiles = new List<(FileInfo File, string Key)>();
                foreach (var file in SafeFiles(dl))
                {
                    var key = "dl|" + Paths.Key(file.FullName);
                    if (excluded.Contains(Paths.Key(file.FullName)))
                        continue;
                    if (!IsSettled(key, file, nowSec, liveKeys, ref keepPolling))
                        continue;
                    if (Files.IsLocked(file.FullName))
                    {
                        keepPolling = true;
                        continue;
                    }
                    readyFiles.Add((file, key));
                }
                if (readyFiles.Count > 0)
                {
                    var decisions = DispatchPlanner.EvaluateBatch([.. readyFiles.Select(r => r.File.FullName)], settings, profiles, Ai, now);
                    var readyRows = new List<PlanRow>();
                    var reserved = new HashSet<string>();
                    var anyAi = false;
                    foreach (var (file, key) in readyFiles)
                    {
                        var decision = decisions[file.FullName];
                        if (decision.Action == "needs_user")
                        {
                            var label = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                            var sugOrigin = decision.ByAi ? "下载监测 · AI" : "下载监测";
                            if (Suggestions.UpsertPending(file.FullName, sugOrigin, decision.Library?.Id, label, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet))
                                suggestionsAdded = true;
                            _attempted[key] = nowSec;
                            continue;
                        }
                        if (decision.Action == "stay" || Paths.Same(dl, decision.TargetDirectory))
                            continue;
                        var targetLabel = decision.Library is not null
                            ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                            : Path.GetFileName(decision.TargetDirectory);
                        if (decision.Action == "delay")
                        {
                            var ageMinutes = (now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)).TotalMinutes;
                            if (ageMinutes < decision.DelayMinutes)
                            {
                                var remain = Math.Max(1, (int)Math.Ceiling(decision.DelayMinutes - ageMinutes));
                                nextDelayed[file.FullName] = new DelayedFileInfo(file.FullName, targetLabel, remain);
                                keepPolling = true;
                                continue;
                            }
                        }
                        if (decision.Action == "suggest")
                        {
                            var target = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out _);
                            var sugOrigin = decision.ByAi ? "下载监测 · AI" : "下载监测";
                            if (Suggestions.UpsertPending(file.FullName, sugOrigin, decision.Library?.Id, targetLabel, decision.TargetRoot, target, decision.Reason, snippet: decision.PreReadSnippet))
                                suggestionsAdded = true;
                            _attempted[key] = nowSec;
                            continue;
                        }
                        var autoTarget = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out var renamed);
                        var sig = Files.Signature(file.FullName);
                        if (decision.ByAi)
                            anyAi = true;
                        readyRows.Add(new PlanRow
                        {
                            Source = file.FullName,
                            SourceRoot = dl,
                            Target = autoTarget,
                            Signature = sig,
                            Size = sig[0],
                            Reason = decision.Reason,
                            Conflict = renamed ? "重名，已编号" : null,
                        });
                        _attempted[key] = nowSec;
                    }
                    if (readyRows.Count > 0)
                        RunAutoBatch(readyRows, anyAi ? "下载监测 · AI" : "下载监测");
                }
            }
        }

        // 2. 独立监控文件夹（支持自动分流到全部目标文件夹 @dispatch，或固定归入单个目标文件夹）
        foreach (var watch in watches.Where(w => w.Enabled == true && Directory.Exists(w.Source) && !Files.IsLink(w.Source)))
        {
            var isAutoDispatch = string.Equals(watch.ProfileId, DispatchRule.AutoDispatchTarget, StringComparison.OrdinalIgnoreCase);
            var profile = isAutoDispatch ? null : profiles.FirstOrDefault(p => p.Id == watch.ProfileId);
            if (!isAutoDispatch && (profile is null || !Directory.Exists(profile.Path)))
                continue;

            var excluded = (watch.Excluded ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var readyFiles = new List<FileInfo>();
            foreach (var file in SafeFiles(watch.Source))
            {
                var norm = Paths.Key(file.FullName);
                if (excluded.Contains(norm))
                    continue;
                if (watch.NewOnly == true && watch.Baseline is not null && watch.Baseline.TryGetValue(norm, out var baseId))
                {
                    try
                    {
                        var stat = Files.Stat(file.FullName);
                        if (baseId.Length == 2 && baseId[0] == stat.Device && baseId[1] == stat.FileId)
                            continue;
                    }
                    catch (Exception exception) when (Errors.IsExpected(exception))
                    {
                        continue;
                    }
                }
                var key = $"w:{watch.Id}|" + norm;
                if (!IsSettled(key, file, nowSec, liveKeys, ref keepPolling))
                    continue;
                if (Files.IsLocked(file.FullName))
                {
                    keepPolling = true;
                    continue;
                }
                readyFiles.Add(file);
                _attempted[key] = nowSec;
            }
            if (readyFiles.Count == 0)
                continue;

            var originLabel = $"{Path.GetFileName(watch.Source.TrimEnd('\\'))}监控";

            if (isAutoDispatch)
            {
                var effective = new AutomationSettings
                {
                    DownloadMode = watch.Mode == "suggest" ? "suggest" : "auto",
                    DispatchRules = settings.DispatchRules,
                    Ai = settings.Ai,
                };
                var decisions = DispatchPlanner.EvaluateBatch([.. readyFiles.Select(f => f.FullName)], effective, profiles, Ai, now);
                var readyRows = new List<PlanRow>();
                var reserved = new HashSet<string>();
                var anyAi = false;
                foreach (var file in readyFiles)
                {
                    var decision = decisions[file.FullName];
                    if (decision.Action == "needs_user")
                    {
                        var needLabel = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                        var sugOrigin = decision.ByAi ? $"{originLabel} · AI" : originLabel;
                        if (Suggestions.UpsertPending(file.FullName, sugOrigin, decision.Library?.Id, needLabel, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet))
                            suggestionsAdded = true;
                        continue;
                    }
                    if (decision.Action == "stay" || Paths.Same(watch.Source, decision.TargetDirectory))
                        continue;
                    var label = decision.Library is not null
                        ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                        : Path.GetFileName(decision.TargetDirectory);
                    if (decision.Action == "delay")
                    {
                        var ageMinutes = (now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)).TotalMinutes;
                        if (ageMinutes < decision.DelayMinutes)
                        {
                            var remain = Math.Max(1, (int)Math.Ceiling(decision.DelayMinutes - ageMinutes));
                            nextDelayed[file.FullName] = new DelayedFileInfo(file.FullName, label, remain);
                            keepPolling = true;
                            continue;
                        }
                    }
                    if (decision.Action == "suggest")
                    {
                        var target = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out _);
                        var sugOrigin = decision.ByAi ? $"{originLabel} · AI" : originLabel;
                        if (Suggestions.UpsertPending(file.FullName, sugOrigin, decision.Library?.Id, label, decision.TargetRoot, target, decision.Reason, snippet: decision.PreReadSnippet))
                            suggestionsAdded = true;
                        continue;
                    }
                    var autoTarget = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out var renamed);
                    var sig = Files.Signature(file.FullName);
                    if (decision.ByAi)
                        anyAi = true;
                    readyRows.Add(new PlanRow
                    {
                        Source = file.FullName,
                        SourceRoot = watch.Source,
                        Target = autoTarget,
                        Signature = sig,
                        Size = sig[0],
                        Reason = decision.Reason,
                        Conflict = renamed ? "重名，已编号" : null,
                    });
                }
                if (readyRows.Count > 0)
                    RunAutoBatch(readyRows, anyAi ? $"{originLabel} · AI" : originLabel);
                continue;
            }

            // 绑定单个目标文件夹：优先读取自然语言描述、已有子目录结构与文件预读内容
            var planRoot = Paths.Resolve(profile!.Path);
            var singleDecisions = DispatchPlanner.EvaluateForProfileBatch([.. readyFiles.Select(f => f.FullName)], profile, settings, watch.Mode ?? "auto", Ai);
            var singleRows = new List<PlanRow>();
            var singleReserved = new HashSet<string>();
            var singleAnyAi = false;
            foreach (var file in readyFiles)
            {
                var d = singleDecisions[file.FullName];
                if (d.Action == "needs_user")
                {
                    var sugOrigin = d.ByAi ? $"{originLabel} · AI" : originLabel;
                    if (Suggestions.UpsertPending(file.FullName, sugOrigin, profile.Id, $"{profile.Name} › 待补充去向", planRoot, "", d.Reason, needsTarget: true, snippet: d.PreReadSnippet))
                        suggestionsAdded = true;
                    continue;
                }
                if (d.Action == "stay" || Paths.Same(watch.Source, d.TargetDirectory))
                    continue;
                var target = Files.FreeTarget(d.TargetDirectory, file.Name, singleReserved, out var renamed);
                var label = profile.Flat ? profile.Name : $"{profile.Name} › {Path.GetRelativePath(planRoot, d.TargetDirectory)}";
                if (d.Action == "suggest")
                {
                    var sugOrigin = d.ByAi ? $"{originLabel} · AI" : originLabel;
                    if (Suggestions.UpsertPending(file.FullName, sugOrigin, profile.Id, label, planRoot, target, d.Reason, snippet: d.PreReadSnippet))
                        suggestionsAdded = true;
                    continue;
                }
                var sig = Files.Signature(file.FullName);
                if (d.ByAi)
                    singleAnyAi = true;
                singleRows.Add(new PlanRow
                {
                    Source = file.FullName,
                    SourceRoot = watch.Source,
                    Target = target,
                    Signature = sig,
                    Size = sig[0],
                    Reason = d.Reason,
                    Conflict = renamed ? "重名，已编号" : null,
                });
            }
            if (singleRows.Count > 0)
                RunAutoBatch(singleRows, singleAnyAi ? $"{originLabel} · AI" : originLabel, planRoot);
        }

        // 3. 文件夹托管三档（suggest / auto）：优先读取该目录的自然语言描述、已有子目录与文件预读内容
        foreach (var profile in profiles.Where(p => p.Hosting is "suggest" or "auto" && Directory.Exists(p.Path) && !Files.IsLink(p.Path)))
        {
            var readyFiles = new List<string>();
            foreach (var file in SafeFiles(profile.Path))
            {
                var norm = Paths.Key(file.FullName);
                if (settings.DownloadExcluded.Contains(norm))
                    continue;
                var key = $"h:{profile.Id}|" + norm;
                if (!IsSettled(key, file, nowSec, liveKeys, ref keepPolling))
                    continue;
                if (Files.IsLocked(file.FullName))
                {
                    keepPolling = true;
                    continue;
                }
                readyFiles.Add(file.FullName);
                _attempted[key] = nowSec;
            }
            if (readyFiles.Count == 0)
                continue;

            var hostRoot = Paths.Resolve(profile.Path);
            var hostDecisions = DispatchPlanner.EvaluateForProfileBatch(readyFiles, profile, settings, profile.Hosting!, Ai);
            var hostRows = new List<PlanRow>();
            var hostReserved = new HashSet<string>();
            var hostAnyAi = false;
            foreach (var filePath in readyFiles)
            {
                var d = hostDecisions[filePath];
                if (d.Action == "needs_user")
                {
                    var sugOrigin = d.ByAi ? "文件夹托管 · AI" : "文件夹托管";
                    if (Suggestions.UpsertPending(filePath, sugOrigin, profile.Id, $"{profile.Name} › 待补充去向", hostRoot, "", d.Reason, needsTarget: true, snippet: d.PreReadSnippet))
                        suggestionsAdded = true;
                    continue;
                }
                if (d.Action == "stay" || Paths.Same(Path.GetDirectoryName(filePath)!, d.TargetDirectory))
                    continue;
                var target = Files.FreeTarget(d.TargetDirectory, Path.GetFileName(filePath), hostReserved, out var renamed);
                var sub = Path.GetRelativePath(hostRoot, d.TargetDirectory);
                if (d.Action == "suggest")
                {
                    var sugOrigin = d.ByAi ? "文件夹托管 · AI" : "文件夹托管";
                    if (Suggestions.UpsertPending(filePath, sugOrigin, profile.Id, $"{profile.Name} › {sub}", hostRoot, target, d.Reason, snippet: d.PreReadSnippet))
                        suggestionsAdded = true;
                    continue;
                }
                var sig = Files.Signature(filePath);
                if (d.ByAi)
                    hostAnyAi = true;
                hostRows.Add(new PlanRow
                {
                    Source = filePath,
                    SourceRoot = hostRoot,
                    Target = target,
                    Signature = sig,
                    Size = sig[0],
                    Reason = d.Reason,
                    Conflict = renamed ? "重名，已编号" : null,
                });
            }
            if (hostRows.Count > 0)
                RunAutoBatch(hostRows, hostAnyAi ? "文件夹托管 · AI" : "文件夹托管", hostRoot);
        }

        lock (_gate)
        {
            _delayed.Clear();
            foreach (var (k, v) in nextDelayed)
                _delayed[k] = v;
            foreach (var stale in _observed.Keys.Where(k => !liveKeys.Contains(k)).ToList())
            {
                _observed.Remove(stale);
                _attempted.Remove(stale);
            }
            if (!keepPolling && Volatile.Read(ref _dirty) == 0)
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        if (suggestionsAdded)
            OnSuggestionsChanged?.Invoke();
        return keepPolling;
    }

    /// <summary>一键立即整理下载文件夹（忽略延迟和“仅建议”，把所有命中分流规则的稳定文件立即归位）。</summary>
    public TaskRecord? OrganizeDownloadsNow()
    {
        var settings = SettingsStore.Load();
        var dl = settings.ResolvedDownloadFolder();
        if (!Directory.Exists(dl))
            throw new GuixuException("找不到下载文件夹。");
        var effective = new AutomationSettings
        {
            DownloadMode = "auto",
            DispatchRules = settings.DispatchRules,
            Ai = settings.Ai,
        };
        var profiles = Registry.Profiles;
        var files = SafeFiles(dl).Where(f => !Files.IsLocked(f.FullName)).ToList();
        var decisions = DispatchPlanner.EvaluateBatch([.. files.Select(f => f.FullName)], effective, profiles, Ai);
        var rows = new List<PlanRow>();
        var reserved = new HashSet<string>();
        var suggested = false;
        foreach (var file in files)
        {
            var decision = decisions[file.FullName];
            if (decision.Action == "needs_user")
            {
                var needLabel = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                if (Suggestions.UpsertPending(file.FullName, decision.ByAi ? "一键整理下载 · AI" : "一键整理下载", decision.Library?.Id, needLabel, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet))
                    suggested = true;
                continue;
            }
            if (decision.Action == "stay" || Paths.Same(dl, decision.TargetDirectory))
                continue;
            if (decision.Action == "suggest" && decision.ByAi)
            {
                var sugTarget = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out _);
                var label = decision.Library is not null
                    ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                    : Path.GetFileName(decision.TargetDirectory);
                if (Suggestions.UpsertPending(file.FullName, "一键整理下载 · AI", decision.Library?.Id, label, decision.TargetRoot, sugTarget, decision.Reason, snippet: decision.PreReadSnippet))
                    suggested = true;
                continue;
            }
            var target = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out var renamed);
            var sig = Files.Signature(file.FullName);
            rows.Add(new PlanRow
            {
                Source = file.FullName,
                SourceRoot = dl,
                Target = target,
                Signature = sig,
                Size = sig[0],
                Reason = decision.Reason,
                Conflict = renamed ? "重名，已编号" : null,
            });
        }
        if (suggested)
            OnSuggestionsChanged?.Invoke();
        if (rows.Count == 0)
            return null;
        return _exclusive(() => Operations.Organize(new OrganizePlan { Root = "", Rows = rows }, origin: "一键整理下载"));
    }

    /// <summary>一键整理任意一个已配置的监控文件夹里的现有文件（立即执行，不限仅新文件基线）。</summary>
    public TaskRecord? OrganizeWatchNow(string watchId)
    {
        var watch = WatchStore.LoadWatches().FirstOrDefault(w => w.Id == watchId)
            ?? throw new GuixuException("找不到对应的监控文件夹配置。");
        if (!Directory.Exists(watch.Source))
            throw new GuixuException("监控文件夹不存在。");

        var settings = SettingsStore.Load();
        var profiles = Registry.Profiles;
        var isAutoDispatch = string.Equals(watch.ProfileId, DispatchRule.AutoDispatchTarget, StringComparison.OrdinalIgnoreCase);
        var originLabel = $"整理{Path.GetFileName(watch.Source.TrimEnd('\\'))}";

        var rows = new List<PlanRow>();
        var reserved = new HashSet<string>();
        var files = SafeFiles(watch.Source).Where(f => !Files.IsLocked(f.FullName)).ToList();

        if (isAutoDispatch)
        {
            var effective = new AutomationSettings { DownloadMode = "auto", DispatchRules = settings.DispatchRules, Ai = settings.Ai };
            var decisions = DispatchPlanner.EvaluateBatch([.. files.Select(f => f.FullName)], effective, profiles, Ai);
            var suggested = false;
            foreach (var file in files)
            {
                var decision = decisions[file.FullName];
                if (decision.Action == "needs_user")
                {
                    var needLabel = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                    if (Suggestions.UpsertPending(file.FullName, decision.ByAi ? $"{originLabel} · AI" : originLabel, decision.Library?.Id, needLabel, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet))
                        suggested = true;
                    continue;
                }
                if (decision.Action == "stay" || Paths.Same(watch.Source, decision.TargetDirectory))
                    continue;
                if (decision.Action == "suggest" && decision.ByAi)
                {
                    var sugTarget = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out _);
                    var label = decision.Library is not null
                        ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                        : Path.GetFileName(decision.TargetDirectory);
                    if (Suggestions.UpsertPending(file.FullName, $"{originLabel} · AI", decision.Library?.Id, label, decision.TargetRoot, sugTarget, decision.Reason, snippet: decision.PreReadSnippet))
                        suggested = true;
                    continue;
                }
                var target = Files.FreeTarget(decision.TargetDirectory, file.Name, reserved, out var renamed);
                var sig = Files.Signature(file.FullName);
                rows.Add(new PlanRow
                {
                    Source = file.FullName, SourceRoot = watch.Source, Target = target,
                    Signature = sig, Size = sig[0], Reason = decision.Reason, Conflict = renamed ? "重名，已编号" : null,
                });
            }
            if (suggested)
                OnSuggestionsChanged?.Invoke();
            return rows.Count == 0 ? null : _exclusive(() => Operations.Organize(new OrganizePlan { Root = "", Rows = rows }, origin: originLabel));
        }

        var profile = profiles.FirstOrDefault(p => p.Id == watch.ProfileId)
            ?? throw new GuixuException("绑定的目标文件夹已不存在。");
        var root = Paths.Resolve(profile.Path);
        var singleDecisions = DispatchPlanner.EvaluateForProfileBatch([.. files.Select(f => f.FullName)], profile, settings, "auto", Ai);
        var singleSuggested = false;
        foreach (var file in files)
        {
            var d = singleDecisions[file.FullName];
            if (d.Action == "needs_user")
            {
                if (Suggestions.UpsertPending(file.FullName, d.ByAi ? $"{originLabel} · AI" : originLabel, profile.Id, $"{profile.Name} › 待补充去向", root, "", d.Reason, needsTarget: true, snippet: d.PreReadSnippet))
                    singleSuggested = true;
                continue;
            }
            if (d.Action == "stay" || Paths.Same(watch.Source, d.TargetDirectory))
                continue;
            if (d.Action == "suggest" && d.ByAi)
            {
                var sugTarget = Files.FreeTarget(d.TargetDirectory, file.Name, reserved, out _);
                var label = profile.Flat ? profile.Name : $"{profile.Name} › {Path.GetRelativePath(root, d.TargetDirectory)}";
                if (Suggestions.UpsertPending(file.FullName, $"{originLabel} · AI", profile.Id, label, root, sugTarget, d.Reason, snippet: d.PreReadSnippet))
                    singleSuggested = true;
                continue;
            }
            var target = Files.FreeTarget(d.TargetDirectory, file.Name, reserved, out var renamed);
            var sig = Files.Signature(file.FullName);
            rows.Add(new PlanRow
            {
                Source = file.FullName, SourceRoot = watch.Source, Target = target,
                Signature = sig, Size = sig[0], Reason = d.Reason, Conflict = renamed ? "重名，已编号" : null,
            });
        }
        if (singleSuggested)
            OnSuggestionsChanged?.Invoke();
        return rows.Count == 0 ? null : _exclusive(() => Operations.Organize(new OrganizePlan { Root = root, Rows = rows }, origin: originLabel));
    }

    /// <summary>拖入自动分类：生成预览或直接按分流规则（含 AI）归位；forDirectAuto=true 时拦截低置信度与不确定项并送入建议中心。</summary>
    public OrganizePlan PlanDropClassify(IEnumerable<string> paths, bool forDirectAuto = false)
    {
        var settings = SettingsStore.Load();
        var effective = new AutomationSettings { DownloadMode = "auto", DispatchRules = settings.DispatchRules, Ai = settings.Ai };
        var profiles = Registry.Profiles;
        var rows = new List<PlanRow>();
        var skipped = new List<SkippedItem>();
        var reserved = new HashSet<string>();
        var validFiles = new List<string>();
        foreach (var raw in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(raw);
            if (!File.Exists(full))
            {
                skipped.Add(new SkippedItem { Source = full, Reason = Directory.Exists(full) ? "子文件夹不自动分流" : "文件不存在" });
                continue;
            }
            if (Files.IsLink(full))
            {
                skipped.Add(new SkippedItem { Source = full, Reason = "链接未处理" });
                continue;
            }
            validFiles.Add(full);
        }
        var decisions = DispatchPlanner.EvaluateBatch(validFiles, effective, profiles, Ai);
        var suggested = false;
        foreach (var full in validFiles)
        {
            var decision = decisions[full];
            if (decision.Action == "needs_user")
            {
                if (forDirectAuto)
                {
                    var label = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                    if (Suggestions.UpsertPending(full, decision.ByAi ? "拖入分类 · AI" : "拖入分类", decision.Library?.Id, label, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet))
                        suggested = true;
                }
                skipped.Add(new SkippedItem { Source = full, Reason = decision.Reason });
                continue;
            }
            if (forDirectAuto && decision.Action == "suggest")
            {
                var sugTarget = Files.FreeTarget(decision.TargetDirectory, Path.GetFileName(full), reserved, out _);
                var label = decision.Library is not null
                    ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                    : Path.GetFileName(decision.TargetDirectory);
                if (Suggestions.UpsertPending(full, decision.ByAi ? "拖入分类 · AI" : "拖入分类", decision.Library?.Id, label, decision.TargetRoot, sugTarget, decision.Reason, snippet: decision.PreReadSnippet))
                    suggested = true;
                skipped.Add(new SkippedItem { Source = full, Reason = $"置信度未达自动阈值，已送入建议中心：{decision.Reason}" });
                continue;
            }
            if (decision.Action == "stay" || Paths.Same(Path.GetDirectoryName(full)!, decision.TargetDirectory))
            {
                skipped.Add(new SkippedItem { Source = full, Reason = decision.Reason });
                continue;
            }
            var target = Files.FreeTarget(decision.TargetDirectory, Path.GetFileName(full), reserved, out var renamed);
            var sig = Files.Signature(full);
            rows.Add(new PlanRow
            {
                Source = full,
                SourceRoot = Path.GetDirectoryName(full),
                Target = target,
                Signature = sig,
                Size = sig[0],
                Reason = decision.Reason,
                Conflict = renamed ? "重名，已编号" : null,
            });
        }
        if (suggested)
            OnSuggestionsChanged?.Invoke();
        return new OrganizePlan { Root = "", Rows = rows, SkippedItems = skipped };
    }

    /// <summary>
    /// 悬浮球四个投放区的处理：
    /// - auto：按分流规则直接归位；没有规则命中或需确认的不擅自移动，进入建议列表并返回 NeedsConfirm=true。
    /// - library：归入指定托管库并更新最近使用的库顺序。
    /// - inbox：移入收集箱（稍后处理）。
    /// </summary>
    public BallDropOutcome ExecuteBallDrop(IReadOnlyList<string> rawPaths, string zone = "auto", string? libraryId = null)
    {
        var distinct = rawPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0)
            return new BallDropOutcome(0, 0, 0, 0, "没有可处理的文件", null, false);

        var settings = SettingsStore.Load();
        var profiles = Registry.Profiles;

        if (string.Equals(zone, "inbox", StringComparison.OrdinalIgnoreCase))
        {
            var inbox = settings.ResolvedInboxFolder();
            Directory.CreateDirectory(inbox);
            var moveRecord = _exclusive(() => Operations.Move(distinct, inbox, Collision.KeepBoth, origin: "悬浮球 · 收集箱"))!;
            var doneItems = moveRecord.Items.Where(i => i.Status == OpStatus.Done && i.Target.Length > 0).ToList();
            var skippedCount = moveRecord.Items.Count - doneItems.Count;
            if (doneItems.Count == 0)
                return new BallDropOutcome(0, 0, skippedCount, 0, "已在收集箱中", null, false);
            return new BallDropOutcome(doneItems.Count, 0, skippedCount, 1,
                doneItems.Count == 1 ? "已放入收集箱" : $"已把 {doneItems.Count} 项放入收集箱", moveRecord.Id, false);
        }

        if (string.Equals(zone, "library", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(libraryId))
        {
            var profile = profiles.FirstOrDefault(p => p.Id == libraryId)
                ?? throw new GuixuException("所选托管库已不存在。");
            var libRoot = Paths.Resolve(profile.Path);
            Directory.CreateDirectory(libRoot);
            var reserved = new HashSet<string>();
            var rows = new List<PlanRow>();
            var validLibFiles = new List<string>();
            var skipped = 0;
            var suggestedLib = 0;
            foreach (var full in distinct)
            {
                if (!File.Exists(full) || Files.IsLink(full))
                {
                    skipped++;
                    continue;
                }
                validLibFiles.Add(full);
            }
            var libDecisions = DispatchPlanner.EvaluateForProfileBatch(validLibFiles, profile, settings, "auto", Ai);
            foreach (var full in validLibFiles)
            {
                var d = libDecisions[full];
                if (d.Action == "needs_user")
                {
                    Suggestions.UpsertPending(full, d.ByAi ? $"悬浮球 · {profile.Name} · AI" : $"悬浮球 · {profile.Name}", profile.Id, $"{profile.Name} › 待补充去向", libRoot, "", d.Reason, needsTarget: true, snippet: d.PreReadSnippet);
                    suggestedLib++;
                    continue;
                }
                if (d.Action == "suggest")
                {
                    var sugTarget = Files.FreeTarget(d.TargetDirectory, Path.GetFileName(full), reserved, out _);
                    var sugLabel = profile.Flat ? profile.Name : $"{profile.Name} › {Path.GetRelativePath(libRoot, d.TargetDirectory)}";
                    Suggestions.UpsertPending(full, d.ByAi ? $"悬浮球 · {profile.Name} · AI" : $"悬浮球 · {profile.Name}", profile.Id, sugLabel, libRoot, sugTarget, d.Reason, snippet: d.PreReadSnippet);
                    suggestedLib++;
                    continue;
                }
                if (d.Action == "stay" || Paths.Same(Path.GetDirectoryName(full)!, d.TargetDirectory))
                {
                    skipped++;
                    continue;
                }
                var target = Files.FreeTarget(d.TargetDirectory, Path.GetFileName(full), reserved, out var renamed);
                var sig = Files.Signature(full);
                var reasonLabel = profile.Flat ? profile.Name : $"{profile.Name} › {Path.GetRelativePath(libRoot, d.TargetDirectory)}（{d.Reason}）";
                rows.Add(new PlanRow
                {
                    Source = full, SourceRoot = Path.GetDirectoryName(full), Target = target,
                    Signature = sig, Size = sig[0], Reason = reasonLabel,
                    Conflict = renamed ? "重名，已编号" : null,
                });
            }
            if (suggestedLib > 0)
                OnSuggestionsChanged?.Invoke();
            if (rows.Count == 0)
            {
                var emptyMsg = suggestedLib > 0
                    ? $"{suggestedLib} 个文件未确定子目录，已进入建议中心等待你补充"
                    : $"已在“{profile.Name}”中";
                return new BallDropOutcome(0, suggestedLib, skipped, 0, emptyMsg, null, NeedsConfirm: suggestedLib > 0);
            }
            var record = _exclusive(() => Operations.Organize(new OrganizePlan { Root = libRoot, Rows = rows }, origin: $"悬浮球 · {profile.Name}"))!;
            settings = SettingsStore.Load();
            settings.TouchRecentLibrary(profile.Id);
            SettingsStore.Save(settings);
            var done = record.Items.Where(i => i.Status == OpStatus.Done && i.Target.Length > 0).ToList();
            var destCount = done.Select(i => Path.GetDirectoryName(i.Target) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var libSummary = suggestedLib > 0
                ? $"已归入“{profile.Name}”（{done.Count} 项），另有 {suggestedLib} 项待补充去向"
                : $"已归入“{profile.Name}”";
            return new BallDropOutcome(done.Count, suggestedLib, skipped + (rows.Count - done.Count), destCount,
                libSummary, record.Id, NeedsConfirm: suggestedLib > 0);
        }

        // 默认：自动分类投放区（规则 + AI 语义分流）
        var effective = new AutomationSettings { DownloadMode = "auto", DispatchRules = settings.DispatchRules, Ai = settings.Ai };
        var autoRows = new List<PlanRow>();
        var autoReserved = new HashSet<string>();
        var touchedLibs = new List<string>();
        int suggested = 0, skippedAuto = 0;

        var ballFiles = new List<string>();
        foreach (var full in distinct)
        {
            if (!File.Exists(full) || Files.IsLink(full))
            {
                skippedAuto++;
                continue;
            }
            ballFiles.Add(full);
        }
        var ballDecisions = DispatchPlanner.EvaluateBatch(ballFiles, effective, profiles, Ai);

        foreach (var full in ballFiles)
        {
            var decision = ballDecisions[full];
            var sourceDir = Path.GetDirectoryName(full)!;
            if (decision.Action == "needs_user")
            {
                var label = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                Suggestions.UpsertPending(full, decision.ByAi ? "悬浮球 · AI" : "悬浮球", decision.Library?.Id, label, decision.TargetRoot, "", decision.Reason, needsTarget: true, snippet: decision.PreReadSnippet);
                suggested++;
                continue;
            }
            if (decision.Rule is null || decision.Action is "stay" or "suggest")
            {
                // 没有自动规则命中或 AI 置信度不足：绝不擅自移动，进入建议列表并点亮橙色确认角标
                var fallbackGroup = FileGroups.Of(Files.Extension(Path.GetFileName(full)));
                var suggestDir = decision.Rule is not null && !Paths.Same(sourceDir, decision.TargetDirectory)
                    ? decision.TargetDirectory
                    : Path.Combine(sourceDir, fallbackGroup);
                var suggestTarget = Files.FreeTarget(suggestDir, Path.GetFileName(full), autoReserved, out _);
                var label = decision.Library is not null
                    ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                    : $"原位置 › {Path.GetFileName(suggestDir)}";
                var reason = decision.Rule is null ? "未命中自动分流规则，请确认去向" : decision.Reason;
                Suggestions.UpsertPending(full, decision.ByAi ? "悬浮球 · AI" : "悬浮球", decision.Library?.Id, label, decision.TargetRoot, suggestTarget, reason, snippet: decision.PreReadSnippet);
                suggested++;
                continue;
            }
            if (Paths.Same(sourceDir, decision.TargetDirectory))
            {
                skippedAuto++;
                continue;
            }
            var target = Files.FreeTarget(decision.TargetDirectory, Path.GetFileName(full), autoReserved, out var renamedAuto);
            var sig = Files.Signature(full);
            autoRows.Add(new PlanRow
            {
                Source = full, SourceRoot = sourceDir, Target = target,
                Signature = sig, Size = sig[0], Reason = decision.Reason,
                Conflict = renamedAuto ? "重名，已编号" : null,
            });
            if (decision.Library is not null)
                touchedLibs.Add(decision.Library.Id);
        }

        if (suggested > 0)
            OnSuggestionsChanged?.Invoke();

        string? taskId = null;
        int moved = 0, destinations = 0;
        if (autoRows.Count > 0)
        {
            var record = _exclusive(() => Operations.Organize(new OrganizePlan { Root = "", Rows = autoRows }, origin: "悬浮球"))!;
            var done = record.Items.Where(i => i.Status == OpStatus.Done && i.Target.Length > 0).ToList();
            moved = done.Count;
            if (moved > 0)
            {
                taskId = record.Id;
                var dirs = done.Select(i => Path.GetDirectoryName(i.Target) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                destinations = dirs.Count;
                if (touchedLibs.Count > 0)
                {
                    settings = SettingsStore.Load();
                    foreach (var libId in touchedLibs)
                        settings.TouchRecentLibrary(libId);
                    SettingsStore.Save(settings);
                }
            }
        }

        var summary = (moved, suggested) switch
        {
            (> 0, 0) => destinations == 1 ? $"已归入 1 个位置（{moved} 项）" : $"已归入 {destinations} 个位置",
            (> 0, > 0) => $"已归入 {destinations} 个位置，{suggested} 项待确认",
            (0, > 0) => suggested == 1 ? "未命中自动规则，已进建议列表" : $"{suggested} 个文件需确认去向",
            _ => "已在目标位置，无需移动",
        };
        return new BallDropOutcome(moved, suggested, skippedAuto, destinations, summary, taskId, NeedsConfirm: suggested > 0);
    }

    /// <summary>最近整理或移动过的 5 个文件（只返回仍在目标位置的文件），供悬浮球快捷面板展示。</summary>
    public List<RecentOrganizedItem> RecentOrganizedFiles(int limit = 5)
    {
        var items = new List<RecentOrganizedItem>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in Operations.History())
        {
            if (record.Kind is not (OpKind.Organize or OpKind.Move))
                continue;
            for (var i = record.Items.Count - 1; i >= 0; i--)
            {
                var entry = record.Items[i];
                if (entry.Status != OpStatus.Done || string.IsNullOrEmpty(entry.Target) || !File.Exists(entry.Target))
                    continue;
                if (!seen.Add(entry.Target))
                    continue;
                var parentName = Path.GetFileName(Path.GetDirectoryName(entry.Target)?.TrimEnd('\\') ?? "") ?? "";
                items.Add(new RecentOrganizedItem(entry.Target, Path.GetFileName(entry.Target), parentName, record.Id, record.Time));
                if (items.Count >= limit)
                    return items;
            }
        }
        return items;
    }

    /// <summary>撤销恢复回监视目录的文件：加入排除清单，防止刚撤回又被监测移走。</summary>
    public void OnItemsUndone(IReadOnlyList<string> restoredPaths)
    {
        var settings = SettingsStore.Load();
        var dl = settings.ResolvedDownloadFolder();
        var hostedRoots = Registry.Profiles.Where(p => p.Hosting is "suggest" or "auto").Select(p => p.Path).ToList();
        var settingsChanged = false;

        var watches = WatchStore.LoadWatches();
        var watchesChanged = false;

        foreach (var path in restoredPaths)
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir))
                continue;
            var key = Paths.Key(path);
            if (Paths.Same(dir, dl) || hostedRoots.Any(root => Paths.Same(dir, root)))
            {
                if (!settings.DownloadExcluded.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    settings.DownloadExcluded.Add(key);
                    settingsChanged = true;
                }
            }
            foreach (var watch in watches.Where(w => Paths.Same(dir, w.Source)))
            {
                watch.Excluded ??= [];
                if (!watch.Excluded.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    watch.Excluded.Add(key);
                    watchesChanged = true;
                }
            }
        }
        if (settingsChanged)
            SettingsStore.Save(settings);
        if (watchesChanged)
            WatchStore.SaveWatches(watches);
    }

    private void RunAutoBatch(List<PlanRow> rows, string origin, string root = "")
    {
        var record = _exclusive(() => Operations.Organize(new OrganizePlan { Root = root, Rows = rows }, origin: origin));
        if (record is not null && record.Items.Any(i => i.Status == OpStatus.Done))
            OnAutoOrganized?.Invoke(record, origin);
    }

    private bool IsSettled(string key, FileInfo file, double nowSec, HashSet<string> liveKeys, ref bool keepPolling)
    {
        (long Size, long Mtime) sig;
        try
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            sig = (file.Length, file.LastWriteTimeUtc.Ticks);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            return false;
        }
        liveKeys.Add(key);
        lock (_gate)
        {
            if (!_observed.TryGetValue(key, out var prev) || prev.Size != sig.Size || prev.MtimeTicks != sig.Mtime)
            {
                _observed[key] = (sig.Size, sig.Mtime, nowSec);
                _attempted.Remove(key);
                keepPolling = true;
                return false;
            }
            if (nowSec - prev.Since < _settleSeconds)
            {
                keepPolling = true;
                return false;
            }
            if (_attempted.TryGetValue(key, out var last) && nowSec - last < 60)
                return false;
            return true;
        }
    }

    private static List<FileInfo> SafeFiles(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => !Files.IsIgnoredSystemOrTemp(f.Name))];
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            return [];
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            foreach (var watcher in _watchers)
                watcher.Dispose();
            _watchers.Clear();
        }
    }
}
