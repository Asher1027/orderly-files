using System.Reflection;
using Guixu.Agent.Shell;
using Guixu.Core;
using Guixu.Ipc;

// 归序后台服务。界面的所有文件改动都经这里的统一操作引擎执行。
//   Guixu.Agent                    启动服务，常驻
//   Guixu.Agent --data <目录>      指定数据目录（默认 %LOCALAPPDATA%\Guixu2）
//   Guixu.Agent --pipe <后缀>      在管道名后加后缀，供测试与多开使用
//   Guixu.Agent --recycle <目录>   把回收区统一放到这个目录（测试用；默认是各磁盘根目录下的 .guixu-recycle）
//   Guixu.Agent --call <请求名> [@参数.json | JSON]  向已运行的服务发任意请求，例如
//                                  --call op.newFolder "{\"parent\":\"D:\\\\临时\"}"、--call op.undo、--call op.history
//   Guixu.Agent --ping             连接已运行的服务并打印握手结果
//   Guixu.Agent --stop             请求已运行的服务退出
//   Guixu.Agent --import-legacy [目录]  导入 1.4.0 的数据（默认 %LOCALAPPDATA%\GuiyiOrganizer）；需先退出后台服务
//   Guixu.Agent --index-add <目录>     让已运行的服务把这个文件夹加入全局搜索（后台扫描）
//   Guixu.Agent --index-remove <目录>  从全局搜索里去掉这个文件夹
//   Guixu.Agent --index-status         索引范围、条目数、是否正在扫描
//   Guixu.Agent --search "<输入>" [--limit N]  向已运行的服务搜索
//   Guixu.Agent --bench-index <N>  用 N 条合成文件名实测内存文件名表（不读写磁盘）
//   Guixu.Agent --ball             启动服务并显示悬浮球；拖到球上的文件记入数据目录的 ball-drops.log
//   Guixu.Agent --ball-selftest <文件>  悬浮球自检，约 7 秒后退出
//   Guixu.Agent --make-files <目录> <N>  在新目录里生成 N 个空文件，供界面小样使用

Console.OutputEncoding = System.Text.Encoding.UTF8;

string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

Win32.SetProcessDpiAwarenessContext(-4);

if (Option("--ball-selftest") is { } probeFile)
    return BallSelfTest.Run(probeFile);

if (Option("--make-files") is { } sampleDirectory)
{
    // 小样用：在一个新目录里生成 N 个空文件（名称合成、扩展名混合）和少量子文件夹。只写这个目录。
    var total = int.Parse(args[Array.IndexOf(args, "--make-files") + 2]);
    if (Directory.Exists(sampleDirectory) && Directory.EnumerateFileSystemEntries(sampleDirectory).Any())
    {
        Console.Error.WriteLine("目录已存在且不为空，未生成。");
        return 1;
    }
    Directory.CreateDirectory(sampleDirectory);
    IndexBenchmark.MakeFiles(sampleDirectory, total);
    return 0;
}

if (Option("--bench-scan") is { } scanRoot)
{
    // 把一个真实目录扫进一份临时索引库，报告耗时。只读这个目录；索引库写在 --data 指定的位置。
    var store = Path.Combine(Option("--data") ?? Path.GetTempPath(), $"bench-search-{Guid.NewGuid():N}.sqlite3");
    var search = new SearchIndex(store);
    search.AddRoot(scanRoot);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var scanned = search.Scan();
    var scanMs = clock.ElapsedMilliseconds;
    var resumed = new SearchIndex(store);
    clock.Restart();
    resumed.Load();
    Console.WriteLine($"条目数 {scanned:N0}，扫描并写入 {scanMs} ms，重启后装载 {clock.ElapsedMilliseconds} ms，内存表 {resumed.MemoryBytes / 1048576.0:F1} MB，索引库 {new FileInfo(store).Length / 1048576.0:F1} MB");
    return 0;
}

if (Option("--bench-index") is { } benchCount)
{
    IndexBenchmark.Run(int.Parse(benchCount));
    return 0;
}

var dataDirectory = Option("--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guixu2");
var pipeName = PipeNames.ForCurrentUser(Option("--pipe"));
var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

if (args.Contains("--import-legacy"))
{
    // 把 1.4.0 的数据复制进 2.0 的数据目录。后台服务必须没有在运行：导入期间占着它的实例锁。
    var legacy = Option("--import-legacy") is { } given && !given.StartsWith("--") ? given : LegacyImport.DefaultSource;
    ProcessLock exclusive;
    try
    {
        exclusive = new ProcessLock(Path.Combine(dataDirectory, "agent.lock"));
    }
    catch (GuixuException)
    {
        Console.Error.WriteLine("后台服务正在运行。请先用 --stop 退出它，再导入。");
        return 3;
    }
    try
    {
        using var held = exclusive;
        var report = LegacyImport.Run(legacy, dataDirectory);
        Console.WriteLine($"已从 {report.Source} 导入：托管库 {report.Profiles} 个，监测来源 {report.Watches} 个，操作记录 {report.Tasks} 条，索引文件 {report.CatalogFiles} 个，标签 {report.Tags} 个。");
        foreach (var line in report.Skipped)
            Console.WriteLine("跳过  " + line);
        foreach (var line in report.Notes)
            Console.WriteLine("注意  " + line);
        return 0;
    }
    catch (GuixuException exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 1;
    }
}

// 以下几个选项是客户端：连上已运行的后台服务，发一个请求，打印结果后退出。
(string Method, System.Text.Json.JsonElement? Payload)? clientRequest =
    Option("--call") is { } method ? (method, CallPayload(Array.IndexOf(args, "--call") + 2))
    : args.Contains("--stop") ? (Methods.Shutdown, null)
    : args.Contains("--ping") ? (Methods.Ping, null)
    : args.Contains("--index-status") ? (Methods.IndexStatus, null)
    : Option("--search") is { } searchText ? (Methods.Search, IpcJson.Element(new SearchRequest { Text = searchText, Limit = int.Parse(Option("--limit") ?? "10") }, IpcJson.Default.SearchRequest))
    : Option("--index-add") is { } addRoot ? (Methods.IndexAddRoot, IpcJson.Element(new PathRequest { Path = addRoot }, IpcJson.Default.PathRequest))
    : Option("--index-remove") is { } removeRoot ? (Methods.IndexRemoveRoot, IpcJson.Element(new PathRequest { Path = removeRoot }, IpcJson.Default.PathRequest))
    : null;

if (clientRequest is { } outgoing)
{
    try
    {
        await using var client = await AgentClient.ConnectAsync(pipeName);
        var reply = await client.SendAsync(outgoing.Method, outgoing.Payload);
        Console.WriteLine(reply.Error ?? (reply.Payload is { } payload ? Readable(payload) : "ok"));
        return reply.Error is null ? 0 : 1;
    }
    catch (Exception exception) when (exception is TimeoutException or IOException)
    {
        Console.Error.WriteLine("后台服务没有运行。");
        return 2;
    }
}

// --call 的参数：省略时不带参数；@文件 读取 JSON 文件；否则按 JSON 文本解析。
System.Text.Json.JsonElement? CallPayload(int position)
{
    if (position >= args.Length || args[position].StartsWith("--", StringComparison.Ordinal))
        return null;
    var text = args[position].StartsWith('@') ? File.ReadAllText(args[position][1..]) : args[position];
    using var document = System.Text.Json.JsonDocument.Parse(text);
    return document.RootElement.Clone();
}

// 缩进并保留中文，命令行里可以直接读。
static string Readable(System.Text.Json.JsonElement element)
{
    using var buffer = new MemoryStream();
    using (var writer = new System.Text.Json.Utf8JsonWriter(buffer, new System.Text.Json.JsonWriterOptions
    {
        Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    }))
        element.WriteTo(writer);
    return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
}

ProcessLock instance;
try
{
    // 同一个数据目录只允许一个后台服务：它是唯一改动磁盘和写日志的进程。
    instance = new ProcessLock(Path.Combine(dataDirectory, "agent.lock"));
}
catch (GuixuException)
{
    Console.Error.WriteLine("后台服务已在运行。");
    return 3;
}

using (instance)
{
    var organizer = new Organizer(Path.Combine(dataDirectory, "history"));
    // 启动时先核对上次中断的操作，再开始接受请求。
    var recovered = organizer.Recover().Count;
    // 标签：支持任意文件夹里的文件和文件夹；第一次启动时把 1.4.0 托管库索引里的标签并进来。
    var recycleOverride = Option("--recycle");
    var catalog = new Catalog(Path.Combine(dataDirectory, "catalog.sqlite3"));
    var tags = new FileTags(Path.Combine(dataDirectory, "tags.sqlite3"),
        recycleOverride is null ? null : candidate => Paths.IsRelativeTo(candidate, recycleOverride));
    tags.ImportCatalog(catalog);
    // 文件操作：新建、重命名、移动、复制、整理、删除到回收区及其撤销。同样先核对中断的操作。
    var operations = new OperationEngine(dataDirectory, recycleLocator: recycleOverride is null ? null : _ => recycleOverride,
        systemBin: new WindowsRecycleBin(), tags: tags);
    recovered += operations.Recover().Count;
    // 全局搜索：装载上次的索引并开始监听变更。不在启动时重新扫描磁盘。
    using var indexHost = new IndexHost(Path.Combine(dataDirectory, "search.sqlite3"), catalog: catalog, tags: tags);
    indexHost.Start();
    var favorites = new Favorites(Path.Combine(dataDirectory, "favorites.json"));
    var registry = new Registry(Path.Combine(dataDirectory, "managed.json"));
    var tabSession = new TabSession(Path.Combine(dataDirectory, "tabs.json"));
    var smartFolders = new SmartFolderStore(Path.Combine(dataDirectory, "smart-folders.json"));
    var pipeSuffix = Option("--pipe");
    var settle = double.TryParse(Option("--settle"), System.Globalization.CultureInfo.InvariantCulture, out var givenSettle) ? givenSettle : 4.0;
    AgentServer? server = null;
    FloatingBall? ball = null;
    TrayHost? tray = null;
    HotkeyHost? hotkeyHost = null;

    using var automation = new AutomationEngine(
        dataDirectory,
        operations,
        registry,
        exclusive: work => server is null ? work() : server.Exclusive(work),
        settleSeconds: settle);

    void OpenUiFromAgent(string? extraArgs)
    {
        if (string.Equals(extraArgs, "--new-window", StringComparison.Ordinal))
        {
            NotificationSender.ActivateUi("__new_window__", "", "--new-window");
            return;
        }
        string? page = null;
        if (extraArgs is not null && extraArgs.StartsWith("--page ", StringComparison.Ordinal))
            page = extraArgs["--page ".Length..].Trim();
        NotificationSender.ActivateUi(null, page, extraArgs);
    }

    void OpenSearchFromAgent(string? initialQuery)
    {
        var cli = string.IsNullOrEmpty(initialQuery) ? "--search-bar" : $"--search-bar \"{initialQuery.Replace("\"", "")}\"";
        NotificationSender.ActivateUi("__search__", initialQuery ?? "", cli);
    }

    void OpenQuickPreviewFromAgent(string filePath)
    {
        NotificationSender.ActivateUi("__preview__", filePath, $"--quick-preview \"{filePath}\"");
    }

    void StartBall()
    {
        if (ball is not null)
            return;
        var host = new FloatingBallHost
        {
            ExecuteDrop = (paths, zone, libId) => automation.ExecuteBallDrop(paths, zone, libId),
            UndoTask = taskId =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(taskId) && operations.Find(taskId) is { } target)
                        return server!.Exclusive(() => operations.Undo(target)).Restored > 0;
                    return server!.Exclusive(operations.UndoLatest).Restored > 0;
                }
                catch
                {
                    return false;
                }
            },
            PendingCount = () => automation.Suggestions.PendingCount(),
            IsPaused = () => automation.SettingsStore.Load().IsPaused(DateTimeOffset.UtcNow),
            TogglePause = () =>
            {
                var s = automation.SettingsStore.Load();
                s.PausedUntilUtc = s.IsPaused(DateTimeOffset.UtcNow) ? null : DateTimeOffset.UtcNow.AddHours(1).ToString("O");
                automation.SettingsStore.Save(s);
                tray?.RefreshTooltip();
                ball?.Refresh();
            },
            RecentLibraries = () => [.. automation.SettingsStore.Load().RecentLibraries(registry.Profiles, 2).Select(p => (p.Id, p.Name))],
            RecentFiles = () => automation.RecentOrganizedFiles(5),
            OpenUi = OpenUiFromAgent,
            OpenSearchBar = OpenSearchFromAgent,
            OpenQuickPreview = OpenQuickPreviewFromAgent,
            LoadPlacements = () =>
            {
                var s = automation.SettingsStore.Load();
                return (s.BallPlacements, s.BallLastMonitor);
            },
            SavePlacement = (monitor, placement) =>
            {
                var s = automation.SettingsStore.Load();
                s.BallPlacements[monitor] = placement;
                s.BallLastMonitor = monitor;
                automation.SettingsStore.Save(s);
            },
        };
        ball = new FloatingBall(host);
        var thread = new Thread(() => ball.Run()) { IsBackground = true, Name = "GuixuFloatingBall" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    void SetBallEnabled(bool enabled)
    {
        if (enabled)
        {
            StartBall();
        }
        else if (ball is not null)
        {
            ball.Close();
            ball = null;
        }
    }

    void ToggleBall()
    {
        var next = ball is null;
        var s = automation.SettingsStore.Load();
        s.BallEnabled = next;
        automation.SettingsStore.Save(s);
        SetBallEnabled(next);
    }

    var startupSettings = automation.SettingsStore.Load();
    var isResidentDefault = string.IsNullOrEmpty(pipeSuffix);

    if (isResidentDefault)
    {
        hotkeyHost = new HotkeyHost(startupSettings.SearchHotkey, () => OpenSearchFromAgent(""));
        hotkeyHost.Start();

        // 首次启动时把用户常用文件夹、托管库和收藏夹加入全局搜索索引，并在空闲时完成首次扫描。
        if (!startupSettings.IndexInitialized && indexHost.Index.Roots().Count == 0)
        {
            var defaultRoots = new List<string?>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                startupSettings.ResolvedDownloadFolder(),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            };
            defaultRoots.AddRange(registry.Profiles.Select(p => (string?)p.Path));
            defaultRoots.AddRange(favorites.List().Select(f => (string?)f.Path));
            indexHost.EnsureDefaultRoots(defaultRoots.OfType<string>());
            startupSettings.IndexInitialized = true;
            automation.SettingsStore.Save(startupSettings);
        }
    }

    server = new AgentServer(
        organizer,
        pipeName,
        version,
        recovered,
        indexHost,
        operations,
        favorites,
        tags,
        registry,
        tabSession,
        automation,
        onAutoStartChanged: enabled =>
        {
            if (isResidentDefault)
                AutoStart.Apply(enabled);
        },
        dataDirectory: dataDirectory,
        onBallSettingChanged: enabled =>
        {
            if (isResidentDefault || args.Contains("--ball"))
                SetBallEnabled(enabled);
        },
        isBallVisible: () => ball is not null,
        onHotkeyChanged: spec => hotkeyHost?.UpdateHotkey(spec),
        hotkeyState: () => hotkeyHost?.State ?? (true, false),
        smartFolders: smartFolders,
        onContextMenuChanged: enabled =>
        {
            if (isResidentDefault)
                ShellContextMenu.Apply(enabled);
        });

    automation.OnAutoOrganized = (record, origin) =>
    {
        NotificationSender.NotifyAutoOrganized(record, origin, automation.SettingsStore.Load(), pipeSuffix);
        ball?.Refresh();
    };
    automation.OnSuggestionsChanged = () =>
    {
        tray?.RefreshTooltip();
        ball?.Refresh();
    };
    automation.Start();

    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        server.Stop();
    };
    // 回收区到期转出：启动 1 分钟后做一次，之后每小时一次；和界面发来的操作排队，不同时进行。
    using var expiry = new Timer(_ =>
    {
        try
        {
            var keepDays = automation.SettingsStore.Load().RecycleKeepDays;
            var keepSpan = keepDays is 7 or 30 or 90 ? TimeSpan.FromDays(keepDays) : RecycleArea.DefaultKeep;
            if (server.Exclusive(() => operations.ExpireRecycled(DateTimeOffset.UtcNow, keepSpan)) is { } record)
                Console.WriteLine(OpSummary.Describe(record));
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            Console.Error.WriteLine("回收区到期转出没有完成：" + Errors.Text(exception));
        }
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
    Console.WriteLine($"归序后台服务 {version} 已启动：管道 {pipeName}，数据目录 {dataDirectory}，核对中断任务 {recovered} 个，索引 {indexHost.Index.Count:N0} 条。");

    if (args.Contains("--ball") || (isResidentDefault && startupSettings.BallEnabled))
        StartBall();

    // 正常常驻或带 --tray 时挂载系统托盘图标；带 --pipe 的自动化测试不挂托盘。
    if (isResidentDefault || args.Contains("--tray"))
    {
        tray = new TrayHost(
            pendingCount: () => automation.Suggestions.PendingCount(),
            isPaused: () => automation.SettingsStore.Load().IsPaused(DateTimeOffset.UtcNow),
            isBallVisible: () => ball is not null,
            openUi: OpenUiFromAgent,
            openSearch: () => OpenSearchFromAgent(""),
            organizeDownloads: () =>
            {
                try
                {
                    if (automation.OrganizeDownloadsNow() is { } record)
                        NotificationSender.NotifyAutoOrganized(record, "一键整理下载", automation.SettingsStore.Load(), pipeSuffix);
                }
                catch { }
            },
            togglePause: () =>
            {
                var s = automation.SettingsStore.Load();
                s.PausedUntilUtc = s.IsPaused(DateTimeOffset.UtcNow) ? null : DateTimeOffset.UtcNow.AddHours(1).ToString("O");
                automation.SettingsStore.Save(s);
                tray?.RefreshTooltip();
                ball?.Refresh();
            },
            toggleBall: ToggleBall,
            exit: () => server.Stop());
        tray.Start();
    }

    await server.RunAsync();
    hotkeyHost?.Dispose();
    tray?.Dispose();
    ball?.Close();
}
return 0;
