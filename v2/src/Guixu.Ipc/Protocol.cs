using System.Buffers.Binary;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Ipc;

/// <summary>
/// 后台服务与界面进程之间的消息。只有三类：请求、响应、事件。
/// 线上格式是 4 字节小端长度加 UTF-8 JSON。
/// </summary>
public sealed class IpcMessage
{
    public const int ProtocolVersion = 1;

    [JsonPropertyName("v")] public int Version { get; set; } = ProtocolVersion;
    /// <summary>request、response 或 event。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    /// <summary>请求编号；响应带回同一个编号，事件为 0。</summary>
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("method")] public string Method { get; set; } = "";
    [JsonPropertyName("payload")] public JsonElement? Payload { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    public static IpcMessage Request(long id, string method, JsonElement? payload = null) =>
        new() { Kind = "request", Id = id, Method = method, Payload = payload };

    public IpcMessage Reply(JsonElement? payload = null) =>
        new() { Kind = "response", Id = Id, Method = Method, Payload = payload };

    public IpcMessage Fail(string error) =>
        new() { Kind = "response", Id = Id, Method = Method, Error = error };
}

public static class Methods
{
    /// <summary>握手：返回协议版本、服务版本和进程号。</summary>
    public const string Ping = "ping";
    /// <summary>最近的操作记录摘要。</summary>
    public const string HistoryList = "history.list";
    /// <summary>请求后台服务退出。</summary>
    public const string Shutdown = "shutdown";
    /// <summary>全局搜索。请求 <see cref="SearchRequest"/>，响应 <see cref="SearchReply"/>。</summary>
    public const string Search = "search";
    /// <summary>告诉后台服务某个搜索结果被打开了，之后它会靠前。请求 <see cref="PathRequest"/>。</summary>
    public const string SearchUsed = "search.used";
    /// <summary>索引状态：范围、条目数、是否正在扫描。响应 <see cref="IndexStatus"/>。</summary>
    public const string IndexStatus = "index.status";
    /// <summary>增加一个索引范围并在后台扫描。请求 <see cref="PathRequest"/>，立即返回 <see cref="IndexStatus"/>。</summary>
    public const string IndexAddRoot = "index.addRoot";
    /// <summary>取消一个索引范围并删掉它的索引内容。请求 <see cref="PathRequest"/>。</summary>
    public const string IndexRemoveRoot = "index.removeRoot";
    /// <summary>在后台重新扫描一个范围；不给路径则全部。请求 <see cref="PathRequest"/>。</summary>
    public const string IndexRescan = "index.rescan";
}

/// <summary>文件操作类请求。全部经后台服务的统一操作引擎执行，一次一个，都可以撤销（彻底删除除外）。</summary>
public static class OpMethods
{
    /// <summary>parent，name 可省（默认“新建文件夹”）。</summary>
    public const string NewFolder = "op.newFolder";
    /// <summary>parent，name。</summary>
    public const string NewFile = "op.newFile";
    /// <summary>path，name。</summary>
    public const string Rename = "op.rename";
    /// <summary>paths，destination，collision 可省（keep_both | skip）。</summary>
    public const string Move = "op.move";
    public const string Copy = "op.copy";
    /// <summary>paths，destination 可省，name 可省：压缩为 ZIP 归档。</summary>
    public const string Compress = "op.compress";
    /// <summary>path，destination 可省，intoSubfolder：安全解压 ZIP 归档。</summary>
    public const string Extract = "op.extract";
    /// <summary>paths：删除到回收区。</summary>
    public const string Delete = "op.delete";
    /// <summary>paths：彻底删除，不能撤销。界面必须先单独确认。</summary>
    public const string Purge = "op.purge";
    /// <summary>taskId 可省：省略时撤销最近一条还能撤销的操作。</summary>
    public const string Undo = "op.undo";
    /// <summary>最近的操作记录。</summary>
    public const string History = "op.history";
    /// <summary>text 可省：回收区清单。</summary>
    public const string RecycleList = "recycle.list";
    /// <summary>ids。</summary>
    public const string RecycleRestore = "recycle.restore";
    /// <summary>ids：从回收区彻底删除；不给 ids 时清空回收区。</summary>
    public const string RecyclePurge = "recycle.purge";

    public static bool IsMutation(string method) =>
        method is NewFolder or NewFile or Rename or Move or Copy or Compress or Extract or Delete or Purge or Undo or RecycleRestore or RecyclePurge
            or OrganizeMethods.Apply or AutomationMethods.OrganizeDownloads or AutomationMethods.OrganizeWatch or SuggestionMethods.Accept or BallMethods.Drop
            or ToolMethods.BatchRenameApply or ToolMethods.ConfigImport;
}

/// <summary>标签：查看和修改文件和文件夹的标签。改动只由后台服务写入。</summary>
public static class TagMethods
{
    public const string Summary = "tags.summary";
    public const string InFolder = "tags.inFolder";
    public const string For = "tags.for";
    public const string Items = "tags.items";
    public const string Change = "tags.change";
    public const string Rename = "tags.rename";
    public const string Delete = "tags.delete";
}

/// <summary>指定目标整理与原位整理：预览、确认执行，以及托管库增删改查。</summary>
public static class OrganizeMethods
{
    public const string Libraries = "organize.libraries";
    public const string ScanFolder = "organize.scanFolder";
    public const string CreateLibrary = "organize.createLibrary";
    public const string SaveLibrary = "organize.saveLibrary";
    public const string DeleteLibrary = "organize.deleteLibrary";
    public const string Preview = "organize.preview";
    public const string Apply = "organize.apply";
}

/// <summary>自动化、分流规则、目录监测与规则试运行。</summary>
public static class AutomationMethods
{
    public const string Status = "automation.status";
    public const string SaveSettings = "automation.saveSettings";
    public const string Pause = "automation.pause";
    public const string SaveWatch = "automation.saveWatch";
    public const string DeleteWatch = "automation.deleteWatch";
    public const string OrganizeDownloads = "automation.organizeDownloads";
    public const string OrganizeWatch = "automation.organizeWatch";
    public const string Simulate = "automation.simulate";
    public const string TestAi = "automation.testAi";
    public const string ImportLegacy = "automation.importLegacy";
}

/// <summary>建议中心：列表、接受（可改目标）、忽略、生成规则。</summary>
public static class SuggestionMethods
{
    public const string List = "suggestions.list";
    public const string Accept = "suggestions.accept";
    public const string Ignore = "suggestions.ignore";
    public const string CreateRule = "suggestions.createRule";
    public const string DismissHabit = "suggestions.dismissHabit";
}

/// <summary>界面会话状态（多标签页恢复）。</summary>
public static class SessionMethods
{
    public const string TabsGet = "session.tabs.get";
    public const string TabsSave = "session.tabs.save";
}

/// <summary>桌面悬浮球：查询投放区与最近文件、执行投放、显示/隐藏切换。</summary>
public static class BallMethods
{
    public const string Status = "ball.status";
    public const string Drop = "ball.drop";
    public const string Toggle = "ball.toggle";
}

/// <summary>智能文件夹（保存的搜索条件，侧栏视图）。</summary>
public static class SmartMethods
{
    public const string List = "smart.list";
    public const string Save = "smart.save";
    public const string Delete = "smart.delete";
}

/// <summary>阶段 4 增强工具：批量重命名、重复文件检查、空间分析与清理、常见来源预设、整理周报、配置导出导入。</summary>
public static class ToolMethods
{
    public const string BatchRenamePreview = "tools.batchRenamePreview";
    public const string BatchRenameApply = "tools.batchRenameApply";
    public const string Duplicates = "tools.duplicates";
    public const string Space = "tools.space";
    public const string Presets = "tools.presets";
    public const string WeeklyReport = "tools.weeklyReport";
    public const string ConfigExport = "tools.configExport";
    public const string ConfigImport = "tools.configImport";
}

public sealed class TagRequest
{
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("paths")] public List<string>? Paths { get; set; }
    [JsonPropertyName("tag")] public string? Tag { get; set; }
    [JsonPropertyName("from")] public string? From { get; set; }
    [JsonPropertyName("to")] public string? To { get; set; }
    [JsonPropertyName("add")] public List<string>? Add { get; set; }
    [JsonPropertyName("remove")] public List<string>? Remove { get; set; }
}

public sealed class TagCountDto
{
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class TagSummaryReply
{
    [JsonPropertyName("tags")] public List<TagCountDto> Tags { get; set; } = [];
}

public sealed class FolderTagsReply
{
    [JsonPropertyName("items")] public Dictionary<string, List<string>> Items { get; set; } = [];
}

public sealed class TaggedItemDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("folder")] public bool Folder { get; set; }
    [JsonPropertyName("missing")] public bool Missing { get; set; }
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
}

public sealed class TagItemsReply
{
    [JsonPropertyName("items")] public List<TaggedItemDto> Items { get; set; } = [];
}

public sealed class RuleDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("match")] public string Match { get; set; } = "";
}

public sealed class FolderCategoryDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
    [JsonPropertyName("sampleFiles")] public List<string> SampleFiles { get; set; } = [];
    [JsonPropertyName("dominantTypes")] public List<string> DominantTypes { get; set; } = [];
    [JsonPropertyName("summary")] public string? Summary { get; set; }
}

public sealed class FolderScanRequest
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("useAi")] public bool? UseAi { get; set; }
}

public sealed class FolderScanReply
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("hasExistingCategories")] public bool HasExistingCategories { get; set; }
    [JsonPropertyName("rootFileCount")] public int RootFileCount { get; set; }
    [JsonPropertyName("totalFileCount")] public int TotalFileCount { get; set; }
    [JsonPropertyName("localSummary")] public string LocalSummary { get; set; } = "";
    [JsonPropertyName("aiSummary")] public string? AiSummary { get; set; }
    [JsonPropertyName("suggestedDescription")] public string? SuggestedDescription { get; set; }
    [JsonPropertyName("usedAi")] public bool UsedAi { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("rootSampleFiles")] public List<string> RootSampleFiles { get; set; } = [];
    [JsonPropertyName("subfolders")] public List<FolderCategoryDto> Subfolders { get; set; } = [];
}

public sealed class LibraryDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("standard")] public string Standard { get; set; } = "";
    [JsonPropertyName("fallback")] public string Fallback { get; set; } = "";
    [JsonPropertyName("hosting")] public string Hosting { get; set; } = "index_only";
    [JsonPropertyName("accept")] public string? Accept { get; set; }
    [JsonPropertyName("aiDescription")] public string? AiDescription { get; set; }
    [JsonPropertyName("folderSummary")] public string? FolderSummary { get; set; }
    [JsonPropertyName("preferExistingFolders")] public bool PreferExistingFolders { get; set; }
    [JsonPropertyName("knownSubfolders")] public List<FolderCategoryDto> KnownSubfolders { get; set; } = [];
    [JsonPropertyName("flat")] public bool Flat { get; set; }
    [JsonPropertyName("rules")] public int Rules { get; set; }
    [JsonPropertyName("ruleItems")] public List<RuleDto> RuleItems { get; set; } = [];
}

public sealed class LibrariesReply
{
    [JsonPropertyName("libraries")] public List<LibraryDto> Libraries { get; set; } = [];
}

public sealed class CreateLibraryRequest
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("standard")] public string? Standard { get; set; }
    [JsonPropertyName("fallback")] public string? Fallback { get; set; }
    [JsonPropertyName("hosting")] public string? Hosting { get; set; }
    [JsonPropertyName("accept")] public string? Accept { get; set; }
    [JsonPropertyName("aiDescription")] public string? AiDescription { get; set; }
    [JsonPropertyName("folderSummary")] public string? FolderSummary { get; set; }
    [JsonPropertyName("preferExistingFolders")] public bool? PreferExistingFolders { get; set; }
    [JsonPropertyName("knownSubfolders")] public List<FolderCategoryDto>? KnownSubfolders { get; set; }
    [JsonPropertyName("flat")] public bool Flat { get; set; }
    [JsonPropertyName("template")] public string? Template { get; set; }
    [JsonPropertyName("rules")] public List<RuleDto>? Rules { get; set; }
}

public sealed class OrganizePreviewRequest
{
    /// <summary>in_place（原位整理）、library（整理到已有托管库）或 folder（整理到任意文件夹）。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "in_place";
    [JsonPropertyName("folder")] public string? Folder { get; set; }
    [JsonPropertyName("paths")] public List<string>? Paths { get; set; }
    /// <summary>原位整理方式：type、date 或 type_date。</summary>
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("extensions")] public string? Extensions { get; set; }
    [JsonPropertyName("profileId")] public string? ProfileId { get; set; }
    [JsonPropertyName("destination")] public string? Destination { get; set; }
    [JsonPropertyName("standard")] public string? Standard { get; set; }
    [JsonPropertyName("recursive")] public bool Recursive { get; set; }
    [JsonPropertyName("preserveTree")] public bool PreserveTree { get; set; }
}

public sealed class OrganizeRowDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("relativeTarget")] public string RelativeTarget { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("conflict")] public string? Conflict { get; set; }
    [JsonPropertyName("signature")] public long[] Signature { get; set; } = [];
}

public sealed class SkippedDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

public sealed class OrganizePreviewReply
{
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("rows")] public List<OrganizeRowDto> Rows { get; set; } = [];
    [JsonPropertyName("skipped")] public List<SkippedDto> Skipped { get; set; } = [];
}

public sealed class OrganizeApplyRequest
{
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("rows")] public List<OrganizeRowDto> Rows { get; set; } = [];
}

public sealed class DispatchRuleDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("condition")] public string Condition { get; set; } = "";
    [JsonPropertyName("targetLibraryId")] public string TargetLibraryId { get; set; } = "@inplace";
    [JsonPropertyName("action")] public string Action { get; set; } = "suggest";
    [JsonPropertyName("delayMinutes")] public int DelayMinutes { get; set; } = 30;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}

public sealed class AutomationSettingsDto
{
    [JsonPropertyName("downloadWatchEnabled")] public bool DownloadWatchEnabled { get; set; }
    [JsonPropertyName("downloadFolder")] public string DownloadFolder { get; set; } = "";
    [JsonPropertyName("downloadMode")] public string DownloadMode { get; set; } = "suggest";
    [JsonPropertyName("directDropAuto")] public bool DirectDropAuto { get; set; }
    [JsonPropertyName("closeToTray")] public bool CloseToTray { get; set; } = true;
    [JsonPropertyName("closePromptShown")] public bool ClosePromptShown { get; set; }
    [JsonPropertyName("autoStart")] public bool AutoStart { get; set; }
    [JsonPropertyName("notificationsEnabled")] public bool NotificationsEnabled { get; set; } = true;
    [JsonPropertyName("doNotDisturb")] public bool DoNotDisturb { get; set; }
    [JsonPropertyName("ballEnabled")] public bool BallEnabled { get; set; } = true;
    [JsonPropertyName("inboxFolder")] public string InboxFolder { get; set; } = "";
    [JsonPropertyName("searchHotkey")] public string SearchHotkey { get; set; } = "Alt+S";
    [JsonPropertyName("recycleKeepDays")] public int RecycleKeepDays { get; set; } = 30;
    [JsonPropertyName("contextMenuEnabled")] public bool ContextMenuEnabled { get; set; }
    [JsonPropertyName("preferredTerminal")] public string PreferredTerminal { get; set; } = "auto";
    [JsonPropertyName("onboardingShown")] public bool OnboardingShown { get; set; }
    [JsonPropertyName("pausedUntilUtc")] public string? PausedUntilUtc { get; set; }
    [JsonPropertyName("dispatchRules")] public List<DispatchRuleDto> DispatchRules { get; set; } = [];
    [JsonPropertyName("ai")] public AiConfigDto? Ai { get; set; }
}

public sealed class AiConfigDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("strategy")] public string Strategy { get; set; } = "ai_first";
    [JsonPropertyName("provider")] public string Provider { get; set; } = "deepseek";
    [JsonPropertyName("apiFormat")] public string ApiFormat { get; set; } = "chat_completions";
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    [JsonPropertyName("model")] public string Model { get; set; } = "deepseek-chat";
    [JsonPropertyName("hasApiKey")] public bool HasApiKey { get; set; }
    [JsonPropertyName("apiKeyHint")] public string? ApiKeyHint { get; set; }
    /// <summary>仅写入时传给后台服务加密保存；读取响应中永远为空。</summary>
    [JsonPropertyName("apiKey")] public string? ApiKey { get; set; }
    [JsonPropertyName("clearApiKey")] public bool ClearApiKey { get; set; }
    [JsonPropertyName("readSnippet")] public bool ReadSnippet { get; set; } = true;
    [JsonPropertyName("confidenceThreshold")] public double ConfidenceThreshold { get; set; } = 0.75;
    [JsonPropertyName("timeoutSeconds")] public int TimeoutSeconds { get; set; } = 25;
    [JsonPropertyName("lastError")] public string? LastError { get; set; }
    [JsonPropertyName("ready")] public bool Ready { get; set; }
    [JsonPropertyName("notReadyReason")] public string? NotReadyReason { get; set; }
}

public sealed class AiTestRequest
{
    [JsonPropertyName("apiFormat")] public string ApiFormat { get; set; } = "";
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("apiKey")] public string? ApiKey { get; set; }
    [JsonPropertyName("timeoutSeconds")] public int TimeoutSeconds { get; set; } = 25;
}

public sealed class AiTestReply
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("latencyMs")] public int LatencyMs { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

public sealed class WatchDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("profileId")] public string ProfileId { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("newOnly")] public bool NewOnly { get; set; } = true;
    [JsonPropertyName("mode")] public string Mode { get; set; } = "auto";
}

public sealed class DelayedFileDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("targetLabel")] public string TargetLabel { get; set; } = "";
    [JsonPropertyName("remainingMinutes")] public int RemainingMinutes { get; set; }
}

public sealed class AutomationStatusReply
{
    [JsonPropertyName("settings")] public AutomationSettingsDto Settings { get; set; } = new();
    [JsonPropertyName("pendingSuggestions")] public int PendingSuggestions { get; set; }
    [JsonPropertyName("paused")] public bool Paused { get; set; }
    [JsonPropertyName("delayed")] public List<DelayedFileDto> Delayed { get; set; } = [];
    [JsonPropertyName("watches")] public List<WatchDto> Watches { get; set; } = [];
    [JsonPropertyName("templates")] public List<string> Templates { get; set; } = [];
    [JsonPropertyName("legacyAvailable")] public bool LegacyAvailable { get; set; }
    [JsonPropertyName("legacyPath")] public string? LegacyPath { get; set; }
    [JsonPropertyName("ballVisible")] public bool BallVisible { get; set; }
    [JsonPropertyName("searchHotkeyRegistered")] public bool SearchHotkeyRegistered { get; set; }
    [JsonPropertyName("searchHotkeyConflict")] public bool SearchHotkeyConflict { get; set; }
    [JsonPropertyName("searchHotkeyDisplay")] public string SearchHotkeyDisplay { get; set; } = "Alt+S";
}

public sealed class BallDropRequest
{
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = [];
    /// <summary>auto、library 或 inbox。</summary>
    [JsonPropertyName("zone")] public string Zone { get; set; } = "auto";
    [JsonPropertyName("libraryId")] public string? LibraryId { get; set; }
}

public sealed class BallDropReply
{
    [JsonPropertyName("movedCount")] public int MovedCount { get; set; }
    [JsonPropertyName("suggestedCount")] public int SuggestedCount { get; set; }
    [JsonPropertyName("skippedCount")] public int SkippedCount { get; set; }
    [JsonPropertyName("destinationCount")] public int DestinationCount { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("taskId")] public string? TaskId { get; set; }
    [JsonPropertyName("needsConfirm")] public bool NeedsConfirm { get; set; }
}

public sealed class RecentOrganizedDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folderName")] public string FolderName { get; set; } = "";
    [JsonPropertyName("taskId")] public string TaskId { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
}

public sealed class BallStatusReply
{
    [JsonPropertyName("visible")] public bool Visible { get; set; }
    [JsonPropertyName("pendingSuggestions")] public int PendingSuggestions { get; set; }
    [JsonPropertyName("paused")] public bool Paused { get; set; }
    [JsonPropertyName("inboxFolder")] public string InboxFolder { get; set; } = "";
    [JsonPropertyName("recentLibraries")] public List<LibraryDto> RecentLibraries { get; set; } = [];
    [JsonPropertyName("recentFiles")] public List<RecentOrganizedDto> RecentFiles { get; set; } = [];
}

public sealed class SmartFolderDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("scopeFolder")] public string? ScopeFolder { get; set; }
}

public sealed class SmartFoldersReply
{
    [JsonPropertyName("items")] public List<SmartFolderDto> Items { get; set; } = [];
}

public sealed class BatchRenamePreviewRequest
{
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = [];
    [JsonPropertyName("find")] public string Find { get; set; } = "";
    [JsonPropertyName("replace")] public string Replace { get; set; } = "";
    [JsonPropertyName("useRegex")] public bool UseRegex { get; set; }
    [JsonPropertyName("ignoreCase")] public bool IgnoreCase { get; set; } = true;
    [JsonPropertyName("numberEnabled")] public bool NumberEnabled { get; set; }
    [JsonPropertyName("numberPrefix")] public string NumberPrefix { get; set; } = "";
    [JsonPropertyName("numberSuffix")] public string NumberSuffix { get; set; } = "";
    [JsonPropertyName("startNumber")] public int StartNumber { get; set; } = 1;
    [JsonPropertyName("step")] public int Step { get; set; } = 1;
    [JsonPropertyName("digits")] public int Digits { get; set; } = 2;
    [JsonPropertyName("numberPosition")] public string NumberPosition { get; set; } = "suffix";
    [JsonPropertyName("dateEnabled")] public bool DateEnabled { get; set; }
    [JsonPropertyName("dateFormat")] public string DateFormat { get; set; } = "yyyyMMdd";
    [JsonPropertyName("dateSource")] public string DateSource { get; set; } = "modified";
    [JsonPropertyName("datePosition")] public string DatePosition { get; set; } = "prefix";
    [JsonPropertyName("caseMode")] public string CaseMode { get; set; } = "none";
    [JsonPropertyName("includeExtension")] public bool IncludeExtension { get; set; }
}

public sealed class BatchRenameRowDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("oldName")] public string OldName { get; set; } = "";
    [JsonPropertyName("newName")] public string NewName { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("note")] public string Note { get; set; } = "";
    [JsonPropertyName("signature")] public long[] Signature { get; set; } = [];
}

public sealed class BatchRenamePreviewReply
{
    [JsonPropertyName("rows")] public List<BatchRenameRowDto> Rows { get; set; } = [];
}

public sealed class BatchRenameApplyRequest
{
    [JsonPropertyName("rows")] public List<BatchRenameRowDto> Rows { get; set; } = [];
}

public sealed class DuplicateScanRequest
{
    [JsonPropertyName("roots")] public List<string> Roots { get; set; } = [];
    [JsonPropertyName("minSizeBytes")] public long MinSizeBytes { get; set; } = 1;
}

public sealed class DuplicateFileDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("modified")] public string Modified { get; set; } = "";
    [JsonPropertyName("suggestedKeep")] public bool SuggestedKeep { get; set; }
}

public sealed class DuplicateGroupDto
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("reclaimableBytes")] public long ReclaimableBytes { get; set; }
    [JsonPropertyName("files")] public List<DuplicateFileDto> Files { get; set; } = [];
}

public sealed class DuplicateScanReply
{
    [JsonPropertyName("scannedFiles")] public int ScannedFiles { get; set; }
    [JsonPropertyName("groupCount")] public int GroupCount { get; set; }
    [JsonPropertyName("duplicateFileCount")] public int DuplicateFileCount { get; set; }
    [JsonPropertyName("reclaimableBytes")] public long ReclaimableBytes { get; set; }
    [JsonPropertyName("groups")] public List<DuplicateGroupDto> Groups { get; set; } = [];
}

public sealed class SpaceAnalyzeRequest
{
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("largeThresholdMB")] public int LargeThresholdMB { get; set; } = 50;
}

public sealed class SpaceBucketDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
    [JsonPropertyName("ratio")] public double Ratio { get; set; }
}

public sealed class CleanupCandidateDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("modified")] public string Modified { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

public sealed class SpaceAnalyzeReply
{
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
    [JsonPropertyName("folderCount")] public int FolderCount { get; set; }
    [JsonPropertyName("topFolders")] public List<SpaceBucketDto> TopFolders { get; set; } = [];
    [JsonPropertyName("categories")] public List<SpaceBucketDto> Categories { get; set; } = [];
    [JsonPropertyName("largeFiles")] public List<CleanupCandidateDto> LargeFiles { get; set; } = [];
    [JsonPropertyName("staleDownloads")] public List<CleanupCandidateDto> StaleDownloads { get; set; } = [];
    [JsonPropertyName("oldInstallers")] public List<CleanupCandidateDto> OldInstallers { get; set; } = [];
}

public sealed class SourcePresetDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("detectedPath")] public string? DetectedPath { get; set; }
}

public sealed class SourcePresetsReply
{
    [JsonPropertyName("presets")] public List<SourcePresetDto> Presets { get; set; } = [];
}

public sealed class WeeklyStatDto
{
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class WeeklyReportReply
{
    [JsonPropertyName("periodLabel")] public string PeriodLabel { get; set; } = "";
    [JsonPropertyName("totalTasks")] public int TotalTasks { get; set; }
    [JsonPropertyName("organizedFiles")] public int OrganizedFiles { get; set; }
    [JsonPropertyName("undoneTasks")] public int UndoneTasks { get; set; }
    [JsonPropertyName("pendingSuggestions")] public int PendingSuggestions { get; set; }
    [JsonPropertyName("byOrigin")] public List<WeeklyStatDto> ByOrigin { get; set; } = [];
    [JsonPropertyName("topDestinations")] public List<WeeklyStatDto> TopDestinations { get; set; } = [];
}

public sealed class ConfigTransferReply
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("profiles")] public int Profiles { get; set; }
    [JsonPropertyName("dispatchRules")] public int DispatchRules { get; set; }
    [JsonPropertyName("watches")] public int Watches { get; set; }
    [JsonPropertyName("favorites")] public int Favorites { get; set; }
    [JsonPropertyName("smartFolders")] public int SmartFolders { get; set; }
}

public sealed class PauseRequest
{
    /// <summary>正数为暂停分钟数，0 为恢复，-1 为暂停直到手动恢复。</summary>
    [JsonPropertyName("minutes")] public int Minutes { get; set; }
}

public sealed class SimulateRequest
{
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("profileId")] public string? ProfileId { get; set; }
    [JsonPropertyName("useAi")] public bool? UseAi { get; set; }
}

public sealed class SimulationRowDto
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("matchedRule")] public string MatchedRule { get; set; } = "";
    [JsonPropertyName("targetLabel")] public string TargetLabel { get; set; } = "";
    [JsonPropertyName("targetPath")] public string TargetPath { get; set; } = "";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("delayMinutes")] public int DelayMinutes { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("byAi")] public bool ByAi { get; set; }
    [JsonPropertyName("confidence")] public double? Confidence { get; set; }
    [JsonPropertyName("needsUserInput")] public bool NeedsUserInput { get; set; }
    [JsonPropertyName("snippet")] public string? Snippet { get; set; }
}

public sealed class SimulateReply
{
    [JsonPropertyName("rows")] public List<SimulationRowDto> Rows { get; set; } = [];
}

public sealed class SuggestionDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("origin")] public string Origin { get; set; } = "";
    [JsonPropertyName("libraryId")] public string? LibraryId { get; set; }
    [JsonPropertyName("targetLabel")] public string TargetLabel { get; set; } = "";
    [JsonPropertyName("targetRoot")] public string TargetRoot { get; set; } = "";
    [JsonPropertyName("targetPath")] public string TargetPath { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("created")] public double Created { get; set; }
    [JsonPropertyName("needsTarget")] public bool NeedsTarget { get; set; }
    [JsonPropertyName("snippet")] public string? Snippet { get; set; }
}

public sealed class HabitHintDto
{
    [JsonPropertyName("patternKey")] public string PatternKey { get; set; } = "";
    [JsonPropertyName("keyword")] public string Keyword { get; set; } = "";
    [JsonPropertyName("libraryId")] public string LibraryId { get; set; } = "";
    [JsonPropertyName("libraryName")] public string LibraryName { get; set; } = "";
    [JsonPropertyName("subfolder")] public string Subfolder { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class SuggestionsReply
{
    [JsonPropertyName("items")] public List<SuggestionDto> Items { get; set; } = [];
    [JsonPropertyName("habit")] public HabitHintDto? Habit { get; set; }
    [JsonPropertyName("counts")] public Dictionary<string, int> Counts { get; set; } = [];
}

public sealed class SuggestionActionRequest
{
    [JsonPropertyName("ids")] public List<string>? Ids { get; set; }
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("customDestination")] public string? CustomDestination { get; set; }
    [JsonPropertyName("patternKey")] public string? PatternKey { get; set; }
    [JsonPropertyName("condition")] public string? Condition { get; set; }
    [JsonPropertyName("ruleName")] public string? RuleName { get; set; }
    [JsonPropertyName("targetLibraryId")] public string? TargetLibraryId { get; set; }
}

public sealed class LegacyImportReply
{
    [JsonPropertyName("profiles")] public int Profiles { get; set; }
    [JsonPropertyName("watches")] public int Watches { get; set; }
    [JsonPropertyName("tasks")] public int Tasks { get; set; }
    [JsonPropertyName("tags")] public int Tags { get; set; }
}

public sealed class TabEntryDto
{
    [JsonPropertyName("folder")] public string? Folder { get; set; }
    [JsonPropertyName("query")] public string? Query { get; set; }
    [JsonPropertyName("tag")] public string? Tag { get; set; }
}

public sealed class TabStateDto
{
    [JsonPropertyName("active")] public int Active { get; set; }
    [JsonPropertyName("tabs")] public List<TabEntryDto> Tabs { get; set; } = [];
}

/// <summary>收藏夹（侧栏里固定的文件夹）。改动只由后台服务写入。</summary>
public static class PlaceMethods
{
    /// <summary>列出收藏夹，响应 <see cref="PlacesReply"/>。顺带按文件身份找回改名或移动过的文件夹。</summary>
    public const string List = "places.list";
    /// <summary>path，index 可省。</summary>
    public const string Pin = "places.pin";
    /// <summary>path。</summary>
    public const string Unpin = "places.unpin";
    /// <summary>path，index：调整顺序。</summary>
    public const string Move = "places.move";
    /// <summary>path，newPath：找不到的收藏重新指向另一个文件夹。</summary>
    public const string Relocate = "places.relocate";
}

public sealed class PlaceRequest
{
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("newPath")] public string? NewPath { get; set; }
}

public sealed class PlaceDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("missing")] public bool Missing { get; set; }
    [JsonPropertyName("moved")] public bool Moved { get; set; }
}

public sealed class PlacesReply
{
    [JsonPropertyName("items")] public List<PlaceDto> Items { get; set; } = [];
    /// <summary>收藏夹保存过没有；没有时界面放入默认的常用位置。</summary>
    [JsonPropertyName("initialized")] public bool Initialized { get; set; }
}

public sealed class OpRequest
{
    [JsonPropertyName("paths")] public List<string>? Paths { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("destination")] public string? Destination { get; set; }
    [JsonPropertyName("parent")] public string? Parent { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("ids")] public List<string>? Ids { get; set; }
    [JsonPropertyName("taskId")] public string? TaskId { get; set; }
    [JsonPropertyName("itemIndex")] public int? ItemIndex { get; set; }
    [JsonPropertyName("collision")] public string? Collision { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("intoSubfolder")] public bool IntoSubfolder { get; set; }
}

public sealed class OpItemDto
{
    [JsonPropertyName("op")] public string Op { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class OpReply
{
    [JsonPropertyName("taskId")] public string TaskId { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    /// <summary>一句话结果，界面直接显示。</summary>
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("items")] public List<OpItemDto> Items { get; set; } = [];
    /// <summary>这条记录现在还能不能撤销。</summary>
    [JsonPropertyName("undoable")] public bool Undoable { get; set; }
}

public sealed class OpHistoryEntry
{
    [JsonPropertyName("taskId")] public string TaskId { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("undoable")] public bool Undoable { get; set; }
    [JsonPropertyName("items")] public List<OpItemDto> Items { get; set; } = [];
}

public sealed class RecycleEntryDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("original")] public string Original { get; set; } = "";
    [JsonPropertyName("folder")] public bool Folder { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    /// <summary>删除时间（Unix 秒）。</summary>
    [JsonPropertyName("deleted")] public double Deleted { get; set; }
}

public sealed class RecycleReply
{
    [JsonPropertyName("entries")] public List<RecycleEntryDto> Entries { get; set; } = [];
    [JsonPropertyName("totalSize")] public long TotalSize { get; set; }
}

public sealed class SearchRequest
{
    /// <summary>搜索条里的原始输入，词和筛选写法都在里面；为空时返回最近打开或整理过的项目。</summary>
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("limit")] public int Limit { get; set; } = 50;
    /// <summary>可选：限定只在这个文件夹下搜索（主窗口 Ctrl+F 搜索当前文件夹）。</summary>
    [JsonPropertyName("scopeFolder")] public string? ScopeFolder { get; set; }
}

public sealed class SearchHitDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folder")] public bool Folder { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    /// <summary>修改时间，Unix 纪元起的纳秒数。</summary>
    [JsonPropertyName("mtime")] public long Mtime { get; set; }
    /// <summary>是否为最近打开或最近整理过的项目。</summary>
    [JsonPropertyName("recent")] public bool Recent { get; set; }
}

public sealed class SearchReply
{
    [JsonPropertyName("hits")] public List<SearchHitDto> Hits { get; set; } = [];
    /// <summary>匹配总数，可能多于返回的条数。</summary>
    [JsonPropertyName("total")] public int Total { get; set; }
    /// <summary>这次搜索里没有生效的部分的说明；没有时省略。</summary>
    [JsonPropertyName("note")] public string? Note { get; set; }
    /// <summary>后台服务处理这次搜索用的时间，微秒。</summary>
    [JsonPropertyName("micros")] public long Micros { get; set; }
}

public sealed class PathRequest
{
    [JsonPropertyName("path")] public string? Path { get; set; }
}

public sealed class IndexStatus
{
    [JsonPropertyName("roots")] public List<string> Roots { get; set; } = [];
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("memoryBytes")] public long MemoryBytes { get; set; }
    [JsonPropertyName("scanning")] public bool Scanning { get; set; }
    /// <summary>最近一次完成索引扫描的 Unix 秒数。</summary>
    [JsonPropertyName("lastScanned")] public double? LastScanned { get; set; }
    /// <summary>最近一次后台扫描的错误；没有时省略。</summary>
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class PingReply
{
    [JsonPropertyName("protocol")] public int Protocol { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("pid")] public int ProcessId { get; set; }
    /// <summary>启动时中断恢复核对过的任务数。</summary>
    [JsonPropertyName("recovered")] public int Recovered { get; set; }
}

public sealed class TaskSummary
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("items")] public int Items { get; set; }
}

[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(PingReply))]
[JsonSerializable(typeof(List<TaskSummary>))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(SearchReply))]
[JsonSerializable(typeof(PathRequest))]
[JsonSerializable(typeof(IndexStatus))]
[JsonSerializable(typeof(OpRequest))]
[JsonSerializable(typeof(OpReply))]
[JsonSerializable(typeof(List<OpHistoryEntry>))]
[JsonSerializable(typeof(RecycleReply))]
[JsonSerializable(typeof(PlaceRequest))]
[JsonSerializable(typeof(PlacesReply))]
[JsonSerializable(typeof(TagRequest))]
[JsonSerializable(typeof(TagSummaryReply))]
[JsonSerializable(typeof(FolderTagsReply))]
[JsonSerializable(typeof(TagItemsReply))]
[JsonSerializable(typeof(LibrariesReply))]
[JsonSerializable(typeof(FolderCategoryDto))]
[JsonSerializable(typeof(FolderScanRequest))]
[JsonSerializable(typeof(FolderScanReply))]
[JsonSerializable(typeof(CreateLibraryRequest))]
[JsonSerializable(typeof(OrganizePreviewRequest))]
[JsonSerializable(typeof(OrganizePreviewReply))]
[JsonSerializable(typeof(OrganizeApplyRequest))]
[JsonSerializable(typeof(TabStateDto))]
[JsonSerializable(typeof(AutomationSettingsDto))]
[JsonSerializable(typeof(AiConfigDto))]
[JsonSerializable(typeof(AiTestRequest))]
[JsonSerializable(typeof(AiTestReply))]
[JsonSerializable(typeof(AutomationStatusReply))]
[JsonSerializable(typeof(WatchDto))]
[JsonSerializable(typeof(PauseRequest))]
[JsonSerializable(typeof(SimulateRequest))]
[JsonSerializable(typeof(SimulateReply))]
[JsonSerializable(typeof(SuggestionsReply))]
[JsonSerializable(typeof(SuggestionActionRequest))]
[JsonSerializable(typeof(LegacyImportReply))]
[JsonSerializable(typeof(BallDropRequest))]
[JsonSerializable(typeof(BallDropReply))]
[JsonSerializable(typeof(RecentOrganizedDto))]
[JsonSerializable(typeof(BallStatusReply))]
[JsonSerializable(typeof(SmartFolderDto))]
[JsonSerializable(typeof(SmartFoldersReply))]
[JsonSerializable(typeof(BatchRenamePreviewRequest))]
[JsonSerializable(typeof(BatchRenameRowDto))]
[JsonSerializable(typeof(BatchRenamePreviewReply))]
[JsonSerializable(typeof(BatchRenameApplyRequest))]
[JsonSerializable(typeof(DuplicateScanRequest))]
[JsonSerializable(typeof(DuplicateScanReply))]
[JsonSerializable(typeof(SpaceAnalyzeRequest))]
[JsonSerializable(typeof(SpaceAnalyzeReply))]
[JsonSerializable(typeof(SourcePresetsReply))]
[JsonSerializable(typeof(WeeklyReportReply))]
[JsonSerializable(typeof(ConfigTransferReply))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class IpcJson : JsonSerializerContext
{
    public static JsonElement Element<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        JsonSerializer.SerializeToElement(value, info);
}

public static class PipeNames
{
    /// <summary>每个 Windows 用户一条管道；服务端另外限制只有当前用户可以连接。</summary>
    public static string ForCurrentUser(string? suffix = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"guixu-agent-{identity.User?.Value ?? Environment.UserName}{(suffix is null ? "" : "-" + suffix)}";
    }
}

public static class Framing
{
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    public static async Task WriteAsync(Stream stream, IpcMessage message, CancellationToken cancellation = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, IpcJson.Default.IpcMessage);
        if (body.Length > MaxMessageBytes)
            throw new InvalidDataException("消息超过长度上限。");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, cancellation);
        await stream.FlushAsync(cancellation);
    }

    /// <summary>读取一条消息；对端正常关闭连接时返回 null。</summary>
    public static async Task<IpcMessage?> ReadAsync(Stream stream, CancellationToken cancellation = default)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, cancellation);
        if (read == 0)
            return null;
        if (read < 4)
            throw new EndOfStreamException("消息头不完整。");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes)
            throw new InvalidDataException($"消息长度无效：{length}");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellation);
        return JsonSerializer.Deserialize(body, IpcJson.Default.IpcMessage)
            ?? throw new InvalidDataException("消息为空。");
    }
}
