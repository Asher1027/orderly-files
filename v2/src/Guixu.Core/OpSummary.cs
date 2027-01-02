namespace Guixu.Core;

/// <summary>把一条操作记录说成一句话，用于状态栏、通知和命令行。</summary>
public static class OpSummary
{
    public static string Describe(TaskRecord record)
    {
        var done = record.Items.Count(item => item.Status == OpStatus.Done);
        var undone = record.Items.Count(item => item.Status == ItemStatus.Undone);
        var failed = record.Items.Count(item => item.Status is ItemStatus.Failed or ItemStatus.NeedsAttention);
        var skipped = record.Items.Count(item => item.Status == OpStatus.Skipped);
        var cancelled = record.Items.Count(item => item.Status == ItemStatus.Cancelled);
        string? only = record.Items.Count == 1 ? Name(record.Items[0]) : null;

        var toSystemBin = record.Items.Count(item => item.Status == OpStatus.Done && item.Op == OpKind.SystemBin);
        var head = record.Kind switch
        {
            OpKind.NewFolder or OpKind.NewFile => done > 0 ? $"已新建“{Path.GetFileName(record.Items[0].Target)}”" : null,
            OpKind.Rename => done > 0 ? $"已重命名为“{Path.GetFileName(record.Items[0].Target)}”" : null,
            OpKind.Delete when toSystemBin > 0 && toSystemBin == done =>
                $"已把{Count(only, done)}移入 Windows 回收站（这个位置不能使用归序回收区），要还原请到 Windows 回收站",
            OpKind.Delete when toSystemBin > 0 =>
                $"已把{Count(only, done)}移入回收区，其中 {toSystemBin} 个在 Windows 回收站",
            OpKind.Delete => done > 0 ? $"已把{Count(only, done)}移入回收区" : null,
            OpKind.Expire => done > 0 ? $"回收区里{Count(only, done)}已到保留期，转入 Windows 回收站" : null,
            OpKind.Restore => done > 0 ? $"已恢复{Count(only, done)}" : null,
            OpKind.Purge => done > 0 ? $"已彻底删除{Count(only, done)}" : null,
            OpKind.Compress => done > 0 ? $"已压缩为“{Path.GetFileName(record.Items[0].Target)}”" : null,
            OpKind.Extract => done > 0 ? (record.Items.Count == 1 && record.Items[0].Folder == true ? $"已解压到“{Path.GetFileName(record.Items[0].Target)}”" : $"已解压 {done} 个项目") : null,
            _ => done > 0 ? $"已{OpKind.Label(record.Kind)}{Count(only, done)}" : null,
        };
        var parts = new List<string>();
        if (head is not null)
            parts.Add(head);
        if (undone > 0)
            parts.Add($"已撤销{Count(only, undone)}");
        if (failed > 0)
            parts.Add($"{failed} 个没有完成：{FirstError(record, ItemStatus.Failed, ItemStatus.NeedsAttention)}");
        if (skipped > 0)
            parts.Add(only is not null ? FirstError(record, OpStatus.Skipped) : $"跳过 {skipped} 个：{FirstError(record, OpStatus.Skipped)}");
        if (cancelled > 0)
            parts.Add($"取消了 {cancelled} 个");
        return parts.Count == 0 ? "没有需要处理的项目。" : string.Join("；", parts);
    }

    private static string Count(string? only, int count) => only is not null ? $"“{only}”" : $" {count} 个项目";

    private static string Name(TaskItem item) => Path.GetFileName(item.Source.Length > 0 ? item.Source : item.Target);

    private static string FirstError(TaskRecord record, params string[] states) =>
        record.Items.FirstOrDefault(item => states.Contains(item.Status) && item.Error.Length > 0)?.Error.TrimEnd('。') ?? "";
}
