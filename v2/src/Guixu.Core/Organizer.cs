namespace Guixu.Core;

public sealed record UndoResult(int Restored, List<string> Errors);

/// <summary>
/// 操作引擎：先记日志再执行，逐文件保存状态；支持撤销、重试和中断后的核对。
/// 行为移植自 1.4.0 的 core.py。校验按规划分级：同卷移动核对文件身份、大小和时间，
/// 跨卷移动在复制时计算 SHA-256 并读回核对。
/// </summary>
public sealed class Organizer
{
    private readonly FileOps _ops;

    public string HistoryDir { get; }
    public HistoryStore Store { get; }
    public string? ActiveId { get; private set; }

    public Organizer(string historyDir, FileOps? ops = null)
    {
        HistoryDir = historyDir;
        Directory.CreateDirectory(historyDir);
        Store = new HistoryStore(historyDir);
        _ops = ops ?? FileOps.Default;
    }

    private string LockPath => Path.Combine(HistoryDir, "operation.lock");

    public void Save(TaskRecord record, int? itemIndex = null) => Store.Save(record, itemIndex);

    public List<TaskRecord> History() => Store.History();

    public static string TaskStatus(TaskRecord record)
    {
        var states = record.Items.Select(item => item.Status).ToHashSet();
        if (states.Overlaps([ItemStatus.Pending, ItemStatus.Restoring, ItemStatus.Queued]))
            return "interrupted";
        if (states.Contains(ItemStatus.NeedsAttention))
            return "needs_attention";
        if (states.Contains(ItemStatus.Cancelled))
            return "cancelled";
        if (states.Contains(ItemStatus.Failed))
            return states.Overlaps([ItemStatus.Moved, ItemStatus.Undone]) ? "partial" : "failed";
        return states.Count == 1 && states.Contains(ItemStatus.Undone) ? "undone" : "completed";
    }

    public TaskRecord Execute(OrganizePlan plan, Action<int, int, string>? progress = null, TaskControl? control = null, PhaseCallback? phase = null)
    {
        using var guard = new ProcessLock(LockPath);
        try
        {
            return ExecuteLocked(plan, progress, control, phase);
        }
        finally
        {
            ActiveId = null;
        }
    }

    private TaskRecord ExecuteLocked(OrganizePlan plan, Action<int, int, string>? progress, TaskControl? control, PhaseCallback? phase)
    {
        var root = plan.Root;
        var record = new TaskRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Time = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Root = root,
            Status = "running",
            SkippedItems = [.. plan.SkippedItems],
            Items = [.. plan.Rows.Select(TaskItem.FromRow)],
            RetryOf = plan.RetryOf,
        };
        ActiveId = record.Id;
        Save(record);
        var total = record.Items.Count;
        for (var index = 0; index < total; index++)
        {
            var item = record.Items[index];
            if (control is not null && !Continue(control))
            {
                foreach (var remaining in record.Items.Skip(index))
                {
                    remaining.Status = ItemStatus.Cancelled;
                    remaining.Error = "用户取消，尚未处理。";
                }
                break;
            }
            string source = item.Source, target = item.Target;
            var name = Path.GetFileName(source);
            progress?.Invoke(index, total, name);
            item.Status = ItemStatus.Pending;
            // 移动之前先写日志，中断后才有据可查。
            Save(record, index);
            var context = Context(record, index, phase);
            try
            {
                Paths.Validate(item.SourceRoot ?? root, source);
                Paths.Validate(root, target);
                if (!Files.IsRegular(source) || !Files.SameSignature(Files.Signature(source), item.Signature))
                    throw new GuixuException("文件在预览后发生变化，请重新预览。");
                item.Stage = "moving";
                Save(record, index);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Paths.Validate(root, target);
                _ops.MoveExclusive(source, target, context);
                item.TargetSignature = Files.Signature(target);
                item.Status = ItemStatus.Moved;
                item.Stage = "done";
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                bool sourceExists = Files.Exists(source), targetExists = Files.Exists(target);
                string state;
                if (!sourceExists && targetExists)
                    state = ItemStatus.Pending;
                else if (sourceExists && targetExists && item.Stage is "published" or "source_removed")
                    state = ItemStatus.NeedsAttention;
                else
                    state = ItemStatus.Failed;
                item.Status = state;
                item.Error = Errors.Text(exception);
                if (state == ItemStatus.NeedsAttention)
                    item.RecoveryState = ItemStatus.Pending;
            }
            Save(record, index);
            progress?.Invoke(index + 1, total, name);
        }
        record.Status = TaskStatus(record);
        Save(record);
        return record;
    }

    public UndoResult Undo(TaskRecord record, IReadOnlySet<int>? indices = null, Action<string>? beforeRestore = null, TaskControl? control = null, PhaseCallback? phase = null)
    {
        using var guard = new ProcessLock(LockPath);
        ActiveId = record.Id;
        try
        {
            return UndoLocked(record, indices, beforeRestore, control, phase);
        }
        finally
        {
            ActiveId = null;
        }
    }

    private UndoResult UndoLocked(TaskRecord record, IReadOnlySet<int>? indices, Action<string>? beforeRestore, TaskControl? control, PhaseCallback? phase)
    {
        var restored = 0;
        var errors = new List<string>();
        var root = record.Root;
        for (var index = record.Items.Count - 1; index >= 0; index--)
        {
            if (indices is not null && !indices.Contains(index))
                continue;
            var item = record.Items[index];
            if (item.Status is not (ItemStatus.Moved or ItemStatus.Pending))
                continue;
            if (control is not null && !Continue(control))
            {
                errors.Add("已停止恢复，其余文件保留在当前位置。");
                break;
            }
            string source = item.Source, target = item.Target;
            var context = Context(record, index, phase);
            try
            {
                Paths.Validate(item.SourceRoot ?? root, source);
                Paths.Validate(root, target);
                if (item.Status == ItemStatus.Pending && Files.Exists(source) && !Files.Exists(target))
                {
                    item.Status = ItemStatus.Cancelled;
                    Save(record, index);
                    continue;
                }
                var expected = item.TargetSignature ?? item.Signature;
                var matches = Files.IsRegular(target) && Files.SameSignature(Files.Signature(target), expected);
                if (item.Status == ItemStatus.Pending && item.Digest is not null && !Files.Exists(source))
                    matches = Files.IsRegular(target) && _ops.Digest(target, context) == item.Digest;
                if (!matches || (item.Digest is not null && _ops.Digest(target, context) != item.Digest))
                    throw new GuixuException("整理后的文件已变化，未自动恢复。");
                if (Files.Exists(source))
                    throw Errors.Exists(source);
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                beforeRestore?.Invoke(source);
                item.Status = ItemStatus.Restoring;
                item.Stage = "restoring";
                Save(record, index);
                _ops.MoveExclusive(target, source, context);
                item.RestoredSignature = Files.Signature(source);
                item.Status = ItemStatus.Undone;
                restored++;
                Save(record, index);
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                if (item.Status == ItemStatus.Restoring && Files.Exists(target) && !Files.Exists(source))
                    item.Status = ItemStatus.Moved;
                item.Error = Errors.Text(exception);
                Save(record, index);
                errors.Add($"{Path.GetFileName(source)}：{Errors.Text(exception)}");
            }
        }
        record.Status = TaskStatus(record);
        Save(record);
        return new UndoResult(restored, errors);
    }

    /// <summary>把失败、取消或尚未处理的文件重新组成一份预览。</summary>
    public OrganizePlan RetryPlan(TaskRecord record, IReadOnlySet<int>? indices = null)
    {
        var rows = new List<PlanRow>();
        for (var index = 0; index < record.Items.Count; index++)
        {
            var item = record.Items[index];
            if ((indices is null || indices.Contains(index)) && item.Status is ItemStatus.Failed or ItemStatus.Cancelled or ItemStatus.Queued)
            {
                rows.Add(new PlanRow
                {
                    Source = item.Source,
                    Target = item.Target,
                    Signature = item.Signature,
                    Size = item.Size,
                    SourceRoot = item.SourceRoot,
                });
            }
        }
        return new OrganizePlan { Root = record.Root, Rows = rows, RetryOf = record.Id };
    }

    /// <summary>启动时核对日志与磁盘。拿不准的情况一律标记为需要人工核对，现有文件全部保留。</summary>
    public List<TaskRecord> Recover()
    {
        var reports = new List<TaskRecord>();
        using var guard = new ProcessLock(LockPath);
        foreach (var record in History())
        {
            var changed = false;
            for (var index = 0; index < record.Items.Count; index++)
            {
                var item = record.Items[index];
                var state = item.Status;
                if (state is not (ItemStatus.Pending or ItemStatus.Queued or ItemStatus.Restoring or ItemStatus.NeedsAttention))
                    continue;
                if (state == ItemStatus.NeedsAttention)
                    state = item.RecoveryState ?? ItemStatus.Pending;
                item.RecoveryState = state;
                changed = true;
                string source = item.Source, target = item.Target;
                var sourceRoot = item.SourceRoot ?? record.Root;
                try
                {
                    Paths.Validate(sourceRoot, source);
                    Paths.Validate(record.Root, target);
                    var restoring = state == ItemStatus.Restoring;
                    var moved = item.TargetSignature ?? item.Signature;
                    if (state == ItemStatus.Queued)
                    {
                        Mark(item, ItemStatus.Cancelled, "上次退出时尚未处理，可重试。");
                    }
                    else if (restoring && Files.Exists(source) && !Files.Exists(target) && Files.IsRegular(source) && Matches(source, item, moved))
                    {
                        item.RestoredSignature = Files.Signature(source);
                        Mark(item, ItemStatus.Undone, "已核对中断的恢复操作。");
                    }
                    else if (!restoring && !Files.Exists(source) && Files.IsRegular(target) && Matches(target, item, moved))
                    {
                        item.TargetSignature = Files.Signature(target);
                        Mark(item, ItemStatus.Moved, "已核对中断的迁移操作。");
                    }
                    else if (Files.Exists(source) && !Files.Exists(target) && Files.IsRegular(source) && Files.SameSignature(Files.Signature(source), item.Signature))
                    {
                        RemoveOwnPartial(item, Path.GetDirectoryName(target)!, record.Root);
                        Mark(item, ItemStatus.Failed, "上次操作中断，源文件保留，可重试。");
                    }
                    else if (restoring && Files.Exists(target) && !Files.Exists(source) && Files.IsRegular(target) && Matches(target, item, moved))
                    {
                        RemoveOwnPartial(item, Path.GetDirectoryName(source)!, sourceRoot);
                        Mark(item, ItemStatus.Moved, "恢复操作中断，归档文件保留，可再次撤销。");
                    }
                    else
                    {
                        Mark(item, ItemStatus.NeedsAttention, "上次操作中断，位置或内容需要核对；现有文件均保留。");
                    }
                }
                catch (Exception exception) when (Errors.IsExpected(exception))
                {
                    Mark(item, ItemStatus.NeedsAttention, "中断检查未完成：" + Errors.Text(exception));
                }
                if (item.Status != ItemStatus.NeedsAttention)
                    item.RecoveryState = null;
                Save(record, index);
            }
            if (changed)
            {
                record.Status = TaskStatus(record);
                Save(record);
                reports.Add(record);
            }
        }
        return reports;
    }

    /// <summary>有摘要的（跨卷）按内容核对，没有摘要的（同卷）按文件身份、大小和时间核对。</summary>
    private bool Matches(string path, TaskItem item, long[] expected) =>
        item.Digest is not null ? _ops.Digest(path, null) == item.Digest : Files.SameSignature(Files.Signature(path), expected);

    /// <summary>只清理本次传输自己留下的临时文件，同目录下其他 .part 文件不动。</summary>
    private void RemoveOwnPartial(TaskItem item, string expectedDirectory, string root)
    {
        var temporary = item.Temporary;
        if (string.IsNullOrEmpty(temporary) || string.IsNullOrEmpty(item.TransferToken))
            return;
        if (Path.GetFileName(temporary) != $".guixu-{item.TransferToken}.part")
            return;
        if (!Paths.Same(Path.GetDirectoryName(temporary)!, expectedDirectory) || !File.Exists(temporary) || !Files.IsRegular(temporary))
            return;
        Paths.Validate(root, temporary);
        _ops.Delete(temporary);
    }

    private TransferContext Context(TaskRecord record, int index, PhaseCallback? phase)
    {
        var item = record.Items[index];
        var token = Guid.NewGuid().ToString("N");
        item.TransferToken = token;
        return new TransferContext(token, (stage, temporary) =>
        {
            item.Stage = stage;
            item.Temporary = temporary;
            Save(record, index);
        }, phase, digest => item.Digest = digest);
    }

    private static bool Continue(TaskControl control)
    {
        try
        {
            control.Checkpoint();
            return true;
        }
        catch (TaskCancelledException)
        {
            return false;
        }
    }

    private static void Mark(TaskItem item, string status, string error)
    {
        item.Status = status;
        item.Error = error;
    }
}
