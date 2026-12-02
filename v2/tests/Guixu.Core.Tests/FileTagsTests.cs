using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>任意文件与文件夹的标签：读写、移动/改名跟随、删除到回收区隐藏、恢复后仍在、重命名/删除标签、导入 1.4.0 标签。</summary>
public sealed class FileTagsTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Add_query_rename_and_delete_tags()
    {
        var work = _temp.Dir("工作");
        var a = Put(work, "合同.pdf", "pdf");
        var b = Put(work, "发票.pdf", "pdf");
        var sub = _temp.Dir("工作", "项目资料");
        var tags = new FileTags(_temp.At("data", "tags.sqlite3"));

        tags.Change([a, sub], ["重要", "合同", "重要"], []);
        tags.Change([b], ["重要"], []);

        var folder = tags.InFolder(work);
        Assert.Equal(["重要", "合同"], folder["合同.pdf"]);
        Assert.Equal(["重要", "合同"], folder["项目资料"]);
        Assert.Equal([("重要", 3), ("合同", 2)], tags.Summary());

        // 改名标签并合并大小写。
        tags.RenameTag("重要", "核心");
        Assert.Equal([("核心", 3), ("合同", 2)], tags.Summary());
        Assert.Equal(3, tags.Items("核心").Count);

        // 去掉单文件的一个标签、再整体删掉标签。
        tags.Change([a], [], ["合同"]);
        Assert.Equal(["核心"], tags.For([a])[a]);
        tags.DeleteTag("核心");
        Assert.Equal([("合同", 1)], tags.Summary());
        Assert.DoesNotContain("合同.pdf", tags.InFolder(work).Keys);
    }

    [Fact]
    public void Tags_follow_external_rename_and_move_by_file_identity()
    {
        var work = _temp.Dir("工作");
        var other = _temp.Dir("归档");
        var file = Put(work, "初稿.md", "hello");
        var tags = new FileTags(_temp.At("data", "tags.sqlite3"));
        tags.Change([file], ["待审"], []);

        var moved = Path.Combine(other, "终稿.md");
        File.Move(file, moved);

        // 按标签列出时经 NTFS 文件身份找回新路径。
        var listed = Assert.Single(tags.Items("待审"));
        Assert.False(listed.Missing);
        Assert.True(Paths.Same(moved, listed.Path));
        Assert.Equal(["待审"], tags.For([moved])[moved]);
    }

    [Fact]
    public void Tags_survive_recycle_and_restore_and_follow_organize_and_undo()
    {
        var work = _temp.Dir("工作");
        var a = Put(work, "报告.pdf", "report");
        var folder = _temp.Dir("工作", "方案");
        var inside = Put(folder, "说明.txt", "note");
        var recycle = _temp.Dir("recycle");
        var tags = new FileTags(_temp.At("data", "tags.sqlite3"), candidate => Paths.IsRelativeTo(candidate, recycle));
        var engine = new OperationEngine(_temp.At("data"), recycleLocator: _ => recycle, tags: tags);

        tags.Change([a], ["重要"], []);
        tags.Change([inside], ["项目"], []);

        // 删除到回收区：标签视图里暂时隐藏。
        var del = engine.Delete([a]);
        Assert.Empty(tags.Items("重要"));

        // 撤销删除：回到原位且标签仍在。
        engine.Undo(del);
        var restored = Assert.Single(tags.Items("重要"));
        Assert.True(Paths.Same(a, restored.Path));

        // 改名父文件夹：里面的文件标签跟着更新。
        var renamed = Path.Combine(work, "方案-改名");
        engine.Rename(folder, "方案-改名");
        var childItem = Assert.Single(tags.Items("项目"));
        Assert.True(Paths.Same(Path.Combine(renamed, "说明.txt"), childItem.Path));

        // 原位整理并撤销：标签一路跟随。
        var plan = InPlacePlanner.Plan(work, "type");
        var organized = engine.Organize(plan);
        Assert.Equal("completed", organized.Status);
        var organizedPath = Path.Combine(work, "文档", "报告.pdf");
        Assert.True(File.Exists(organizedPath));
        Assert.True(Paths.Same(organizedPath, Assert.Single(tags.Items("重要")).Path));

        var undone = engine.Undo(organized);
        Assert.Empty(undone.Errors);
        Assert.True(File.Exists(a));
        Assert.True(Paths.Same(a, Assert.Single(tags.Items("重要")).Path));

        // 彻底删除后清除标签记录。
        engine.Purge([a]);
        Assert.Empty(tags.Items("重要"));
    }

    [Fact]
    public void Imports_legacy_catalog_tags_once()
    {
        var lib = _temp.Dir("资料库");
        var file = Put(lib, "合同.pdf", "pdf");
        var catalog = new Catalog(_temp.At("data", "catalog.sqlite3"));
        var profile = new Profile { Id = "p1", Name = "工作", Path = lib, Standard = Standards.FileType, Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他" };
        catalog.SyncLibraries([profile]);
        catalog.Scan();
        var row = Assert.Single(catalog.Query().Rows);
        catalog.SetLabels([row.Id], "合同,重要");

        var tags = new FileTags(_temp.At("data", "tags.sqlite3"));
        Assert.Equal(1, tags.ImportCatalog(catalog));
        Assert.Equal(0, tags.ImportCatalog(catalog));
        Assert.Equal(["合同", "重要"], tags.For([file])[file]);
    }
}
