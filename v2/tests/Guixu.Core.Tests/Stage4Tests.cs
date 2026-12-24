using System.IO.Compression;
using System.Text.Json;
using Guixu.Ipc;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>
/// 阶段 4 增强与发布核心测试：
/// - 批量重命名（查找替换/正则、序号、日期、大小写、冲突检测、交叉互换两阶段改名与整批撤销）
/// - 重复文件精确检查（大小分组 + 头尾指纹 + SHA-256 核对、建议保留最早一份、删除进回收区）
/// - 空间分析与清理建议（目录与类别占比、大文件、超 90 天未动下载、旧安装包）
/// - 智能文件夹、常见来源预设、整理周报与配置导出导入
/// - 压缩包（只读列表不解压）、音视频、Office 快速预览识别
/// - 阶段 4 命名管道接口集成测试
/// </summary>
public sealed class Stage4Tests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Batch_rename_preview_apply_cyclic_swap_and_undo()
    {
        var dataDir = _temp.Dir("data");
        var recycleDir = _temp.Dir("recycle");
        var work = _temp.Dir("photos");
        var f1 = Put(work, "IMG_old_A.jpg", "111");
        var f2 = Put(work, "IMG_old_B.jpg", "222");
        File.SetLastWriteTime(f1, new DateTime(2026, 12, 1, 9, 0, 0));
        File.SetLastWriteTime(f2, new DateTime(2026, 12, 2, 9, 0, 0));

        // 1. 组合规则：查找替换 + 序号 + 日期 + 小写，且保留扩展名
        var preview = BatchRenamePlanner.Preview([f1, f2], new BatchRenameOptions
        {
            Find = "old",
            Replace = "trip",
            CaseMode = "lower",
            DateEnabled = true,
            DateFormat = "yyyyMMdd",
            DateSource = "modified",
            DatePosition = "prefix",
            NumberEnabled = true,
            NumberPrefix = "_",
            StartNumber = 1,
            Digits = 2,
            NumberPosition = "suffix",
        });

        Assert.Equal(2, preview.Count);
        Assert.All(preview, r => Assert.Equal("ready", r.Status));
        Assert.Equal("20261201_img_trip_a_01.jpg", preview[0].NewName);
        Assert.Equal("20261202_img_trip_b_02.jpg", preview[1].NewName);

        var ops = new OperationEngine(dataDir, recycleLocator: _ => recycleDir);
        var record = ops.BatchRename(preview);
        Assert.Equal(OpKind.BatchRename, record.Kind);
        Assert.Equal("completed", record.Status);
        Assert.True(File.Exists(Path.Combine(work, "20261201_img_trip_a_01.jpg")));
        Assert.True(File.Exists(Path.Combine(work, "20261202_img_trip_b_02.jpg")));

        // 整批撤销回到原名
        var undone = ops.Undo(record);
        Assert.Equal(2, undone.Restored);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));

        // 2. 交叉互换（a.txt <-> b.txt）与整批撤销
        var a = Put(work, "a.txt", "content-A");
        var b = Put(work, "b.txt", "content-B");
        var swapRows = new List<BatchRenameRow>
        {
            new(a, "a.txt", "b.txt", b, "ready", "", Files.Signature(a)),
            new(b, "b.txt", "a.txt", a, "ready", "", Files.Signature(b)),
        };
        var swapRecord = ops.BatchRename(swapRows);
        Assert.Equal("completed", swapRecord.Status);
        Assert.Equal("content-B", File.ReadAllText(a));
        Assert.Equal("content-A", File.ReadAllText(b));

        var swapUndo = ops.Undo(swapRecord);
        Assert.Equal(2, swapUndo.Restored);
        Assert.Equal("content-A", File.ReadAllText(a));
        Assert.Equal("content-B", File.ReadAllText(b));

        // 3. 非法名称拦截
        var bad = BatchRenamePlanner.Preview([a], new BatchRenameOptions { Find = "a", Replace = "bad:name" });
        Assert.Equal("invalid", bad[0].Status);
    }

    [Fact]
    public void Duplicate_scanner_finds_exact_matches_and_respects_different_content()
    {
        var root = _temp.Dir("dup");
        var sub = _temp.Dir("dup", "备份");
        var bigPayload = new string('A', 48 * 1024) + "MIDDLE_1" + new string('Z', 48 * 1024);
        var sameSizeDiffMiddle = new string('A', 48 * 1024) + "MIDDLE_2" + new string('Z', 48 * 1024);

        var orig = Put(root, "报告.pdf", bigPayload);
        var copy = Put(sub, "报告_副本.pdf", bigPayload);
        var diff = Put(root, "报告_改动版.pdf", sameSizeDiffMiddle);
        Put(root, "唯一.txt", "unique");

        File.SetLastWriteTime(orig, new DateTime(2026, 1, 10));
        File.SetLastWriteTime(copy, new DateTime(2026, 5, 10));

        var result = DuplicateScanner.Scan([root]);
        Assert.Equal(4, result.ScannedFiles);
        Assert.Equal(1, result.GroupCount);
        Assert.Equal(1, result.DuplicateFileCount);
        Assert.Equal(new FileInfo(orig).Length, result.ReclaimableBytes);

        var group = result.Groups[0];
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(orig, group.Files[0].Path);
        Assert.True(group.Files[0].SuggestedKeep);
        Assert.Equal(copy, group.Files[1].Path);
        Assert.False(group.Files[1].SuggestedKeep);
        Assert.DoesNotContain(group.Files, f => Paths.Same(f.Path, diff));
    }

    [Fact]
    public void Space_analyzer_reports_folders_categories_and_cleanup_candidates()
    {
        var root = _temp.Dir("disk");
        var videos = _temp.Dir("disk", "视频");
        var dl = _temp.Dir("downloads");

        var bigVid = Put(videos, "演示录像.mp4", new string('v', 2048));
        var oldInstaller = Put(dl, "setup_old.exe", new string('e', 512));
        var staleFile = Put(dl, "很久以前.pdf", new string('p', 256));
        var freshFile = Put(dl, "刚刚下载.pdf", new string('n', 128));

        var now = new DateTime(2026, 12, 24, 12, 0, 0);
        File.SetLastWriteTime(bigVid, now.AddDays(-2));
        File.SetLastWriteTime(oldInstaller, now.AddDays(-45));
        File.SetLastWriteTime(staleFile, now.AddDays(-120));
        File.SetLastWriteTime(freshFile, now.AddDays(-1));

        var res = SpaceAnalyzer.Analyze(root, dl, largeThresholdBytes: 1024, staleDownloadDays: 90, oldInstallerDays: 30, now: now);
        Assert.Equal(1, res.FileCount);
        Assert.Single(res.TopFolders);
        Assert.Equal("视频", res.TopFolders[0].Name);
        Assert.Contains(res.LargeFiles, f => Paths.Same(f.Path, bigVid));
        Assert.Contains(res.StaleDownloads, f => Paths.Same(f.Path, staleFile));
        Assert.DoesNotContain(res.StaleDownloads, f => Paths.Same(f.Path, freshFile));
        Assert.Contains(res.OldInstallers, f => Paths.Same(f.Path, oldInstaller));
    }

    [Fact]
    public void Smart_folders_weekly_report_and_config_portability_work_end_to_end()
    {
        var data1 = _temp.Dir("data1");
        var data2 = _temp.Dir("data2");
        var recycle1 = _temp.Dir("rec1");
        var libDir = _temp.Dir("文档库");
        var srcDir = _temp.Dir("来源");

        var reg1 = new Registry(Path.Combine(data1, "managed.json"));
        reg1.Save(new Profile { Id = "p-doc", Name = "文档库", Path = libDir, Standard = Standards.FileType, Fallback = "其他" });
        var fav1 = new Favorites(Path.Combine(data1, "favorites.json"));
        fav1.Pin(libDir);
        var smart1 = new SmartFolderStore(Path.Combine(data1, "smart-folders.json"));
        Assert.True(smart1.List().Count >= 2);
        smart1.Save(new SmartFolder { Id = "sf-1", Name = "重要合同", Query = "合同 .pdf" });

        var ops1 = new OperationEngine(data1, recycleLocator: _ => recycle1);
        using var auto1 = new AutomationEngine(data1, ops1, reg1, settleSeconds: 10);
        auto1.SettingsStore.Save(new AutomationSettings
        {
            DownloadWatchEnabled = true,
            SearchHotkey = "Alt+S",
            DispatchRules = [new DispatchRule { Id = "r1", Name = "合同", Condition = "关键词=合同", TargetLibraryId = "p-doc", Action = "auto" }],
        });

        // 产生一次整理操作用于周报统计
        var sample = Put(srcDir, "采购合同.pdf", "pdf");
        var dest = Path.Combine(libDir, "文档", "采购合同.pdf");
        ops1.Organize(new OrganizePlan
        {
            Root = libDir,
            Rows = [new PlanRow { Source = sample, SourceRoot = srcDir, Target = dest, Signature = Files.Signature(sample), Size = 3 }],
        }, origin: "悬浮球");

        var weekly = WeeklyReportBuilder.Build(ops1, auto1.Suggestions);
        Assert.Equal(1, weekly.OrganizedFiles);
        Assert.Contains(weekly.ByOrigin, o => o.Label == "悬浮球" && o.Count == 1);
        Assert.Contains(weekly.TopDestinations, d => d.Label == "文档" && d.Count == 1);

        // 配置导出与导入到全新数据目录（安全规则：自动监测默认停用）
        var bundleFile = _temp.At("export", "guixu-config.json");
        ConfigPortability.ExportToFile(bundleFile, reg1, auto1, fav1, smart1);
        Assert.True(File.Exists(bundleFile));

        var reg2 = new Registry(Path.Combine(data2, "managed.json"));
        var fav2 = new Favorites(Path.Combine(data2, "favorites.json"));
        var smart2 = new SmartFolderStore(Path.Combine(data2, "smart-folders.json"));
        var ops2 = new OperationEngine(data2, recycleLocator: _ => _temp.Dir("rec2"));
        using var auto2 = new AutomationEngine(data2, ops2, reg2, settleSeconds: 10);

        var summary = ConfigPortability.ImportFromFile(bundleFile, reg2, auto2, fav2, smart2);
        Assert.Equal(1, summary.Profiles);
        Assert.Equal(1, summary.DispatchRules);
        Assert.Contains(smart2.List(), s => s.Id == "sf-1" && s.Query == "合同 .pdf");
        Assert.False(auto2.SettingsStore.Load().DownloadWatchEnabled);

        // 常见来源预设至少包含 5 项且不抛异常
        var presets = SourcePresets.Detect();
        Assert.Equal(5, presets.Count);
    }

    [Fact]
    public void Preview_reads_zip_archive_without_extracting_and_identifies_media_and_office()
    {
        var dir = _temp.Dir("preview");
        var zipPath = Path.Combine(dir, "归档包.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("文档/合同.txt");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("hello contract");
            zip.CreateEntry("空目录/");
        }

        var zipPreview = FilePreview.Read(zipPath);
        Assert.Equal("archive", zipPreview.Kind);
        Assert.Equal(2, zipPreview.ArchiveTotalCount);
        Assert.NotNull(zipPreview.ArchiveEntries);
        Assert.Contains(zipPreview.ArchiveEntries!, e => e.Path == "文档/合同.txt" && !e.IsDirectory);
        // 确认未向磁盘解压任何内部目录
        Assert.False(Directory.Exists(Path.Combine(dir, "文档")));

        Assert.Equal("audio", FilePreview.Read(Put(dir, "录音.mp3", "id3")).Kind);
        Assert.Equal("video", FilePreview.Read(Put(dir, "演示.mp4", "mp4")).Kind);
        Assert.Equal("office", FilePreview.Read(Put(dir, "计划.docx", "pk")).Kind);
        Assert.Equal("office", FilePreview.Read(Put(dir, "预算.xlsx", "pk")).Kind);
        Assert.Equal("office", FilePreview.Read(Put(dir, "汇报.pptx", "pk")).Kind);
    }

    [Fact]
    public async Task Stage4_ipc_tools_and_smart_folders_work_over_pipe()
    {
        var dataDir = _temp.Dir("ipc-data");
        var recycleDir = _temp.Dir("ipc-rec");
        var work = _temp.Dir("ipc-work");
        var f1 = Put(work, "Demo_1.txt", "same-body");
        var f2 = Put(work, "Demo_2.txt", "same-body");

        var pipe = $"guixu-test-s4-{Guid.NewGuid():N}";
        var organizer = new Organizer(Path.Combine(dataDir, "history"));
        var ops = new OperationEngine(dataDir, recycleLocator: _ => recycleDir);
        var favs = new Favorites(Path.Combine(dataDir, "favorites.json"));
        var reg = new Registry(Path.Combine(dataDir, "managed.json"));
        var smart = new SmartFolderStore(Path.Combine(dataDir, "smart-folders.json"));
        using var auto = new AutomationEngine(dataDir, ops, reg, settleSeconds: 10);

        var server = new AgentServer(organizer, pipe, "2.0.0", 0, operations: ops, favorites: favs, registry: reg, automation: auto, smartFolders: smart);
        var run = server.RunAsync();
        try
        {
            await using var client = await AgentClient.ConnectAsync(pipe);

            // 智能文件夹增删查
            var saveSf = await client.SendAsync(SmartMethods.Save,
                IpcJson.Element(new SmartFolderDto { Name = "文本", Query = ".txt" }, IpcJson.Default.SmartFolderDto));
            var sfList = JsonSerializer.Deserialize(saveSf.Payload!.Value, IpcJson.Default.SmartFoldersReply)!;
            Assert.Contains(sfList.Items, s => s.Name == "文本");

            // 批量重命名预览 + 执行
            var brPrev = await client.SendAsync(ToolMethods.BatchRenamePreview,
                IpcJson.Element(new BatchRenamePreviewRequest { Paths = [f1, f2], Find = "Demo", Replace = "Note" }, IpcJson.Default.BatchRenamePreviewRequest));
            var rows = JsonSerializer.Deserialize(brPrev.Payload!.Value, IpcJson.Default.BatchRenamePreviewReply)!.Rows;
            Assert.Equal("Note_1.txt", rows[0].NewName);

            var brApply = await client.SendAsync(ToolMethods.BatchRenameApply,
                IpcJson.Element(new BatchRenameApplyRequest { Rows = rows }, IpcJson.Default.BatchRenameApplyRequest));
            Assert.Null(brApply.Error);
            Assert.True(File.Exists(Path.Combine(work, "Note_1.txt")));

            // 精确查重
            var dupResp = await client.SendAsync(ToolMethods.Duplicates,
                IpcJson.Element(new DuplicateScanRequest { Roots = [work] }, IpcJson.Default.DuplicateScanRequest));
            var dup = JsonSerializer.Deserialize(dupResp.Payload!.Value, IpcJson.Default.DuplicateScanReply)!;
            Assert.Equal(1, dup.GroupCount);

            // 空间分析
            var spaceResp = await client.SendAsync(ToolMethods.Space,
                IpcJson.Element(new SpaceAnalyzeRequest { Folder = work, LargeThresholdMB = 1 }, IpcJson.Default.SpaceAnalyzeRequest));
            var space = JsonSerializer.Deserialize(spaceResp.Payload!.Value, IpcJson.Default.SpaceAnalyzeReply)!;
            Assert.Equal(2, space.FileCount);

            await client.SendAsync(Methods.Shutdown);
        }
        finally
        {
            server.Stop();
            await run;
        }
    }
}
