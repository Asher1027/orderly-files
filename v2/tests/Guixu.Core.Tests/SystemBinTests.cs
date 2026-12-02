using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>Windows 回收站的两种用法：回收区到期转出，以及归序回收区在某个位置不能用时的退路。</summary>
public sealed class SystemBinTests : IDisposable
{
    /// <summary>假的 Windows 回收站：收下的东西挪到一个临时文件夹里，拒绝的原因可以指定。</summary>
    private sealed class FakeBin(string folder) : ISystemRecycleBin
    {
        public Func<string, long, string?> Refuse { get; set; } = (_, _) => null;
        public List<string> Received { get; } = [];
        public bool Ignore { get; set; }

        public string? Refusal(string path, long size) => Refuse(path, size);

        public void Send(string path)
        {
            if (Ignore)
                return;
            Received.Add(Path.GetFileName(path));
            var target = Path.Combine(folder, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path));
            if (Directory.Exists(path))
                Directory.Move(path, target);
            else
                File.Move(path, target);
        }
    }

    private readonly TempDir _temp = new();
    private readonly string _work;
    private readonly FakeBin _bin;

    public SystemBinTests()
    {
        _work = _temp.Dir("工作区");
        _bin = new FakeBin(_temp.Dir("Windows 回收站"));
    }

    public void Dispose() => _temp.Dispose();

    private OperationEngine Engine(Func<string, string>? locate = null) =>
        new(_temp.At("data"), recycleLocator: locate ?? (_ => _temp.At("回收区")), systemBin: _bin);

    [Fact]
    public void Expired_items_go_to_the_windows_recycle_bin_and_the_rest_stay()
    {
        var engine = Engine();
        var a = Put(_work, "旧报告.pdf", "a");
        var b = Put(_work, "大视频.mp4", "bb");
        var gone = Put(_work, "已经不在.txt", "c");
        engine.Delete([a, b, gone]);
        var stored = engine.Recycle.List().Single(entry => entry.Name == "已经不在.txt").StoredPath;
        File.Delete(stored);
        _bin.Refuse = (path, _) => path.EndsWith(".mp4") ? "超过 Windows 回收站的容量" : null;

        // 还没到期：什么都不做，也不留记录。
        Assert.Null(engine.ExpireRecycled(DateTimeOffset.UtcNow, TimeSpan.FromDays(30)));
        Assert.Equal(3, engine.Recycle.List().Count);

        var record = engine.ExpireRecycled(DateTimeOffset.UtcNow.AddDays(31), TimeSpan.FromDays(30));
        Assert.NotNull(record);
        Assert.Equal(OpKind.Expire, record.Kind);
        Assert.Equal(["旧报告.pdf"], _bin.Received);
        // 收不了的留在回收区，下次再试；内容已经不在的条目从清单里去掉。
        Assert.Equal("大视频.mp4", Assert.Single(engine.Recycle.List()).Name);
        Assert.Contains("转入 Windows 回收站", OpSummary.Describe(record));
        Assert.False(engine.CanUndo(record));
        Assert.Contains("Windows 回收站", engine.Undo(record).Errors[0]);
    }

    [Fact]
    public void Delete_falls_back_to_the_windows_recycle_bin_where_the_recycle_area_cannot_be_made()
    {
        // 回收区所在位置被一个同名文件占着，建不了文件夹：模拟磁盘根目录不允许写入。
        var blocker = Put(_temp.Root, "不能写入", "x");
        var engine = Engine(_ => Path.Combine(blocker, "回收区"));
        var file = Put(_work, "合同.docx", "合同");
        var record = engine.Delete([file]);

        Assert.Equal("completed", record.Status);
        Assert.False(File.Exists(file));
        Assert.Equal(["合同.docx"], _bin.Received);
        Assert.Equal(OpKind.SystemBin, record.Items[0].Op);
        Assert.Contains("Windows 回收站", OpSummary.Describe(record));
        Assert.Empty(engine.Recycle.List());
        // 在归序里撤销不了，Ctrl+Z 跳过它；直接撤销会说明去哪里还原。
        Assert.False(engine.CanUndo(record));
        Assert.Throws<GuixuException>(() => engine.UndoLatest());
        Assert.Contains("Windows 回收站", engine.Undo(record).Errors[0]);
    }

    [Fact]
    public void Delete_keeps_the_file_when_neither_recycle_area_nor_windows_bin_can_take_it()
    {
        var blocker = Put(_temp.Root, "不能写入", "x");
        var engine = Engine(_ => Path.Combine(blocker, "回收区"));
        _bin.Refuse = (_, _) => "这个磁盘没有回收站";
        var file = Put(_work, "合同.docx", "合同");
        var record = engine.Delete([file]);

        Assert.Equal("failed", record.Status);
        Assert.True(File.Exists(file));
        Assert.Empty(_bin.Received);
        Assert.Contains("这个磁盘没有回收站", record.Items[0].Error);
    }

    [Fact]
    public void A_bin_that_silently_keeps_the_item_is_reported_and_nothing_is_lost()
    {
        var engine = Engine();
        var file = Put(_work, "a.txt", "a");
        engine.Delete([file]);
        _bin.Ignore = true;
        var record = engine.ExpireRecycled(DateTimeOffset.UtcNow.AddDays(31), TimeSpan.FromDays(30))!;
        Assert.Equal("failed", record.Status);
        Assert.Contains("没有收下", record.Items[0].Error);
        Assert.Single(engine.Recycle.List());
        Assert.True(File.Exists(engine.Recycle.List()[0].StoredPath));
    }
}
