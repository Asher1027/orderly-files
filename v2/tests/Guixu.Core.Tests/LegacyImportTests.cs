using System.Security.Cryptography;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>从 1.4.0 的数据目录导入：复制、核对、不覆盖、不碰原数据。</summary>
public sealed class LegacyImportTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _legacy;
    private readonly string _target;
    private readonly string _library;
    private readonly string _inbox;

    public LegacyImportTests()
    {
        _legacy = _temp.Dir("GuiyiOrganizer");
        _target = _temp.At("Guixu2");
        _library = _temp.Dir("资料库");
        _inbox = _temp.Dir("下载");
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>按 1.4.0 的目录布局造一份数据。2.0 沿用它的文件格式，所以直接用 2.0 的类来写。</summary>
    private (TaskRecord Record, string Tagged) MakeLegacyData()
    {
        var profile = new Profile
        {
            Id = "one", Name = "资料库", Path = _library, Standard = Standards.FileType,
            Rules = [new Rule { Name = "文档", Match = "pdf,txt" }], Fallback = "其他",
        };
        new Registry(Path.Combine(_legacy, "managed.json")).Save(profile);
        new WatchStore(Path.Combine(_legacy, "watchers.json")).SaveWatches(
        [
            new WatchConfig { Id = "w1", Source = _inbox, ProfileId = "one", Enabled = true, Mode = "auto" },
            new WatchConfig { Id = "w2", Source = _temp.Dir("桌面"), ProfileId = "one", Enabled = false },
        ]);
        var moved = Put(_inbox, "合同.pdf", "contract");
        var record = new Organizer(Path.Combine(_legacy, "history")).Execute(ManagedRules.TransferPlan(profile, files: [moved]));
        var tagged = Put(Path.Combine(_library, "文档"), "笔记.txt", "notes");
        var catalog = new Catalog(Path.Combine(_legacy, "catalog.sqlite3"));
        catalog.SyncLibraries([profile]);
        catalog.Scan();
        catalog.SetLabels([catalog.Query(new CatalogQuery { Text = "笔记" }).Rows[0].Id], tags: "重要", favorite: true);
        File.WriteAllText(Path.Combine(_legacy, "app.lock"), "0");
        return (record, tagged);
    }

    private static Dictionary<string, string> Snapshot(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(folder, path),
            path => $"{File.GetLastWriteTimeUtc(path).Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}");

    [Fact]
    public void Imports_settings_history_and_labels_without_touching_the_source()
    {
        var (record, tagged) = MakeLegacyData();
        var before = Snapshot(_legacy);
        Assert.True(LegacyImport.LooksLikeLegacyData(_legacy));
        Assert.Null(LegacyImport.Previous(_target));

        var report = LegacyImport.Run(_legacy, _target);

        Assert.Equal(before, Snapshot(_legacy));
        Assert.Equal((1, 2, 1, 2, 1), (report.Profiles, report.Watches, report.Tasks, report.CatalogFiles, report.Tags));
        Assert.Empty(report.Skipped);
        Assert.Contains(report.Notes, note => note.Contains("已全部停用"));

        // 托管库原样过来。
        var profile = Assert.Single(new Registry(Path.Combine(_target, "managed.json")).Profiles);
        Assert.Equal((_library, "资料库"), (profile.Path, profile.Name));
        // 监测来源都在，但一个都没有开启。
        var watches = new WatchStore(Path.Combine(_target, "watchers.json")).LoadWatches();
        Assert.Equal(["w1", "w2"], watches.Select(watch => watch.Id));
        Assert.All(watches, watch => Assert.False(watch.Enabled));
        Assert.Equal("auto", watches[0].Mode);
        // 1.4.0 做的移动可以在 2.0 的数据目录里撤销。
        var engine = new Organizer(Path.Combine(_target, "history"));
        var imported = Assert.Single(engine.History());
        Assert.Equal(record.Id, imported.Id);
        Assert.Equal(1, engine.Undo(imported).Restored);
        Assert.Equal("contract", Read(Path.Combine(_inbox, "合同.pdf")));
        // 标签和收藏跟着索引过来，并且认得出还是那个文件。
        var catalog = new Catalog(Path.Combine(_target, "catalog.sqlite3"));
        var row = Assert.Single(catalog.Query(new CatalogQuery { Tag = "重要", Favorites = true }).Rows);
        Assert.Equal(tagged, row.Path);
        catalog.SetLabels([row.Id], tags: "重要,已导入");
        // 撤销只写在 2.0 这边：1.4.0 的记录里那次移动仍是“已移动”。
        Assert.Equal(before, Snapshot(_legacy));

        var marker = LegacyImport.Previous(_target)!;
        Assert.Equal((_legacy, 1), (marker.Source, marker.Tasks));
        Assert.Empty(Directory.GetDirectories(_target, ".import-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Second_import_never_overwrites_what_2_0_already_has()
    {
        MakeLegacyData();
        LegacyImport.Run(_legacy, _target);
        var catalog = new Catalog(Path.Combine(_target, "catalog.sqlite3"));
        catalog.SetLabels([catalog.Query().Rows[0].Id], tags: "只在新版里");
        var kept = Snapshot(_target).Where(pair => !pair.Key.EndsWith(LegacyImport.MarkerName)).ToDictionary();

        var again = LegacyImport.Run(_legacy, _target);

        Assert.Equal((0, 0, 0, 0), (again.Profiles, again.Watches, again.Tasks, again.CatalogFiles));
        Assert.Equal(4, again.Skipped.Count);
        Assert.Equal(kept, Snapshot(_target).Where(pair => !pair.Key.EndsWith(LegacyImport.MarkerName)).ToDictionary());
        Assert.Contains("只在新版里", new Catalog(Path.Combine(_target, "catalog.sqlite3")).Tags());
    }

    [Fact]
    public void Partial_and_damaged_legacy_data_is_reported_not_guessed()
    {
        // 只有托管设置，而且主文件已损坏、备份可用。
        var registry = new Registry(Path.Combine(_legacy, "managed.json"));
        var profile = new Profile { Id = "one", Name = "资料库", Path = _library, Standard = Standards.FileType, Rules = [], Fallback = "其他" };
        registry.Save(profile);
        registry.Write(registry.Profiles);
        File.WriteAllText(Path.Combine(_legacy, "managed.json"), "{broken");
        File.WriteAllText(Path.Combine(_legacy, "watchers.json"), "not json");
        Directory.Delete(_library, recursive: true);

        var report = LegacyImport.Run(_legacy, _target);

        Assert.Equal((1, 0, 0, 0), (report.Profiles, report.Watches, report.Tasks, report.CatalogFiles));
        Assert.Contains(report.Notes, note => note.Contains("上次有效"));
        Assert.Contains(report.Notes, note => note.Contains("当前不存在"));
        Assert.Contains(report.Skipped, line => line.StartsWith("监测设置"));
        Assert.False(File.Exists(Path.Combine(_target, "watchers.json")));
        Assert.Equal("{broken", Read(Path.Combine(_legacy, "managed.json")));
    }

    [Fact]
    public void Refuses_wrong_folders_and_a_running_1_4_0()
    {
        Assert.Throws<GuixuException>(() => LegacyImport.Run(_temp.Dir("空文件夹"), _target));
        MakeLegacyData();
        Assert.Throws<GuixuException>(() => LegacyImport.Run(_legacy, _legacy));
        Assert.Throws<GuixuException>(() => LegacyImport.Run(_legacy, Path.Combine(_legacy, "v2")));
        // 1.4.0 运行时锁着 app.lock 的第一个字节。
        using (var held = new FileStream(Path.Combine(_legacy, "app.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            held.Lock(0, 1);
            var refused = Assert.Throws<GuixuException>(() => LegacyImport.Run(_legacy, _target));
            Assert.Contains("正在运行", refused.Message);
            Assert.False(Directory.Exists(_target));
        }
        Assert.Equal(1, LegacyImport.Run(_legacy, _target).Profiles);
    }

    /// <summary>
    /// 跨版本验证：GUIXU_LEGACY_DATA 指向由 1.4.0 的 Python 代码写出的完整数据目录
    /// （托管库、监测来源、一次整理、一个打了标签的文件）。未设置时直接返回。
    /// </summary>
    [Fact]
    public void Imports_a_data_folder_written_by_1_4_0_when_sample_is_provided()
    {
        var sample = Environment.GetEnvironmentVariable("GUIXU_LEGACY_DATA");
        if (string.IsNullOrEmpty(sample))
            return;
        var source = Path.Combine(sample, "GuiyiOrganizer");
        var before = Snapshot(source);
        var report = LegacyImport.Run(source, _target);
        Assert.Equal(before, Snapshot(source));
        Assert.Empty(report.Skipped);
        Assert.Equal((1, 1, 1, 1), (report.Profiles, report.Watches, report.Tasks, report.Tags));
        var engine = new Organizer(Path.Combine(_target, "history"));
        Assert.Empty(engine.Recover());
        var result = engine.Undo(engine.History()[0]);
        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Restored);
        var catalog = new Catalog(Path.Combine(_target, "catalog.sqlite3"));
        Assert.Equal("笔记.txt", Assert.Single(catalog.Query(new CatalogQuery { Tag = "旧版标签" }).Rows).Name);
    }
}
