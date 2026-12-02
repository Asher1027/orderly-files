using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>收藏夹：固定、排序、取消，以及文件夹被改名或移动后按文件身份找回。</summary>
public sealed class FavoritesTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly Favorites _favorites;

    public FavoritesTests() => _favorites = new Favorites(_temp.At("data", "favorites.json"));

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Pin_order_move_and_unpin_persist()
    {
        var a = _temp.Dir("甲");
        var b = _temp.Dir("乙");
        var c = _temp.Dir("丙");
        Assert.False(_favorites.Initialized);
        _favorites.Pin(a);
        _favorites.Pin(b);
        _favorites.Pin(c, index: 0);
        _favorites.Pin(a + "\\");   // 已经在里面：不重复
        Assert.True(_favorites.Initialized);
        Assert.Equal([c, a, b], _favorites.List().Select(view => view.Path));

        _favorites.Move(b, 0);
        _favorites.Unpin(c);
        var reopened = new Favorites(_temp.At("data", "favorites.json"));
        Assert.Equal([b, a], reopened.List().Select(view => view.Path));
        Assert.Throws<GuixuException>(() => reopened.Unpin(c));
        Assert.Throws<GuixuException>(() => reopened.Pin(_temp.At("不存在")));
        Assert.Throws<GuixuException>(() => reopened.Pin(Put(_temp.Root, "文件.txt")));
    }

    [Fact]
    public void Renamed_or_moved_folder_is_found_again_by_identity()
    {
        var folder = _temp.Dir("项目", "2026 年度预算");
        _favorites.Pin(folder);
        var renamed = _temp.At("项目", "2026 预算（定稿）");
        Directory.Move(folder, renamed);

        var view = Assert.Single(_favorites.List());
        Assert.Equal(renamed, view.Path);
        Assert.True(view.Moved);
        Assert.False(view.Missing);
        // 新路径已经记下：下一次不再算“移动过”。
        Assert.False(Assert.Single(_favorites.List()).Moved);

        var moved = _temp.At("归档", "2026 预算（定稿）");
        Directory.CreateDirectory(_temp.At("归档"));
        Directory.Move(renamed, moved);
        Assert.Equal(moved, Assert.Single(_favorites.List()).Path);
    }

    [Fact]
    public void Deleted_folder_shows_as_missing_and_can_be_relocated()
    {
        var folder = _temp.Dir("旧位置");
        _favorites.Pin(folder);
        Directory.Delete(folder);
        // 同名的新文件夹不是原来那个；但路径存在时按路径算（和资源管理器的快速访问一致）。
        var view = Assert.Single(_favorites.List());
        Assert.True(view.Missing);
        Assert.Equal(folder, view.Path);

        var replacement = _temp.Dir("新位置");
        _favorites.Relocate(folder, replacement);
        Assert.Equal(replacement, Assert.Single(_favorites.List()).Path);
        Assert.False(_favorites.List()[0].Missing);
    }

    [Fact]
    public void Folder_moved_into_the_recycle_area_counts_as_missing()
    {
        var folder = _temp.Dir("要删除的");
        _favorites.Pin(folder);
        var recycle = _temp.Dir(RecycleArea.FolderName, "S-1", "id");
        Directory.Move(folder, Path.Combine(recycle, "要删除的"));
        Assert.True(Assert.Single(_favorites.List()).Missing);
    }

    [Fact]
    public void Damaged_file_is_kept_aside_and_the_list_starts_empty()
    {
        var file = _temp.At("data", "favorites.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{坏掉的");
        Assert.Empty(_favorites.List());
        Assert.True(File.Exists(file + ".broken"));
    }
}
