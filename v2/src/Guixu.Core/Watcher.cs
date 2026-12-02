using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Guixu.Core;

/// <summary>一个被监测的来源文件夹。可选字段缺省时不写入文件，与 1.4.0 的格式一致。</summary>
public sealed class WatchConfig
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("profile_id")] public string ProfileId { get; set; } = "";
    [JsonPropertyName("enabled")] public bool? Enabled { get; set; }
    [JsonPropertyName("new_only")] public bool? NewOnly { get; set; }
    /// <summary>开启“仅新文件”时已存在的文件：路径键 → [卷序列号, 文件编号]。</summary>
    [JsonPropertyName("baseline")] public Dictionary<string, long[]>? Baseline { get; set; }
    /// <summary>撤销回来源的文件，不再被自动整理。</summary>
    [JsonPropertyName("excluded")] public List<string>? Excluded { get; set; }
    /// <summary>auto 自动整理，suggest 只给建议。</summary>
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class WatchStore : SessionState
{
    public WatchStore(string path) : base(path, ValidWatches)
    {
    }

    public static bool ValidWatches(JsonNode? node)
    {
        if (node is not JsonArray array)
            return false;
        var ids = new HashSet<string>();
        foreach (var entry in array)
        {
            if (entry is not JsonObject watch)
                return false;
            foreach (var key in new[] { "id", "source", "profile_id" })
            {
                if (!IsString(watch[key]) || watch[key]!.GetValue<string>().Length == 0)
                    return false;
            }
            if (!ids.Add(watch["id"]!.GetValue<string>()) || !Path.IsPathFullyQualified(watch["source"]!.GetValue<string>()))
                return false;
            if (watch.ContainsKey("excluded") && (watch["excluded"] is not JsonArray excluded || !excluded.All(IsString)))
                return false;
            if (watch.ContainsKey("baseline"))
            {
                if (watch["baseline"] is not JsonObject baseline)
                    return false;
                foreach (var (_, identity) in baseline)
                {
                    if (identity is not JsonArray { Count: 2 } pair || !pair.All(n => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number))
                        return false;
                }
            }
            foreach (var key in new[] { "enabled", "new_only" })
            {
                if (watch.ContainsKey(key) && !IsBoolean(watch[key]))
                    return false;
            }
            if (watch.ContainsKey("mode") && !(IsString(watch["mode"]) && watch["mode"]!.GetValue<string>() is "auto" or "suggest"))
                return false;
        }
        return true;
    }

    public List<WatchConfig> LoadWatches() =>
        Read(null) is { } data ? data.Deserialize(GuixuJson.Compact.ListWatchConfig) ?? [] : [];

    public void SaveWatches(List<WatchConfig> watches) =>
        Save(JsonSerializer.SerializeToNode(watches, GuixuJson.Compact.ListWatchConfig)!);
}

/// <summary>
/// 来源文件夹的检查逻辑：文件的大小和修改时间稳定一段时间后才交给整理；
/// 跳过临时文件、基线内的旧文件和排除清单；多个来源轮流处理。
/// 这里只做判断，由调用方决定何时触发（定时轮询或系统变更通知）。
/// </summary>
public sealed class WatchScanner(double settleSeconds = 4, double retrySeconds = 60, Func<double>? clock = null)
{
    private readonly Func<double> _clock = clock ?? (() => Environment.TickCount64 / 1000.0);
    private readonly Dictionary<(string Watch, string Path), ((long Size, long Mtime) Signature, double Since)> _observed = [];
    private readonly Dictionary<(string Watch, string Path), double> _attempted = [];
    private string? _lastWatch;

    public static Dictionary<string, long[]> Baseline(string source)
    {
        var result = new Dictionary<string, long[]>();
        foreach (var path in Directory.EnumerateFiles(source))
        {
            var stat = Files.Stat(path);
            if (!stat.IsDirectory && !stat.IsReparsePoint)
                result[Paths.Key(path)] = [stat.Device, stat.FileId];
        }
        return result;
    }

    /// <summary>返回至多一个来源及其已稳定的文件（每次最多 50 个）；没有时返回 null。</summary>
    public (WatchConfig Watch, List<string> Paths)? Ready(IReadOnlyList<WatchConfig> watches)
    {
        var now = _clock();
        var found = new List<(WatchConfig Watch, List<string> Paths)>();
        var live = new HashSet<(string, string)>();
        foreach (var watch in watches)
        {
            if (watch.Enabled != true)
                continue;
            if (!Directory.Exists(watch.Source) || Files.IsLink(watch.Source))
                continue;
            List<FileInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(watch.Source).EnumerateFiles()];
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                continue;
            }
            var candidates = new List<string>();
            foreach (var entry in entries)
            {
                if (entry.Name.StartsWith('.') || Files.Suffix(entry.Name).ToLowerInvariant() is ".tmp" or ".part" or ".crdownload")
                    continue;
                (long Size, long Mtime) signature;
                var normalized = Paths.Key(entry.FullName);
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    signature = (entry.Length, entry.LastWriteTimeUtc.Ticks);
                    if (watch.Excluded?.Contains(normalized) == true)
                        continue;
                    if (watch.NewOnly == true && watch.Baseline is not null && watch.Baseline.TryGetValue(normalized, out var identity))
                    {
                        var stat = Files.Stat(entry.FullName);
                        if (identity.Length == 2 && identity[0] == stat.Device && identity[1] == stat.FileId)
                            continue;
                    }
                }
                catch (Exception exception) when (Errors.IsExpected(exception))
                {
                    continue;
                }
                var key = (watch.Id, normalized);
                live.Add(key);
                if (!_observed.TryGetValue(key, out var previous) || previous.Signature != signature)
                {
                    _observed[key] = (signature, now);
                    _attempted.Remove(key);
                    continue;
                }
                var attempted = _attempted.TryGetValue(key, out var last);
                if (now - previous.Since >= settleSeconds && (!attempted || now - last >= retrySeconds))
                    candidates.Add(entry.FullName);
            }
            if (candidates.Count > 0)
                found.Add((watch, candidates.Take(50).ToList()));
        }
        foreach (var key in _observed.Keys.Where(key => !live.Contains(key)).ToList())
        {
            _observed.Remove(key);
            _attempted.Remove(key);
        }
        if (found.Count == 0)
            return null;
        var order = watches.Select(watch => watch.Id).ToList();
        var lastIndex = _lastWatch is null ? -1 : order.IndexOf(_lastWatch);
        var start = lastIndex >= 0 ? (lastIndex + 1) % order.Count : 0;
        int Rank(string id) => ((order.IndexOf(id) - start) % order.Count + order.Count) % order.Count;
        var selected = found.MinBy(pair => Rank(pair.Watch.Id));
        _lastWatch = selected.Watch.Id;
        return selected;
    }

    public void MarkAttempted(WatchConfig watch, IEnumerable<string> paths)
    {
        var now = _clock();
        foreach (var path in paths)
            _attempted[(watch.Id, Paths.Key(path))] = now;
    }
}
