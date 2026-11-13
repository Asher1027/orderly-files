using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>移植自 1.4.0 的 test_core.py。</summary>
public sealed class OrganizerTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _root;
    private readonly Organizer _engine;

    public OrganizerTests()
    {
        _root = _temp.Dir("files");
        _engine = new Organizer(_temp.At("history"));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Preview_is_read_only_and_skips_directories_and_temp()
    {
        Put(_root, "报告.pdf");
        Put(_root, "sub/keep.txt");
        Put(_root, "download.crdownload");
        var plan = InPlacePlanner.Plan(_root);
        Assert.Single(plan.Rows);
        Assert.True(File.Exists(Path.Combine(_root, "报告.pdf")));
        Assert.False(Directory.Exists(Path.Combine(_root, "文档")));
    }

    [Fact]
    public void Duplicate_move_and_undo_after_restart()
    {
        Put(_root, "报告.pdf", "new");
        Put(_root, "文档/报告.pdf", "old");
        _engine.Execute(InPlacePlanner.Plan(_root));
        Assert.Equal("new", Read(Path.Combine(_root, "文档", "报告 (2).pdf")));
        Assert.Equal("old", Read(Path.Combine(_root, "文档", "报告.pdf")));
        var engine = new Organizer(_engine.HistoryDir);
        var result = engine.Undo(engine.History()[0]);
        Assert.Equal(1, result.Restored);
        Assert.Empty(result.Errors);
        Assert.Equal("new", Read(Path.Combine(_root, "报告.pdf")));
    }

    [Fact]
    public void New_collision_after_preview_never_overwrites()
    {
        var source = Put(_root, "a.txt");
        var preview = InPlacePlanner.Plan(_root);
        Put(_root, "文档/a.txt", "precious");
        var record = _engine.Execute(preview);
        Assert.Equal(ItemStatus.Failed, record.Items[0].Status);
        Assert.True(File.Exists(source));
        Assert.Equal("precious", Read(Path.Combine(_root, "文档", "a.txt")));
    }

    [Fact]
    public void Changed_source_is_skipped()
    {
        var source = Put(_root, "a.txt");
        var preview = InPlacePlanner.Plan(_root);
        File.WriteAllText(source, "changed after preview");
        Assert.Equal(ItemStatus.Failed, _engine.Execute(preview).Items[0].Status);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void Undo_preserves_new_original_and_changed_destination()
    {
        Put(_root, "a.txt");
        var record = _engine.Execute(InPlacePlanner.Plan(_root));
        Put(_root, "a.txt", "new original");
        var result = _engine.Undo(record);
        Assert.Equal(0, result.Restored);
        Assert.NotEmpty(result.Errors);
        File.Delete(Path.Combine(_root, "a.txt"));
        Put(_root, "文档/a.txt", "modified destination");
        Assert.Equal(0, _engine.Undo(record).Restored);
        Assert.Equal("modified destination", Read(Path.Combine(_root, "文档", "a.txt")));
    }

    [Fact]
    public void Filter_and_month()
    {
        Put(_root, "a.JPG");
        Put(_root, "b.txt");
        var preview = InPlacePlanner.Plan(_root, "type_date", ".jpg");
        Assert.Single(preview.Rows);
        Assert.Equal("图片", ParentName(Path.GetDirectoryName(preview.Rows[0].Target)!));
    }

    [Fact]
    public void Interrupted_move_can_be_recovered()
    {
        Put(_root, "a.txt");
        var record = _engine.Execute(InPlacePlanner.Plan(_root));
        record.Items[0].Status = ItemStatus.Pending;
        _engine.Save(record);
        var result = _engine.Undo(_engine.History()[0]);
        Assert.Equal(1, result.Restored);
        Assert.Empty(result.Errors);
    }

    /// <summary>
    /// 跨版本验证：GUIXU_LEGACY_SAMPLE 指向一个由 1.4.0 的 Python 引擎整理过的目录（含 history 和 files）。
    /// 2.0 引擎读取它的日志并撤销。未设置该环境变量时直接返回。
    /// </summary>
    [Fact]
    public void Undoes_moves_made_by_1_4_0_when_sample_is_provided()
    {
        var sample = Environment.GetEnvironmentVariable("GUIXU_LEGACY_SAMPLE");
        if (string.IsNullOrEmpty(sample))
            return;
        var engine = new Organizer(Path.Combine(sample, "history"));
        Assert.Empty(engine.Store.Warnings);
        Assert.Empty(engine.Recover());
        var record = Assert.Single(engine.History());
        Assert.Equal(3, record.Items.Count);
        Assert.All(record.Items, item =>
        {
            Assert.Equal(ItemStatus.Moved, item.Status);
            Assert.Equal(item.TargetSignature, Files.Signature(item.Target));
        });
        var result = engine.Undo(record);
        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Restored);
        Assert.Equal("pdf body", Read(Path.Combine(sample, "files", "报告.pdf")));
        Assert.Equal("undone", new Organizer(engine.HistoryDir).History()[0].Status);
    }

    [Fact]
    public void Move_reports_per_file_progress()
    {
        Put(_root, "a.txt");
        Put(_root, "b.txt");
        var events = new List<(int Completed, int Total)>();
        var record = _engine.Execute(InPlacePlanner.Plan(_root), (completed, total, _) => events.Add((completed, total)));
        Assert.Equal(2, record.Items.Count);
        Assert.Equal((0, 2), events[0]);
        Assert.Equal((2, 2), events[^1]);
    }
}
