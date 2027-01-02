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
    /// <summary>默认终端与 PowerShell 宿主偏好（auto / wt / pwsh / powershell / cmd）。</summary>
    [JsonPropertyName("preferred_terminal")] public string PreferredTerminal { get; set; } = "auto";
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
    double? Confidence = null,
    bool NeedsUserInput = false,
    string? PreReadSnippet = null);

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
        double? Confidence = null,
        bool NeedsUserInput = false,
        string? PreReadSnippet = null);

    private static readonly HashSet<string> GenericCategoryNames =
        new(FileGroups.Groups.Select(g => g.Name).Append("其他"), StringComparer.OrdinalIgnoreCase);

    private static bool TryValidateTargetPath(string root, string dir, string fileName)
    {
        try
        {
            Paths.Validate(root, Path.Combine(dir, fileName));
            return true;
        }
        catch (Exception ex) when (Errors.IsExpected(ex))
        {
            return false;
        }
    }

    private static string? MaybePreRead(string filePath, AutomationSettings settings) =>
        (settings.Ai?.ReadSnippet ?? true) ? FilePreReader.Read(filePath) : null;

    /// <summary>
    /// 在目标托管库内决定子目录：优先采用 AI 指定的已有子目录 → 本地自然语言/已有目录匹配 → 显式非泛化规则 → 次要预设兜底；
    /// 当文件夹已有用户分类目录且启用优先已有目录时，拒绝 AI 幻觉返回的泛化名（文档/图片/其他），不确定则标记 uncertain=true 交用户处理。
    /// </summary>
    internal static (string TargetDirectory, string? Detail, bool Uncertain, bool NeedsNewFolderConfirm) ResolveSubfolderInProfile(
        string filePath,
        Profile profile,
        string? aiSubfolder,
        string? preReadSnippet,
        FolderStructureSnapshot? cachedSnapshot = null)
    {
        var targetRoot = Paths.Resolve(profile.Path);
        if (profile.Flat)
            return (targetRoot, null, false, false);

        var fileName = Path.GetFileName(filePath);
        var snap = cachedSnapshot ?? FolderStructureScanner.Scan(targetRoot, existingSummaries: profile.KnownSubfolders);

        // 1. AI 已明确选定子目录：优先对齐磁盘上已有的同名目录，防止幻觉退回“文档/图片/其他”
        if (!string.IsNullOrWhiteSpace(aiSubfolder))
        {
            var matchedExisting = snap.Subfolders.FirstOrDefault(s => string.Equals(s.Name, aiSubfolder, StringComparison.OrdinalIgnoreCase));
            if (matchedExisting is not null)
            {
                var dir = Path.Combine(targetRoot, matchedExisting.Name);
                if (!TryValidateTargetPath(targetRoot, dir, fileName))
                    return (targetRoot, "目标子目录路径校验未通过（可能为链接或受限路径）", true, false);
                return (dir, $"已有目录「{matchedExisting.Name}」", false, false);
            }
            if (profile.EffectivePreferExistingFolders && snap.HasExistingCategories)
            {
                if (GenericCategoryNames.Contains(aiSubfolder) || string.Equals(aiSubfolder, profile.Fallback, StringComparison.OrdinalIgnoreCase))
                    return (targetRoot, $"AI 建议的「{aiSubfolder}」不在已有分类目录中，已拦截交你补充处理", true, false);
                var proposedDir = Path.Combine(targetRoot, aiSubfolder);
                if (!TryValidateTargetPath(targetRoot, proposedDir, fileName))
                    return (targetRoot, "AI 建议的新子目录路径校验未通过", true, false);
                return (proposedDir, $"建议新建子目录「{aiSubfolder}」（待确认）", false, true);
            }
            var rawDir = Path.Combine(targetRoot, aiSubfolder);
            if (!TryValidateTargetPath(targetRoot, rawDir, fileName))
                return (targetRoot, "目标子目录路径校验未通过", true, false);
            return (rawDir, aiSubfolder, false, false);
        }

        // 2. 优先匹配用户已有的分类子目录（结合自然语言描述与文件预读内容）
        if (profile.EffectivePreferExistingFolders && snap.HasExistingCategories)
        {
            var localMatch = LocalSmartClassifier.ClassifyIntoExistingFolders(filePath, profile, snap, preReadSnippet);
            if (localMatch is not null)
            {
                var dir = Path.Combine(targetRoot, localMatch.Subfolder);
                if (!TryValidateTargetPath(targetRoot, dir, fileName))
                    return (targetRoot, "匹配到的已有子目录路径校验未通过", true, false);
                return (dir, localMatch.Reason, false, false);
            }

            // 次要检查：仅允许显式自定义规则（非默认“文档/图片”类型规则且非回退到 Fallback）
            if (profile.Rules.Count > 0 && profile.Standard != Standards.FileType)
            {
                var (sub, why) = ManagedRules.Classify(filePath, profile);
                if (!string.Equals(sub, profile.Fallback, StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.Combine(targetRoot, sub);
                    if (!TryValidateTargetPath(targetRoot, dir, fileName))
                        return (targetRoot, "规则目标子目录路径校验未通过", true, false);
                    return (dir, why, false, false);
                }
            }

            // 无确定结果：不要硬塞进泛化“文档/图片/其他”，交由用户补充处理
            return (targetRoot, "未在已有分类目录中找到确定匹配", true, false);
        }

        // 3. 若用户写了自然语言描述且没有设置显式规则，不要盲目落入“其他”，交由用户补充处理
        if (profile.Rules.Count == 0 && !string.IsNullOrWhiteSpace(profile.AiDescription))
            return (targetRoot, "根据自然语言描述未找到确定分类", true, false);

        // 4. 次要兜底：原有托管库规则
        var (fallbackSub, fallbackWhy) = ManagedRules.Classify(filePath, profile);
        var fallbackDir = Path.Combine(targetRoot, fallbackSub);
        if (!TryValidateTargetPath(targetRoot, fallbackDir, fileName))
            return (targetRoot, "默认分类目录路径校验未通过", true, false);
        return (fallbackDir, fallbackWhy, false, false);
    }

    private static bool IsCatchAllAccept(string? accept) =>
        (accept ?? "").Trim() is "*" or "全部";

    private static bool IsBroadTypeAccept(string? accept)
    {
        var trimmed = (accept ?? "").Trim();
        if (trimmed.Length == 0 || IsCatchAllAccept(trimmed))
            return false;
        var clauses = trimmed.Split([';', '；', '&', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses.Length == 0)
            return false;
        foreach (var clause in clauses)
        {
            var eq = clause.IndexOf('=');
            if (eq <= 0)
                return false;
            var key = clause[..eq].Trim();
            if (!key.Equals("类型", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public static Decision Evaluate(string filePath, AutomationSettings settings, IReadOnlyList<Profile> profiles, DateTimeOffset? now = null)
        => EvaluateCore(filePath, settings, profiles, now, includeCatchAllAccept: true);

    private static Decision EvaluateCore(
        string filePath,
        AutomationSettings settings,
        IReadOnlyList<Profile> profiles,
        DateTimeOffset? now,
        bool includeCatchAllAccept,
        Func<Profile, FolderStructureSnapshot>? getSnapshot = null,
        bool allowBroadTypeAccept = true)
    {
        var sourceDir = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        var hasCustomTargetIntent = profiles.Any(p => Directory.Exists(p.Path) && (
            !string.IsNullOrWhiteSpace(p.Accept)
            || !string.IsNullOrWhiteSpace(p.AiDescription)
            || (!p.Flat && p.EffectivePreferExistingFolders)
            || settings.Ai.Enabled));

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
                    var preRead = MaybePreRead(filePath, settings);
                    var (resolvedDir, detail, uncertain, _) = ResolveSubfolderInProfile(filePath, library, null, preRead, getSnapshot?.Invoke(library));
                    if (uncertain)
                    {
                        return new Decision(rule, library, targetRoot, targetRoot, "needs_user", 0,
                            $"{rule.Name} → {library.Name}：{detail}，请补充指定子目录", NeedsUserInput: true, PreReadSnippet: TrimSnippet(preRead));
                    }
                    targetDir = resolvedDir;
                    var sub = Path.GetRelativePath(targetRoot, resolvedDir);
                    subReason = $"{rule.Name}（{rule.Condition}）→ {library.Name} › {sub}（{detail}）";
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

        // 2. 用户设定的“目标文件夹”自动接收条件（具体条件优先；宽泛 类型= 次之；* / 全部 兜底最后）
        var orderedProfiles = profiles
            .Where(p => !string.IsNullOrWhiteSpace(p.Accept) && Directory.Exists(p.Path))
            .Where(p => includeCatchAllAccept || !IsCatchAllAccept(p.Accept))
            .Where(p => allowBroadTypeAccept || (!IsBroadTypeAccept(p.Accept) && !IsCatchAllAccept(p.Accept)))
            .OrderBy(p => IsCatchAllAccept(p.Accept) ? 2 : IsBroadTypeAccept(p.Accept) ? 1 : 0)
            .ToList();
        var matchingBroadProfiles = allowBroadTypeAccept
            ? orderedProfiles.Where(p => IsBroadTypeAccept(p.Accept) && RuleMatcher.Matches(filePath, p.Accept!.Trim(), now)).ToList()
            : [];
        var hasNaturalDesc = profiles.Any(p => Directory.Exists(p.Path) && !string.IsNullOrWhiteSpace(p.AiDescription));
        foreach (var profile in orderedProfiles)
        {
            var accept = profile.Accept!.Trim();
            var isCatchAll = IsCatchAllAccept(accept);
            var isBroad = IsBroadTypeAccept(accept);
            var matches = isCatchAll || RuleMatcher.Matches(filePath, accept, now);
            if (!matches)
                continue;
            // 若多个自然语言托管目录同时匹配同一宽泛类型条件（如都写了 类型=文档），禁止按先后顺序盲选第一个；不影响 * 兜底
            if (isBroad && !isCatchAll && hasNaturalDesc && matchingBroadProfiles.Count > 1)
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
                var preRead = MaybePreRead(filePath, settings);
                var (resolvedDir, detail, uncertain, _) = ResolveSubfolderInProfile(filePath, profile, null, preRead, getSnapshot?.Invoke(profile));
                if (uncertain)
                {
                    var synthUncertain = new DispatchRule { Id = "target-" + profile.Id, Name = profile.Name, Condition = accept, TargetLibraryId = profile.Id, Action = "suggest", Enabled = true };
                    return new Decision(synthUncertain, profile, targetRoot, targetRoot, "needs_user", 0,
                        $"目标文件夹「{profile.Name}」：{detail}，请补充指定子目录", NeedsUserInput: true, PreReadSnippet: TrimSnippet(preRead));
                }
                targetDir = resolvedDir;
                var sub = Path.GetRelativePath(targetRoot, resolvedDir);
                reason = $"目标文件夹「{profile.Name}」› {sub}（{detail}）";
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

        // 3. 若用户未配置任何自定义目标/自然语言描述/AI，沿用默认预设分流规则（次要兜底）
        if (!hasCustomTargetIntent)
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
    /// 批量分流评估：支持 ai_first（默认，优先读取自然语言描述、已有子目录与文件预读）与 hybrid；
    /// 兜底规则“*”永远在自然语言与 AI 之后生效；没有确定结果时返回 needs_user 交由用户补充处理。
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
        var hasNaturalLanguageProfiles = profiles.Any(p => Directory.Exists(p.Path) && (
            !string.IsNullOrWhiteSpace(p.AiDescription)
            || (!p.Flat && p.EffectivePreferExistingFolders)));
        var hasCatchAllProfile = profiles.Any(p => Directory.Exists(p.Path) && p.Accept?.Trim() is "*" or "全部");

        var snapshotCache = new Dictionary<string, FolderStructureSnapshot>(StringComparer.OrdinalIgnoreCase);
        FolderStructureSnapshot GetSnap(Profile p)
        {
            if (!snapshotCache.TryGetValue(p.Id, out var snap))
            {
                snap = FolderStructureScanner.Scan(p.Path, existingSummaries: p.KnownSubfolders);
                snapshotCache[p.Id] = snap;
            }
            return snap;
        }

        Decision ToNeedsUser(string filePath, Profile? lib, string reason, bool byAi, double? conf, string? snippet)
        {
            var srcDir = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
            var root = lib is not null ? Paths.Resolve(lib.Path) : srcDir;
            var displaySnippet = snippet ?? ((settings.Ai?.ReadSnippet ?? true) ? FilePreReader.ReadPreviewTag(filePath) : null);
            return new Decision(null, lib, root, root, "needs_user", 0, reason, ByAi: byAi, Confidence: conf, NeedsUserInput: true, PreReadSnippet: displaySnippet);
        }

        Decision? TryCatchAll(string filePath)
        {
            if (!hasCatchAllProfile)
                return null;
            var d = EvaluateCore(filePath, settings, profiles, now, includeCatchAllAccept: true, getSnapshot: GetSnap);
            return d.Action == "stay" ? null : d;
        }

        Decision? ToAiDecision(string filePath, AiFileDecision ai)
        {
            if (string.Equals(ai.TargetLibraryId, AiRouter.StayTarget, StringComparison.OrdinalIgnoreCase) || ai.Confidence < 0.35)
                return null;
            var profile = profiles.FirstOrDefault(p => string.Equals(p.Id, ai.TargetLibraryId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(p.Path));
            if (profile is null)
                return null;
            var targetRoot = Paths.Resolve(profile.Path);
            var (targetDir, detail, uncertain, needsConfirmNew) = ResolveSubfolderInProfile(filePath, profile, ai.TargetSubfolder, ai.PreReadSnippet, profile.Flat ? null : GetSnap(profile));
            var threshold = Math.Clamp(aiConfig.ConfidenceThreshold, 0.35, 0.99);
            var pct = (int)Math.Round(ai.Confidence * 100);
            if (uncertain)
                return ToNeedsUser(filePath, profile, $"AI（{pct}%）：{detail ?? ai.Reason}（请补充处理）", true, ai.Confidence, ai.PreReadSnippet);
            var action = settings.DownloadMode == "suggest" || ai.Confidence < threshold || needsConfirmNew ? "suggest" : "auto";
            var syntheticRule = new DispatchRule
            {
                Id = "ai-" + profile.Id,
                Name = $"AI → {profile.Name}",
                Condition = "AI 语义分析",
                TargetLibraryId = profile.Id,
                Action = action,
                Enabled = true,
            };
            var reason = needsConfirmNew ? $"AI（{pct}%）：{ai.Reason}（{detail}）" : $"AI（{pct}%）：{ai.Reason}";
            return new Decision(syntheticRule, profile, targetRoot, targetDir, action, 0, reason, ByAi: true, Confidence: ai.Confidence, PreReadSnippet: ai.PreReadSnippet);
        }

        if (aiFirst)
        {
            var aiMap = aiRouter!.ClassifyBatch(filePaths, profiles, aiConfig, bypassCache: bypassAiCache);
            foreach (var filePath in filePaths)
            {
                if (aiMap.TryGetValue(filePath, out var aiRes))
                {
                    if (ToAiDecision(filePath, aiRes) is { } aiDecision)
                    {
                        results[filePath] = aiDecision;
                        continue;
                    }
                    // AI 已明确返回 stay/低置信度（或触发图片未视觉识别防盲猜保护）：仅允许非宽泛精确规则，严禁被次要“类型=文档/图片”劫持
                    var strictFallback = EvaluateCore(filePath, settings, profiles, now,
                        includeCatchAllAccept: false, getSnapshot: GetSnap, allowBroadTypeAccept: false);
                    if (strictFallback.Action != "stay")
                    {
                        results[filePath] = strictFallback;
                        continue;
                    }
                    var aiReason = !string.IsNullOrWhiteSpace(aiRes.Reason)
                        ? $"AI 分析：{aiRes.Reason}（待你补充去向）"
                        : "AI 无法确定分类去向，请补充处理";
                    results[filePath] = ToNeedsUser(filePath, null, aiReason, true, aiRes.Confidence, aiRes.PreReadSnippet);
                    continue;
                }

                // AI 本批未返回结果（网络/超时降级）：先用自然语言描述与已有子目录本地匹配，再考虑精确规则
                var preRead = MaybePreRead(filePath, settings);
                var isBlindGenericImage = FilePreReader.IsVisionImageFile(filePath)
                    && FilePreReader.IsGenericImageFileName(Path.GetFileName(filePath));
                if (!isBlindGenericImage
                    && hasNaturalLanguageProfiles
                    && LocalSmartClassifier.ClassifyTargetLibrary(filePath, profiles, preRead, getSnapshot: GetSnap) is { Confidence: >= 0.50 } localHit)
                {
                    var targetRoot = Paths.Resolve(localHit.Profile.Path);
                    var (resolvedDir, detail, uncertain, _) = ResolveSubfolderInProfile(filePath, localHit.Profile, localHit.Subfolder, preRead, localHit.Profile.Flat ? null : GetSnap(localHit.Profile));
                    if (uncertain)
                    {
                        results[filePath] = ToNeedsUser(filePath, localHit.Profile, $"自然语言匹配「{localHit.Profile.Name}」：{detail}，请补充指定子目录", false, localHit.Confidence, TrimSnippet(preRead));
                        continue;
                    }
                    var localAction = settings.DownloadMode == "suggest" || localHit.Confidence < 0.72 ? "suggest" : "auto";
                    var localRule = new DispatchRule { Id = "nl-" + localHit.Profile.Id, Name = $"描述匹配 → {localHit.Profile.Name}", Condition = "自然语言描述", TargetLibraryId = localHit.Profile.Id, Action = localAction, Enabled = true };
                    results[filePath] = new Decision(localRule, localHit.Profile, targetRoot, resolvedDir, localAction, 0, $"{localHit.Reason}（{detail}）", PreReadSnippet: TrimSnippet(preRead));
                    continue;
                }

                var fallback = EvaluateCore(filePath, settings, profiles, now,
                    includeCatchAllAccept: !hasNaturalLanguageProfiles,
                    getSnapshot: GetSnap,
                    allowBroadTypeAccept: !hasNaturalLanguageProfiles);
                if (fallback.Action == "stay")
                    results[filePath] = ToNeedsUser(filePath, null, "AI 暂未返回结果且无法确定分类去向，请补充处理", false, null, TrimSnippet(preRead));
                else
                    results[filePath] = fallback;
            }
            return results;
        }

        // hybrid：先匹配显式非兜底规则，兜底“*”延后到自然语言/AI 之后，避免抢跑
        var unmatched = new List<string>();
        foreach (var filePath in filePaths)
        {
            var d = EvaluateCore(filePath, settings, profiles, now, includeCatchAllAccept: !(aiReady || hasNaturalLanguageProfiles), getSnapshot: GetSnap);
            results[filePath] = d;
            if (d.Action == "stay")
                unmatched.Add(filePath);
        }

        if (unmatched.Count > 0 && aiReady)
        {
            var aiMap = aiRouter!.ClassifyBatch(unmatched, profiles, aiConfig, bypassCache: bypassAiCache);
            foreach (var filePath in unmatched)
            {
                if (aiMap.TryGetValue(filePath, out var aiRes) && ToAiDecision(filePath, aiRes) is { } aiDecision)
                {
                    results[filePath] = aiDecision;
                    continue;
                }
                if (TryCatchAll(filePath) is { } catchAllHit)
                {
                    results[filePath] = catchAllHit;
                    continue;
                }
                if (aiMap.TryGetValue(filePath, out var stayAi))
                {
                    var why = string.IsNullOrWhiteSpace(stayAi.Reason) ? "AI 未能确定去向，请补充处理" : $"AI 分析：{stayAi.Reason}（待你补充去向）";
                    results[filePath] = ToNeedsUser(filePath, null, why, true, stayAi.Confidence, stayAi.PreReadSnippet);
                }
                else
                {
                    results[filePath] = ToNeedsUser(filePath, null, "AI 暂未返回确定结果，请补充处理", true, null, null);
                }
            }
        }
        else if (unmatched.Count > 0 && hasNaturalLanguageProfiles)
        {
            // AI 未启用时，依然优先读取文件夹自然语言描述与文件预读内容，无确定结果再尝试兜底或交由用户补充处理
            foreach (var filePath in unmatched)
            {
                var preRead = MaybePreRead(filePath, settings);
                var snippetTag = TrimSnippet(preRead);
                var local = LocalSmartClassifier.ClassifyTargetLibrary(filePath, profiles, preRead, GetSnap);
                if (local is not null)
                {
                    var targetRoot = Paths.Resolve(local.Profile.Path);
                    var (targetDir, _, uncertain, _) = ResolveSubfolderInProfile(filePath, local.Profile, local.Subfolder, preRead, local.Profile.Flat ? null : GetSnap(local.Profile));
                    if (uncertain)
                    {
                        results[filePath] = ToNeedsUser(filePath, local.Profile, $"匹配到「{local.Profile.Name}」，但未确定子目录，请补充处理", false, local.Confidence, snippetTag);
                        continue;
                    }
                    var action = settings.DownloadMode == "suggest" ? "suggest" : "auto";
                    var synth = new DispatchRule
                    {
                        Id = "local-nl-" + local.Profile.Id,
                        Name = local.Profile.Name,
                        Condition = "自然语言与目录结构",
                        TargetLibraryId = local.Profile.Id,
                        Action = action,
                        Enabled = true,
                    };
                    results[filePath] = new Decision(synth, local.Profile, targetRoot, targetDir, action, 0, local.Reason, ByAi: false, Confidence: local.Confidence, PreReadSnippet: snippetTag);
                }
                else if (TryCatchAll(filePath) is { } catchAllHit)
                {
                    results[filePath] = catchAllHit;
                }
                else
                {
                    results[filePath] = ToNeedsUser(filePath, null, "依据自然语言描述与文件预读未找到确定去向，请补充处理", false, null, snippetTag);
                }
            }
        }
        return results;
    }

    /// <summary>
    /// 单个被托管文件夹的批量分类（用于单库监控、文件夹托管三档、悬浮球投放托管库与单库整理预览）：
    /// 优先读取文件夹自然语言描述与已有子目录结构，并预读文件内容；文档/图片规则为次要兜底；不确定结果交用户补充处理。
    /// </summary>
    public static Dictionary<string, Decision> EvaluateForProfileBatch(
        IReadOnlyList<string> filePaths,
        Profile profile,
        AutomationSettings settings,
        string mode,
        AiRouter? aiRouter = null,
        bool bypassAiCache = false)
    {
        var results = new Dictionary<string, Decision>(StringComparer.OrdinalIgnoreCase);
        if (filePaths.Count == 0 || !Directory.Exists(profile.Path))
            return results;

        var targetRoot = Paths.Resolve(profile.Path);
        var defaultAction = mode == "suggest" ? "suggest" : "auto";
        if (profile.Flat)
        {
            foreach (var fp in filePaths)
            {
                var synth = new DispatchRule { Id = "profile-" + profile.Id, Name = profile.Name, TargetLibraryId = profile.Id, Action = defaultAction, Enabled = true };
                results[fp] = new Decision(synth, profile, targetRoot, targetRoot, defaultAction, 0, $"直接归入「{profile.Name}」");
            }
            return results;
        }

        var snap = FolderStructureScanner.Scan(targetRoot, existingSummaries: profile.KnownSubfolders);
        var aiConfig = settings.Ai ?? new AiDispatchConfig();
        var aiReady = aiRouter is not null && AiRouter.IsReady(aiConfig, out _);
        var useSmartFlow = profile.EffectivePreferExistingFolders || snap.HasExistingCategories || !string.IsNullOrWhiteSpace(profile.AiDescription);

        Dictionary<string, AiFileDecision>? aiMap = null;
        if (aiReady && useSmartFlow)
            aiMap = aiRouter!.ClassifyIntoProfileBatch(filePaths, profile, aiConfig, snap, bypassAiCache);

        var threshold = Math.Clamp(aiConfig.ConfidenceThreshold, 0.35, 0.99);
        foreach (var fp in filePaths)
        {
            if (aiMap is not null && aiMap.TryGetValue(fp, out var aiRes))
            {
                var pct = (int)Math.Round(aiRes.Confidence * 100);
                if (!string.Equals(aiRes.TargetLibraryId, AiRouter.StayTarget, StringComparison.OrdinalIgnoreCase)
                    && aiRes.Confidence >= 0.35
                    && !string.IsNullOrWhiteSpace(aiRes.TargetSubfolder))
                {
                    var (dir, detail, uncertain, needsConfirmNew) = ResolveSubfolderInProfile(fp, profile, aiRes.TargetSubfolder, aiRes.PreReadSnippet, snap);
                    if (uncertain)
                    {
                        results[fp] = new Decision(null, profile, targetRoot, targetRoot, "needs_user", 0,
                            $"AI（{pct}%）：{detail ?? aiRes.Reason}", ByAi: true, Confidence: aiRes.Confidence, NeedsUserInput: true, PreReadSnippet: aiRes.PreReadSnippet);
                        continue;
                    }
                    var action = mode == "suggest" || aiRes.Confidence < threshold || needsConfirmNew ? "suggest" : "auto";
                    var synth = new DispatchRule { Id = "ai-" + profile.Id, Name = $"AI → {profile.Name}", TargetLibraryId = profile.Id, Action = action, Enabled = true };
                    var reason = needsConfirmNew ? $"AI（{pct}%）：{aiRes.Reason}（{detail}）" : $"AI（{pct}%）：{aiRes.Reason}";
                    results[fp] = new Decision(synth, profile, targetRoot, dir, action, 0, reason, ByAi: true, Confidence: aiRes.Confidence, PreReadSnippet: aiRes.PreReadSnippet);
                    continue;
                }
                // AI 返回 stay 或极低置信度：未经过视觉识别的通用命名图片严禁再回退本地匹配，直接交由用户补充
                var preReadFallback = MaybePreRead(fp, settings);
                var blockLocalFallback = !aiRes.VisionUsed
                    && FilePreReader.IsVisionImageFile(fp)
                    && FilePreReader.IsGenericImageFileName(Path.GetFileName(fp));
                var localHit = !blockLocalFallback && snap.HasExistingCategories
                    ? LocalSmartClassifier.ClassifyIntoExistingFolders(fp, profile, snap, preReadFallback)
                    : null;
                if (localHit is not null)
                {
                    var dir = Path.Combine(targetRoot, localHit.Subfolder);
                    if (TryValidateTargetPath(targetRoot, dir, Path.GetFileName(fp)))
                    {
                        var synth = new DispatchRule { Id = "local-" + profile.Id, Name = profile.Name, TargetLibraryId = profile.Id, Action = defaultAction, Enabled = true };
                        results[fp] = new Decision(synth, profile, targetRoot, dir, defaultAction, 0, localHit.Reason, ByAi: false, Confidence: localHit.Confidence, PreReadSnippet: TrimSnippet(preReadFallback));
                        continue;
                    }
                }
                var why = string.IsNullOrWhiteSpace(aiRes.Reason) ? "未在已有分类目录中找到确定去向，请补充处理" : $"AI 分析：{aiRes.Reason}（待你补充去向）";
                results[fp] = new Decision(null, profile, targetRoot, targetRoot, "needs_user", 0, why, ByAi: true, Confidence: aiRes.Confidence, NeedsUserInput: true, PreReadSnippet: aiRes.PreReadSnippet ?? TrimSnippet(preReadFallback));
                continue;
            }

            if (useSmartFlow)
            {
                var preRead = MaybePreRead(fp, settings);
                var (resolvedDir, detail, uncertain, _) = ResolveSubfolderInProfile(fp, profile, null, preRead, snap);
                if (uncertain)
                {
                    results[fp] = new Decision(null, profile, targetRoot, targetRoot, "needs_user", 0,
                        $"{detail ?? "无法确定去向"}，请手动指定目录", NeedsUserInput: true, PreReadSnippet: TrimSnippet(preRead));
                }
                else
                {
                    var synth = new DispatchRule { Id = "profile-" + profile.Id, Name = profile.Name, TargetLibraryId = profile.Id, Action = defaultAction, Enabled = true };
                    results[fp] = new Decision(synth, profile, targetRoot, resolvedDir, defaultAction, 0, detail ?? "匹配已有分类目录", PreReadSnippet: TrimSnippet(preRead));
                }
            }
            else
            {
                var (sub, why) = ManagedRules.Classify(fp, profile);
                var dir = Path.Combine(targetRoot, sub);
                if (!TryValidateTargetPath(targetRoot, dir, Path.GetFileName(fp)))
                {
                    results[fp] = new Decision(null, profile, targetRoot, targetRoot, "needs_user", 0, "规则目标目录路径校验未通过，请手动指定", NeedsUserInput: true);
                }
                else
                {
                    var synth = new DispatchRule { Id = "profile-" + profile.Id, Name = profile.Name, TargetLibraryId = profile.Id, Action = defaultAction, Enabled = true };
                    results[fp] = new Decision(synth, profile, targetRoot, dir, defaultAction, 0, why);
                }
            }
        }
        return results;
    }

    private static string? TrimSnippet(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Length <= 140 ? raw : raw[..140] + "…";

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
            .Where(e => !Files.IsIgnoredSystemOrTemp(e.Name))
            .ToList();

        var candidateFiles = entries
            .Where(e => (e.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
            .Select(e => e.FullName)
            .ToList();

        Dictionary<string, Decision> batchDecisions = selectedProfile is null
            ? EvaluateBatch(candidateFiles, settings, profiles, useAi ? aiRouter : null, now, bypassAiCache: true)
            : EvaluateForProfileBatch(candidateFiles, selectedProfile, settings, selectedProfile.Hosting == "auto" ? "auto" : "suggest", useAi ? aiRouter : null, bypassAiCache: true);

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

            var decision = batchDecisions.TryGetValue(entry.FullName, out var found)
                ? found
                : Evaluate(entry.FullName, settings, profiles, now);
            if (decision.Action == "needs_user")
            {
                var label = decision.Library is not null ? $"{decision.Library.Name} › 待补充去向" : "待补充去向";
                results.Add(new SimulationRow(entry.FullName, decision.ByAi ? "AI" : "待补充", label, entry.FullName, "needs_user", 0, decision.Reason, decision.ByAi, decision.Confidence, NeedsUserInput: true, PreReadSnippet: decision.PreReadSnippet));
                continue;
            }
            if (decision.Action == "stay" || Paths.Same(Path.GetDirectoryName(entry.FullName)!, decision.TargetDirectory))
            {
                var stayLabel = selectedProfile is not null && decision.Action != "stay" ? "已在目标中" : "留在原处";
                var stayReason = selectedProfile is not null && decision.Action != "stay" ? "文件已在正确分类目录中" : decision.Reason;
                results.Add(new SimulationRow(entry.FullName, decision.Rule?.Name ?? (decision.ByAi ? "AI" : "兜底"), stayLabel, entry.FullName, "stay", 0, stayReason, decision.ByAi, decision.Confidence, PreReadSnippet: decision.PreReadSnippet));
                continue;
            }
            var target = Files.FreeTarget(decision.TargetDirectory, entry.Name, reserved, out _);
            var targetLabel = decision.Library is not null
                ? (decision.Library.Flat ? decision.Library.Name : $"{decision.Library.Name} › {Path.GetRelativePath(decision.TargetRoot, decision.TargetDirectory)}")
                : Path.GetFileName(decision.TargetDirectory);
            results.Add(new SimulationRow(entry.FullName, decision.Rule?.Name ?? selectedProfile?.Name ?? "", targetLabel, target, decision.Action, decision.DelayMinutes, decision.Reason, decision.ByAi, decision.Confidence, PreReadSnippet: decision.PreReadSnippet));
        }
        return results;
    }
}
