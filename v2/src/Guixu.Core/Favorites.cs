using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

/// <summary>侧栏“收藏夹”里的一个文件夹。除了路径还记下文件身份，文件夹在同一个盘上改名或移动后仍然找得到。</summary>
public sealed class FavoriteFolder
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("volume")] public long Volume { get; set; }
    [JsonPropertyName("id_low")] public long IdLow { get; set; }
    [JsonPropertyName("id_high")] public ulong IdHigh { get; set; }
    [JsonPropertyName("birth")] public long Birth { get; set; }
}

public sealed class FavoriteList
{
    [JsonPropertyName("items")] public List<FavoriteFolder> Items { get; set; } = [];
}

/// <summary>列给界面的一项。Missing：找不到了（磁盘没接上，或文件夹被删除）；Moved：这次按文件身份找到了新位置。</summary>
public sealed record FavoriteView(string Path, bool Missing, bool Moved);

/// <summary>
/// 收藏夹：固定到侧栏的文件夹，按用户排的顺序。保存在数据目录的 favorites.json，只由后台服务写。
/// 文件夹被改名或在同一个盘上移动（包括在资源管理器里做的）后，按文件编号重新找到它并更新路径。
/// </summary>
public sealed class Favorites(string filePath)
{
    public const int Limit = 50;

    private readonly Lock _gate = new();

    /// <summary>还没保存过：界面据此放入默认的几个常用位置。</summary>
    public bool Initialized => File.Exists(filePath);

    public List<FavoriteView> List()
    {
        lock (_gate)
        {
            var list = Load();
            var views = new List<FavoriteView>();
            var changed = false;
            foreach (var item in list.Items)
            {
                if (Directory.Exists(item.Path))
                {
                    views.Add(new FavoriteView(item.Path, false, false));
                }
                else if (Locate(item) is { } found)
                {
                    item.Path = found;
                    changed = true;
                    views.Add(new FavoriteView(found, false, true));
                }
                else
                {
                    views.Add(new FavoriteView(item.Path, true, false));
                }
            }
            if (changed)
                Save(list);
            return views;
        }
    }

    /// <summary>固定一个文件夹；index 为空时放在最后。已经在收藏夹里的不重复添加。</summary>
    public void Pin(string path, int? index = null)
    {
        var folder = Folder(path);
        lock (_gate)
        {
            var list = Load();
            if (list.Items.Any(item => Paths.Same(item.Path, folder)))
                return;
            if (list.Items.Count >= Limit)
                throw new GuixuException($"收藏夹最多放 {Limit} 个文件夹。");
            list.Items.Insert(Math.Clamp(index ?? list.Items.Count, 0, list.Items.Count), Describe(folder));
            Save(list);
        }
    }

    public void Unpin(string path)
    {
        lock (_gate)
        {
            var list = Load();
            if (list.Items.RemoveAll(item => Paths.Same(item.Path, path)) == 0)
                throw new GuixuException("收藏夹里没有这个文件夹。");
            Save(list);
        }
    }

    /// <summary>调整顺序：把 path 放到第 index 位（从 0 起）。</summary>
    public void Move(string path, int index)
    {
        lock (_gate)
        {
            var list = Load();
            var item = list.Items.FirstOrDefault(entry => Paths.Same(entry.Path, path)) ?? throw new GuixuException("收藏夹里没有这个文件夹。");
            list.Items.Remove(item);
            list.Items.Insert(Math.Clamp(index, 0, list.Items.Count), item);
            Save(list);
        }
    }

    /// <summary>找不到的收藏重新指向另一个文件夹，位置不变。</summary>
    public void Relocate(string path, string newPath)
    {
        var folder = Folder(newPath);
        lock (_gate)
        {
            var list = Load();
            var index = list.Items.FindIndex(entry => Paths.Same(entry.Path, path));
            if (index < 0)
                throw new GuixuException("收藏夹里没有这个文件夹。");
            if (list.Items.Where((entry, at) => at != index).Any(entry => Paths.Same(entry.Path, folder)))
                throw new GuixuException("这个文件夹已经在收藏夹里了。");
            list.Items[index] = Describe(folder);
            Save(list);
        }
    }

    private static string Folder(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
            throw new GuixuException("只能固定存在的文件夹。");
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\') : full;
    }

    private static FavoriteFolder Describe(string folder)
    {
        var id = FileIdentity.Of(folder);
        return new FavoriteFolder { Path = folder, Volume = id.Volume, IdLow = id.IdLow, IdHigh = id.IdHigh, Birth = id.Birth };
    }

    /// <summary>按文件编号在原来的盘上找。找到的必须还是同一个文件夹（创建时间相同），并且不在回收区里。</summary>
    private static string? Locate(FavoriteFolder item) =>
        new FileIdentity(item.Volume, item.IdLow, item.IdHigh, item.Birth).Locate(item.Path, folder: true);

    private FavoriteList Load()
    {
        try
        {
            return File.Exists(filePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(filePath), GuixuJson.Compact.FavoriteList) ?? new FavoriteList()
                : new FavoriteList();
        }
        catch (JsonException)
        {
            // 文件损坏：保留原文件备查，从空收藏夹开始。
            File.Copy(filePath, filePath + ".broken", overwrite: true);
            return new FavoriteList();
        }
    }

    private void Save(FavoriteList list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var temporary = filePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(list, GuixuJson.Indented.FavoriteList));
        File.Move(temporary, filePath, overwrite: true);
    }
}
