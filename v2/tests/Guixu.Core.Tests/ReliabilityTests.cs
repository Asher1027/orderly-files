using System.Text.Json.Nodes;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>移植自 1.4.0 的 test_reliability.py：只用临时文件和注入的中断。</summary>
public sealed class ReliabilityTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _source;
    private readonly HookOps _ops = new();
    private readonly Organizer _engine;

    public ReliabilityTests()
    {
        _source = _temp.Dir("source");
        _engine = new Organizer(_temp.At("history"), _ops);
    }

    public void Dispose() => _temp.Dispose();

    private OrganizePlan Files(int count = 3)
    {
        for (var i = 0; i < count; i++)
            Put(_source, $"{i}.txt", $"data-{i}");
        return InPlacePlanner.Plan(_source);
    }

    private OrganizePlan ManagedPreview()
    {
        Files(1);
        var profile = new Profile
        {
            Id = "one", Name = "资料", Path = _temp.At("library"), Standard = Standards.FileType,
            Rules = [new Rule { Name = "文档", Match = "txt" }], Fallback = "其他",
        };
        new Registry(_temp.At("managed.json")).Save(profile);
        return ManagedRules.TransferPlan(profile, folder: _source);
    }

    [Fact]
    public void Cancel_after_first_file_and_retry_only_remaining()
    {
        var control = new TaskControl();
        var record = _engine.Execute(Files(), (completed, _, _) =>
        {
            if (completed == 1)
                control.Cancel();
        }, control);
        Assert.Equal(["moved", "cancelled", "cancelled"], Statuses(record));
        Assert.Equal("cancelled", Organizer.TaskStatus(record));
        var retry = _engine.Execute(_engine.RetryPlan(record));
        Assert.Equal(record.Id, retry.RetryOf);
        Assert.All(retry.Items, item => Assert.Equal(ItemStatus.Moved, item.Status));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_source, "文档"), "*.txt").Length);
    }

    [Fact]
    public void Paused_task_preserves_remaining_then_resumes()
    {
        var control = new TaskControl();
        using var paused = new ManualResetEventSlim();
        var preview = Files();
        TaskRecord? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = _engine.Execute(preview, (completed, _, _) =>
                {
                    if (completed == 1 && !paused.IsSet)
                    {
                        control.Pause();
                        paused.Set();
                    }
                }, control);
            }
            catch (Exception exception)
            {
                error = exception;
            }
        });
        thread.Start();
        try
        {
            Assert.True(paused.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(File.Exists(Path.Combine(_source, "1.txt")));
            Assert.True(thread.IsAlive);
        }
        finally
        {
            control.Resume();
            thread.Join(TimeSpan.FromSeconds(5));
        }
        Assert.False(thread.IsAlive);
        Assert.Null(error);
        Assert.Equal(3, result!.Items.Count);
        Assert.All(result.Items, item => Assert.Equal(ItemStatus.Moved, item.Status));
    }

    [Fact]
    public void Cancel_wakes_a_paused_task()
    {
        var control = new TaskControl();
        control.Pause();
        var preview = Files();
        TaskRecord? result = null;
        var thread = new Thread(() => result = _engine.Execute(preview, control: control));
        thread.Start();
        control.Cancel();
        thread.Join(TimeSpan.FromSeconds(5));
        Assert.False(thread.IsAlive);
        Assert.All(result!.Items, item => Assert.Equal(ItemStatus.Cancelled, item.Status));
        Assert.True(File.Exists(Path.Combine(_source, "0.txt")));
    }

    [Fact]
    public void Single_file_undo_does_not_restore_other_items()
    {
        var record = _engine.Execute(Files());
        var result = _engine.Undo(record, new HashSet<int> { 1 });
        Assert.Equal(1, result.Restored);
        Assert.Empty(result.Errors);
        Assert.Equal(["moved", "undone", "moved"], Statuses(record));
        Assert.True(File.Exists(Path.Combine(_source, "1.txt")));
        Assert.False(File.Exists(Path.Combine(_source, "0.txt")));
    }

    [Fact]
    public void Protection_save_failure_prevents_restore()
    {
        var record = _engine.Execute(Files(1));
        var result = _engine.Undo(record, beforeRestore: _ => throw new IOException("cannot save exclusions"));
        Assert.Equal(0, result.Restored);
        Assert.NotEmpty(result.Errors);
        Assert.True(File.Exists(record.Items[0].Target));
        Assert.False(File.Exists(record.Items[0].Source));
    }

    [Fact]
    public void Recovery_after_native_move_before_status_save()
    {
        var preview = Files(1);
        _ops.AfterMove = (_, _) => throw new SimulatedTermination();
        Assert.Throws<SimulatedTermination>(() => _engine.Execute(preview));
        var engine = new Organizer(_engine.HistoryDir);
        var record = engine.Recover()[0];
        Assert.Equal(ItemStatus.Moved, record.Items[0].Status);
        var result = engine.Undo(record);
        Assert.Equal(1, result.Restored);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Copy_interruption_cleans_only_own_partial()
    {
        var preview = ManagedPreview();
        var unrelated = Put(Path.Combine(preview.Root, "文档"), ".guixu-unrelated.part", "keep");
        _ops.ForceCopy = true;
        _ops.Copy = (_, target, _) =>
        {
            target.Write("partial"u8);
            throw new SimulatedTermination();
        };
        Assert.Throws<SimulatedTermination>(() => _engine.Execute(preview));
        _ops.Reset();
        var partial = _engine.History()[0].Items[0].Temporary!;
        Assert.True(File.Exists(partial));
        var record = new Organizer(_engine.HistoryDir).Recover()[0];
        Assert.Equal(ItemStatus.Failed, record.Items[0].Status);
        Assert.False(File.Exists(partial));
        Assert.Equal("keep", Read(unrelated));
        Assert.True(File.Exists(preview.Rows[0].Source));
        var retry = _engine.Execute(_engine.RetryPlan(record));
        Assert.Equal(ItemStatus.Moved, retry.Items[0].Status);
    }

    [Fact]
    public void Publish_interruption_preserves_both_copies()
    {
        var preview = ManagedPreview();
        _ops.ForceCopy = true;
        _ops.AfterRename = (_, _) => throw new SimulatedTermination();
        Assert.Throws<SimulatedTermination>(() => _engine.Execute(preview));
        _ops.Reset();
        var record = _engine.Recover()[0];
        Assert.Equal(ItemStatus.NeedsAttention, record.Items[0].Status);
        Assert.Equal("data-0", Read(preview.Rows[0].Source));
        Assert.Equal("data-0", Read(preview.Rows[0].Target));
        Assert.Empty(_engine.RetryPlan(record).Rows);
    }

    [Fact]
    public void Target_collision_during_copy_never_overwrites()
    {
        var preview = ManagedPreview();
        var target = preview.Rows[0].Target;
        _ops.ForceCopy = true;
        _ops.Copy = (_, _, real) =>
        {
            real();
            File.WriteAllText(target, "precious");
        };
        var record = _engine.Execute(preview);
        Assert.Equal(ItemStatus.Failed, record.Items[0].Status);
        Assert.Equal("precious", Read(target));
        Assert.True(File.Exists(preview.Rows[0].Source));
        Assert.Empty(Partials(Path.GetDirectoryName(target)!));
    }

    // 1.4.0 的 test_source_change_during_copy 在 2.0 中拆成三项：
    // 复制期间源文件禁止写入；关闭后、发布前被改动则放弃；发布后被改动则两处都保留。

    [Fact]
    public void Source_is_write_locked_during_copy()
    {
        var preview = ManagedPreview();
        string source = preview.Rows[0].Source, target = preview.Rows[0].Target;
        _ops.ForceCopy = true;
        _ops.Copy = (_, _, real) =>
        {
            real();
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(source, "new live contents"));
        };
        var record = _engine.Execute(preview);
        Assert.Equal(ItemStatus.Moved, record.Items[0].Status);
        Assert.Equal("data-0", Read(target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void Source_change_before_publish_preserves_changed_source()
    {
        var preview = ManagedPreview();
        string source = preview.Rows[0].Source, target = preview.Rows[0].Target;
        _ops.ForceCopy = true;
        _ops.BeforeDigest = path =>
        {
            if (path.EndsWith(".part"))
                File.WriteAllText(source, "new live contents");
        };
        var record = _engine.Execute(preview);
        Assert.Equal(ItemStatus.Failed, record.Items[0].Status);
        Assert.Equal("new live contents", Read(source));
        Assert.False(File.Exists(target));
        Assert.Empty(Partials(Path.GetDirectoryName(target)!));
    }

    [Fact]
    public void Source_change_after_publish_keeps_both_for_review()
    {
        var preview = ManagedPreview();
        string source = preview.Rows[0].Source, target = preview.Rows[0].Target;
        _ops.ForceCopy = true;
        _ops.AfterRename = (_, _) => File.WriteAllText(source, "new live contents");
        var record = _engine.Execute(preview);
        Assert.Equal(ItemStatus.NeedsAttention, record.Items[0].Status);
        Assert.Equal("new live contents", Read(source));
        Assert.Equal("data-0", Read(target));
    }

    [Fact]
    public void Removing_source_failure_keeps_both_until_review()
    {
        var preview = ManagedPreview();
        string source = preview.Rows[0].Source, target = preview.Rows[0].Target;
        _ops.ForceCopy = true;
        _ops.BeforeDelete = path =>
        {
            if (Paths.Same(path, source))
                throw new UnauthorizedAccessException("locked");
        };
        var record = _engine.Execute(preview);
        _ops.Reset();
        Assert.Equal(ItemStatus.NeedsAttention, record.Items[0].Status);
        Assert.Equal(Read(source), Read(target));
        Assert.Equal(ItemStatus.NeedsAttention, _engine.Recover()[0].Items[0].Status);
        File.Delete(target);
        Assert.Equal(ItemStatus.Failed, _engine.Recover()[0].Items[0].Status);
        Assert.Equal("data-0", Read(source));
    }

    [Fact]
    public void Recovery_can_be_rechecked_after_disk_returns()
    {
        var preview = ManagedPreview();
        var record = _engine.Execute(preview);
        record.Items[0].Status = ItemStatus.Pending;
        _engine.Save(record);
        var detached = _temp.At("detached");
        Directory.Move(record.Root, detached);
        Assert.Equal(ItemStatus.NeedsAttention, _engine.Recover()[0].Items[0].Status);
        Directory.Move(detached, record.Root);
        Assert.Equal(ItemStatus.Moved, _engine.Recover()[0].Items[0].Status);
        Assert.True(File.Exists(record.Items[0].Target));
    }

    [Fact]
    public void Source_removal_interruption_recovers_as_moved()
    {
        var preview = ManagedPreview();
        var origin = preview.Rows[0].Source;
        _ops.ForceCopy = true;
        _ops.AfterDelete = path =>
        {
            if (Paths.Same(path, origin))
                throw new SimulatedTermination();
        };
        Assert.Throws<SimulatedTermination>(() => _engine.Execute(preview));
        _ops.Reset();
        var record = _engine.Recover()[0];
        Assert.Equal(ItemStatus.Moved, record.Items[0].Status);
        Assert.True(File.Exists(preview.Rows[0].Target));
    }

    [Fact]
    public void Undo_interruption_reconciles_as_restored()
    {
        var record = _engine.Execute(Files(1));
        _ops.AfterMove = (_, _) => throw new SimulatedTermination();
        Assert.Throws<SimulatedTermination>(() => _engine.Undo(record));
        _ops.Reset();
        Assert.Equal(ItemStatus.Undone, _engine.Recover()[0].Items[0].Status);
        Assert.True(File.Exists(Path.Combine(_source, "0.txt")));
    }

    [Fact]
    public void Undo_copy_interruption_keeps_archive_and_cleans_partial()
    {
        var record = _engine.Execute(Files(1));
        _ops.ForceCopy = true;
        _ops.Copy = (_, target, _) =>
        {
            target.Write("partial"u8);
            throw new SimulatedTermination();
        };
        Assert.Throws<SimulatedTermination>(() => _engine.Undo(record));
        _ops.Reset();
        var temporary = _engine.History()[0].Items[0].Temporary!;
        Assert.True(File.Exists(temporary));
        Assert.Equal(ItemStatus.Moved, _engine.Recover()[0].Items[0].Status);
        Assert.False(File.Exists(temporary));
        Assert.True(File.Exists(record.Items[0].Target));
    }

    [Fact]
    public void Queued_recovery_leaves_source_untouched()
    {
        var preview = Files(1);
        _engine.Save(new TaskRecord
        {
            Id = "interrupted", Time = "2026-10-14T00:00:00", Root = _source,
            Items = [TaskItem.FromRow(preview.Rows[0])],
        });
        Assert.Equal(ItemStatus.Cancelled, _engine.Recover()[0].Items[0].Status);
        Assert.Equal("data-0", Read(Path.Combine(_source, "0.txt")));
    }

    [Fact]
    public void Legacy_json_import_is_idempotent_and_preserves_original()
    {
        var row = Files(1).Rows[0];
        var content = new JsonObject
        {
            ["id"] = "legacy", ["time"] = "2025-01-01T00:00:00", ["root"] = _source,
            ["items"] = new JsonArray(new JsonObject
            {
                ["source"] = row.Source, ["target"] = row.Target,
                ["signature"] = new JsonArray([.. row.Signature.Select(value => (JsonNode)value)]),
                ["size"] = row.Size, ["status"] = "pending", ["error"] = "",
            }),
        }.ToJsonString();
        var legacy = Path.Combine(_engine.HistoryDir, "legacy.json");
        File.WriteAllText(legacy, content);
        var engine = new Organizer(_engine.HistoryDir);
        var loaded = engine.History()[0];
        Assert.Equal(row.Signature, loaded.Items[0].Signature);
        loaded.Items[0].Status = ItemStatus.Cancelled;
        engine.Save(loaded);
        var resumed = new Organizer(engine.HistoryDir);
        Assert.Single(resumed.History());
        Assert.Equal(ItemStatus.Cancelled, resumed.History()[0].Items[0].Status);
        Assert.Equal(content, Read(legacy));
    }

    [Fact]
    public void Signature_reader_accepts_file_ids_beyond_64_bits()
    {
        var item = System.Text.Json.JsonSerializer.Deserialize(
            """{"source":"a","target":"b","status":"moved","signature":[8,1794561084737542500,18446744073709551615,340282366920938463463374607431768211455]}""",
            GuixuJson.Compact.TaskItem)!;
        Assert.Equal([8, 1794561084737542500, -1, -1], item.Signature);
    }

    [Fact]
    public void Settings_recover_backup_and_preserve_damaged_file()
    {
        var store = new SessionState(_temp.At("pending.json"));
        store.Save(new JsonObject { ["paths"] = new JsonArray("first") });
        store.Save(new JsonObject { ["paths"] = new JsonArray("second") });
        File.WriteAllText(store.FilePath, "{broken");
        var resumed = new SessionState(store.FilePath);
        Assert.Equal("first", resumed.Load()["paths"]![0]!.GetValue<string>());
        Assert.Contains("上次有效", resumed.Warning);
        resumed.Save(new JsonObject { ["paths"] = new JsonArray("restored") });
        Assert.Equal("{broken", Read(Directory.GetFiles(_temp.Root, "*.damaged")[0]));
        Assert.Equal("first", JsonNode.Parse(Read(store.FilePath + ".bak"))!["paths"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Registry_rejects_invalid_structure_and_uses_good_backup()
    {
        var preview = ManagedPreview();
        var registry = new Registry(_temp.At("managed.json"));
        registry.Write(registry.Profiles);
        File.WriteAllText(registry.FilePath, """[{"rules":42}]""");
        var resumed = new Registry(registry.FilePath);
        Assert.Equal(preview.Root, resumed.Profiles[0].Path);
        Assert.NotEmpty(resumed.Warning);
    }

    [Fact]
    public void Skipped_details_explain_each_omission()
    {
        Put(_source, ".hidden.txt", "hidden");
        Put(_source, "download.part", "partial");
        Directory.CreateDirectory(Path.Combine(_source, "sub"));
        Put(_source, "photo.jpg", "photo");
        var preview = InPlacePlanner.Plan(_source, extensions: "txt");
        Assert.Equal(4, preview.Skipped);
        Assert.All(preview.SkippedItems, item => Assert.NotEmpty(item.Reason));
    }

    [Fact]
    public void Process_lock_rejects_second_owner_then_releases()
    {
        var path = _temp.At("lock");
        using (new ProcessLock(path))
            Assert.Throws<GuixuException>(() => new ProcessLock(path));
        using (new ProcessLock(path))
        {
        }
    }

    [Fact]
    public void Copy_reports_byte_progress_and_leaves_no_partial()
    {
        var preview = ManagedPreview();
        var events = new List<(string Label, long Completed, long Total)>();
        _ops.ForceCopy = true;
        var record = _engine.Execute(preview, phase: (label, completed, total, _) => events.Add((label, completed, total)));
        Assert.Equal(ItemStatus.Moved, record.Items[0].Status);
        Assert.Contains(events, e => e.Label == "复制" && e.Completed == e.Total);
        Assert.Contains(events, e => e.Label == "校验");
        Assert.Empty(Partials(preview.Root));
    }
}
