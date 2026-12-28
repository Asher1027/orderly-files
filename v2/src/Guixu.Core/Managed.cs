using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Guixu.Core;

public sealed class Rule
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("match")] public string Match { get; set; } = "";

    public Rule Clone() => new() { Name = Name, Match = Match };
}

/// <summary>一个托管库：目标文件夹、分类标准和规则。</summary>
public sealed class Profile
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("standard")] public string Standard { get; set; } = "";
    [JsonPropertyName("rules")] public List<Rule> Rules { get; set; } = [];
    [JsonPropertyName("fallback")] public string Fallback { get; set; } = "";
    /// <summary>文件夹托管三档：index_only（仅索引，默认）、suggest（先建议）、auto（自动整理根目录新文件）。</summary>
    [JsonPropertyName("hosting")] public string? Hosting { get; set; }
    /// <summary>自动接收条件（供监控文件夹自动分流使用，如“类型=图片”“关键词=发票,合同”或“*”表示接收全部）。</summary>
    [JsonPropertyName("accept")] public string? Accept { get; set; }
    /// <summary>给 AI 看的自然语言说明（如“存放大学课程PPT、实验报告、作业”），自动分类前优先读取。</summary>
    [JsonPropertyName("ai_description")] public string? AiDescription { get; set; }
    /// <summary>扫描或 AI 分析得出的文件夹组织结构摘要。</summary>
    [JsonPropertyName("folder_summary")] public string? FolderSummary { get; set; }
    /// <summary>扫描识别出的用户已有分类子文件夹列表及各自概况。</summary>
    [JsonPropertyName("known_subfolders")] public List<FolderCategoryInfo>? KnownSubfolders { get; set; }
    /// <summary>是否优先沿用文件夹内已有的分类子目录（文档/图片等预设规则退居次要兜底）。</summary>
    [JsonPropertyName("prefer_existing_folders")] public bool? PreferExistingFolders { get; set; }
    /// <summary>为 true 时文件直接放入该目标文件夹根目录，不额外建子目录；为 false 时优先按已有目录或规则分子目录。</summary>
    [JsonPropertyName("flat")] public bool Flat { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>实际是否启用“优先沿用已有子目录/自然语言描述”模式（兼容旧配置）。</summary>
    [JsonIgnore]
    public bool EffectivePreferExistingFolders =>
        PreferExistingFolders ?? (!string.IsNullOrWhiteSpace(AiDescription) || KnownSubfolders is { Count: > 0 });

    public Profile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Path = Path,
        Standard = Standard,
        Rules = [.. Rules.Select(rule => rule.Clone())],
        Fallback = Fallback,
        Hosting = Hosting,
        Accept = Accept,
        AiDescription = AiDescription,
        FolderSummary = FolderSummary,
        KnownSubfolders = KnownSubfolders is null ? null : [.. KnownSubfolders.Select(s => s.Clone())],
        PreferExistingFolders = PreferExistingFolders,
        Flat = Flat,
        Extra = Extra is null ? null : new(Extra),
    };
}

public static class Standards
{
    public const string FileType = "文件类型";
    public const string Keyword = "文件名关键词";
    public const string Month = "修改月份";
    public const string Extension = "扩展名";
    public const string Combined = "组合条件";

    public static readonly IReadOnlyList<string> All = [FileType, Keyword, Month, Extension, Combined];
}

/// <summary>托管库的规则：确定性的、由用户定义的分类。移植自 1.4.0 的 managed.py。</summary>
public static partial class ManagedRules
{
    public static readonly IReadOnlyDictionary<string, Rule[]> Templates = new Dictionary<string, Rule[]>
    {
        ["学习资料"] = [new() { Name = "课程文档", Match = "扩展名=pdf,doc,docx,ppt,pptx" }, new() { Name = "课程图片", Match = "扩展名=jpg,jpeg,png" }],
        ["办公票据"] = [new() { Name = "合同", Match = "关键词=合同,协议;扩展名=pdf,doc,docx" }, new() { Name = "发票", Match = "关键词=发票,收据" }],
        ["项目资料"] = [new() { Name = "设计资料", Match = "关键词=设计,方案" }, new() { Name = "项目文档", Match = "扩展名=pdf,doc,docx,md" }],
    };

    private static readonly HashSet<string> ReservedNames = new(
        new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(1, 9).Select(n => $"COM{n}"))
            .Concat(Enumerable.Range(1, 9).Select(n => $"LPT{n}")));

    [GeneratedRegex("""[<>:"/\\|?*\x00-\x1f]""")]
    private static partial Regex InvalidCharacters();

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthPattern();

    public static string SafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name != name.Trim() || name.EndsWith('.') || InvalidCharacters().IsMatch(name))
            throw new GuixuException($"子文件夹名称无效：'{name}'");
        if (ReservedNames.Contains(name.Split('.')[0].ToUpperInvariant()))
            throw new GuixuException($"Windows 保留名称：{name}");
        return name;
    }

    public static List<Rule> Preset(string standard) => standard switch
    {
        Standards.FileType => [.. FileGroups.Groups.Select(group => new Rule { Name = group.Name, Match = string.Join(',', group.Extensions) })],
        Standards.Keyword => [new() { Name = "合同", Match = "合同,协议" }, new() { Name = "发票", Match = "发票,收据" }],
        Standards.Month => [new() { Name = DateTime.Now.ToString("yyyy-MM"), Match = DateTime.Now.ToString("yyyy-MM") }],
        Standards.Combined => [.. Templates["办公票据"].Select(rule => rule.Clone())],
        _ => [new() { Name = "PDF", Match = "pdf" }, new() { Name = "图片", Match = "jpg,png,webp" }],
    };

    public static List<string> SplitTerms(string value) =>
        [.. value.Split([',', '，', ';', '；', '\n']).Select(term => term.Trim().ToLowerInvariant()).Where(term => term.Length > 0)];

    /// <summary>解析“关键词=合同,协议;扩展名=pdf,docx”形式的组合条件；各条件之间为同时满足。</summary>
    public static Dictionary<string, List<string>> ParseConditions(string value)
    {
        var conditions = new Dictionary<string, List<string>>();
        foreach (var segment in value.Split([';', '；', '\n']))
        {
            if (segment.Trim().Length == 0)
                continue;
            var separator = segment.IndexOf('=');
            var key = (separator < 0 ? segment : segment[..separator]).Trim();
            var terms = separator < 0 ? [] : SplitTerms(segment[(separator + 1)..]);
            if (separator < 0 || key is not ("关键词" or "扩展名" or "月份") || conditions.ContainsKey(key) || terms.Count == 0)
                throw new GuixuException("组合条件格式示例：关键词=合同,协议;扩展名=pdf,docx");
            if (key == "月份" && terms.Any(term => !MonthPattern().IsMatch(term)))
                throw new GuixuException("月份请填写 YYYY-MM。");
            conditions[key] = terms;
        }
        if (conditions.Count == 0)
            throw new GuixuException("组合规则至少需要一个条件。");
        return conditions;
    }

    public static void CheckProfile(Profile profile)
    {
        if (!Standards.All.Contains(profile.Standard))
            throw new GuixuException("请选择分类标准。");
        var names = new HashSet<string>();
        foreach (var rule in profile.Rules)
        {
            if (!names.Add(SafeName(rule.Name).ToLowerInvariant()))
                throw new GuixuException("子文件夹名称不能重复。");
            var terms = SplitTerms(rule.Match);
            if (profile.Standard == Standards.Combined)
                RuleMatcher.Parse(rule.Match);
            if (profile.Standard == Standards.Month && terms.Any(term => !MonthPattern().IsMatch(term)))
                throw new GuixuException("月份请填写 YYYY-MM，例如 2026-09。");
        }
        if (profile.Hosting is not (null or "" or "index_only" or "suggest" or "auto"))
            throw new GuixuException("文件夹托管档位无效。");
        if (names.Contains(SafeName(profile.Fallback).ToLowerInvariant()))
            throw new GuixuException("未匹配文件夹需使用单独的名称。");
    }

    /// <summary>返回 (子文件夹名, 命中原因)。规则从上到下匹配，首条命中生效。</summary>
    public static (string Destination, string Reason) Classify(string source, Profile profile)
    {
        var name = System.IO.Path.GetFileName(source);
        var lowered = name.ToLowerInvariant();
        var extension = Files.Extension(name);
        var standard = profile.Standard;
        foreach (var rule in profile.Rules)
        {
            var terms = SplitTerms(rule.Match);
            bool matched;
            if (standard == Standards.Combined)
            {
                matched = RuleMatcher.Matches(source, rule.Match);
            }
            else if (standard == Standards.Keyword)
            {
                matched = terms.Any(lowered.Contains);
            }
            else
            {
                var value = standard == Standards.Month ? Month(source) : extension;
                matched = terms.Select(term => term.TrimStart('.')).Contains(value);
            }
            if (matched)
                return (rule.Name, $"{standard}：{rule.Match}");
        }
        return (profile.Fallback, "未命中规则，使用默认分类");
    }

    /// <summary>
    /// 迁移预览：把一个来源文件夹或一组文件归入托管库。只读磁盘。
    /// </summary>
    public static OrganizePlan TransferPlan(Profile profile, string? folder = null, IEnumerable<string>? files = null,
        bool recursive = false, string extensions = "", bool preserveTree = false)
    {
        CheckProfile(profile);
        var root = Paths.Resolve(profile.Path, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("托管目标不是文件夹。");
        var candidates = new List<string>();
        var skipped = new List<SkippedItem>();
        string? origin = null;
        if (!string.IsNullOrEmpty(folder))
        {
            origin = Paths.Resolve(folder, strict: true);
            if (!Directory.Exists(origin))
                throw new GuixuException("来源不是文件夹。");
            if (Paths.IsRelativeTo(origin, root) || Paths.IsRelativeTo(root, origin))
                throw new GuixuException("批量迁移的来源和目标不能相同或互相包含。请使用原位整理或选择独立文件夹。");
            if (recursive)
                Walk(origin, candidates, skipped);
            else
                candidates.AddRange(Directory.EnumerateFileSystemEntries(origin));
        }
        else
        {
            candidates.AddRange((files ?? []).Select(System.IO.Path.GetFullPath));
        }
        var allowed = SplitTerms(extensions).Select(term => term.TrimStart('.')).ToHashSet();
        var rows = new List<PlanRow>();
        var reserved = new HashSet<string>();
        var seen = new HashSet<string>();
        foreach (var candidate in candidates.OrderBy(path => path.ToLowerInvariant(), StringComparer.Ordinal))
        {
            if (!seen.Add(candidate.ToLowerInvariant()))
                continue;
            try
            {
                var reason = Files.SkipReason(candidate, allowed);
                if (reason.Length > 0)
                {
                    skipped.Add(new SkippedItem { Source = candidate, Reason = reason });
                    continue;
                }
                var source = Paths.Resolve(candidate, strict: true);
                var sourceDirectory = System.IO.Path.GetDirectoryName(source)!;
                var name = System.IO.Path.GetFileName(source);
                var (destination, matchReason) = Classify(source, profile);
                var directory = System.IO.Path.Combine(root, destination);
                if (preserveTree && origin is not null && !Paths.Same(origin, sourceDirectory))
                    directory = System.IO.Path.Combine(directory, System.IO.Path.GetRelativePath(origin, sourceDirectory));
                Paths.Validate(root, System.IO.Path.Combine(directory, name));
                if (Paths.Same(sourceDirectory, directory))
                {
                    skipped.Add(new SkippedItem { Source = source, Reason = "文件已在正确分类目录中" });
                    continue;
                }
                var target = Files.FreeTarget(directory, name, reserved, out var renamed);
                var signature = Files.Signature(source);
                rows.Add(new PlanRow
                {
                    Source = source,
                    SourceRoot = origin ?? sourceDirectory,
                    Target = target,
                    Signature = signature,
                    Size = signature[0],
                    Reason = matchReason,
                    Conflict = renamed ? "重名，已编号" : "无",
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                skipped.Add(new SkippedItem { Source = candidate, Reason = Errors.Text(exception) });
            }
        }
        return new OrganizePlan { Root = root, Rows = rows, SkippedItems = skipped };
    }

    /// <summary>把一次拖入的文件和文件夹合并成一份不重名的预览。</summary>
    public static OrganizePlan ImportPlan(Profile profile, IEnumerable<string> paths, bool recursive = false,
        string extensions = "", bool preserveTree = false)
    {
        var rows = new List<PlanRow>();
        var seen = new HashSet<string>();
        var reserved = new HashSet<string>();
        var skipped = new List<SkippedItem>();
        var root = Paths.Resolve(profile.Path, strict: true);
        foreach (var raw in paths)
        {
            var path = System.IO.Path.GetFullPath(raw);
            if (Files.IsLink(path))
            {
                skipped.Add(new SkippedItem { Source = path, Reason = "文件或目录链接，未处理" });
                continue;
            }
            if (!Files.Exists(path))
                throw new GuixuException($"路径不存在：{path}");
            var isFolder = Directory.Exists(path);
            var part = TransferPlan(profile, isFolder ? path : null, isFolder ? null : [path], recursive, extensions, preserveTree);
            skipped.AddRange(part.SkippedItems);
            foreach (var row in part.Rows)
            {
                if (!seen.Add(row.Source.ToLowerInvariant()))
                    continue;
                var name = System.IO.Path.GetFileName(row.Source);
                var directory = System.IO.Path.GetDirectoryName(row.Target)!;
                var target = row.Target;
                var number = 2;
                while (Files.Exists(target) || reserved.Contains(target.ToLowerInvariant()))
                {
                    target = System.IO.Path.Combine(directory, $"{Files.Stem(name)} ({number}){Files.Suffix(name)}");
                    number++;
                }
                row.Target = target;
                if (number > 2)
                    row.Conflict = "重名，已编号";
                reserved.Add(target.ToLowerInvariant());
                rows.Add(row);
            }
        }
        var unique = skipped.GroupBy(item => (item.Source.ToLowerInvariant(), item.Reason)).Select(group => group.Last()).ToList();
        return new OrganizePlan { Root = root, Rows = rows, SkippedItems = unique };
    }

    /// <summary>
    /// 文件夹托管：托管库根目录自身出现新文件时，按该库规则归入子文件夹（允许来源位于托管库根目录）。
    /// 子文件夹本身和隐藏文件自动跳过。
    /// </summary>
    public static OrganizePlan HostingPlan(Profile profile, IEnumerable<string>? files = null)
    {
        CheckProfile(profile);
        var root = Paths.Resolve(profile.Path, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("托管目录不存在。");
        var candidates = files is not null
            ? files.Select(System.IO.Path.GetFullPath)
            : Directory.EnumerateFiles(root);
        var rows = new List<PlanRow>();
        var skipped = new List<SkippedItem>();
        var reserved = new HashSet<string>();
        foreach (var candidate in candidates.OrderBy(path => path.ToLowerInvariant(), StringComparer.Ordinal))
        {
            try
            {
                var reason = Files.SkipReason(candidate);
                if (reason.Length > 0)
                {
                    skipped.Add(new SkippedItem { Source = candidate, Reason = reason });
                    continue;
                }
                var source = Paths.Resolve(candidate, strict: true);
                var sourceDirectory = System.IO.Path.GetDirectoryName(source)!;
                if (!Paths.Same(sourceDirectory, root))
                {
                    skipped.Add(new SkippedItem { Source = source, Reason = "不在托管库根目录" });
                    continue;
                }
                var name = System.IO.Path.GetFileName(source);
                var (destination, matchReason) = Classify(source, profile);
                var directory = System.IO.Path.Combine(root, destination);
                Paths.Validate(root, System.IO.Path.Combine(directory, name));
                var target = Files.FreeTarget(directory, name, reserved, out var renamed);
                var signature = Files.Signature(source);
                rows.Add(new PlanRow
                {
                    Source = source,
                    SourceRoot = root,
                    Target = target,
                    Signature = signature,
                    Size = signature[0],
                    Reason = matchReason,
                    Conflict = renamed ? "重名，已编号" : "无",
                });
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                skipped.Add(new SkippedItem { Source = candidate, Reason = Errors.Text(exception) });
            }
        }
        return new OrganizePlan { Root = root, Rows = rows, SkippedItems = skipped };
    }

    private static string Month(string source) => File.GetLastWriteTime(source).ToString("yyyy-MM");

    private static void Walk(string directory, List<string> files, List<SkippedItem> skipped)
    {
        files.AddRange(Directory.EnumerateFiles(directory));
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (System.IO.Path.GetFileName(child).StartsWith('.') || Files.IsLink(child))
                skipped.Add(new SkippedItem { Source = child, Reason = "隐藏目录或目录链接，未递归" });
            else
                Walk(child, files, skipped);
        }
    }
}

/// <summary>托管库清单，保存在一个带备份的 JSON 文件里。</summary>
public sealed class Registry
{
    private readonly SessionState _store;

    public string FilePath { get; }
    public List<Profile> Profiles { get; private set; }
    public string Warning { get; }

    public Registry(string path)
    {
        FilePath = path;
        _store = new SessionState(path, ValidProfiles);
        var data = _store.Read(null);
        Profiles = data is null ? [] : data.Deserialize(GuixuJson.Compact.ListProfile) ?? [];
        Warning = _store.Warning;
    }

    public static bool ValidProfiles(JsonNode? node)
    {
        if (node is not JsonArray array)
            return false;
        List<Profile> profiles;
        try
        {
            foreach (var entry in array)
            {
                if (entry is not JsonObject item || !new[] { "id", "name", "path", "standard", "fallback" }.All(key => IsString(item[key])))
                    return false;
                if (item["rules"] is not JsonArray rules || !rules.All(rule => rule is JsonObject fields && IsString(fields["name"]) && IsString(fields["match"])))
                    return false;
            }
            profiles = array.Deserialize(GuixuJson.Compact.ListProfile) ?? [];
        }
        catch (JsonException)
        {
            return false;
        }
        var ids = new HashSet<string>();
        var paths = new HashSet<string>();
        foreach (var profile in profiles)
        {
            if (profile.Id.Length == 0 || profile.Name.Length == 0 || !Path.IsPathFullyQualified(profile.Path))
                return false;
            try
            {
                ManagedRules.CheckProfile(profile);
            }
            catch (GuixuException)
            {
                return false;
            }
            if (!ids.Add(profile.Id) || !paths.Add(Paths.Key(profile.Path)))
                return false;
        }
        return true;
    }

    /// <summary>保存一个托管库。若目录已有用户子目录或启用“优先已有目录”，绝不向磁盘塞入空的预设子目录。</summary>
    public Profile Save(Profile profile)
    {
        ManagedRules.CheckProfile(profile);
        var root = Paths.Resolve(profile.Path);
        if (Profiles.Any(other => other.Id != profile.Id && Paths.Same(other.Path, root)))
            throw new GuixuException("这个文件夹已经被托管。");
        var hasDiskSubfolders = Directory.Exists(root)
            && Directory.EnumerateDirectories(root).Any(d => !Path.GetFileName(d).StartsWith('.'));
        var materializeRuleDirs = !profile.Flat && !profile.EffectivePreferExistingFolders && !hasDiskSubfolders && profile.Rules.Count > 0;
        if (materializeRuleDirs)
        {
            var names = profile.Rules.Select(rule => rule.Name).Append(profile.Fallback).ToList();
            foreach (var name in names)
            {
                var child = Path.Combine(root, name);
                Paths.Validate(root, Path.Combine(child, "__check__"));
                if (File.Exists(child))
                    throw new GuixuException($"存在同名文件，无法创建子文件夹：{name}");
            }
            Directory.CreateDirectory(root);
            foreach (var name in names)
                Directory.CreateDirectory(Path.Combine(root, name));
        }
        else
        {
            Directory.CreateDirectory(root);
        }
        var saved = profile.Clone();
        saved.Path = root;
        var next = Profiles.ToList();
        var existingIndex = next.FindIndex(other => other.Id == saved.Id);
        if (existingIndex >= 0)
            next[existingIndex] = saved;
        else
            next.Add(saved);
        Write(next);
        return saved;
    }

    public void Write(List<Profile> profiles)
    {
        _store.Save(JsonSerializer.SerializeToNode(profiles, GuixuJson.Compact.ListProfile)!);
        Profiles = profiles;
    }

    /// <summary>从清单中移除；磁盘上的文件夹和文件不动。</summary>
    public void Remove(string profileId) => Write([.. Profiles.Where(profile => profile.Id != profileId)]);

    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;
}
