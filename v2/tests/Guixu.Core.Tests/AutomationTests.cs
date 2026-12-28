using System.Text.Json;
using Guixu.Ipc;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>
/// 阶段 2 核心能力测试：八类条件匹配与下载来源（Zone.Identifier）、分流规则与试运行、
/// 下载监测（建议/自动、4 秒稳定、占用推迟、安装包延迟、撤销后自动加入排除清单）、
/// 文件夹托管三档、建议中心重启持久化与习惯规则生成、单文件撤销。
/// </summary>
public sealed class AutomationTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Rule_matcher_supports_all_eight_conditions_and_zone_identifier()
    {
        var dir = _temp.Dir("samples");
        var pdf = Put(dir, "2026_采购合同_终稿.pdf", new string('x', 4096));
        ZoneIdentifier.Write(pdf, "https://github.com/Asher1027/orderly-files/releases/contract.pdf");
        var oldTime = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(pdf, oldTime);

        var origin = ZoneIdentifier.Read(pdf);
        Assert.NotNull(origin);
        Assert.Equal("github.com", origin!.Domain);

        var now = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        Assert.True(RuleMatcher.Matches(pdf, "关键词=合同;扩展名=pdf;类型=文档;月份=2026-09;大小=>2KB;来源=github.com;存放=>30天;正则=^2026_.*终稿", now));
        Assert.False(RuleMatcher.Matches(pdf, "大小=>1MB", now));
        Assert.False(RuleMatcher.Matches(pdf, "来源=gitlab.com", now));
        Assert.False(RuleMatcher.Matches(pdf, "存放=<7天", now));
        Assert.True(RuleMatcher.MatchSize(5 * 1024 * 1024, "1MB..10MB"));
        Assert.Throws<GuixuException>(() => RuleMatcher.Parse("未知条件=abc"));
    }

    [Fact]
    public void Dry_run_simulation_shows_destinations_without_moving_files()
    {
        var dl = _temp.Dir("下载");
        var workLib = _temp.Dir("工作资料");
        var invoice = Put(dl, "增值税发票.pdf", "pdf");
        var installer = Put(dl, "setup.exe", "exe");
        var unknown = Put(dl, "random.dat", "dat");

        var registry = new Registry(_temp.At("data", "managed.json"));
        var saved = registry.Save(new Profile
        {
            Id = "work", Name = "工作资料", Path = workLib, Standard = Standards.Combined,
            Rules = [new Rule { Name = "发票", Match = "关键词=发票;扩展名=pdf" }], Fallback = "其他",
        });
        var settings = new AutomationSettings
        {
            DownloadMode = "auto",
            DispatchRules =
            [
                new DispatchRule { Id = "r1", Name = "安装包延迟", Condition = "扩展名=exe", TargetLibraryId = DispatchRule.InPlaceTarget, Action = "delay", DelayMinutes = 30 },
                new DispatchRule { Id = "r2", Name = "财务票据", Condition = "关键词=发票", TargetLibraryId = saved.Id, Action = "auto" },
            ],
        };

        var sim = DispatchPlanner.Simulate(dl, settings, registry.Profiles);
        Assert.Equal(3, sim.Count);
        Assert.Contains(sim, r => r.Source == invoice && r.Action == "auto" && r.TargetLabel == "工作资料 › 发票");
        Assert.Contains(sim, r => r.Source == installer && r.Action == "delay" && r.DelayMinutes == 30);
        Assert.Contains(sim, r => r.Source == unknown && r.Action == "stay");
        // 原文件全部未动。
        Assert.True(File.Exists(invoice) && File.Exists(installer) && File.Exists(unknown));
    }

    [Fact]
    public void Suggestions_persist_across_restart_and_undo_excludes_from_rewatch()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var dl = _temp.Dir("下载");
        var workLib = _temp.Dir("工作资料");

        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var registry = new Registry(Path.Combine(data, "managed.json"));
        var profile = registry.Save(new Profile
        {
            Id = "work", Name = "工作资料", Path = workLib, Standard = Standards.Keyword,
            Rules = [new Rule { Name = "合同", Match = "合同" }], Fallback = "其他",
        });
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 4.0, clock: () => now);
        auto.SettingsStore.Save(new AutomationSettings
        {
            DownloadWatchEnabled = true,
            DownloadFolder = dl,
            DownloadMode = "suggest",
            DispatchRules = [new DispatchRule { Id = "d1", Name = "合同进工作库", Condition = "关键词=合同", TargetLibraryId = profile.Id, Action = "auto" }],
        });

        var file = Put(dl, "年度采购合同.pdf", "content");
        // 第 0 秒首次看到，未满 4 秒稳定期不生成建议。
        auto.Tick();
        Assert.Equal(0, auto.Suggestions.PendingCount());

        // 推进 5 秒：文件已稳定，进入建议中心。
        now = now.AddSeconds(5);
        auto.Tick();
        Assert.Equal(1, auto.Suggestions.PendingCount());

        // 模拟重启：新建一个 SuggestionStore 读取同一个数据库，建议仍在。
        var reopened = new SuggestionStore(Path.Combine(data, "suggestions.sqlite3"));
        var pending = Assert.Single(reopened.ListPending());
        Assert.Equal("下载监测", pending.Origin);
        Assert.Equal("工作资料 › 合同", pending.TargetLabel);

        // 接受建议：文件移入 工作资料\合同，操作记录来源为“建议中心”。
        var record = auto.Suggestions.Accept([pending.Id], ops, registry.Profiles);
        Assert.Equal("建议中心", record.Origin);
        var movedPath = Path.Combine(workLib, "合同", "年度采购合同.pdf");
        Assert.True(File.Exists(movedPath));
        Assert.Equal(0, auto.Suggestions.PendingCount());

        // 用户按 Ctrl+Z 撤销：文件回到下载文件夹，并且自动加入排除清单，后续扫描不再重复触发。
        ops.Undo(record);
        Assert.True(File.Exists(file));
        now = now.AddSeconds(10);
        auto.Tick();
        now = now.AddSeconds(10);
        auto.Tick();
        Assert.Equal(0, auto.Suggestions.PendingCount());
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Locked_files_and_delayed_installers_wait_until_ready_and_folder_hosting_works()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var dl = _temp.Dir("下载");
        var hostedDir = _temp.Dir("图片库");
        var now = DateTimeOffset.UtcNow;

        var registry = new Registry(Path.Combine(data, "managed.json"));
        registry.Save(new Profile
        {
            Id = "pics", Name = "图片库", Path = hostedDir, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他", Hosting = "auto",
        });
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        TaskRecord? autoBatch = null;
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 2.0, clock: () => now);
        auto.OnAutoOrganized = (rec, _) => autoBatch = rec;
        auto.SettingsStore.Save(new AutomationSettings
        {
            DownloadWatchEnabled = true,
            DownloadFolder = dl,
            DownloadMode = "auto",
            DispatchRules =
            [
                new DispatchRule { Id = "d1", Name = "安装包延迟", Condition = "扩展名=exe", TargetLibraryId = DispatchRule.InPlaceTarget, Action = "delay", DelayMinutes = 30 },
                new DispatchRule { Id = "d2", Name = "文档直接归位", Condition = "扩展名=txt", TargetLibraryId = DispatchRule.InPlaceTarget, Action = "auto" },
            ],
        });

        var doc = Put(dl, "readme.txt", "hello");
        var exe = Put(dl, "installer.exe", "binary");
        File.SetLastWriteTimeUtc(exe, now.UtcDateTime);
        var pic = Put(hostedDir, "photo.png", "png");

        // 锁住 readme.txt：模拟浏览器正在占用。
        using (var lockStream = new FileStream(doc, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            auto.Tick();
            now = now.AddSeconds(3);
            auto.Tick();
            // readme.txt 因被占用未移动；installer.exe 处于 30 分钟延迟等待中；hostedDir 里的 photo.png 已自动归入 图片库\图片！
            Assert.True(File.Exists(doc));
            Assert.True(File.Exists(exe));
            Assert.Single(auto.DelayedFiles());
            Assert.True(File.Exists(Path.Combine(hostedDir, "图片", "photo.png")));
        }

        // 释放文件锁后再检查：readme.txt 立即归入 下载\文档；installer.exe 仍未满 30 分钟。
        now = now.AddSeconds(3);
        auto.Tick();
        Assert.True(File.Exists(Path.Combine(dl, "文档", "readme.txt")));
        Assert.NotNull(autoBatch);
        Assert.True(File.Exists(exe));

        // 推进 31 分钟：installer.exe 延迟到期，自动归入 下载\安装程序。
        now = now.AddMinutes(31);
        auto.Tick();
        Assert.True(File.Exists(Path.Combine(dl, "安装程序", "installer.exe")));
        Assert.Empty(auto.DelayedFiles());
    }

    [Fact]
    public void Single_item_undo_and_habit_rule_generation_work_through_ipc()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var dl = _temp.Dir("下载");
        var workLib = _temp.Dir("工作资料");
        var a = Put(dl, "报销发票_01.pdf", "1");
        var b = Put(dl, "报销发票_02.pdf", "2");
        var c = Put(dl, "报销发票_03.pdf", "3");

        var registry = new Registry(Path.Combine(data, "managed.json"));
        var lib = registry.Save(new Profile
        {
            Id = "work", Name = "工作资料", Path = workLib, Standard = Standards.Keyword,
            Rules = [new Rule { Name = "发票", Match = "发票" }], Fallback = "其他",
        });
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);
        long id = 0;

        T Call<T>(string method, JsonElement? payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        {
            var reply = server.Handle(IpcMessage.Request(++id, method, payload));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(info)!;
        }

        // 整理 3 张发票到工作资料库。
        var preview = Call(OrganizeMethods.Preview, IpcJson.Element(new OrganizePreviewRequest { Kind = "library", ProfileId = lib.Id, Paths = [a, b, c] }, IpcJson.Default.OrganizePreviewRequest), IpcJson.Default.OrganizePreviewReply);
        var applied = Call(OrganizeMethods.Apply, IpcJson.Element(new OrganizeApplyRequest { Root = preview.Root, Rows = preview.Rows, Origin = "手动整理" }, IpcJson.Default.OrganizeApplyRequest), IpcJson.Default.OpReply);
        Assert.Equal(3, applied.Items.Count);

        // 只撤销第 0 项，其余两项保留在目标库！
        var singleUndo = Call(OpMethods.Undo, IpcJson.Element(new OpRequest { TaskId = applied.TaskId, ItemIndex = 0 }, IpcJson.Default.OpRequest), IpcJson.Default.OpReply);
        Assert.Contains("已撤销 1 项", singleUndo.Message);
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(b));

        // 累计 3 次把“报销发票”归入 工作资料 › 发票：建议中心浮现习惯提示，可一键生成分流规则。
        var suggestions = Call(SuggestionMethods.List, null, IpcJson.Default.SuggestionsReply);
        Assert.NotNull(suggestions.Habit);
        Assert.Equal(3, suggestions.Habit!.Count);

        Call(SuggestionMethods.CreateRule, IpcJson.Element(new SuggestionActionRequest { PatternKey = suggestions.Habit.PatternKey }, IpcJson.Default.SuggestionActionRequest), IpcJson.Default.SuggestionsReply);
        var status = Call(AutomationMethods.Status, null, IpcJson.Default.AutomationStatusReply);
        Assert.Contains(status.Settings.DispatchRules, r => r.TargetLibraryId == lib.Id && r.Action == "auto");
    }

    [Fact]
    public void Multi_watched_folders_auto_dispatch_to_multiple_target_folders_with_flat_and_undo()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var monA = _temp.Dir("监控_桌面");
        var monB = _temp.Dir("监控_微信");
        var targetCatchAll = _temp.Dir("目标_其他");
        var targetPics = _temp.Dir("目标_图片");
        var targetBills = _temp.Dir("目标_票据");

        var oldFile = Put(monA, "历史旧图.png", "old");
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        var registry = new Registry(Path.Combine(data, "managed.json"));
        // 故意先把兜底“*”放在前面，验证具体条件目标文件夹依然优先命中。
        var catchAll = registry.Save(new Profile
        {
            Id = "t-other", Name = "其他归档", Path = targetCatchAll, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他", Accept = "*", Flat = true,
        });
        var pics = registry.Save(new Profile
        {
            Id = "t-pics", Name = "图片收藏", Path = targetPics, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他", Accept = "类型=图片", Flat = true,
        });
        var bills = registry.Save(new Profile
        {
            Id = "t-bills", Name = "票据合同", Path = targetBills, Standard = Standards.Keyword,
            Rules = [new Rule { Name = "发票", Match = "发票,收据" }], Fallback = "其他", Accept = "关键词=发票,收据", Flat = false,
        });

        // Flat=true 的目标文件夹不应被预建空子目录。
        Assert.Empty(Directory.GetDirectories(targetPics));
        Assert.Empty(Directory.GetDirectories(targetCatchAll));

        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 2.0, clock: () => now);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);
        long id = 0;

        T Call<T>(string method, JsonElement? payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        {
            var reply = server.Handle(IpcMessage.Request(++id, method, payload));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(info)!;
        }

        // 添加两个监控文件夹：默认 @dispatch + auto + NewOnly=true
        var st1 = Call(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto { Source = monA, NewOnly = true }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);
        var st2 = Call(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto { Source = monB, NewOnly = true }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);
        Assert.Equal(2, st2.Watches.Count);
        Assert.All(st2.Watches, w =>
        {
            Assert.Equal(DispatchRule.AutoDispatchTarget, w.ProfileId);
            Assert.Equal("auto", w.Mode);
        });
        var watchAId = st1.Watches.Single(w => Paths.Same(w.Source, monA)).Id;

        // 两个监控目录分别落入新文件
        var newImg = Put(monA, "截图_01.png", "img");
        var newInv = Put(monB, "差旅发票.pdf", "inv");
        var newMisc = Put(monB, "备注.txt", "txt");

        auto.Tick();
        now = now.AddSeconds(3);
        auto.Tick();

        // 新文件自动归入各自目标文件夹；旧文件按 NewOnly=true 留在原处。
        Assert.True(File.Exists(oldFile));
        var movedImg = Path.Combine(targetPics, "截图_01.png");
        var movedInv = Path.Combine(targetBills, "发票", "差旅发票.pdf");
        var movedMisc = Path.Combine(targetCatchAll, "备注.txt");
        Assert.True(File.Exists(movedImg));
        Assert.True(File.Exists(movedInv));
        Assert.True(File.Exists(movedMisc));
        Assert.False(File.Exists(newImg));
        Assert.False(File.Exists(newInv));
        Assert.False(File.Exists(newMisc));

        // 撤销刚移走的图片后回到 monA 且不会被再次移走
        var latestPicTask = ops.History().First(t => t.Items.Any(i => Paths.Same(i.Target, movedImg)));
        ops.Undo(latestPicTask);
        Assert.True(File.Exists(newImg));
        now = now.AddSeconds(5);
        auto.Tick();
        now = now.AddSeconds(5);
        auto.Tick();
        Assert.True(File.Exists(newImg));

        // 一键整理现有文件：把 monA 中原本保留的“历史旧图.png”和撤销回来的图片立即整理进图片收藏
        var orgReply = Call(AutomationMethods.OrganizeWatch, IpcJson.Element(new PathRequest { Path = watchAId }, IpcJson.Default.PathRequest), IpcJson.Default.OpReply);
        Assert.True(orgReply.Undoable);
        Assert.True(File.Exists(Path.Combine(targetPics, "历史旧图.png")));
        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public void SuggestionStore_observe_habit_extracts_keywords_and_tolerates_numeric_names()
    {
        var libDir = _temp.Dir("工作资料");
        var profiles = new List<Profile> { new() { Id = "lib-1", Name = "工作资料", Path = libDir } };
        var store = new SuggestionStore(_temp.At("suggestions.sqlite3"));

        store.ObserveHabit(_temp.At("20260901_报销发票_01.pdf"), Path.Combine(libDir, "发票", "a.pdf"), profiles);
        store.ObserveHabit(_temp.At("20260902-报销发票(2).pdf"), Path.Combine(libDir, "发票", "b.pdf"), profiles);
        store.ObserveHabit(_temp.At("20260903 报销发票 03.pdf"), Path.Combine(libDir, "发票", "c.pdf"), profiles);
        store.ObserveHabit(_temp.At("20260904_001.pdf"), Path.Combine(libDir, "发票", "d.pdf"), profiles);

        var habit = store.TopHabit();
        Assert.NotNull(habit);
        Assert.Equal("报销发票", habit!.Keyword);
        Assert.Equal(3, habit.Count);
    }
}
