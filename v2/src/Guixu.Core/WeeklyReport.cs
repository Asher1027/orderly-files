using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

public sealed record WeeklyStatItem(string Label, int Count);

public sealed record WeeklyReport(
    string PeriodLabel,
    int TotalTasks,
    int OrganizedFiles,
    int UndoneTasks,
    int PendingSuggestions,
    List<WeeklyStatItem> ByOrigin,
    List<WeeklyStatItem> TopDestinations);

/// <summary>整理周报：汇总过去 7 天整理了多少文件、来源分布、主要归入位置与待处理建议数。</summary>
public static class WeeklyReportBuilder
{
    public static WeeklyReport Build(OperationEngine operations, SuggestionStore suggestions, DateTime? now = null)
    {
        var end = now ?? DateTime.Now;
        var start = end.AddDays(-7);

        int tasks = 0, files = 0, undone = 0;
        var byOrigin = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byDest = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in operations.History())
        {
            if (!DateTime.TryParse(record.Time, out var when) || when < start)
                continue;
            tasks++;
            if (record.Status == "undone")
                undone++;

            var originLabel = string.IsNullOrWhiteSpace(record.Origin) ? "手动操作" : record.Origin;
            var doneItems = record.Items.Where(i => i.Status == OpStatus.Done && !string.IsNullOrEmpty(i.Target)).ToList();
            if (record.Kind is OpKind.Organize or OpKind.Move)
            {
                files += doneItems.Count;
                byOrigin[originLabel] = byOrigin.GetValueOrDefault(originLabel) + doneItems.Count;
                foreach (var item in doneItems)
                {
                    var dir = Path.GetDirectoryName(item.Target) ?? "";
                    if (dir.Length == 0)
                        continue;
                    var folderLabel = Path.GetFileName(dir.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(folderLabel))
                        folderLabel = dir;
                    byDest[folderLabel] = byDest.GetValueOrDefault(folderLabel) + 1;
                }
            }
        }

        return new WeeklyReport(
            $"{start:MM-dd} 至 {end:MM-dd}",
            tasks,
            files,
            undone,
            suggestions.PendingCount(),
            [.. byOrigin.OrderByDescending(kv => kv.Value).Select(kv => new WeeklyStatItem(kv.Key, kv.Value))],
            [.. byDest.OrderByDescending(kv => kv.Value).Take(8).Select(kv => new WeeklyStatItem(kv.Key, kv.Value))]);
    }
}

public sealed class ConfigExportBundle
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("exported_at")] public string ExportedAt { get; set; } = "";
    [JsonPropertyName("profiles")] public List<Profile> Profiles { get; set; } = [];
    [JsonPropertyName("automation")] public AutomationSettings Automation { get; set; } = new();
    [JsonPropertyName("watches")] public List<WatchConfig> Watches { get; set; } = [];
    [JsonPropertyName("favorites")] public List<string> Favorites { get; set; } = [];
    [JsonPropertyName("smart_folders")] public List<SmartFolder> SmartFolders { get; set; } = [];
}

public sealed record ConfigImportSummary(int Profiles, int DispatchRules, int Watches, int Favorites, int SmartFolders);

/// <summary>配置导出与导入：把托管库、分流规则、监测配置、收藏夹与智能文件夹保存为单个 JSON 文件，便于换机或重装恢复。</summary>
public static class ConfigPortability
{
    public static void ExportToFile(
        string outputPath,
        Registry registry,
        AutomationEngine automation,
        Favorites favorites,
        SmartFolderStore smartFolders)
    {
        var exportedAutomation = automation.SettingsStore.Load();
        exportedAutomation.Ai = exportedAutomation.Ai.WithoutSecrets();
        var bundle = new ConfigExportBundle
        {
            Schema = 1,
            ExportedAt = DateTime.Now.ToString("O"),
            Profiles = [.. registry.Profiles],
            Automation = exportedAutomation,
            Watches = automation.WatchStore.LoadWatches(),
            Favorites = [.. favorites.List().Select(f => f.Path)],
            SmartFolders = smartFolders.List(),
        };
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = outputPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(bundle, GuixuJson.Indented.ConfigExportBundle));
        File.Move(tmp, outputPath, overwrite: true);
    }

    public static ConfigImportSummary ImportFromFile(
        string inputPath,
        Registry registry,
        AutomationEngine automation,
        Favorites favorites,
        SmartFolderStore smartFolders)
    {
        if (!File.Exists(inputPath))
            throw new GuixuException("要导入的配置文件不存在。");
        ConfigExportBundle? bundle;
        try
        {
            bundle = JsonSerializer.Deserialize(File.ReadAllText(inputPath), GuixuJson.Compact.ConfigExportBundle);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            throw new GuixuException("读取配置文件失败：" + ex.Message);
        }
        if (bundle is null)
            throw new GuixuException("配置文件内容为空。");

        // 合并托管库（按 Id 去重更新）
        var mergedProfiles = registry.Profiles.ToList();
        foreach (var p in bundle.Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Path))
                continue;
            var idx = mergedProfiles.FindIndex(x => x.Id == p.Id);
            if (idx >= 0) mergedProfiles[idx] = p;
            else mergedProfiles.Add(p);
        }
        registry.Write(mergedProfiles);

        // 导入自动化与分流规则（出于安全考虑，导入的自动下载监测保持关闭，并保留本机已加密保存的 AI API Key）
        if (bundle.Automation is not null)
        {
            var existingAuto = automation.SettingsStore.Load();
            var imported = bundle.Automation;
            imported.DownloadWatchEnabled = false;
            imported.Ai ??= new AiDispatchConfig();
            if (string.IsNullOrWhiteSpace(imported.Ai.ApiKeyProtected) && !string.IsNullOrWhiteSpace(existingAuto.Ai.ApiKeyProtected))
            {
                imported.Ai.ApiKeyProtected = existingAuto.Ai.ApiKeyProtected;
                imported.Ai.ApiKeyHint = existingAuto.Ai.ApiKeyHint;
            }
            automation.SettingsStore.Save(imported);
        }

        // 导入监测来源（全部先停用，防止换机时误移动）
        var existingWatches = automation.WatchStore.LoadWatches();
        foreach (var w in bundle.Watches)
        {
            w.Enabled = false;
            existingWatches.RemoveAll(x => x.Id == w.Id);
            existingWatches.Add(w);
        }
        automation.WatchStore.SaveWatches(existingWatches);
        automation.Reload();

        // 合并收藏夹（只加存在的路径）
        var favAdded = 0;
        foreach (var fav in bundle.Favorites)
        {
            if (!string.IsNullOrWhiteSpace(fav) && Directory.Exists(fav))
            {
                favorites.Pin(fav);
                favAdded++;
            }
        }

        // 合并智能文件夹
        var existingSmart = smartFolders.List();
        foreach (var sf in bundle.SmartFolders)
        {
            existingSmart.RemoveAll(x => x.Id == sf.Id);
            existingSmart.Add(sf);
        }
        smartFolders.ReplaceAll(existingSmart);

        return new ConfigImportSummary(
            bundle.Profiles.Count,
            bundle.Automation?.DispatchRules.Count ?? 0,
            bundle.Watches.Count,
            favAdded,
            bundle.SmartFolders.Count);
    }
}
