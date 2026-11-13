using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>移植自 1.4.0 的 test_managed.py 和 test_schemes.py。</summary>
public sealed class ManagedTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _source;
    private readonly string _library;
    private readonly Registry _registry;
    private readonly HookOps _ops = new();
    private readonly Organizer _engine;
    private readonly Profile _profile;

    public ManagedTests()
    {
        _source = _temp.Dir("inbox");
        _library = _temp.At("library");
        _registry = new Registry(_temp.At("settings.json"));
        _engine = new Organizer(_temp.At("history"), _ops);
        _profile = new Profile
        {
            Id = "one", Name = "资料", Path = _library, Standard = Standards.FileType,
            Rules = [new Rule { Name = "阅读", Match = "pdf,txt" }, new Rule { Name = "照片", Match = ".jpg,png" }],
            Fallback = "待分类",
        };
        _registry.Save(_profile);
    }

    public void Dispose() => _temp.Dispose();

    private Profile With(Action<Profile> change)
    {
        var copy = _profile.Clone();
        change(copy);
        return copy;
    }

    [Fact]
    public void Create_custom_structure_and_persist_multiple()
    {
        Assert.Equal(["待分类", "照片", "阅读"], Directory.GetDirectories(_library).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        _registry.Save(With(p => { p.Id = "two"; p.Path = _temp.At("second"); }));
        Assert.Equal(2, new Registry(_registry.FilePath).Profiles.Count);
        _registry.Remove("one");
        Assert.True(Directory.Exists(_library));
        Assert.Single(_registry.Profiles);
    }

    [Fact]
    public void Folder_migration_and_persistent_undo()
    {
        string a = Put(_source, "报告.pdf"), b = Put(_source, "image.PNG"), c = Put(_source, "unknown.xyz");
        var preview = ManagedRules.TransferPlan(_profile, folder: _source);
        Assert.Equal(3, preview.Rows.Count);
        Assert.True(File.Exists(a));
        var record = _engine.Execute(preview);
        Assert.All(record.Items, item => Assert.Equal(ItemStatus.Moved, item.Status));
        Assert.True(File.Exists(Path.Combine(_library, "照片", "image.PNG")));
        Assert.True(File.Exists(Path.Combine(_library, "待分类", "unknown.xyz")));
        var result = _engine.Undo(_engine.History()[0]);
        Assert.Equal(3, result.Restored);
        Assert.Empty(result.Errors);
        Assert.All(new[] { a, b, c }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Single_files_from_multiple_roots_and_dedup()
    {
        var a = Put(_source, "a.txt");
        var b = Put(_temp.Dir("other"), "b.pdf", "test");
        var preview = ManagedRules.TransferPlan(_profile, files: [a, b, a]);
        Assert.Equal(2, preview.Rows.Count);
        Assert.Equal(2, _engine.Undo(_engine.Execute(preview)).Restored);
    }

    [Fact]
    public void Recursive_collision_and_filter()
    {
        Put(_source, "one/a.pdf", "one");
        Put(_source, "two/a.pdf", "two");
        Put(_source, "pic.png");
        Assert.Single(ManagedRules.TransferPlan(_profile, folder: _source).Rows);
        var recursive = ManagedRules.TransferPlan(_profile, folder: _source, recursive: true, extensions: "pdf");
        Assert.Equal(["a (2).pdf", "a.pdf"], recursive.Rows.Select(row => Path.GetFileName(row.Target)).Order(StringComparer.Ordinal));
        Assert.Equal(2, _engine.Undo(_engine.Execute(recursive)).Restored);
        Assert.Equal("one", Read(Path.Combine(_source, "one", "a.pdf")));
        Assert.Equal("two", Read(Path.Combine(_source, "two", "a.pdf")));
    }

    [Fact]
    public void Keywords_priority_and_fallback()
    {
        var profile = With(p =>
        {
            p.Standard = Standards.Keyword;
            p.Rules = [new Rule { Name = "合同", Match = "合同" }, new Rule { Name = "其他合同", Match = "合同,协议" }];
        });
        string a = Put(_source, "合同2026.pdf"), b = Put(_source, "notes.txt");
        var preview = ManagedRules.TransferPlan(profile, files: [a, b]);
        var byName = preview.Rows.ToDictionary(row => Path.GetFileName(row.Source), row => ParentName(row.Target));
        Assert.Equal("合同", byName["合同2026.pdf"]);
        Assert.Equal("待分类", byName["notes.txt"]);
    }

    [Fact]
    public void Date_rules_use_user_names()
    {
        var a = Put(_source, "a.txt");
        File.SetLastWriteTime(a, new DateTime(2025, 4, 15));
        var profile = With(p =>
        {
            p.Standard = Standards.Month;
            p.Rules = [new Rule { Name = "春季", Match = "2025-03,2025-04" }];
        });
        Assert.Equal("春季", ParentName(ManagedRules.TransferPlan(profile, files: [a]).Rows[0].Target));
    }

    [Fact]
    public void Reject_overlap_and_invalid_names()
    {
        foreach (var folder in new[] { _library, _temp.Root, Path.Combine(_library, "阅读") })
            Assert.Throws<GuixuException>(() => ManagedRules.TransferPlan(_profile, folder: folder));
        foreach (var name in new[] { "../outside", "a/b", "CON", "a.", "a:b" })
            Assert.Throws<GuixuException>(() => ManagedRules.SafeName(name));
        var invalid = With(p => p.Rules = [new Rule { Name = "../escape", Match = "txt" }]);
        Assert.Throws<GuixuException>(() => _registry.Save(invalid));
    }

    [Fact]
    public void Copy_fallback_verifies_and_undoes_different_identity()
    {
        var a = Put(_source, "cross.txt", "across volumes");
        var preview = ManagedRules.TransferPlan(_profile, files: [a]);
        _ops.ForceCopy = true;
        var record = _engine.Execute(preview);
        var item = record.Items[0];
        Assert.Equal(ItemStatus.Moved, item.Status);
        Assert.NotNull(item.Digest);
        Assert.NotEqual(item.Signature[3], item.TargetSignature![3]);
        Assert.Equal(1, _engine.Undo(record).Restored);
        Assert.Equal("across volumes", Read(a));
    }

    [Fact]
    public void Same_volume_move_does_not_read_content()
    {
        var a = Put(_source, "same.txt", "same volume");
        var events = new List<string>();
        var record = _engine.Execute(ManagedRules.TransferPlan(_profile, files: [a]), phase: (label, _, _, _) => events.Add(label));
        var item = record.Items[0];
        Assert.Equal(ItemStatus.Moved, item.Status);
        Assert.Null(item.Digest);
        Assert.Empty(events);
        Assert.Equal(item.Signature, item.TargetSignature);
        Assert.Equal(1, _engine.Undo(record).Restored);
    }

    /// <summary>
    /// 不注入任何东西的真实跨卷移动：临时目录与测试程序所在目录不在同一个盘时才有意义，否则直接返回。
    /// </summary>
    [Fact]
    public void Real_cross_volume_move_and_undo()
    {
        var elsewhere = Path.Combine(AppContext.BaseDirectory, "cross-volume-" + Guid.NewGuid().ToString("N"));
        if (string.Equals(Path.GetPathRoot(elsewhere), Path.GetPathRoot(_temp.Root), StringComparison.OrdinalIgnoreCase))
            return;
        Directory.CreateDirectory(elsewhere);
        try
        {
            var library = Paths.Resolve(Path.Combine(elsewhere, "library"));
            var profile = With(p => { p.Id = "far"; p.Path = library; });
            new Registry(_temp.At("far.json")).Save(profile);
            var a = Put(_source, "far.txt", "to another drive");
            var engine = new Organizer(_temp.At("history-far"));
            var events = new List<string>();
            var record = engine.Execute(ManagedRules.TransferPlan(profile, files: [a]), phase: (label, _, _, _) => events.Add(label));
            var item = record.Items[0];
            Assert.Equal(ItemStatus.Moved, item.Status);
            Assert.False(File.Exists(a));
            Assert.Equal("to another drive", Read(Path.Combine(library, "阅读", "far.txt")));
            Assert.NotNull(item.Digest);
            Assert.Contains("复制", events);
            Assert.Contains("校验", events);
            Assert.NotEqual(item.Signature[2], item.TargetSignature![2]);
            Assert.Empty(Partials(library));
            var result = engine.Undo(record);
            Assert.Equal(1, result.Restored);
            Assert.Empty(result.Errors);
            Assert.Equal("to another drive", Read(a));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public void Copy_failure_preserves_source_and_existing_target()
    {
        var a = Put(_source, "a.txt", "original");
        var existing = Put(_temp.Root, "existing.txt", "existing");
        var collision = Assert.ThrowsAny<IOException>(() => _ops.CopyMove(a, existing, null));
        Assert.True(Errors.IsExists(collision));
        Assert.Equal("original", Read(a));
        Assert.Equal("existing", Read(existing));
        var partial = _temp.At("partial.txt");
        _ops.Copy = (_, _, _) => throw new IOException("disk full");
        Assert.ThrowsAny<IOException>(() => _ops.CopyMove(a, partial, null));
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(partial));
        Assert.Empty(Partials(_temp.Root));
    }

    [Fact]
    public void Cross_volume_interruption_recovery()
    {
        var a = Put(_source, "a.txt");
        _ops.ForceCopy = true;
        var record = _engine.Execute(ManagedRules.TransferPlan(_profile, files: [a]));
        _ops.Reset();
        var item = record.Items[0];
        item.Status = ItemStatus.Pending;
        item.TargetSignature = null;
        var result = _engine.Undo(record);
        Assert.Equal(1, result.Restored);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Already_classified_file_is_skipped()
    {
        var path = Put(Path.Combine(_library, "阅读"), "a.txt", "data");
        Assert.Empty(ManagedRules.TransferPlan(_profile, files: [path]).Rows);
    }

    [Fact]
    public void Duplicate_profile_and_case_insensitive_names_rejected()
    {
        Assert.Throws<GuixuException>(() => _registry.Save(With(p => p.Id = "two")));
        Assert.Throws<GuixuException>(() => _registry.Save(With(p =>
            p.Rules = [new Rule { Name = "PDF", Match = "pdf" }, new Rule { Name = "pdf", Match = "txt" }])));
    }

    [Fact]
    public void Mixed_batch_drop_collision_dedup_and_undo()
    {
        var a = Put(_source, "拖入 目录/a.txt", "one");
        var b = Put(_source, "另一个目录/a.txt", "two");
        var c = Put(_source, "单独 文件.pdf", "three");
        var preview = ManagedRules.ImportPlan(_profile, [Path.GetDirectoryName(a)!, Path.GetDirectoryName(b)!, c, a], recursive: true);
        Assert.Equal(3, preview.Rows.Count);
        Assert.Equal(3, preview.Rows.Select(row => row.Target.ToLowerInvariant()).Distinct().Count());
        var record = _engine.Execute(preview);
        Assert.All(record.Items, item => Assert.Equal(ItemStatus.Moved, item.Status));
        Assert.Equal(3, _engine.Undo(record).Restored);
        Assert.Equal("one", Read(a));
        Assert.Equal("two", Read(b));
    }

    [Fact]
    public void Invalid_drop_is_read_only()
    {
        var a = Put(_source, "a.txt");
        Assert.Throws<GuixuException>(() => ManagedRules.ImportPlan(_profile, [a, _temp.At("missing")]));
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(Path.Combine(_library, "阅读", "a.txt")));
    }

    [Fact]
    public void Combinations_hierarchy_collision_and_undo()
    {
        var origin = _temp.Dir("来源", "子目录");
        var destination = _temp.At("托管");
        var source = Put(origin, "合同.pdf", "source");
        var existing = Put(Path.Combine(destination, "合同", "子目录"), "合同.pdf", "existing");
        var other = Put(origin, "合同.txt", "other");
        var profile = new Profile
        {
            Id = "1", Name = "托管", Path = destination, Standard = Standards.Combined,
            Rules = [ManagedRules.Templates["办公票据"][0].Clone()], Fallback = "其他",
        };
        ManagedRules.CheckProfile(profile);
        var preview = ManagedRules.ImportPlan(profile, [_temp.At("来源")], recursive: true, preserveTree: true);
        var rows = preview.Rows.ToDictionary(row => Path.GetFileName(row.Source));
        Assert.Equal(Path.Combine(destination, "合同", "子目录", "合同 (2).pdf"), rows["合同.pdf"].Target);
        Assert.Contains("关键词=合同", rows["合同.pdf"].Reason);
        Assert.Equal("重名，已编号", rows["合同.pdf"].Conflict);
        Assert.Equal(Path.Combine(destination, "其他", "子目录"), Path.GetDirectoryName(rows["合同.txt"].Target));
        var engine = new Organizer(_temp.At("history-schemes"));
        var result = engine.Execute(preview);
        Assert.Equal("existing", Read(existing));
        Assert.True(File.Exists(rows["合同.pdf"].Target));
        engine.Undo(result);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(other));
        Assert.Equal("existing", Read(existing));
    }

    [Fact]
    public void Invalid_combination_is_rejected()
    {
        var profile = new Profile
        {
            Standard = Standards.Combined, Rules = [new Rule { Name = "文档", Match = "关键词=合同;错误=pdf" }], Fallback = "其他",
        };
        Assert.Throws<GuixuException>(() => ManagedRules.CheckProfile(profile));
    }
}
