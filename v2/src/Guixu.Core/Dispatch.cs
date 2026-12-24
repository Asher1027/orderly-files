using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

/// <summary>
/// 一条分流规则：决定下载或拖入的文件进哪个库（或原位归入类型子文件夹），以及是直接归位、先给建议还是延迟 N 分钟。
/// 规则从上到下匹配，首条命中生效；全部未命中时文件留在原处，不乱挪动。
/// </summary>
public sealed class DispatchRule
{
    /// <summary>内置目标编号：没有指定外部托管库时，按文件类型归入所在文件夹的子目录。</summary>
    public const string InPlaceTarget = "@inplace";
    /// <summary>监控目录目标编号：按已设定的全部目标文件夹与分流规则自动分流。</summary>
    public const string AutoDispatchTarget = "@dispatch";

    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("condition")] public string Condition { get; set; } = "";
    [JsonPropertyName("target_library_id")] public string TargetLibraryId { get; set; } = InPlaceTarget;
    /// <summary>auto 直接归位，suggest 只进建议中心，delay 延迟 DelayMinutes 分钟后归位。</summary>
    [JsonPropertyName("action")] public string Action { get; set; } = "suggest";
    [JsonPropertyName("delay_minutes")] public int DelayMinutes { get; set; } = 30;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    public DispatchRule Clone() => new()
    {
        Id = Id, Name = Name, Condition = Condition, TargetLibraryId = TargetLibraryId,
        Action = Action, DelayMinutes = DelayMinutes, Enabled = Enabled,
    };
}

/// <summary>悬浮球在单个显示器上的记忆位置：支持贴边半隐藏或自由坐标。</summary>
public sealed class BallPlacement
{
    /// <summary>left、right、top 或 none。</summary>
    [JsonPropertyName("edge")] public string Edge { get; set; } = "right";
    /// <summary>沿工作区高度（或顶部贴边时沿宽度）的相对位置 0..1，分辨率/缩放变化后仍落在合理位置。</summary>
    [JsonPropertyName("ratio")] public double Ratio { get; set; } = 0.5;
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("docked")] public bool Docked { get; set; } = true;
}

/// <summary>自动化与后台常驻设置，保存在数据目录的 automation.json。</summary>
public sealed partial class AutomationSettings
{
    [JsonPropertyName("download_watch_enabled")] public bool DownloadWatchEnabled { get; set; }
    [JsonPropertyName("download_folder")] public string? DownloadFolder { get; set; }
    /// <summary>suggest 先给建议（默认），auto 直接归位。</summary>
    [JsonPropertyName("download_mode")] public string DownloadMode { get; set; } = "suggest";
    /// <summary>拖入自动分类时是否直接归位（默认首次展示预览，勾选后直接整理）。</summary>
    [JsonPropertyName("direct_drop_auto")] public bool DirectDropAuto { get; set; }
    /// <summary>关闭主窗口时最小化到托盘继续后台监测。</summary>
    [JsonPropertyName("close_to_tray")] public bool CloseToTray { get; set; } = true;
    [JsonPropertyName("close_prompt_shown")] public bool ClosePromptShown { get; set; }
    [JsonPropertyName("auto_start")] public bool AutoStart { get; set; }
    [JsonPropertyName("notifications_enabled")] public bool NotificationsEnabled { get; set; } = true;
    [JsonPropertyName("do_not_disturb")] public bool DoNotDisturb { get; set; }
    /// <summary>是否显示桌面悬浮球（默认开启）。</summary>
    [JsonPropertyName("ball_enabled")] public bool BallEnabled { get; set; } = true;
    /// <summary>悬浮球“收集箱（稍后处理）”文件夹路径；留空时使用“下载\收集箱”。</summary>
    [JsonPropertyName("inbox_folder")] public string? InboxFolder { get; set; }
    /// <summary>全局快速搜索热键，默认 Alt+S。</summary>
    [JsonPropertyName("search_hotkey")] public string SearchHotkey { get; set; } = HotkeyParser.DefaultHotkey;
    /// <summary>是否已初始化过默认全局搜索范围。</summary>
    [JsonPropertyName("index_initialized")] public bool IndexInitialized { get; set; }
    /// <summary>回收区保留天数（默认 30 天，可选 7 / 30 / 90）。</summary>
    [JsonPropertyName("recycle_keep_days")] public int RecycleKeepDays { get; set; } = 30;
    /// <summary>是否在系统文件夹右键菜单中添加“用归序打开”。</summary>
    [JsonPropertyName("context_menu_enabled")] public bool ContextMenuEnabled { get; set; }
    /// <summary>是否已展示过首次启动三步引导。</summary>
    [JsonPropertyName("onboarding_shown")] public bool OnboardingShown { get; set; }
    /// <summary>最近使用的托管库编号（悬浮球展开时展示前两个有效库）。</summary>
    [JsonPropertyName("recent_library_ids")] public List<string> RecentLibraryIds { get; set; } = [];
    /// <summary>各显示器上的悬浮球位置记忆（按显示器设备名保存）。</summary>
    [JsonPropertyName("ball_placements")] public Dictionary<string, BallPlacement> BallPlacements { get; set; } = [];
    [JsonPropertyName("ball_last_monitor")] public string? BallLastMonitor { get; set; }
    /// <summary>暂停自动整理截止时间（UTC ISO 字符串，或 "forever"）。</summary>
    [JsonPropertyName("paused_until_utc")] public string? PausedUntilUtc { get; set; }
    /// <summary>撤销回下载文件夹的文件路径键，不再自动整理。</summary>
    [JsonPropertyName("download_excluded")] public List<string> DownloadExcluded { get; set; } = [];
    [JsonPropertyName("dispatch_rules")] public List<DispatchRule> DispatchRules { get; set; } = [];
    /// <summary>AI 智能分流配置（通用 OpenAI 兼容接口 + DPAPI 加密 API Key）。</summary>
    [JsonPropertyName("ai")] public AiDispatchConfig Ai { get; set; } = new();

    public bool IsPaused(DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(PausedUntilUtc))
            return false;
        if (PausedUntilUtc == "forever")
            return true;
        return DateTimeOffset.TryParse(PausedUntilUtc, out var until) && now < until;
    }

    public string ResolvedDownloadFolder() =>
        !string.IsNullOrWhiteSpace(DownloadFolder) && Directory.Exists(DownloadFolder)
            ? DownloadFolder
            : KnownDownloadsFolder() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public string ResolvedInboxFolder() =>
        !string.IsNullOrWhiteSpace(InboxFolder) ? Path.GetFullPath(InboxFolder) : Path.Combine(ResolvedDownloadFolder(), "收集箱");

    public void TouchRecentLibrary(string? libraryId)
    {
        if (string.IsNullOrWhiteSpace(libraryId) || libraryId == DispatchRule.InPlaceTarget)
            return;
        RecentLibraryIds.RemoveAll(id => string.Equals(id, libraryId, StringComparison.OrdinalIgnoreCase));
        RecentLibraryIds.Insert(0, libraryId);
        if (RecentLibraryIds.Count > 6)
            RecentLibraryIds.RemoveRange(6, RecentLibraryIds.Count - 6);
    }

    public List<Profile> RecentLibraries(IReadOnlyList<Profile> profiles, int max = 2)
    {
        var ordered = new List<Profile>(max);
        foreach (var id in RecentLibraryIds)
        {
            if (profiles.FirstOrDefault(p => p.Id == id && Directory.Exists(p.Path)) is { } match && !ordered.Contains(match))
                ordered.Add(match);
            if (ordered.Count >= max)
                return ordered;
        }
        foreach (var profile in profiles)
        {
            if (Directory.Exists(profile.Path) && !ordered.Contains(profile))
                ordered.Add(profile);
            if (ordered.Count >= max)
                break;
        }
        return ordered;
    }

    public static string? KnownDownloadsFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(id, 0, 0, out var pointer) != 0)
            return null;
        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>首次还没有任何分流规则时提供的默认预设：安装包延迟 30 分钟，常见文档、表格、图片、压缩包按类型归位。</summary>
    public static List<DispatchRule> DefaultRules(IReadOnlyList<Profile> profiles)
    {
        string Pick(string keyword) =>
            profiles.FirstOrDefault(p => p.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase))?.Id ?? DispatchRule.InPlaceTarget;
        return
        [
            new() { Id = "preset-installer", Name = "安装包延迟整理", Condition = "扩展名=exe,msi,msix", TargetLibraryId = DispatchRule.InPlaceTarget, Action = "delay", DelayMinutes = 30 },
            new() { Id = "preset-finance", Name = "票据与合同", Condition = "关键词=发票,收据,合同,协议", TargetLibraryId = Pick("工作"), Action = "auto" },
            new() { Id = "preset-image", Name = "图片", Condition = "类型=图片", TargetLibraryId = Pick("图片"), Action = "auto" },
            new() { Id = "preset-doc", Name = "文档与演示", Condition = "类型=文档,表格,演示文稿", TargetLibraryId = Pick("工作"), Action = "auto" },
            new() { Id = "preset-archive", Name = "压缩包", Condition = "类型=压缩包", TargetLibraryId = DispatchRule.InPlaceTarget, Action = "suggest" },
        ];
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}

public sealed partial class AutomationSettingsStore(string filePath)
{
    private readonly Lock _gate = new();

    public AutomationSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(filePath))
                    return new AutomationSettings();
                return JsonSerializer.Deserialize(File.ReadAllText(filePath), GuixuJson.Compact.AutomationSettings) ?? new AutomationSettings();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return new AutomationSettings();
            }
        }
    }

    public void Save(AutomationSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.SearchHotkey))
        {
            if (!HotkeyParser.TryParse(settings.SearchHotkey, out var parsedHotkey, out var hotkeyError))
                throw new GuixuException(hotkeyError!);
            settings.SearchHotkey = parsedHotkey.Canonical;
        }
        else
        {
            settings.SearchHotkey = HotkeyParser.DefaultHotkey;
        }
        foreach (var rule in settings.DispatchRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Name))
                throw new GuixuException("分流规则需要填写名称。");
            RuleMatcher.Parse(rule.Condition);
            if (rule.Action is not ("auto" or "suggest" or "delay"))
                throw new GuixuException($"未知的分流动作：{rule.Action}");
            if (rule.Action == "delay" && rule.DelayMinutes is < 1 or > 10080)
                throw new GuixuException("延迟时间请设在 1 到 10080 分钟之间。");
            if (string.IsNullOrWhiteSpace(rule.Id))
                rule.Id = Guid.NewGuid().ToString("N")[..10];
        }
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temp = filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, GuixuJson.Indented.AutomationSettings));
            File.Move(temp, filePath, overwrite: true);
        }
    }
}

/// <summary>规则试运行的一行结果：全程只读，显示每个文件会去哪里、为什么去那里。</summary>
public sealed record SimulationRow(
    string Source,
    string MatchedRule,
    string TargetLabel,
    string TargetPath,
    string Action,
    int DelayMinutes,
    string Reason,
    bool ByAi = false,
    double? Confidence = null);

/// <summary>分流与试运行规划器：不改动磁盘。</summary>
public static class DispatchPlanner
{
    public sealed record Decision(
        DispatchRule? Rule,
        Profile? Library,
        string TargetRoot,
        string TargetDirectory,
        string Action,
        int DelayMinutes,
        string Reason,
        bool ByAi = false,
        double? Confidence = null);

    public static Decision Evaluate(string filePath, AutomationSettings settings, IReadOnlyList<Profile> profiles, DateTimeOffset? now = null)
    {
        var sourceDir = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        var hasCustomTargetAccept = profiles.Any(p => Directory.Exists(p.Path) && (!string.IsNullOrWhiteSpace(p.Accept) || settings.Ai.Enabled));

        Decision? TryRule(DispatchRule rule)
        {
            if (!rule.Enabled || !RuleMatcher.Matches(filePath, rule.Condition, now))
                return null;
            Profile? library = null;
            string targetRoot, targetDir, subReason;
            if (rule.TargetLibraryId != DispatchRule.InPlaceTarget)
            {
                library = profiles.FirstOrDefault(p => p.Id == rule.TargetLibraryId);
                if (library is null || !Directory.Exists(library.Path))
                    return null;
                targetRoot = Paths.Resolve(library.Path);
                if (library.Flat)
                {
                    targetDir = targetRoot;
                    subReason = $"{rule.Name}（{rule.Condition}）→ {library.Name}";
                }
                else
                {
                    var (sub, why) = ManagedRules.Classify(filePath, library);
                    targetDir = Path.Combine(targetRoot, sub);
                    subReason = $"{rule.Name}（{rule.Condition}）→ {library.Name} › {sub}（{why}）";
                }
            }
            else
            {
                targetRoot = sourceDir;
                var group = FileGroups.Of(Files.Extension(Path.GetFileName(filePath)));
                targetDir = Path.Combine(sourceDir, group);
                subReason = $"{rule.Name}（{rule.Condition}）→ {group}";
            }
            var action = settings.DownloadMode == "suggest" && rule.Action == "auto" ? "suggest" : rule.Action;
            return new Decision(rule, library, targetRoot, targetDir, action, rule.DelayMinutes, subReason);
        }

        // 1. 用户显式创建的高级分流规则（非默认 preset-*）优先匹配
        foreach (var rule in settings.DispatchRules.Where(r => !r.Id.StartsWith("preset-", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryRule(rule) is { } matched)
                return matched;
        }

        // 2. 用户设定的“目标文件夹”自动接收条件（先匹配具体条件，最后匹配“* / 全部”兜底目标）
        var orderedProfiles = profiles
            .Where(p => !string.IsNullOrWhiteSpace(p.Accept) && Directory.Exists(p.Path))
            .OrderBy(p => p.Accept!.Trim() is "*" or "全部" ? 1 : 0);
        foreach (var profile in orderedProfiles)
        {
            var accept = profile.Accept!.Trim();
            var matches = accept is "*" or "全部" || RuleMatcher.Matches(filePath, accept, now);
            if (!matches)
                continue;
            var targetRoot = Paths.Resolve(profile.Path);
            string targetDir, reason;
            if (profile.Flat)
            {
                targetDir = targetRoot;
                reason = $"目标文件夹「{profile.Name}」（{accept}）";
            }
            else
            {
                var (sub, why) = ManagedRules.Classify(filePath, profile);
                targetDir = Path.Combine(targetRoot, sub);
                reason = $"目标文件夹「{profile.Name}」› {sub}（{why}）";
            }
            var action = settings.DownloadMode == "suggest" ? "suggest" : "auto";
            var syntheticRule = new DispatchRule
            {
                Id = "target-" + profile.Id,
                Name = profile.Name,
                Condition = accept,
                TargetLibraryId = profile.Id,
                Action = "auto",
                Enabled = true,
            };
            return new Decision(syntheticRule, profile, targetRoot, targetDir, action, 0, reason);
        }

        // 3. 若用户未配置任何自定义目标文件夹接收条件，沿用默认预设分流规则
        if (!hasCustomTargetAccept)
        {
            var fallbackRules = settings.DispatchRules.Count > 0 ? settings.DispatchRules : AutomationSettings.DefaultRules(profiles);
            foreach (var rule in fallbackRules)
            {
                if (TryRule(rule) is { } matched)
                    return matched;
            }
        }

        return new Decision(null, null, sourceDir, sourceDir, "stay", 0, "未命中任何目标文件夹或分流规则，留在原处");
    }

    /// <summary>
    /// 批量分流评估：支持 hybrid（规则先秒分，未命中交 AI 批量分析）和 ai_first（AI 优先分析，未命中或失败回退规则）。
    /// </summary>
    public static Dictionary<string, Decision> EvaluateBatch(
        IReadOnlyList<string> filePaths,
        AutomationSettings settings,
        IReadOnlyList<Profile> profiles,
        AiRouter? aiRouter = null,
        DateTimeOffset? now = null,
        bool bypassAiCache = false)
    {
        var results = new Dictionary<string, Decision>(StringComparer.OrdinalIgnoreCase);
        if (filePaths.Count == 0)
            return results;

        var aiConfig = settings.Ai ?? new AiDispatchConfig();
        var aiReady = aiRouter is not null && AiRouter.IsReady(aiConfig, out _);
        var aiFirst = aiReady && string.Equals(aiConfig.Strategy, "ai_first", StringComparison.OrdinalIgnoreCase);

        Decision? ToAiDecision(string filePath, AiFileDecision ai)
        {
            if (string.Equals(ai.TargetLibraryId, AiRouter.StayTarget, StringComparison.OrdinalIgnoreCase) || ai.Confidence < 0.35)
                return null;
            var profile = profiles.FirstOrDefault(p => string.Equals(p.Id, ai.TargetLibraryId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(p.Path));
            if (profile is null)
                return null;
            var targetRoot = Paths.Resolve(profile.Path);
            string targetDir;
            if (profile.Flat)
            {
                targetDir = targetRoot;
            }
            else
            {
                var (sub, _) = ManagedRules.Classify(filePath, profile);
                targetDir = Path.Combine(targetRoot, sub);
            }
            var threshold = Math.Clamp(aiConfig.ConfidenceThreshold, 0.35, 0.99);
            var pct = (int)Math.Round(ai.Confidence * 100);
            var action = settings.DownloadMode == "suggest" || ai.Confidence < threshold ? "suggest" : "auto";
            var syntheticRule = new DispatchRule
            {
                Id = "ai-" + profile.Id,
                Name = $"AI → {profile.Name}",
                Condition = "AI 语义分析",
                TargetLibraryId = profile.Id,
                Action = action,
                Enabled = true,
            };
            var reason = $"AI（{pct}%）：{ai.Reason}";
            return new Decision(syntheticRule, profile, targetRoot, targetDir, action, 0, reason, ByAi: true, Confidence: ai.Confidence);
        }

        if (aiFirst)
        {
            var aiMap = aiRouter!.ClassifyBatch(filePaths, profiles, aiConfig, bypassCache: bypassAiCache);
            foreach (var filePath in filePaths)
            {
                if (aiMap.TryGetValue(filePath, out var aiRes) && ToAiDecision(filePath, aiRes) is { } aiDecision)
                {
                    results[filePath] = aiDecision;
                    continue;
                }
                var fallback = Evaluate(filePath, settings, profiles, now);
                if (fallback.Action == "stay" && aiMap.TryGetValue(filePath, out var stayAi) && !string.IsNullOrWhiteSpace(stayAi.Reason))
                    fallback = fallback with { Reason = $"AI 分析：{stayAi.Reason}", ByAi = true, Confidence = stayAi.Confidence };
                results[filePath] = fallback;
            }
            return results;
        }

        // hybrid（默认）：精确规则先秒分，未命中的文件一次性打包交由 AI 分析
        var unmatched = new List<string>();
        foreach (var filePath in filePaths)
        {
            var d = Evaluate(filePath, settings, profiles, now);
            results[filePath] = d;
            if (d.Action == "stay")
                unmatched.Add(filePath);
        }

        if (unmatched.Count > 0 && aiReady)
        {
            var aiMap = aiRouter!.ClassifyBatch(unmatched, profiles, aiConfig, bypassCache: bypassAiCache);
            foreach (var filePath in unmatched)
            {
                if (!aiMap.TryGetValue(filePath, out var aiRes))
                    continue;
                if (ToAiDecision(filePath, aiRes) is { } aiDecision)
                    results[filePath] = aiDecision;
                else if (!string.IsNullOrWhiteSpace(aiRes.Reason))
                    results[filePath] = results[filePath] with { Reason = $"AI 分析：{aiRes.Reason}", ByAi = true, Confidence = aiRes.Confidence };
            }
        }
        return results;
    }

    /// <summary>对一个文件夹模拟一遍分流规则（含 AI 分析）或某个托管库的规则，返回逐个文件的去向。</summary>
    public static List<SimulationRow> Simulate(
        string folder,
        AutomationSettings settings,
        IReadOnlyList<Profile> profiles,
        string? profileId = null,
        DateTimeOffset? now = null,
        AiRouter? aiRouter = null,
        bool useAi = true)
    {
        var root = Paths.Resolve(folder, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("要试运行的文件夹不存在。");
        var results = new List<SimulationRow>();
        var reserved = new HashSet<string>();
        var selectedProfile = string.IsNullOrWhiteSpace(profileId) ? null : profiles.FirstOrDefault(p => p.Id == profileId);
        var entries = new DirectoryInfo(root).EnumerateFileSystemInfos()
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .Where(e => !e.Name.StartsWith('.') && Files.Suffix(e.Name).ToLowerInvariant() is not (".tmp" or ".part" or ".crdownload"))
            .ToList();

        Dictionary<string, Decision>? batchDecisions = null;
        if (selectedProfile is null)
        {
            var candidateFiles = entries
                .Where(e => (e.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                .Select(e => e.FullName)
                .ToList();
            batchDecisions = EvaluateBatch(candidateFiles, settings, profiles, useAi ? aiRouter : null, now, bypassAiCache: true);
        }

        foreach (var entry in entries)
        {
            if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                results.Add(new SimulationRow(entry.FullName, "—", "留在原处", entry.FullName, "skip", 0, "子文件夹默认不自动移动"));
                continue;
            }
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                results.Add(new SimulationRow(entry.FullName, "—", "跳过", entry.FullName, "skip", 0, "链接或按需云文件默认跳过"));
                continue;
            }
            if (selectedProfile is not null)
            {
                var libRoot = Paths.Resolve(selectedProfile.Path);
                var (sub, why) = ManagedRules.Classify(entry.FullName, selectedProfile);
                var dir = selectedProfile.Flat ? libRoot : Path.Combine(libRoot, sub);
                if (Paths.Same(Path.GetDirectoryName(entry.FullName)!, dir))
                {
                    results.Add(new SimulationRow(entry.FullName, selectedProfile.Name, "已在目标中", entry.FullName, "stay", 0, "文件已在正确分类目录中"));
                    continue;
                }
                var target = Files.FreeTarget(dir, entry.Name, reserved, out _);
                var action = selectedProfile.Hosting == "auto" ? "auto" : "suggest";
                var label = selectedProfile.Flat ? selectedProfile.Name : $"{selectedProfile.Name} › {sub}";
                results.Add(new SimulationRow(entry.FullName, selectedProfile.Name, label, target, action, 0, why));
            }
            else
            {
                var decision = batchDecisions!.TryGetValue(entry.FullName, out var found)
                    ? found
                    : Evaluate(entry.FullName, settings, profiles, now);
                if (decision.Action == "stay" || Paths.Same(Path.GetDirectoryName(entry.FullName)!, decision.TargetDirectory))
                {
                    results.Add(new SimulationRow(entry.FullName, decision.Rule?.Name ?? (decision.ByAi ? "AI" : "兜底"), "留在原处", entry.FullName, "stay", 0, decision.Reason, decision.ByAi, decision.Confidence));
                    continue;
                }
                var target = Files.FreeTarget(decision.TargetDirectory, entry.Name, reserved, out _);
                var label = decision.Library is not null
                    ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetFileName(decision.TargetDirectory)}")
                    : Path.GetFileName(decision.TargetDirectory);
                results.Add(new SimulationRow(entry.FullName, decision.Rule?.Name ?? "", label, target, decision.Action, decision.DelayMinutes, decision.Reason, decision.ByAi, decision.Confidence));
            }
        }
        return results;
    }
}
