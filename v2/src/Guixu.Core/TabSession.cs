using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

/// <summary>主窗口里一个打开的标签页：文件夹、搜索或某个标签。</summary>
public sealed class TabEntry
{
    [JsonPropertyName("folder")] public string? Folder { get; set; }
    [JsonPropertyName("query")] public string? Query { get; set; }
    [JsonPropertyName("tag")] public string? Tag { get; set; }
}

public sealed class TabState
{
    [JsonPropertyName("active")] public int Active { get; set; }
    [JsonPropertyName("tabs")] public List<TabEntry> Tabs { get; set; } = [];
}

/// <summary>主窗口打开过的标签页，重启后恢复。保存在数据目录的 tabs.json，只由后台服务写。</summary>
public sealed class TabSession(string filePath)
{
    public const int Limit = 20;

    private readonly Lock _gate = new();

    public TabState Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(filePath))
                    return new TabState();
                return JsonSerializer.Deserialize(File.ReadAllText(filePath), GuixuJson.Compact.TabState) ?? new TabState();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return new TabState();
            }
        }
    }

    public void Save(TabState state)
    {
        lock (_gate)
        {
            var cleaned = new TabState
            {
                Tabs = [.. state.Tabs
                    .Where(tab => !string.IsNullOrWhiteSpace(tab.Folder) || !string.IsNullOrWhiteSpace(tab.Query) || !string.IsNullOrWhiteSpace(tab.Tag))
                    .Take(Limit)],
            };
            cleaned.Active = cleaned.Tabs.Count == 0 ? 0 : Math.Clamp(state.Active, 0, cleaned.Tabs.Count - 1);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temporary = filePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(cleaned, GuixuJson.Indented.TabState));
            File.Move(temporary, filePath, overwrite: true);
        }
    }
}
