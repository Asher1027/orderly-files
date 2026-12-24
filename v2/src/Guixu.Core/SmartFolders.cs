using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

public sealed class SmartFolder
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("scope_folder")] public string? ScopeFolder { get; set; }
}

public sealed class SmartFolderList
{
    [JsonPropertyName("items")] public List<SmartFolder> Items { get; set; } = [];
}

/// <summary>智能文件夹存储（smart-folders.json）：把常用搜索条件保存为侧栏项，不复制也不移动原文件。</summary>
public sealed class SmartFolderStore(string filePath)
{
    private readonly Lock _gate = new();

    public List<SmartFolder> List()
    {
        lock (_gate)
        {
            if (!File.Exists(filePath))
            {
                var defaults = DefaultItems();
                SaveLocked(defaults);
                return defaults;
            }
            try
            {
                return JsonSerializer.Deserialize(File.ReadAllText(filePath), GuixuJson.Compact.SmartFolderList)?.Items ?? [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return DefaultItems();
            }
        }
    }

    public List<SmartFolder> Save(SmartFolder item)
    {
        if (string.IsNullOrWhiteSpace(item.Name))
            throw new GuixuException("智能文件夹需要填写名称。");
        if (string.IsNullOrWhiteSpace(item.Query))
            throw new GuixuException("智能文件夹需要填写搜索条件，例如 .pdf 本周 或 >50MB。");

        lock (_gate)
        {
            var items = LoadLocked();
            var id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N")[..10] : item.Id.Trim();
            var next = new SmartFolder
            {
                Id = id,
                Name = item.Name.Trim(),
                Query = item.Query.Trim(),
                ScopeFolder = string.IsNullOrWhiteSpace(item.ScopeFolder) ? null : item.ScopeFolder.Trim(),
            };
            var idx = items.FindIndex(x => x.Id == id);
            if (idx >= 0) items[idx] = next;
            else items.Add(next);
            SaveLocked(items);
            return items;
        }
    }

    public List<SmartFolder> Delete(string id)
    {
        lock (_gate)
        {
            var items = LoadLocked();
            items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveLocked(items);
            return items;
        }
    }

    public void ReplaceAll(List<SmartFolder> items)
    {
        lock (_gate)
            SaveLocked(items);
    }

    private List<SmartFolder> LoadLocked()
    {
        if (!File.Exists(filePath))
            return DefaultItems();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(filePath), GuixuJson.Compact.SmartFolderList)?.Items ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return DefaultItems();
        }
    }

    private void SaveLocked(List<SmartFolder> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new SmartFolderList { Items = items }, GuixuJson.Indented.SmartFolderList));
        File.Move(tmp, filePath, overwrite: true);
    }

    private static List<SmartFolder> DefaultItems() =>
    [
        new() { Id = "smart-recent-pdf", Name = "本月 PDF", Query = ".pdf 本月" },
        new() { Id = "smart-large", Name = "大文件 (>50MB)", Query = ">50MB" },
    ];
}
