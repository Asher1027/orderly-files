using System.Security.AccessControl;
using System.Security.Principal;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>统一操作引擎：新建、重命名、移动、复制、删除到回收区、恢复、彻底删除，以及它们的撤销和中断核对。</summary>
public sealed class OperationEngineTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _work;
    private readonly string _recycle;
    private readonly HookOps _ops = new();
    private readonly OperationEngine _engine;

    public OperationEngineTests()
    {
        _work = _temp.Dir("工作区");
        _recycle = _temp.At("回收区");
        _engine = new OperationEngine(_temp.At("data"), _ops, _ => _recycle);
    }

    public void Dispose() => _temp.Dispose();

    private string At(params string[] parts) => Path.Combine([_work, .. parts]);

    private static void Ok(TaskRecord record, string status = "completed") => Assert.Equal(status, record.Status);

    private static string[] Tree(string folder) =>
        [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path) + (File.Exists(path) ? "=" + File.ReadAllText(path) : "/"))
            .Order(StringComparer.Ordinal)];

    // ── 新建 ─────────────────────────────────────────────────

    [Fact]
    public void New_folder_numbers_duplicates_and_undo_removes_only_empty_folders()
    {
        var first = _engine.NewFolder(_work);
        var second = _engine.NewFolder(_work);
        Ok(first);
        Assert.Equal(At("新建文件夹"), first.Items[0].Target);
        Assert.Equal(At("新建文件夹 (2)"), second.Items[0].Target);
        Assert.True(Directory.Exists(At("新建文件夹 (2)")));

        Assert.Equal(1, _engine.Undo(second).Restored);
        Assert.False(Directory.Exists(At("新建文件夹 (2)")));
        Put(At("新建文件夹"), "里面的文件.txt");
        var kept = _engine.Undo(first);
        Assert.Equal(0, kept.Restored);
        Assert.Contains("已有内容", kept.Errors[0]);
        Assert.True(File.Exists(At("新建文件夹", "里面的文件.txt")));
    }

    [Fact]
    public void New_file_uses_template_when_present_and_undo_keeps_edited_files()
    {
        Put(_engine.TemplatesFolder, "模板.docx", "docx template body");
        var docx = _engine.NewFile(_work, "报告.docx");
        var text = _engine.NewFile(_work, "笔记.txt");
        Assert.Equal("docx template body", Read(At("报告.docx")));
        Assert.Equal(0, new FileInfo(At("笔记.txt")).Length);
        Assert.Empty(Partials(_work));

        File.WriteAllText(At("笔记.txt"), "已经写了内容");
        Assert.Contains("已被修改", _engine.Undo(text).Errors[0]);
        Assert.True(File.Exists(At("笔记.txt")));
        Assert.Equal(1, _engine.Undo(docx).Restored);
        Assert.False(File.Exists(At("报告.docx")));
    }

    [Fact]
    public void Names_follow_windows_rules()
    {
        foreach (var bad in new[] { "", "  ", "a/b", "a:b", "x?", "名称.", "名称 ", "CON", "con.txt", "LPT1", "..", new string('a', 256) })
            Assert.Throws<GuixuException>(() => Names.Check(bad));
        foreach (var good in new[] { "报告.pdf", ".gitignore", "a b", "CONSOLE.txt", "第 3 版（终稿）" })
            Assert.Equal(good, Names.Check(good));
        Assert.Throws<GuixuException>(() => _engine.NewFolder(_work, "a|b"));
        Assert.Empty(Directory.GetFileSystemEntries(_work));
    }

    // ── 重命名 ───────────────────────────────────────────────

    [Fact]
    public void Rename_file_and_folder_then_undo()
    {
        var file = Put(_work, "草稿.txt", "draft");
        var folder = _temp.Dir("工作区", "旧名字");
        Put(folder, "里面.txt", "inside");
        var renamedFile = _engine.Rename(file, "终稿.txt");
        var renamedFolder = _engine.Rename(folder, "新名字");
        Ok(renamedFile);
        Ok(renamedFolder);
        Assert.Equal("draft", Read(At("终稿.txt")));
        Assert.Equal("inside", Read(At("新名字", "里面.txt")));

        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.True(Directory.Exists(folder));
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.Equal("draft", Read(file));
        Assert.Throws<GuixuException>(() => _engine.UndoLatest());
    }

    [Fact]
    public void Rename_never_overwrites_and_allows_case_only_change()
    {
        var file = Put(_work, "a.txt", "a");
        Put(_work, "b.txt", "precious");
        Assert.Throws<GuixuException>(() => _engine.Rename(file, "b.txt"));
        Assert.Equal("precious", Read(At("b.txt")));
        Assert.Equal("skipped", _engine.Rename(file, "a.txt").Status);

        var record = _engine.Rename(file, "A.txt");
        Ok(record);
        Assert.Equal(["A.txt", "b.txt"], Directory.GetFiles(_work).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(1, _engine.Undo(record).Restored);
        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(_work).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // ── 移动 ─────────────────────────────────────────────────

    [Fact]
    public void Move_files_and_folders_keeps_both_on_collision_and_undo_restores()
    {
        var target = _temp.Dir("工作区", "目标");
        var a = Put(_work, "合同.pdf", "new");
        Put(target, "合同.pdf", "old");
        var folder = _temp.Dir("工作区", "资料");
        Put(folder, "子目录/说明.txt", "readme");
        var record = _engine.Move([a, folder, a], target);
        Ok(record);
        Assert.Equal(2, record.Items.Count);
        Assert.Equal("old", Read(Path.Combine(target, "合同.pdf")));
        Assert.Equal("new", Read(Path.Combine(target, "合同 (2).pdf")));
        Assert.Equal("readme", Read(Path.Combine(target, "资料", "子目录", "说明.txt")));
        Assert.Equal("重名，已编号", record.Items[0].Conflict);

        var undo = _engine.Undo(record);
        Assert.Equal((2, 0), (undo.Restored, undo.Errors.Count));
        Assert.Equal("new", Read(a));
        Assert.Equal("readme", Read(Path.Combine(folder, "子目录", "说明.txt")));
        Assert.Equal("old", Read(Path.Combine(target, "合同.pdf")));
        Assert.Equal("undone", record.Status);
    }

    [Fact]
    public void Move_skips_what_cannot_or_need_not_move()
    {
        var target = _temp.Dir("工作区", "目标");
        var folder = _temp.Dir("工作区", "外层");
        var inner = _temp.Dir("工作区", "外层", "内层");
        var here = Put(target, "已在这里.txt");
        var clash = Put(_work, "同名.txt", "mine");
        Put(target, "同名.txt", "theirs");
        var record = _engine.Move([folder, At("不存在.txt")], inner, Collision.Skip);
        Assert.Equal("skipped", record.Status);
        Assert.Contains("自己里面", record.Items[0].Error);
        Assert.Contains("不存在", record.Items[1].Error);
        Assert.True(Directory.Exists(inner));
        var second = _engine.Move([here, clash], target, Collision.Skip);
        Assert.Contains("已经在这个文件夹里", second.Items[0].Error);
        Assert.Contains("同名项", second.Items[1].Error);
        Assert.Equal("theirs", Read(Path.Combine(target, "同名.txt")));
        Assert.Equal("mine", Read(clash));
    }

    [Fact]
    public void Undo_move_keeps_changed_files_and_occupied_origins()
    {
        var target = _temp.Dir("工作区", "目标");
        var a = Put(_work, "a.txt", "a");
        var b = Put(_work, "b.txt", "b");
        var record = _engine.Move([a, b], target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "edited after move");
        Put(_work, "b.txt", "new file in the old place");
        var undo = _engine.Undo(record);
        Assert.Equal(0, undo.Restored);
        Assert.Equal(2, undo.Errors.Count);
        Assert.Equal("edited after move", Read(Path.Combine(target, "a.txt")));
        Assert.Equal("new file in the old place", Read(b));
        Assert.Equal("b", Read(Path.Combine(target, "b.txt")));
    }

    [Fact]
    public void Cross_volume_folder_move_copies_verifies_then_removes_source()
    {
        var target = _temp.Dir("另一个盘");
        var folder = _temp.Dir("工作区", "项目");
        Put(folder, "方案.pptx", "slides");
        Put(folder, "数据/表.xlsx", "sheet");
        _temp.Dir("工作区", "项目", "空目录");
        var before = Tree(folder);
        var events = new List<string>();
        _ops.ForceCrossVolume = true;
        var record = _engine.Move([folder], target, phase: (label, _, _, _) => events.Add(label));
        Ok(record);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(before, Tree(Path.Combine(target, "项目")));
        Assert.Contains("复制", events);
        Assert.Contains("校验", events);
        Assert.Empty(Partials(target));
        Assert.Empty(Directory.GetDirectories(target, ".guixu-*"));

        // 跨盘撤销同样先复制核对再删除。
        Assert.Equal(1, _engine.Undo(record).Restored);
        Assert.Equal(before, Tree(folder));
        Assert.False(Directory.Exists(Path.Combine(target, "项目")));
    }

    [Fact]
    public void Cross_volume_folder_copy_failure_leaves_source_and_no_partial()
    {
        var target = _temp.Dir("另一个盘");
        var folder = _temp.Dir("工作区", "项目");
        Put(folder, "1.txt", "one");
        Put(folder, "2.txt", "two");
        var copied = 0;
        _ops.ForceCrossVolume = true;
        _ops.Copy = (_, _, real) =>
        {
            if (++copied == 2)
                throw new IOException("disk full");
            real();
        };
        var record = _engine.Move([folder], target);
        Assert.Equal("failed", record.Status);
        Assert.Equal(["1.txt=one", "2.txt=two"], Tree(folder));
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public void Interrupted_cross_volume_folder_move_keeps_both_for_review()
    {
        var target = _temp.Dir("另一个盘");
        var folder = _temp.Dir("工作区", "项目");
        Put(folder, "1.txt", "one");
        _ops.ForceCrossVolume = true;
        _ops.BeforeDeleteTree = path =>
        {
            if (Paths.Same(path, folder))
                throw new SimulatedTermination();
        };
        Assert.Throws<SimulatedTermination>(() => _engine.Move([folder], target));
        _ops.Reset();
        var recovered = new OperationEngine(_temp.At("data"), _ops, _ => _recycle).Recover();
        var item = Assert.Single(recovered).Items[0];
        Assert.Equal(ItemStatus.NeedsAttention, item.Status);
        Assert.Equal(["1.txt=one"], Tree(folder));
        Assert.Equal(["1.txt=one"], Tree(Path.Combine(target, "项目")));
    }

    [Fact]
    public void Interrupted_same_volume_move_recovers_as_done_and_can_be_undone()
    {
        var target = _temp.Dir("工作区", "目标");
        var a = Put(_work, "a.txt", "a");
        _ops.AfterMove = (_, _) => throw new SimulatedTermination();
        Assert.Throws<SimulatedTermination>(() => _engine.Move([a], target));
        _ops.Reset();
        var engine = new OperationEngine(_temp.At("data"), _ops, _ => _recycle);
        var record = Assert.Single(engine.Recover());
        Assert.Equal(OpStatus.Done, record.Items[0].Status);
        Assert.Equal(1, engine.Undo(record).Restored);
        Assert.Equal("a", Read(a));
    }

    [Fact]
    public void Cancelled_batch_moves_only_the_first_file()
    {
        var target = _temp.Dir("工作区", "目标");
        var files = Enumerable.Range(1, 3).Select(i => Put(_work, $"{i}.txt", $"{i}")).ToList();
        var control = new TaskControl();
        var record = _engine.Move(files, target, progress: (done, _, _) =>
        {
            if (done == 1)
                control.Cancel();
        }, control: control);
        Assert.Equal([OpStatus.Done, ItemStatus.Cancelled, ItemStatus.Cancelled], record.Items.Select(item => item.Status));
        Assert.Equal("partial", record.Status);
        Assert.True(File.Exists(files[1]));
    }

    // ── 复制 ─────────────────────────────────────────────────

    [Fact]
    public void Copy_into_same_folder_keeps_both_and_undo_moves_copy_to_recycle()
    {
        var a = Put(_work, "预算.xlsx", "numbers");
        var folder = _temp.Dir("工作区", "素材");
        Put(folder, "图.png", "png");
        var record = _engine.Copy([a, folder], _work);
        Ok(record);
        Assert.Equal("numbers", Read(At("预算 (2).xlsx")));
        Assert.Equal("png", Read(At("素材 (2)", "图.png")));
        Assert.Equal("numbers", Read(a));
        Assert.Empty(Partials(_work));

        Assert.Equal(2, _engine.Undo(record).Restored);
        Assert.False(File.Exists(At("预算 (2).xlsx")));
        Assert.False(Directory.Exists(At("素材 (2)")));
        Assert.Equal(2, _engine.Recycle.List().Count);
        Assert.Equal("numbers", Read(a));
    }

    [Fact]
    public void Copy_failure_leaves_no_partial_and_undo_keeps_edited_copy()
    {
        var a = Put(_work, "a.txt", "aaa");
        var target = _temp.Dir("目标");
        _ops.Copy = (_, target2, _) =>
        {
            target2.Write("par"u8);
            throw new IOException("disk full");
        };
        Assert.Equal("failed", _engine.Copy([a], target).Status);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        _ops.Reset();

        var record = _engine.Copy([a], target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "edited copy");
        Assert.Contains("副本已被修改", _engine.Undo(record).Errors[0]);
        Assert.Equal("edited copy", Read(Path.Combine(target, "a.txt")));
    }

    // ── 删除、回收区、恢复 ───────────────────────────────────

    [Fact]
    public void Delete_moves_into_recycle_and_undo_restores_with_numbering_if_occupied()
    {
        var a = Put(_work, "旧合同.docx", "contract");
        var folder = _temp.Dir("工作区", "临时导出");
        Put(folder, "x.csv", "1,2");
        var record = _engine.Delete([a, folder]);
        Ok(record);
        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(folder));
        var entries = _engine.Recycle.List();
        Assert.Equal(2, entries.Count);
        var doc = entries.Single(entry => entry.Name == "旧合同.docx");
        Assert.Equal(a, doc.OriginalPath);
        Assert.Equal(8, doc.Size);
        Assert.True(File.Exists(doc.StoredPath));
        Assert.Equal(record.Id, doc.TaskId);
        Assert.Single(_engine.Recycle.List("临时"));

        Put(_work, "旧合同.docx", "someone made a new one");
        var undo = _engine.Undo(record);
        Assert.Equal(2, undo.Restored);
        Assert.Equal("contract", Read(At("旧合同 (2).docx")));
        Assert.Equal("someone made a new one", Read(a));
        Assert.Equal("1,2", Read(Path.Combine(folder, "x.csv")));
        Assert.Empty(_engine.Recycle.List());
        Assert.Empty(Directory.GetDirectories(_recycle));
    }

    [Fact]
    public void Restore_from_recycle_recreates_missing_folders_and_can_be_undone()
    {
        var nested = Put(_work, "甲/乙/报告.pdf", "pdf");
        _engine.Delete([nested]);
        Directory.Delete(At("甲"), recursive: true);
        var id = _engine.Recycle.List()[0].Id;
        var restore = _engine.Restore([id, "no-such-id"]);
        Assert.Equal("completed", restore.Status);
        Assert.Equal("pdf", Read(nested));
        Assert.Contains("已经没有", restore.Items[1].Error);

        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.False(File.Exists(nested));
        Assert.Single(_engine.Recycle.List());
    }

    [Fact]
    public void Purge_is_permanent_and_cannot_be_undone()
    {
        var a = Put(_work, "a.txt");
        var folder = _temp.Dir("工作区", "整个文件夹");
        var readOnly = Put(folder, "只读.txt");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var record = _engine.Purge([a, folder]);
        Ok(record);
        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(folder));
        Assert.Contains("无法撤销", _engine.Undo(record).Errors[0]);
        Assert.Throws<GuixuException>(() => _engine.UndoLatest());

        var b = Put(_work, "b.txt");
        var delete = _engine.Delete([b]);
        Assert.True(_engine.CanUndo(delete));
        var id = _engine.Recycle.List()[0].Id;
        var stored = _engine.Recycle.List()[0].StoredPath;
        Ok(_engine.PurgeRecycled([id]));
        Assert.False(File.Exists(stored));
        Assert.Empty(_engine.Recycle.List());
        // 删除记录里那一项已无从恢复：Ctrl+Z 跳过它；直接撤销会说明原因而不是出错。
        Assert.False(_engine.CanUndo(delete));
        Assert.Throws<GuixuException>(() => _engine.UndoLatest());
        Assert.Contains("已经没有", _engine.Undo(delete).Errors[0]);
    }

    [Fact]
    public void Records_whose_results_are_gone_are_not_offered_for_undo()
    {
        var created = _engine.NewFile(_work, "新建文本文档.txt");
        var file = created.Items[0].Target;
        Assert.True(_engine.CanUndo(created));
        var rename = _engine.Rename(file, "说明.txt");
        // 新建的文件已经改名：那条“新建”不再显示撤销，Ctrl+Z 先撤销重命名。
        Assert.False(_engine.CanUndo(created));
        Assert.True(_engine.CanUndo(rename));
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.True(File.Exists(file));
        // 改回原名后，新建又可以撤销了。
        Assert.True(_engine.CanUndo(created));
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Undo_steps_back_through_delete_restore_and_rename()
    {
        var a = Put(_work, "a.txt", "a");
        _engine.Rename(a, "b.txt");
        var b = At("b.txt");
        var delete = _engine.Delete([b]);
        _engine.Restore([_engine.Recycle.List()[0].Id]);
        Assert.Equal("a", Read(b));
        // 已经从回收区恢复，这条删除不再显示“撤销”。
        Assert.False(_engine.CanUndo(delete));

        // Ctrl+Z 依次撤销：恢复（放回回收区原来的条目）→ 删除 → 重命名。
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.False(File.Exists(b));
        Assert.Single(_engine.Recycle.List());
        Assert.True(_engine.CanUndo(delete));
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.Equal("a", Read(b));
        Assert.Empty(_engine.Recycle.List());
        Assert.Equal(1, _engine.UndoLatest().Restored);
        Assert.Equal("a", Read(a));
        Assert.Throws<GuixuException>(() => _engine.UndoLatest());
    }

    [Fact]
    public void Interrupted_delete_keeps_recycle_list_consistent()
    {
        var a = Put(_work, "a.txt", "a");
        _ops.AfterMove = (_, _) => throw new SimulatedTermination();
        Assert.Throws<SimulatedTermination>(() => _engine.Delete([a]));
        _ops.Reset();
        var engine = new OperationEngine(_temp.At("data"), _ops, _ => _recycle);
        Assert.Equal(OpStatus.Done, Assert.Single(engine.Recover()).Items[0].Status);
        var entry = Assert.Single(engine.Recycle.List());
        Assert.Equal(a, entry.OriginalPath);
        Assert.Equal(1, engine.UndoLatest().Restored);
        Assert.Equal("a", Read(a));
    }

    [Fact]
    public void Recycle_folder_is_private_to_the_current_user()
    {
        var a = Put(_work, "私人.txt");
        _engine.Delete([a]);
        var security = new DirectoryInfo(_recycle).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var who = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference.Value).ToHashSet();
        using var me = WindowsIdentity.GetCurrent();
        Assert.Contains(me.User!.Value, who);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value, who);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null).Value, who);
        Assert.Equal(3, who.Count);
    }

    [Fact]
    public void Recycle_reports_expired_entries_and_total_size()
    {
        Put(_work, "1.txt", "12345");
        Put(_work, "2.txt", "123");
        _engine.Delete([At("1.txt"), At("2.txt")]);
        Assert.Equal(8, _engine.Recycle.TotalSize);
        Assert.Empty(_engine.Recycle.Expired(DateTimeOffset.UtcNow, TimeSpan.FromDays(30)));
        Assert.Equal(2, _engine.Recycle.Expired(DateTimeOffset.UtcNow.AddDays(31), TimeSpan.FromDays(30)).Count);
    }

    [Fact]
    public void Refuses_to_delete_a_drive_or_the_recycle_area_itself()
    {
        var root = Path.GetPathRoot(_work)!;
        var record = _engine.Delete([root, Path.Combine(_temp.Root, RecycleArea.FolderName, "x")]);
        Assert.Equal("skipped", record.Status);
        Assert.Contains("整个磁盘", record.Items[0].Error);
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void History_persists_and_latest_undo_goes_newest_first()
    {
        var a = Put(_work, "a.txt", "a");
        _engine.Rename(a, "b.txt");
        _engine.NewFolder(_work, "新文件夹");
        var engine = new OperationEngine(_temp.At("data"), _ops, _ => _recycle);
        Assert.Equal([OpKind.NewFolder, OpKind.Rename], engine.History().Select(record => record.Kind));
        engine.UndoLatest();
        Assert.False(Directory.Exists(At("新文件夹")));
        engine.UndoLatest();
        Assert.Equal("a", Read(a));
    }
}
