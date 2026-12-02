using System.Text.Json;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>移植自 1.4.0 的 test_catalog.py 中的索引测试（22 项）。</summary>
public sealed class CatalogTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _first;
    private readonly string _second;
    private readonly List<Profile> _profiles;
    private readonly Catalog _catalog;
    private readonly HookOps _ops = new();
    private readonly Organizer _engine;

    public CatalogTests()
    {
        _first = _temp.Dir("资料甲");
        _second = _temp.Dir("资料乙");
        _profiles = [NewProfile("a", _first), NewProfile("b", _second)];
        _catalog = new Catalog(_temp.At("data", "catalog.sqlite3"));
        _catalog.SyncLibraries(_profiles);
        _engine = new Organizer(_temp.At("data", "history"), _ops);
    }

    public void Dispose() => _temp.Dispose();

    private static Profile NewProfile(string id, string root) => new()
    {
        Id = id, Name = Path.GetFileName(root), Path = root, Standard = Standards.FileType,
        Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他文件",
    };

    private string PutFile(string name = "报告.txt", string text = "hello") => Put(_first, name, text);

    private (string Path, CatalogFile Row) ScanFile(string name = "报告.txt")
    {
        var path = PutFile(name);
        _catalog.Scan();
        return (path, Find(Path.GetFileName(path)));
    }

    private CatalogFile Find(string text) => _catalog.Query(new CatalogQuery { Text = text }).Rows[0];

    private CatalogFile Only(string? libraryId = null) => _catalog.Query(new CatalogQuery { LibraryId = libraryId }).Rows[0];

    private long Total(CatalogQuery? query = null) => _catalog.Query(query).Total;

    private Library LibraryA() => _catalog.Libraries().Single(library => library.Id == "a");

    /// <summary>把同一路径换成另一个文件。</summary>
    private void Replace(string path, string content)
    {
        var replacement = Put(_temp.Root, "replacement.txt", content);
        File.Move(replacement, path, overwrite: true);
    }

    private (string Path, CatalogFile Row, TaskRecord Record) MoveTagged(bool crossVolume = false, bool apply = true)
    {
        var (path, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "重要", favorite: true);
        var preview = _catalog.AnnotatePlan(ManagedRules.ImportPlan(_profiles[1], [path]));
        _ops.ForceCopy = crossVolume;
        var record = _engine.Execute(preview);
        _ops.Reset();
        if (apply)
            _catalog.ApplyRecord(record);
        return (path, row, record);
    }

    [Fact]
    public void Registration_is_read_only_and_imports_old_profiles()
    {
        var file = PutFile();
        var registry = new Registry(_temp.At("data", "managed.json"));
        registry.Write(_profiles);
        var signature = Files.Signature(file);
        var before = Directory.GetFileSystemEntries(_first);
        _catalog.SyncLibraries(new Registry(registry.FilePath).Profiles);
        Assert.Equal(before, Directory.GetFileSystemEntries(_first));
        Assert.Equal(signature, Files.Signature(file));
        Assert.Equal(2, _catalog.Libraries().Count);
    }

    [Fact]
    public void Recursive_scan_skips_temporary_hidden_and_hidden_folders()
    {
        PutFile("子目录/有效.pdf");
        PutFile(".hidden.txt");
        PutFile(".hidden/inside.txt");
        PutFile("download.part");
        _catalog.Scan();
        Assert.Equal(["有效.pdf"], _catalog.Query().Rows.Select(row => row.Name));
    }

    [Fact]
    public void Unicode_casefold_and_literal_wildcards()
    {
        PutFile("会议报告.TXT");
        PutFile("Straße.txt");
        PutFile("100%_完成.txt");
        _catalog.Scan();
        Assert.Equal(1, Total(new CatalogQuery { Text = "STRASSE" }));
        Assert.Equal(1, Total(new CatalogQuery { Text = "会议", Extension = ".txt" }));
        Assert.Equal(1, Total(new CatalogQuery { Text = "%_" }));
        Assert.Equal(0, Total(new CatalogQuery { Text = "' OR 1=1 --" }));
    }

    [Fact]
    public void Type_date_size_sort_and_pagination_filters()
    {
        var first = PutFile("a.txt", "a");
        var second = PutFile("b.md", "bb");
        PutFile("c.txt", "ccc");
        File.SetLastWriteTimeUtc(first, DateTime.UnixEpoch.AddSeconds(1));
        _catalog.Scan();
        Assert.Equal("b.md", _catalog.Query(new CatalogQuery { Extension = "TXT,.md", MinSize = 2, MaxSize = 2 }).Rows[0].Name);
        Assert.Equal(2, Total(new CatalogQuery { Since = Files.Stat(second).MtimeNs }));
        Assert.Equal(2, _catalog.Query(new CatalogQuery { Sort = "size", Descending = true, Limit = 1, Offset = 1 }).Rows[0].Size);
        Assert.Equal(3, Total(new CatalogQuery { Sort = "DROP TABLE files" }));
    }

    [Fact]
    public void Nested_libraries_do_not_duplicate_files_in_all_view()
    {
        var child = Path.Combine(_first, "子库");
        PutFile("子库/inside.txt");
        PutFile("outside.txt");
        var nested = NewProfile("nested", child);
        nested.Name = _profiles[0].Name;
        _catalog.SyncLibraries([.. _profiles, nested]);
        _catalog.Scan();
        Assert.Equal(2, Total());
        Assert.Equal(2, Total(new CatalogQuery { LibraryId = "a" }));
        Assert.Equal(1, Total(new CatalogQuery { LibraryId = "nested" }));
    }

    [Fact]
    public void Tags_favorites_and_library_favorites_persist()
    {
        var (path, row) = ScanFile();
        var signature = Files.Signature(path);
        _catalog.SetLabels([row.Id], tags: "工作, 重要,工作,WORK,work", favorite: true);
        _catalog.FavoriteLibrary("b", true);
        var resumed = new Catalog(_catalog.DatabasePath);
        var result = resumed.Query(new CatalogQuery { Tag = "work", Favorites = true });
        Assert.Equal(1, result.Total);
        Assert.Equal(3, result.Rows[0].Tags.Count);
        Assert.Equal("b", resumed.Libraries()[0].Id);
        Assert.Equal(signature, Files.Signature(path));
        resumed.SetLabels([row.Id], tags: "", favorite: false);
        Assert.Equal(0, resumed.Query(new CatalogQuery { Favorites = true }).Total);
        Assert.Empty(resumed.Tags());
    }

    [Fact]
    public void Same_path_replacement_does_not_inherit_labels()
    {
        var (path, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "原文件", favorite: true);
        Replace(path, "replacement");
        _catalog.Scan();
        var current = Only();
        Assert.NotEqual(row.Id, current.Id);
        Assert.Empty(current.Tags);
        Assert.False(current.Favorite);
    }

    [Fact]
    public void Stale_selection_cannot_label_replacement()
    {
        var (path, row) = ScanFile();
        Replace(path, "replacement");
        Assert.Throws<GuixuException>(() => _catalog.SetLabels([row.Id], tags: "不应该写入"));
        Assert.Empty(_catalog.Tags());
    }

    [Fact]
    public void Modifying_existing_file_keeps_its_labels()
    {
        var (path, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "我的标签");
        File.WriteAllText(path, "modified contents with another length");
        _catalog.Scan();
        var current = Only();
        Assert.Equal(row.Id, current.Id);
        Assert.Equal(["我的标签"], current.Tags);
    }

    [Fact]
    public void Missing_file_hidden_by_default_and_preserves_labels()
    {
        var (path, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "保留", favorite: true);
        File.Delete(path);
        _catalog.Scan();
        Assert.Equal(0, Total());
        var missing = _catalog.Query(new CatalogQuery { IncludeMissing = true }).Rows[0];
        Assert.False(missing.Present);
        Assert.Equal(["保留"], missing.Tags);
    }

    [Fact]
    public void Offline_library_retains_index_and_reports_error()
    {
        var (_, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "离线");
        var offline = _temp.At("disconnected");
        Directory.Move(_first, offline);
        _catalog.Scan();
        Assert.Equal(1, Total());
        Assert.NotEmpty(LibraryA().Error);
        Directory.Move(offline, _first);
        _catalog.Scan();
        Assert.Equal(1, Total(new CatalogQuery { Tag = "离线" }));
        Assert.Empty(LibraryA().Error);
    }

    [Fact]
    public void Cancelled_scan_retains_existing_entries()
    {
        ScanFile();
        PutFile("new.txt");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        _catalog.Scan(stop: stop.Token);
        Assert.Equal(1, Total());
    }

    [Fact]
    public void Remove_and_readd_library_preserves_file_metadata()
    {
        var (_, row) = ScanFile();
        _catalog.SetLabels([row.Id], tags: "保留");
        _catalog.SyncLibraries([_profiles[1]]);
        Assert.Equal(0, Total());
        _catalog.SyncLibraries(_profiles);
        _catalog.Scan();
        Assert.Equal(row.Id, _catalog.Query(new CatalogQuery { Tag = "保留" }).Rows[0].Id);
    }

    [Fact]
    public void Known_move_and_undo_preserve_labels_and_scope()
    {
        var (_, row, record) = MoveTagged();
        Assert.Equal(0, Total(new CatalogQuery { LibraryId = "a" }));
        var moved = Only("b");
        Assert.Equal(row.Id, moved.Id);
        Assert.Equal(["重要"], moved.Tags);
        Assert.Equal(1, _engine.Undo(record).Restored);
        _catalog.ApplyRecord(record);
        var restored = Only("a");
        Assert.Equal(row.Id, restored.Id);
        Assert.True(restored.Favorite);
    }

    [Fact]
    public void Cross_volume_move_and_undo_preserve_labels()
    {
        var (_, row, record) = MoveTagged(crossVolume: true);
        _ops.ForceCopy = true;
        Assert.Equal(1, _engine.Undo(record).Restored);
        _catalog.ApplyRecord(record);
        var restored = Only();
        Assert.Equal(row.Id, restored.Id);
        Assert.Equal(["重要"], restored.Tags);
    }

    [Fact]
    public void Move_journal_replay_preserves_labels_after_restart()
    {
        var (_, row, _) = MoveTagged(crossVolume: true, apply: false);
        var resumed = new Catalog(_catalog.DatabasePath);
        resumed.ApplyRecord(new Organizer(_engine.HistoryDir).History()[0]);
        var current = resumed.Query().Rows[0];
        Assert.Equal(row.Id, current.Id);
        Assert.Equal(["重要"], current.Tags);
    }

    [Fact]
    public void Scan_race_at_destination_merges_metadata_without_loss()
    {
        var (_, row, record) = MoveTagged(crossVolume: true, apply: false);
        _catalog.Scan();
        var discovered = Only("b");
        Assert.NotEqual(row.Id, discovered.Id);
        _catalog.SetLabels([discovered.Id], tags: "新标签");
        _catalog.ApplyRecord(record);
        var result = Only("b");
        Assert.Equal(row.Id, result.Id);
        Assert.Equal(["新标签", "重要"], result.Tags.Order(StringComparer.Ordinal));
        Assert.True(result.Favorite);
        Assert.Equal(1, Total(new CatalogQuery { IncludeMissing = true }));
    }

    [Fact]
    public void Replaying_old_undo_does_not_label_replacement()
    {
        var (path, row, record) = MoveTagged();
        _engine.Undo(record);
        _catalog.ApplyRecord(record);
        Replace(path, "unrelated");
        _catalog.Scan();
        _catalog.ApplyRecord(record);
        var result = Only();
        Assert.NotEqual(row.Id, result.Id);
        Assert.Empty(result.Tags);
    }

    [Fact]
    public void Merged_file_ids_are_never_reused_for_another_file()
    {
        var (_, _, record) = MoveTagged(crossVolume: true, apply: false);
        _catalog.Scan();
        var temporaryId = Only("b").Id;
        _catalog.ApplyRecord(record);
        PutFile("新的文件.txt");
        _catalog.Scan();
        Assert.True(Find("新的文件").Id > temporaryId);
        Assert.Throws<GuixuException>(() => _catalog.SetLabels([temporaryId], tags: "过期选择"));
        Assert.Empty(Find("新的文件").Tags);
    }

    [Fact]
    public void Replaying_old_move_does_not_move_metadata_backwards()
    {
        var (path, _, record) = MoveTagged();
        _engine.Undo(record);
        _catalog.ApplyRecord(record);
        var old = JsonSerializer.Deserialize(JsonSerializer.Serialize(record, GuixuJson.Compact.TaskRecord), GuixuJson.Compact.TaskRecord)!;
        old.Items[0].Status = ItemStatus.Moved;
        _catalog.ApplyRecord(old);
        Assert.Equal(path, Only().Path);
    }

    [Fact]
    public void External_rename_preserves_labels_when_identity_is_available()
    {
        var (path, row) = ScanFile();
        Assert.NotEqual(0, row.Birth);
        _catalog.SetLabels([row.Id], tags: "跟随");
        File.Move(path, Path.Combine(_first, "新名字.txt"));
        _catalog.Scan();
        var result = Only();
        Assert.Equal(row.Id, result.Id);
        Assert.Equal("新名字.txt", result.Name);
        Assert.Equal(["跟随"], result.Tags);
    }

    [Fact]
    public void Tag_constraints_are_validated_before_writes()
    {
        var (_, row) = ScanFile();
        Assert.Throws<GuixuException>(() => _catalog.SetLabels([row.Id], tags: new string('x', 41)));
        Assert.Throws<GuixuException>(() => Catalog.NormalizedTags(Enumerable.Range(0, 21).Select(i => i.ToString())));
        Assert.Empty(_catalog.Tags());
    }

    /// <summary>
    /// 跨版本验证：GUIXU_LEGACY_CATALOG 指向由 1.4.0 的 Python 索引建好并打过标签的样例目录。
    /// 2.0 直接打开它的索引库，认得出同一个文件，并能继续给它打标签。未设置时直接返回。
    /// </summary>
    [Fact]
    public void Opens_catalog_written_by_1_4_0_when_sample_is_provided()
    {
        var sample = Environment.GetEnvironmentVariable("GUIXU_LEGACY_CATALOG");
        if (string.IsNullOrEmpty(sample))
            return;
        var catalog = new Catalog(Path.Combine(sample, "catalog.sqlite3"));
        var row = Assert.Single(catalog.Query(new CatalogQuery { Tag = "旧版标签" }).Rows);
        Assert.Equal("合同扫描件.pdf", row.Name);
        Assert.True(row.Favorite);
        catalog.Scan();
        var rescanned = Assert.Single(catalog.Query().Rows);
        Assert.Equal(row.Id, rescanned.Id);
        Assert.Equal(["旧版标签"], rescanned.Tags);
        catalog.SetLabels([row.Id], tags: "旧版标签,新版标签");
        Assert.Equal(2, catalog.Query().Rows[0].Tags.Count);
    }
}
