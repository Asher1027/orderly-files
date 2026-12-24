using Guixu.Ipc;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>
/// 阶段 3 核心与管道测试：
/// - 全局搜索热键解析与 Ctrl+空格输入法冲突拦截
/// - 搜索条命令匹配（中文、拼音首字母、完整拼音、> 前缀）
/// - 窗口内单文件夹范围搜索、未索引目录即时搜索与系统目录自动排除
/// - 操作引擎与全局索引实时同步、刚整理过的文件加分靠前及空输入最近列表
/// - 悬浮球四投放区（自动分类、无规则命中进建议橙色确认、最近使用的库、收集箱）与一键撤销
/// - 悬浮球命名管道接口（ball.status / ball.drop / ball.toggle）
/// </summary>
public sealed class Stage3Tests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Hotkey_parser_validates_combinations_and_rejects_ctrl_space()
    {
        Assert.True(HotkeyParser.TryParse("Alt+Space", out var def, out var err1));
        Assert.Null(err1);
        Assert.Equal("Alt+Space", def.Canonical);
        Assert.Equal("Alt+空格", def.Display);
        Assert.Equal(HotkeyParser.ModAlt, def.Modifiers);
        Assert.Equal(0x20u, def.VirtualKey);

        Assert.True(HotkeyParser.TryParse("ctrl + alt + 空格", out var combo, out _));
        Assert.Equal("Ctrl+Alt+Space", combo.Canonical);
        Assert.Equal("Ctrl+Alt+空格", combo.Display);

        Assert.True(HotkeyParser.TryParse("Alt+s", out var altS, out _));
        Assert.Equal("Alt+S", altS.Canonical);

        // 显式禁止 Ctrl+Space（中文输入法切换键）
        Assert.False(HotkeyParser.TryParse("Ctrl+Space", out _, out var imeErr));
        Assert.Contains("输入法", imeErr);
        Assert.False(HotkeyParser.TryParse("Ctrl+空格", out _, out _));

        // 缺少修饰键或无效键名拒绝保存
        Assert.False(HotkeyParser.TryParse("Space", out _, out _));
        var store = new AutomationSettingsStore(_temp.At("data", "automation.json"));
        Assert.Throws<GuixuException>(() => store.Save(new AutomationSettings { SearchHotkey = "Ctrl+Space" }));
    }

    [Fact]
    public void Search_commands_match_chinese_pinyin_initials_and_command_prefix()
    {
        var dlHits = SearchCommands.Match("整理下载");
        Assert.Contains(dlHits, c => c.Id == "organize_downloads");

        var initialHits = SearchCommands.Match("zlxz");
        Assert.Contains(initialHits, c => c.Id == "organize_downloads");

        var pinyinHits = SearchCommands.Match("zhenglixiazai");
        Assert.Contains(pinyinHits, c => c.Id == "organize_downloads");

        var recycleHits = SearchCommands.Match("dkhsq");
        Assert.Contains(recycleHits, c => c.Id == "open_recycle");

        var pauseWhenRunning = SearchCommands.Match("暂停自动整理", paused: false);
        Assert.Contains(pauseWhenRunning, c => c.Id == "toggle_pause" && c.Title.Contains("暂停"));

        var resumeWhenPaused = SearchCommands.Match("暂停", paused: true);
        Assert.Contains(resumeWhenPaused, c => c.Id == "toggle_pause" && c.Title.Contains("恢复"));

        // > 前缀列出全部可执行命令
        var all = SearchCommands.Match(">");
        Assert.True(all.Count >= 8);

        // 带文件筛选写法时不混入命令项
        Assert.Empty(SearchCommands.Match("合同 .pdf"));
    }

    [Fact]
    public void Search_index_supports_scoped_search_adhoc_folder_and_system_dir_exclusion()
    {
        var root = _temp.Dir("indexed");
        var subA = _temp.Dir("indexed", "甲部门");
        var subB = _temp.Dir("indexed", "乙部门");
        var sysVolume = _temp.Dir("indexed", "System Volume Information");
        var recycleDir = _temp.Dir("indexed", RecycleArea.FolderName);

        var fileA = Put(subA, "采购合同_甲.pdf", "a");
        var fileB = Put(subB, "采购合同_乙.pdf", "b");
        Put(sysVolume, "采购合同_系统.pdf", "sys");
        Put(recycleDir, "采购合同_已删.pdf", "rec");

        var index = new SearchIndex(_temp.At("data", "search.sqlite3"));
        index.AddRoot(root);
        index.Scan();

        // 全局搜索覆盖两个子目录，但排除 System Volume Information 与回收区
        var globalHits = index.Search("ht .pdf");
        Assert.Equal(2, globalHits.Total);
        Assert.DoesNotContain(globalHits.Hits, h => h.Path.Contains("System Volume Information"));
        Assert.DoesNotContain(globalHits.Hits, h => h.Path.Contains(RecycleArea.FolderName));

        // 限定在甲部门文件夹内搜索（对应 Ctrl+F 搜索当前文件夹）
        var scopedHits = index.Search("ht .pdf", scopeFolder: subA);
        Assert.Equal(1, scopedHits.Total);
        Assert.Equal(fileA, scopedHits.Hits[0].Path);

        // 未加入全局索引的任意文件夹也能用同一套拼音与筛选语法搜索
        var unindexed = _temp.Dir("unindexed");
        var adhocPdf = Put(unindexed, "租赁合同_2026.pdf", "u");
        Put(unindexed, "说明.txt", "t");
        var adhocHits = index.Search("zlht .pdf", scopeFolder: unindexed);
        Assert.Single(adhocHits.Hits);
        Assert.Equal(adhocPdf, adhocHits.Hits[0].Path);
    }

    [Fact]
    public void Operations_sync_immediately_to_search_index_and_boost_organized_files()
    {
        var dataDir = _temp.Dir("data");
        var recycleDir = _temp.Dir("recycle");
        var workspace = _temp.Dir("workspace");
        var inbox = _temp.Dir("workspace", "收件");
        var archive = _temp.Dir("workspace", "归档");

        var oldContract = Put(archive, "项目合同_旧版.pdf", "old");
        var freshContract = Put(inbox, "项目合同_新版.pdf", "new");

        using var indexHost = new IndexHost(Path.Combine(dataDir, "search.sqlite3"));
        indexHost.Index.AddRoot(workspace);
        indexHost.Index.Scan();

        var operations = new OperationEngine(dataDir, recycleLocator: _ => recycleDir);
        operations.OnTaskFinished += indexHost.SyncTask;

        var targetContract = Path.Combine(archive, "项目合同_新版.pdf");
        var sig = Files.Signature(freshContract);
        var record = operations.Organize(new OrganizePlan
        {
            Root = archive,
            Rows = [new PlanRow { Source = freshContract, SourceRoot = inbox, Target = targetContract, Signature = sig, Size = sig[0], Reason = "归档" }],
        }, origin: "悬浮球");
        Assert.Equal("completed", record.Status);

        // 无需重新全盘扫描：刚整理过去的文件立即能在新位置搜到，并标记为 Recent 排在最前
        var hits = indexHost.Index.Search("项目合同");
        Assert.Equal(2, hits.Total);
        Assert.Equal(targetContract, hits.Hits[0].Path);
        Assert.True(hits.Hits[0].IsRecent);

        // 空查询直接返回最近整理/打开的文件
        var recents = indexHost.Index.Search("");
        Assert.Contains(recents.Hits, h => Paths.Same(h.Path, targetContract));

        // 撤销后索引同步还原回原位置
        operations.Undo(record);
        var afterUndo = indexHost.Index.Search("项目合同_新版");
        Assert.Single(afterUndo.Hits);
        Assert.Equal(freshContract, afterUndo.Hits[0].Path);
    }

    [Fact]
    public void Floating_ball_four_zones_classify_suggest_unmatched_and_undo()
    {
        var dataDir = _temp.Dir("data");
        var recycleDir = _temp.Dir("recycle");
        var desktop = _temp.Dir("desktop");
        var inboxDir = _temp.Dir("inbox");
        var financeLib = _temp.Dir("办公票据");
        var studyLib = _temp.Dir("学习资料");

        var registry = new Registry(Path.Combine(dataDir, "managed.json"));
        registry.Save(new Profile
        {
            Id = "lib-fin", Name = "办公票据", Path = financeLib, Standard = Standards.Combined,
            Rules = [new Rule { Name = "发票", Match = "关键词=发票" }, new Rule { Name = "合同", Match = "关键词=合同" }], Fallback = "其他",
        });
        registry.Save(new Profile
        {
            Id = "lib-study", Name = "学习资料", Path = studyLib, Standard = Standards.FileType, Fallback = "其他",
        });

        var operations = new OperationEngine(dataDir, recycleLocator: _ => recycleDir);
        using var automation = new AutomationEngine(dataDir, operations, registry, settleSeconds: 10);
        automation.SettingsStore.Save(new AutomationSettings
        {
            InboxFolder = inboxDir,
            DispatchRules =
            [
                new DispatchRule { Id = "r-fin", Name = "发票归办公库", Condition = "关键词=发票", TargetLibraryId = "lib-fin", Action = "auto", Enabled = true },
            ],
        });

        // 1. 拖到“自动分类”：命中规则的文件直接归位并记录最近使用的库
        var invoice = Put(desktop, "差旅电子发票.pdf", "inv");
        var autoRes = automation.ExecuteBallDrop([invoice], "auto");
        Assert.Equal(1, autoRes.MovedCount);
        Assert.False(autoRes.NeedsConfirm);
        Assert.NotNull(autoRes.TaskId);
        Assert.True(File.Exists(Path.Combine(financeLib, "发票", "差旅电子发票.pdf")));

        // 2. 拖到“自动分类”：没有任何规则命中时不擅自移动文件，进入建议列表并点亮橙色确认标记
        var mystery = Put(desktop, "未命名草稿_abc.bin", "bin");
        var confirmRes = automation.ExecuteBallDrop([mystery], "auto");
        Assert.Equal(0, confirmRes.MovedCount);
        Assert.Equal(1, confirmRes.SuggestedCount);
        Assert.True(confirmRes.NeedsConfirm);
        Assert.True(File.Exists(mystery));
        var pending = automation.Suggestions.ListPending("悬浮球");
        Assert.Single(pending);
        Assert.Equal(mystery, pending[0].SourcePath);

        // 3. 拖到“指定托管库”投放区：归入学习资料库并更新最近库顺序
        var notes = Put(desktop, "高等数学讲义.pdf", "math");
        var libRes = automation.ExecuteBallDrop([notes], "library", "lib-study");
        Assert.Equal(1, libRes.MovedCount);
        Assert.Equal("lib-study", automation.SettingsStore.Load().RecentLibraries(registry.Profiles, 2)[0].Id);

        // 4. 拖到“收集箱（稍后处理）”投放区：移入收集箱且可一键撤销
        var scratch = Put(desktop, "待定素材.png", "png");
        var inboxRes = automation.ExecuteBallDrop([scratch], "inbox");
        Assert.Equal(1, inboxRes.MovedCount);
        var inInbox = Path.Combine(inboxDir, "待定素材.png");
        Assert.True(File.Exists(inInbox));

        // 快捷面板最近整理列表包含刚才整理的 3 个文件
        var recent5 = automation.RecentOrganizedFiles(5);
        Assert.Equal(3, recent5.Count);
        Assert.Equal("待定素材.png", recent5[0].Name);

        // 气泡一键撤销收集箱投放，文件安全回到桌面原处
        var undoTask = operations.Find(inboxRes.TaskId!)!;
        var undo = operations.Undo(undoTask);
        Assert.Equal(1, undo.Restored);
        Assert.True(File.Exists(scratch));
        Assert.False(File.Exists(inInbox));
    }

    [Fact]
    public async Task Ball_ipc_endpoints_report_status_drop_and_toggle()
    {
        var dataDir = _temp.Dir("data");
        var recycleDir = _temp.Dir("recycle");
        var srcDir = _temp.Dir("src");
        var inboxDir = _temp.Dir("inbox");
        var sample = Put(srcDir, "稍后阅读.txt", "hello");

        var pipe = $"guixu-test-s3-{Guid.NewGuid():N}";
        var organizer = new Organizer(Path.Combine(dataDir, "history"));
        var operations = new OperationEngine(dataDir, recycleLocator: _ => recycleDir);
        var registry = new Registry(Path.Combine(dataDir, "managed.json"));
        using var automation = new AutomationEngine(dataDir, operations, registry, settleSeconds: 10);
        automation.SettingsStore.Save(new AutomationSettings { InboxFolder = inboxDir, BallEnabled = true });

        var visibleState = true;
        var server = new AgentServer(
            organizer,
            pipe,
            "2.0.0",
            0,
            operations: operations,
            registry: registry,
            automation: automation,
            onBallSettingChanged: v => visibleState = v,
            isBallVisible: () => visibleState);

        var runTask = server.RunAsync();
        try
        {
            await using var client = await AgentClient.ConnectAsync(pipe);

            var dropReply = await client.SendAsync(BallMethods.Drop,
                IpcJson.Element(new BallDropRequest { Paths = [sample], Zone = "inbox" }, IpcJson.Default.BallDropRequest));
            Assert.Null(dropReply.Error);
            var dropped = System.Text.Json.JsonSerializer.Deserialize(dropReply.Payload!.Value, IpcJson.Default.BallDropReply)!;
            Assert.Equal(1, dropped.MovedCount);
            Assert.True(File.Exists(Path.Combine(inboxDir, "稍后阅读.txt")));

            var statusReply = await client.SendAsync(BallMethods.Status);
            var status = System.Text.Json.JsonSerializer.Deserialize(statusReply.Payload!.Value, IpcJson.Default.BallStatusReply)!;
            Assert.True(status.Visible);
            Assert.Single(status.RecentFiles);

            var toggleReply = await client.SendAsync(BallMethods.Toggle);
            var toggled = System.Text.Json.JsonSerializer.Deserialize(toggleReply.Payload!.Value, IpcJson.Default.BallStatusReply)!;
            Assert.False(toggled.Visible);
            Assert.False(visibleState);

            await client.SendAsync(Methods.Shutdown);
        }
        finally
        {
            server.Stop();
            await runTask;
        }
    }
}
