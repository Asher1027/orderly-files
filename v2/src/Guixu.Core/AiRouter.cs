using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Guixu.Core;

/// <summary>支持的 AI 上游接口协议格式。</summary>
public static class AiApiFormats
{
    public const string ChatCompletions = "chat_completions";
    public const string Responses = "responses";
}

/// <summary>内置 AI 服务商一键预设（支持 OpenAI Chat Completions 与 OpenAI Responses API）。</summary>
public sealed record AiProviderPreset(
    string Id,
    string Label,
    string BaseUrl,
    string DefaultModel,
    bool RequiresApiKey,
    string Note,
    string ApiFormat = AiApiFormats.ChatCompletions);

/// <summary>AI 智能分流配置，保存在 automation.json 中；API Key 仅以 Windows DPAPI 密文存放。</summary>
public sealed class AiDispatchConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    /// <summary>ai_first（默认）：优先读取自然语言描述、已有子目录与文件预读内容；hybrid：显式精确规则先分，其余交 AI。</summary>
    [JsonPropertyName("strategy")] public string Strategy { get; set; } = "ai_first";
    [JsonPropertyName("provider")] public string Provider { get; set; } = "deepseek";
    /// <summary>接口协议格式：chat_completions（默认，/chat/completions）或 responses（OpenAI Responses API，/responses）。</summary>
    [JsonPropertyName("api_format")] public string ApiFormat { get; set; } = AiApiFormats.ChatCompletions;
    [JsonPropertyName("base_url")] public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    [JsonPropertyName("model")] public string Model { get; set; } = "deepseek-chat";
    [JsonPropertyName("api_key_protected")] public string? ApiKeyProtected { get; set; }
    [JsonPropertyName("api_key_hint")] public string? ApiKeyHint { get; set; }
    /// <summary>是否允许只读提取文本/Office 文档前 600 字摘要发送给 AI。</summary>
    [JsonPropertyName("read_snippet")] public bool ReadSnippet { get; set; } = true;
    /// <summary>置信度达到该阈值且监控为自动模式时直接移走；低于阈值（>=0.35）进入建议中心。</summary>
    [JsonPropertyName("confidence_threshold")] public double ConfidenceThreshold { get; set; } = 0.75;
    [JsonPropertyName("timeout_seconds")] public int TimeoutSeconds { get; set; } = 25;

    public AiDispatchConfig Clone() => new()
    {
        Enabled = Enabled,
        Strategy = Strategy,
        Provider = Provider,
        ApiFormat = ApiFormat,
        BaseUrl = BaseUrl,
        Model = Model,
        ApiKeyProtected = ApiKeyProtected,
        ApiKeyHint = ApiKeyHint,
        ReadSnippet = ReadSnippet,
        ConfidenceThreshold = ConfidenceThreshold,
        TimeoutSeconds = TimeoutSeconds,
    };

    /// <summary>导出配置时清除本地加密的 API Key，防止密钥外泄。</summary>
    public AiDispatchConfig WithoutSecrets()
    {
        var copy = Clone();
        copy.ApiKeyProtected = null;
        copy.ApiKeyHint = null;
        return copy;
    }

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKeyProtected);
}

/// <summary>单条 AI 分流结果（包含目标文件夹、可选已有子目录、置信度、理由、预读摘要与是否使用视觉看图）。</summary>
public sealed record AiFileDecision(
    string FilePath,
    string TargetLibraryId,
    double Confidence,
    string Reason,
    string? TargetSubfolder = null,
    string? PreReadSnippet = null,
    bool VisionUsed = false);

public sealed record AiTestOutcome(bool Ok, int LatencyMs, string Message);

/// <summary>AI 扫描理解单个文件夹结构的结果（AI 未开启或出错时优雅回退为本地扫描快照）。</summary>
public sealed class AiFolderAnalysis
{
    public required FolderStructureSnapshot Snapshot { get; init; }
    public bool UsedAi { get; init; }
    public string? Error { get; init; }
}

/// <summary>使用 Windows DPAPI（当前用户作用域）保护本地 API Key，不写明文且零外部依赖。</summary>
public static partial class AiSecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Guixu.AiSecret.v1");
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob dataIn,
        nint description,
        ref DataBlob optionalEntropy,
        nint reserved,
        nint promptStruct,
        uint flags,
        out DataBlob dataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob dataIn,
        nint description,
        ref DataBlob optionalEntropy,
        nint reserved,
        nint promptStruct,
        uint flags,
        out DataBlob dataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);

    public static unsafe string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return "";
        var input = Encoding.UTF8.GetBytes(plainText);
        fixed (byte* inPtr = input)
        fixed (byte* entPtr = Entropy)
        {
            var inBlob = new DataBlob { cbData = (uint)input.Length, pbData = (nint)inPtr };
            var entBlob = new DataBlob { cbData = (uint)Entropy.Length, pbData = (nint)entPtr };
            if (!CryptProtectData(ref inBlob, 0, ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                throw new GuixuException("系统加密保存 API Key 失败。");
            try
            {
                var encrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, encrypted, 0, encrypted.Length);
                return Convert.ToBase64String(encrypted);
            }
            finally
            {
                if (outBlob.pbData != 0)
                    LocalFree(outBlob.pbData);
            }
        }
    }

    public static unsafe string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
            return null;
        byte[] input;
        try
        {
            input = Convert.FromBase64String(protectedBase64);
        }
        catch (FormatException)
        {
            return null;
        }
        if (input.Length == 0)
            return null;
        fixed (byte* inPtr = input)
        fixed (byte* entPtr = Entropy)
        {
            var inBlob = new DataBlob { cbData = (uint)input.Length, pbData = (nint)inPtr };
            var entBlob = new DataBlob { cbData = (uint)Entropy.Length, pbData = (nint)entPtr };
            if (!CryptUnprotectData(ref inBlob, 0, ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                return null;
            try
            {
                var decrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, decrypted, 0, decrypted.Length);
                return Encoding.UTF8.GetString(decrypted);
            }
            finally
            {
                if (outBlob.pbData != 0)
                    LocalFree(outBlob.pbData);
            }
        }
    }

    public static string Mask(string plainText)
    {
        var trimmed = plainText.Trim();
        if (trimmed.Length == 0)
            return "";
        if (trimmed.Length <= 8)
            return "****";
        return $"{trimmed[..3]}****{trimmed[^4..]}";
    }
}

/// <summary>只读轻量摘要提取：委托给 <see cref="FilePreReader"/>（支持纯文本、Office OpenXML、PDF、ZIP 与图片尺寸）。</summary>
public static class AiSnippetExtractor
{
    public static string? Read(string filePath, int maxChars = 600) => FilePreReader.Read(filePath, maxChars);
}

/// <summary>
/// AI 语义分流路由器：通过通用 OpenAI 兼容 Chat Completions 接口，结合多个目标文件夹的说明与示例文件，
/// 批量分析未命中固定规则（或 AI 优先模式下）的新文件，返回结构化目标文件夹 ID、置信度与中文理由。
/// </summary>
public sealed partial class AiRouter
{
    public const string StayTarget = "stay";

    public static readonly IReadOnlyList<AiProviderPreset> Presets =
    [
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat", true, "性价比高，中文理解准确"),
        new("qwen", "通义千问", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", true, "阿里云百炼 DashScope 兼容接口"),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", true, "响应快，提供免费/低价档"),
        new("kimi", "Kimi", "https://api.moonshot.cn/v1", "moonshot-v1-8k", true, "Moonshot OpenAI 兼容接口"),
        new("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct", true, "支持多款开源模型"),
        new("ollama", "本地 Ollama", "http://localhost:11434/v1", "qwen2.5:7b", false, "完全本地离线，无需 API Key"),
        new("openai", "OpenAI Chat", "https://api.openai.com/v1", "gpt-4o-mini", true, "OpenAI Chat Completions 接口（/chat/completions）"),
        new("openai_responses", "OpenAI Responses", "https://api.openai.com/v1", "gpt-4.1-mini", true, "OpenAI Responses API（/responses）及兼容中转上游", AiApiFormats.Responses),
        new("custom", "自定义接口", "", "", false, "任意兼容 /chat/completions 或 /responses 的服务"),
    ];

    private readonly Func<HttpMessageHandler>? _handlerFactory;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, (AiFileDecision Decision, DateTimeOffset ExpiresUtc)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _visionUnsupported = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastError;

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkTag();

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFence();

    public AiRouter(Func<HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory;
    }

    public string? LastError
    {
        get { lock (_cacheGate) return _lastError; }
        private set { lock (_cacheGate) _lastError = value; }
    }

    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
            _visionUnsupported.Clear();
        }
    }

    public static string NormalizeApiFormat(string? apiFormat) =>
        string.Equals((apiFormat ?? "").Trim(), AiApiFormats.Responses, StringComparison.OrdinalIgnoreCase)
            ? AiApiFormats.Responses
            : AiApiFormats.ChatCompletions;

    public static string ResolveApiFormat(string? apiFormat, string? baseUrl)
    {
        var (pathPart, _) = SplitUrlQuery(baseUrl);
        if (pathPart.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            return AiApiFormats.Responses;
        if (pathPart.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return AiApiFormats.ChatCompletions;
        return NormalizeApiFormat(apiFormat);
    }

    public static string NormalizeEndpoint(string baseUrl, string? apiFormat = null)
    {
        var (pathPart, queryPart) = SplitUrlQuery(baseUrl);
        if (pathPart.Length == 0)
            throw new GuixuException("请先填写 AI 接口地址（Base URL）。");
        if (pathPart.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            || pathPart.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return pathPart + queryPart;
        var format = NormalizeApiFormat(apiFormat);
        var suffix = format == AiApiFormats.Responses ? "/responses" : "/chat/completions";
        return pathPart + suffix + queryPart;
    }

    private static (string PathPart, string QueryPart) SplitUrlQuery(string? url)
    {
        var trimmed = (url ?? "").Trim();
        var qIdx = trimmed.IndexOf('?');
        if (qIdx >= 0)
            return (trimmed[..qIdx].TrimEnd('/'), trimmed[qIdx..]);
        return (trimmed.TrimEnd('/'), "");
    }

    public static bool RequiresApiKey(AiDispatchConfig config)
    {
        if (string.Equals(config.Provider, "ollama", StringComparison.OrdinalIgnoreCase)
            || string.Equals(config.Provider, "custom", StringComparison.OrdinalIgnoreCase))
            return false;
        var url = (config.BaseUrl ?? "").Trim();
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("127.0.0.1", StringComparison.Ordinal)
                || host.Equals("::1", StringComparison.Ordinal)
                || host.StartsWith("192.168.", StringComparison.Ordinal)
                || host.StartsWith("10.", StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public static bool IsReady(AiDispatchConfig config, out string? reason)
    {
        if (!config.Enabled)
        {
            reason = "AI 分流未开启";
            return false;
        }
        if (string.IsNullOrWhiteSpace(config.BaseUrl) || string.IsNullOrWhiteSpace(config.Model))
        {
            reason = "请填写完整的 AI 接口地址与模型名称";
            return false;
        }
        if (RequiresApiKey(config) && string.IsNullOrWhiteSpace(config.ApiKeyProtected))
        {
            reason = "请先填写 API Key";
            return false;
        }
        reason = null;
        return true;
    }

    public AiTestOutcome TestConnection(AiDispatchConfig config, string? overridePlainApiKey = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(config.Model))
                return new AiTestOutcome(false, 0, "请填写模型名称。");
            var apiKey = !string.IsNullOrWhiteSpace(overridePlainApiKey)
                ? overridePlainApiKey.Trim()
                : AiSecretStore.Unprotect(config.ApiKeyProtected);

            var content = SendModelRequest(
                config,
                apiKey,
                systemPrompt: null,
                userContent: "只回复OK",
                maxTokens: 16,
                temperature: 0.0,
                timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 5, 60));
            sw.Stop();
            LastError = null;
            var preview = string.IsNullOrWhiteSpace(content) ? "连接正常" : content.Trim();
            if (preview.Length > 40)
                preview = preview[..40] + "…";
            var protocolLabel = ResolveApiFormat(config.ApiFormat, config.BaseUrl) == AiApiFormats.Responses ? "Responses API" : "Chat Completions";
            return new AiTestOutcome(true, (int)sw.ElapsedMilliseconds, $"连接成功（{protocolLabel}，{(int)sw.ElapsedMilliseconds}ms），模型回复：{preview}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            LastError = ex.Message;
            return new AiTestOutcome(false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>
    /// 设置被托管文件夹前调用：先只读扫描文件夹的既有子目录与内容样本；若 AI 已启用则请 AI 理解组织结构、
    /// 概括每个已有子目录的用途并生成建议的自然语言描述。AI 未开启或出错时优雅返回本地扫描结果。
    /// </summary>
    public AiFolderAnalysis AnalyzeFolder(string folderPath, AiDispatchConfig config, string? userDescription = null, bool useAi = true)
    {
        var snapshot = FolderStructureScanner.Scan(folderPath);
        if (!useAi || !IsReady(config, out _))
            return new AiFolderAnalysis { Snapshot = snapshot, UsedAi = false };
        if (snapshot.TotalFileCount == 0 && snapshot.Subfolders.Count == 0)
            return new AiFolderAnalysis { Snapshot = snapshot, UsedAi = false };

        try
        {
            var apiKey = AiSecretStore.Unprotect(config.ApiKeyProtected);
            var payload = new AiFolderAnalysisPayload
            {
                FolderName = Path.GetFileName(snapshot.Path.TrimEnd('\\')) ?? snapshot.Path,
                UserDescription = string.IsNullOrWhiteSpace(userDescription) ? null : userDescription.Trim(),
                RootFileCount = snapshot.RootFileCount,
                RootSampleFiles = snapshot.RootSampleFiles.Count > 0 ? snapshot.RootSampleFiles : null,
                Subfolders = snapshot.Subfolders.Count > 0
                    ? [.. snapshot.Subfolders.Select(s => new AiSubfolderContext
                    {
                        Name = s.Name,
                        FileCount = s.FileCount,
                        DominantTypes = s.DominantTypes.Count > 0 ? s.DominantTypes : null,
                        SampleFiles = s.SampleFiles.Count > 0 ? s.SampleFiles : null,
                    })]
                    : null,
            };
            var content = SendModelRequest(
                config,
                apiKey,
                FolderAnalysisSystemPrompt,
                JsonSerializer.Serialize(payload, GuixuJson.Compact.AiFolderAnalysisPayload),
                maxTokens: 900,
                temperature: 0.1,
                timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 5, 90));
            var parsed = ParseFolderAnalysis(content);
            LastError = null;
            if (parsed is not null)
            {
                if (!string.IsNullOrWhiteSpace(parsed.Summary))
                    snapshot.AiSummary = parsed.Summary.Trim();
                if (!string.IsNullOrWhiteSpace(parsed.SuggestedDescription))
                    snapshot.SuggestedDescription = parsed.SuggestedDescription.Trim();
                if (parsed.Categories is { Count: > 0 })
                {
                    foreach (var cat in parsed.Categories)
                    {
                        if (string.IsNullOrWhiteSpace(cat.Name) || string.IsNullOrWhiteSpace(cat.Purpose))
                            continue;
                        var match = snapshot.Subfolders.FirstOrDefault(s => string.Equals(s.Name, cat.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                            match.Summary = cat.Purpose.Trim();
                    }
                }
                snapshot.UsedAi = true;
                return new AiFolderAnalysis { Snapshot = snapshot, UsedAi = true };
            }
            return new AiFolderAnalysis { Snapshot = snapshot, UsedAi = false, Error = "AI 未返回可解析的目录结构摘要" };
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return new AiFolderAnalysis { Snapshot = snapshot, UsedAi = false, Error = ex.Message };
        }
    }

    /// <summary>批量分析多个文件并分配到已设定的多个目标文件夹（含目标内已有子目录）；自带签名缓存与批量合并请求。</summary>
    public Dictionary<string, AiFileDecision> ClassifyBatch(
        IReadOnlyList<string> filePaths,
        IReadOnlyList<Profile> profiles,
        AiDispatchConfig config,
        bool bypassCache = false)
    {
        var result = new Dictionary<string, AiFileDecision>(StringComparer.OrdinalIgnoreCase);
        if (filePaths.Count == 0 || !IsReady(config, out _))
            return result;

        var validTargets = profiles.Where(p => Directory.Exists(p.Path)).ToList();
        if (validTargets.Count == 0)
            return result;

        var apiKey = AiSecretStore.Unprotect(config.ApiKeyProtected);
        var targetContexts = BuildTargetContexts(validTargets);
        var fingerprint = BuildFingerprint(config, validTargets, targetContexts);
        var nowUtc = DateTimeOffset.UtcNow;

        var toQuery = new List<(string Path, string CacheKey)>();
        foreach (var filePath in filePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(filePath))
                continue;
            var sig = TryFileKey(filePath);
            var cacheKey = $"{fingerprint}|{sig}";
            if (!bypassCache)
            {
                lock (_cacheGate)
                {
                    if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > nowUtc)
                    {
                        result[filePath] = cached.Decision;
                        continue;
                    }
                }
            }
            toQuery.Add((filePath, cacheKey));
        }

        if (toQuery.Count == 0)
            return result;

        var validIds = validTargets.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var textItems = new List<(string Path, string CacheKey)>();
        var visionItems = new List<(string Path, string CacheKey, string DataUrl)>();
        var visionAllowed = config.ReadSnippet && !IsVisionUnsupported(config);

        foreach (var item in toQuery)
        {
            if (visionAllowed && FilePreReader.IsVisionImageFile(item.Path)
                && FilePreReader.TryReadImageDataUrl(item.Path) is { } dataUrl)
                visionItems.Add((item.Path, item.CacheKey, dataUrl));
            else
                textItems.Add(item);
        }

        AiFileDecision FinalizeDecision(string fp, string? previewSnippet, AiDecisionItem? item, bool visionUsed)
        {
            AiFileDecision decision;
            if (item is not null)
            {
                var chosen = (item.TargetId ?? "").Trim();
                var conf = double.IsNaN(item.Confidence) ? 0 : Math.Clamp(item.Confidence, 0.0, 1.0);
                var reason = string.IsNullOrWhiteSpace(item.Reason) ? "AI 语义匹配" : item.Reason.Trim();
                var safeSub = SanitizeSubfolder(item.Subfolder);
                if (string.Equals(chosen, StayTarget, StringComparison.OrdinalIgnoreCase) || !validIds.Contains(chosen))
                    decision = new AiFileDecision(fp, StayTarget, conf, reason, null, previewSnippet, visionUsed);
                else
                {
                    var canonicalProfile = validTargets.First(t => string.Equals(t.Id, chosen, StringComparison.OrdinalIgnoreCase));
                    decision = new AiFileDecision(fp, canonicalProfile.Id, conf, reason, canonicalProfile.Flat ? null : safeSub, previewSnippet, visionUsed);
                }
            }
            else
            {
                decision = new AiFileDecision(fp, StayTarget, 0, "AI 未返回该文件的分类结果", null, previewSnippet, visionUsed);
            }
            return EnforceImageSafetyGuard(fp, decision, visionUsed, previewSnippet);
        }

        // 1. 非图片（或关闭预读/模型不支持视觉的图片）每次最多批量发 15 个文件
        const int batchSize = 15;
        for (var offset = 0; offset < textItems.Count; offset += batchSize)
        {
            var chunk = textItems.GetRange(offset, Math.Min(batchSize, textItems.Count - offset));
            try
            {
                var fileContexts = new List<AiFileContext>(chunk.Count);
                var snippetByIndex = new Dictionary<int, string?>();
                for (var i = 0; i < chunk.Count; i++)
                {
                    var fp = chunk[i].Path;
                    var (ctx, previewSnippet) = BuildFileContext(i, fp, config.ReadSnippet, imageAttached: false);
                    snippetByIndex[i] = previewSnippet;
                    fileContexts.Add(ctx);
                }

                var payloadObj = new AiPromptPayload { Targets = targetContexts, Files = fileContexts };
                var payloadJson = JsonSerializer.Serialize(payloadObj, GuixuJson.Compact.AiPromptPayload);
                var replyText = SendModelRequest(
                    config,
                    apiKey,
                    SystemPrompt,
                    payloadJson,
                    maxTokens: Math.Clamp(chunk.Count * 130 + 256, 512, 2600),
                    temperature: 0.1,
                    timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 5, 90),
                    imageDataUrl: null,
                    out var visionUsed);
                var parsed = ParseDecisions(replyText);
                LastError = null;

                var byIndex = new Dictionary<int, AiDecisionItem>();
                foreach (var item in parsed)
                    byIndex[item.Index] = item;

                for (var i = 0; i < chunk.Count; i++)
                {
                    var (fp, cacheKey) = chunk[i];
                    var decision = FinalizeDecision(fp, snippetByIndex.GetValueOrDefault(i), byIndex.GetValueOrDefault(i), visionUsed);
                    result[fp] = decision;
                    StoreCache(cacheKey, decision, nowUtc);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                // 单批失败时优雅降级，不抛异常阻塞文件监控，也不写入长期缓存便于稍后重试
            }
        }

        // 2. 图片文件逐张多模态看图（并发上限 3），避免多图混index，若模型不支持视觉自动降级并触发防盲猜保护
        void ProcessVisionItem((string Path, string CacheKey, string DataUrl) item)
        {
            try
            {
                var useImage = !IsVisionUnsupported(config);
                var (ctx, previewSnippet) = BuildFileContext(0, item.Path, config.ReadSnippet, imageAttached: useImage);
                var payloadObj = new AiPromptPayload { Targets = targetContexts, Files = [ctx] };
                var payloadJson = JsonSerializer.Serialize(payloadObj, GuixuJson.Compact.AiPromptPayload);
                var replyText = SendModelRequest(
                    config,
                    apiKey,
                    SystemPrompt,
                    payloadJson,
                    maxTokens: 512,
                    temperature: 0.1,
                    timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 10, 90),
                    imageDataUrl: useImage ? item.DataUrl : null,
                    out var visionUsed);
                var parsed = ParseDecisions(replyText);
                LastError = null;
                var first = parsed.FirstOrDefault(x => x.Index == 0) ?? parsed.FirstOrDefault();
                var decision = FinalizeDecision(item.Path, previewSnippet, first, visionUsed);
                lock (_cacheGate)
                    result[item.Path] = decision;
                StoreCache(item.CacheKey, decision, nowUtc);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        if (visionItems.Count == 1)
            ProcessVisionItem(visionItems[0]);
        else if (visionItems.Count > 1)
            Parallel.ForEach(visionItems, new ParallelOptions { MaxDegreeOfParallelism = 3 }, ProcessVisionItem);

        return result;
    }

    /// <summary>
    /// 单个被托管文件夹内分类：优先读取该文件夹的自然语言描述与已有子目录结构，再结合文件预读内容
    /// 决定应放进哪个已有子目录；没有确定结果时返回 stay 交由用户补充处理。
    /// </summary>
    public Dictionary<string, AiFileDecision> ClassifyIntoProfileBatch(
        IReadOnlyList<string> filePaths,
        Profile profile,
        AiDispatchConfig config,
        FolderStructureSnapshot? snapshot = null,
        bool bypassCache = false)
    {
        var result = new Dictionary<string, AiFileDecision>(StringComparer.OrdinalIgnoreCase);
        if (filePaths.Count == 0 || !Directory.Exists(profile.Path) || !IsReady(config, out _))
            return result;

        var snap = snapshot ?? FolderStructureScanner.Scan(profile.Path, existingSummaries: profile.KnownSubfolders);
        var targetCtx = BuildSingleTargetContext(profile, snap);
        var apiKey = AiSecretStore.Unprotect(config.ApiKeyProtected);
        var fingerprint = BuildFingerprint(config, [profile], [targetCtx]) + "|single";
        var nowUtc = DateTimeOffset.UtcNow;

        var toQuery = new List<(string Path, string CacheKey)>();
        foreach (var filePath in filePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(filePath))
                continue;
            var cacheKey = $"{fingerprint}|{TryFileKey(filePath)}";
            if (!bypassCache)
            {
                lock (_cacheGate)
                {
                    if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > nowUtc)
                    {
                        result[filePath] = cached.Decision;
                        continue;
                    }
                }
            }
            toQuery.Add((filePath, cacheKey));
        }
        if (toQuery.Count == 0)
            return result;

        var textItems = new List<(string Path, string CacheKey)>();
        var visionItems = new List<(string Path, string CacheKey, string DataUrl)>();
        var visionAllowed = config.ReadSnippet && !IsVisionUnsupported(config);
        foreach (var item in toQuery)
        {
            if (visionAllowed && FilePreReader.IsVisionImageFile(item.Path)
                && FilePreReader.TryReadImageDataUrl(item.Path) is { } dataUrl)
                visionItems.Add((item.Path, item.CacheKey, dataUrl));
            else
                textItems.Add(item);
        }

        AiFileDecision FinalizeSingle(string fp, string? previewSnippet, AiDecisionItem? item, bool visionUsed)
        {
            AiFileDecision decision;
            if (item is not null)
            {
                var conf = double.IsNaN(item.Confidence) ? 0 : Math.Clamp(item.Confidence, 0.0, 1.0);
                var reason = string.IsNullOrWhiteSpace(item.Reason) ? "AI 目录匹配" : item.Reason.Trim();
                var rawSub = (item.Subfolder ?? item.TargetId ?? "").Trim();
                var safeSub = string.Equals(rawSub, StayTarget, StringComparison.OrdinalIgnoreCase) ? null : SanitizeSubfolder(rawSub);
                if (safeSub is null)
                    decision = new AiFileDecision(fp, StayTarget, conf, reason, null, previewSnippet, visionUsed);
                else
                    decision = new AiFileDecision(fp, profile.Id, conf, reason, safeSub, previewSnippet, visionUsed);
            }
            else
            {
                decision = new AiFileDecision(fp, StayTarget, 0, "AI 未返回该文件的子目录决策", null, previewSnippet, visionUsed);
            }
            return EnforceImageSafetyGuard(fp, decision, visionUsed, previewSnippet);
        }

        const int batchSize = 15;
        for (var offset = 0; offset < textItems.Count; offset += batchSize)
        {
            var chunk = textItems.GetRange(offset, Math.Min(batchSize, textItems.Count - offset));
            try
            {
                var fileContexts = new List<AiFileContext>(chunk.Count);
                var snippetByIndex = new Dictionary<int, string?>();
                for (var i = 0; i < chunk.Count; i++)
                {
                    var fp = chunk[i].Path;
                    var (ctx, previewSnippet) = BuildFileContext(i, fp, config.ReadSnippet, imageAttached: false);
                    snippetByIndex[i] = previewSnippet;
                    fileContexts.Add(ctx);
                }

                var payloadObj = new AiSingleProfilePayload
                {
                    Folder = targetCtx,
                    SecondaryRules = profile.Rules.Count > 0 ? [.. profile.Rules.Select(r => $"{r.Name}({r.Match})")] : null,
                    Files = fileContexts,
                };
                var replyText = SendModelRequest(
                    config,
                    apiKey,
                    SingleProfileSystemPrompt,
                    JsonSerializer.Serialize(payloadObj, GuixuJson.Compact.AiSingleProfilePayload),
                    maxTokens: Math.Clamp(chunk.Count * 120 + 256, 512, 2400),
                    temperature: 0.1,
                    timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 5, 90),
                    imageDataUrl: null,
                    out var visionUsed);
                var parsed = ParseDecisions(replyText);
                LastError = null;

                var byIndex = new Dictionary<int, AiDecisionItem>();
                foreach (var item in parsed)
                    byIndex[item.Index] = item;

                for (var i = 0; i < chunk.Count; i++)
                {
                    var (fp, cacheKey) = chunk[i];
                    var decision = FinalizeSingle(fp, snippetByIndex.GetValueOrDefault(i), byIndex.GetValueOrDefault(i), visionUsed);
                    result[fp] = decision;
                    StoreCache(cacheKey, decision, nowUtc);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        void ProcessSingleVision((string Path, string CacheKey, string DataUrl) item)
        {
            try
            {
                var useImage = !IsVisionUnsupported(config);
                var (ctx, previewSnippet) = BuildFileContext(0, item.Path, config.ReadSnippet, imageAttached: useImage);
                var payloadObj = new AiSingleProfilePayload
                {
                    Folder = targetCtx,
                    SecondaryRules = profile.Rules.Count > 0 ? [.. profile.Rules.Select(r => $"{r.Name}({r.Match})")] : null,
                    Files = [ctx],
                };
                var replyText = SendModelRequest(
                    config,
                    apiKey,
                    SingleProfileSystemPrompt,
                    JsonSerializer.Serialize(payloadObj, GuixuJson.Compact.AiSingleProfilePayload),
                    maxTokens: 512,
                    temperature: 0.1,
                    timeoutSeconds: Math.Clamp(config.TimeoutSeconds, 10, 90),
                    imageDataUrl: useImage ? item.DataUrl : null,
                    out var visionUsed);
                var parsed = ParseDecisions(replyText);
                LastError = null;
                var first = parsed.FirstOrDefault(x => x.Index == 0) ?? parsed.FirstOrDefault();
                var decision = FinalizeSingle(item.Path, previewSnippet, first, visionUsed);
                lock (_cacheGate)
                    result[item.Path] = decision;
                StoreCache(item.CacheKey, decision, nowUtc);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        if (visionItems.Count == 1)
            ProcessSingleVision(visionItems[0]);
        else if (visionItems.Count > 1)
            Parallel.ForEach(visionItems, new ParallelOptions { MaxDegreeOfParallelism = 3 }, ProcessSingleVision);

        return result;
    }

    private static (AiFileContext Context, string? PreviewSnippet) BuildFileContext(int index, string fp, bool readSnippet, bool imageAttached)
    {
        var info = new FileInfo(fp);
        var ext = Files.Extension(info.Name);
        var snippet = readSnippet ? FilePreReader.Read(fp) : null;
        var previewSnippet = snippet is not null && snippet.Length > 140 ? snippet[..140] + "…" : snippet;
        var ctx = new AiFileContext
        {
            Index = index,
            Name = info.Name,
            Ext = ext,
            Type = FileGroups.Of(ext),
            SizeBytes = info.Exists ? info.Length : 0,
            SourceFolder = Path.GetFileName(Path.GetDirectoryName(fp)?.TrimEnd('\\') ?? "") ?? "",
            DownloadDomain = ZoneIdentifier.Read(fp)?.Domain,
            Snippet = snippet,
            ImageAttached = imageAttached ? true : null,
        };
        return (ctx, previewSnippet);
    }

    private static AiFileDecision EnforceImageSafetyGuard(string filePath, AiFileDecision decision, bool visionUsed, string? previewSnippet)
    {
        if (visionUsed
            || string.Equals(decision.TargetLibraryId, StayTarget, StringComparison.OrdinalIgnoreCase)
            || !FilePreReader.IsVisionImageFile(filePath)
            || !FilePreReader.IsGenericImageFileName(Path.GetFileName(filePath)))
            return decision;
        return new AiFileDecision(
            filePath,
            StayTarget,
            Math.Min(decision.Confidence, 0.30),
            "未视觉识别图片内容且文件名无明确归属语义，交由你补充处理",
            null,
            previewSnippet,
            VisionUsed: false);
    }

    private void StoreCache(string cacheKey, AiFileDecision decision, DateTimeOffset nowUtc)
    {
        lock (_cacheGate)
        {
            if (_cache.Count > 2000)
                _cache.Clear();
            _cache[cacheKey] = (decision, nowUtc.AddMinutes(10));
        }
    }

    private string VisionCapabilityKey(AiDispatchConfig config)
    {
        var format = ResolveApiFormat(config.ApiFormat, config.BaseUrl);
        return $"{format}|{(config.BaseUrl ?? "").Trim()}|{(config.Model ?? "").Trim()}";
    }

    private bool IsVisionUnsupported(AiDispatchConfig config)
    {
        var key = VisionCapabilityKey(config);
        var now = DateTimeOffset.UtcNow;
        lock (_cacheGate)
        {
            if (!_visionUnsupported.TryGetValue(key, out var expiresUtc))
                return false;
            if (expiresUtc > now)
                return true;
            _visionUnsupported.Remove(key);
            return false;
        }
    }

    private void MarkVisionUnsupported(AiDispatchConfig config)
    {
        var key = VisionCapabilityKey(config);
        lock (_cacheGate)
        {
            if (_visionUnsupported.Count > 100)
                _visionUnsupported.Clear();
            _visionUnsupported[key] = DateTimeOffset.UtcNow.AddMinutes(15);
        }
    }

    internal static string? SanitizeSubfolder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim().Trim('/', '\\');
        if (trimmed.Length == 0 || string.Equals(trimmed, StayTarget, StringComparison.OrdinalIgnoreCase))
            return null;
        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 3)
            return null;
        try
        {
            var clean = new string[segments.Length];
            for (var i = 0; i < segments.Length; i++)
                clean[i] = ManagedRules.SafeName(segments[i].Trim());
            return Path.Combine(clean);
        }
        catch (GuixuException)
        {
            return null;
        }
    }

    private sealed class VisionUnsupportedException(string message) : Exception(message);

    private string SendModelRequest(
        AiDispatchConfig config,
        string? apiKey,
        string? systemPrompt,
        string userContent,
        int maxTokens,
        double temperature,
        int timeoutSeconds) =>
        SendModelRequest(config, apiKey, systemPrompt, userContent, maxTokens, temperature, timeoutSeconds, imageDataUrl: null, out _);

    private string SendModelRequest(
        AiDispatchConfig config,
        string? apiKey,
        string? systemPrompt,
        string userContent,
        int maxTokens,
        double temperature,
        int timeoutSeconds,
        string? imageDataUrl,
        out bool visionUsed)
    {
        var format = ResolveApiFormat(config.ApiFormat, config.BaseUrl);
        var endpoint = NormalizeEndpoint(config.BaseUrl, format);
        var model = config.Model.Trim();
        var tryImage = !string.IsNullOrWhiteSpace(imageDataUrl) && !IsVisionUnsupported(config);

        if (tryImage)
        {
            try
            {
                var reply = format == AiApiFormats.Responses
                    ? SendResponses(endpoint, apiKey, model, systemPrompt, userContent, timeoutSeconds, imageDataUrl)
                    : SendChatVision(endpoint, apiKey, model, systemPrompt, userContent, imageDataUrl!, maxTokens, temperature, timeoutSeconds);
                visionUsed = true;
                return reply;
            }
            catch (VisionUnsupportedException)
            {
                MarkVisionUnsupported(config);
            }
        }

        visionUsed = false;
        if (format == AiApiFormats.Responses)
            return SendResponses(endpoint, apiKey, model, systemPrompt, userContent, timeoutSeconds, imageDataUrl: null);

        var messages = new List<AiChatMessage>(2);
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new AiChatMessage { Role = "system", Content = systemPrompt });
        messages.Add(new AiChatMessage { Role = "user", Content = userContent });
        var req = new AiChatRequest
        {
            Model = model,
            Temperature = temperature,
            MaxTokens = maxTokens,
            Messages = messages,
        };
        return SendChat(endpoint, apiKey, req, timeoutSeconds);
    }

    private string SendChatVision(
        string endpoint,
        string? apiKey,
        string model,
        string? systemPrompt,
        string userContent,
        string imageDataUrl,
        int maxTokens,
        double temperature,
        int timeoutSeconds)
    {
        var handler = _handlerFactory?.Invoke();
        using var client = handler is not null ? new HttpClient(handler, disposeHandler: true) : new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);

        var messages = new List<AiChatVisionMessage>(2);
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new AiChatVisionMessage
            {
                Role = "system",
                Content = JsonSerializer.SerializeToElement(systemPrompt, GuixuJson.Compact.String),
            });
        }
        var parts = new List<AiChatContentPart>
        {
            new() { Type = "text", Text = userContent },
            new() { Type = "image_url", ImageUrl = new AiChatImageUrl { Url = imageDataUrl } },
        };
        messages.Add(new AiChatVisionMessage
        {
            Role = "user",
            Content = JsonSerializer.SerializeToElement(parts, GuixuJson.Compact.ListAiChatContentPart),
        });
        var body = new AiChatVisionRequest
        {
            Model = model,
            Temperature = temperature,
            MaxTokens = maxTokens,
            Messages = messages,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var json = JsonSerializer.Serialize(body, GuixuJson.Compact.AiChatVisionRequest);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = client.Send(request);
        var responseText = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            var errDetail = TryExtractApiError(responseText) ?? $"HTTP {(int)response.StatusCode}";
            if ((int)response.StatusCode is 400 or 415 or 422 && IndicatesVisionUnsupported(errDetail))
                throw new VisionUnsupportedException(errDetail);
            throw new GuixuException($"AI 接口调用失败：{errDetail}");
        }
        var parsed = JsonSerializer.Deserialize(responseText, GuixuJson.Compact.AiChatResponse);
        var content = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
            throw new GuixuException("AI 接口返回内容为空。");
        return content;
    }

    private string SendChat(string endpoint, string? apiKey, AiChatRequest body, int timeoutSeconds)
    {
        var handler = _handlerFactory?.Invoke();
        using var client = handler is not null ? new HttpClient(handler, disposeHandler: true) : new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var json = JsonSerializer.Serialize(body, GuixuJson.Compact.AiChatRequest);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = client.Send(request);
        var responseText = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            var errDetail = TryExtractApiError(responseText) ?? $"HTTP {(int)response.StatusCode}";
            throw new GuixuException($"AI 接口调用失败：{errDetail}");
        }
        var parsed = JsonSerializer.Deserialize(responseText, GuixuJson.Compact.AiChatResponse);
        var content = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
            throw new GuixuException("AI 接口返回内容为空。");
        return content;
    }

    private string SendResponses(
        string endpoint,
        string? apiKey,
        string model,
        string? systemPrompt,
        string userContent,
        int timeoutSeconds,
        string? imageDataUrl = null)
    {
        var handler = _handlerFactory?.Invoke();
        using var client = handler is not null ? new HttpClient(handler, disposeHandler: true) : new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);

        var stream = false;
        bool? store = false;
        var instructions = string.IsNullOrWhiteSpace(systemPrompt) ? "你是一个简洁准确的助手。" : systemPrompt;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var contentParts = new List<AiResponsesInputContent>(2)
            {
                new() { Type = "input_text", Text = userContent },
            };
            if (!string.IsNullOrWhiteSpace(imageDataUrl))
                contentParts.Add(new AiResponsesInputContent { Type = "input_image", ImageUrl = imageDataUrl });

            var body = new AiResponsesRequest
            {
                Model = model,
                Instructions = instructions,
                Input =
                [
                    new AiResponsesInputMessage
                    {
                        Type = "message",
                        Role = "user",
                        Content = contentParts,
                    },
                ],
                Store = store,
                Stream = stream,
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (stream)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            var json = JsonSerializer.Serialize(body, GuixuJson.Compact.AiResponsesRequest);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = client.Send(request);
            var responseText = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                var errDetail = TryExtractApiError(responseText) ?? $"HTTP {(int)response.StatusCode}";
                if (!string.IsNullOrWhiteSpace(imageDataUrl)
                    && (int)response.StatusCode is 400 or 415 or 422
                    && IndicatesVisionUnsupported(errDetail))
                    throw new VisionUnsupportedException(errDetail);
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && attempt < 2)
                {
                    if (!stream && IndicatesStreamRequired(errDetail))
                    {
                        stream = true;
                        continue;
                    }
                    if (store.HasValue && IndicatesUnsupportedParam(errDetail, "store"))
                    {
                        store = null;
                        continue;
                    }
                }
                throw new GuixuException($"AI 接口调用失败：{errDetail}");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var content = ExtractResponsesText(responseText, mediaType);
            if (string.IsNullOrWhiteSpace(content))
                throw new GuixuException("AI 接口返回内容为空。");
            return content;
        }

        throw new GuixuException("AI 接口调用失败。");
    }

    private static bool IndicatesVisionUnsupported(string errorText)
    {
        // 单张图片损坏、超尺寸或单格式不受支持时，不毒化整个模型的视觉能力缓存
        if (ContainsWord(errorText, "corrupt")
            || ContainsWord(errorText, "corrupted")
            || ContainsWord(errorText, "decode")
            || ContainsWord(errorText, "malformed")
            || ContainsWord(errorText, "dimensions")
            || errorText.Contains("too large", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("invalid image", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("bad image", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("image format", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("failed to load", StringComparison.OrdinalIgnoreCase))
            return false;

        if (errorText.Contains("expected a string", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("must be a string", StringComparison.OrdinalIgnoreCase))
            return true;

        var capabilityDenied = errorText.Contains("not support", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("does not support", StringComparison.OrdinalIgnoreCase)
            || ContainsWord(errorText, "unsupported")
            || ContainsWord(errorText, "disabled")
            || errorText.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("cannot process", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("unknown type", StringComparison.OrdinalIgnoreCase);

        if (!capabilityDenied)
            return false;

        if (ContainsWord(errorText, "vision") || ContainsWord(errorText, "multimodal"))
            return true;

        if (ContainsWord(errorText, "format"))
            return false;

        return ContainsWord(errorText, "image_url")
            || ContainsWord(errorText, "input_image")
            || ContainsWord(errorText, "image")
            || ContainsWord(errorText, "images");
    }

    private static bool ContainsWord(string text, string word)
    {
        var idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || !IsWordChar(text[idx - 1]);
            var afterIdx = idx + word.Length;
            var afterOk = afterIdx >= text.Length || !IsWordChar(text[afterIdx]);
            if (beforeOk && afterOk)
                return true;
            idx++;
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool IndicatesStreamRequired(string errorText) =>
        (ContainsWord(errorText, "stream") || ContainsWord(errorText, "streaming"))
        && (ContainsWord(errorText, "true")
            || ContainsWord(errorText, "must")
            || ContainsWord(errorText, "required")
            || ContainsWord(errorText, "only"));

    private static bool IndicatesUnsupportedParam(string errorText, string paramName) =>
        ContainsWord(errorText, paramName)
        && (ContainsWord(errorText, "unsupported")
            || ContainsWord(errorText, "unknown")
            || ContainsWord(errorText, "invalid")
            || errorText.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || ContainsWord(errorText, "unexpected"));

    internal static string? ExtractResponsesText(string responseText, string? mediaType = null)
    {
        var trimmed = (responseText ?? "").TrimStart();
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return ExtractResponsesTextFromSse(responseText ?? "");

        var parsed = JsonSerializer.Deserialize(responseText ?? "", GuixuJson.Compact.AiResponsesResponse);
        return ExtractTextFromResponsesPayload(parsed);
    }

    private static string? ExtractResponsesTextFromSse(string sseText)
    {
        var deltaSb = new StringBuilder();
        string? doneText = null;
        string? completedText = null;

        using var reader = new StringReader(sseText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || string.Equals(data, "[DONE]", StringComparison.OrdinalIgnoreCase))
                continue;
            AiResponsesStreamEvent? ev;
            try
            {
                ev = JsonSerializer.Deserialize(data, GuixuJson.Compact.AiResponsesStreamEvent);
            }
            catch (JsonException)
            {
                continue;
            }
            if (ev is null)
                continue;

            var evType = ev.Type ?? "";
            if (string.Equals(evType, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(evType, "response.failed", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = ev.Error?.Message ?? ev.Response?.Error?.Message ?? ev.Message ?? "上游返回流式错误";
                throw new GuixuException($"AI 接口调用失败：{errMsg}");
            }
            if (string.Equals(evType, "response.output_text.delta", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(ev.Delta))
                deltaSb.Append(ev.Delta);
            else if (string.Equals(evType, "response.output_text.done", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(ev.Text))
                doneText = ev.Text;
            else if ((string.Equals(evType, "response.completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(evType, "response.done", StringComparison.OrdinalIgnoreCase)
                || string.Equals(evType, "response.incomplete", StringComparison.OrdinalIgnoreCase))
                && ev.Response is not null)
            {
                if (string.Equals(evType, "response.incomplete", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrWhiteSpace(ev.Response.Status))
                    ev.Response.Status = "incomplete";
                var text = ExtractTextFromResponsesPayload(ev.Response);
                if (!string.IsNullOrWhiteSpace(text))
                    completedText = text;
                else if (string.Equals(evType, "response.incomplete", StringComparison.OrdinalIgnoreCase))
                    throw new GuixuException("AI 响应未完成。");
            }
        }

        if (!string.IsNullOrWhiteSpace(completedText))
            return completedText;
        if (!string.IsNullOrWhiteSpace(doneText))
            return doneText;
        return deltaSb.Length > 0 ? deltaSb.ToString() : null;
    }

    private static string? ExtractTextFromResponsesPayload(AiResponsesResponse? parsed)
    {
        if (parsed is null)
            return null;
        if (!string.IsNullOrWhiteSpace(parsed.Error?.Message))
            throw new GuixuException($"AI 接口调用失败：{parsed.Error.Message}");
        if (!string.IsNullOrWhiteSpace(parsed.OutputText))
            return parsed.OutputText;

        var sb = new StringBuilder();
        string? refusal = null;
        if (parsed.Output is { Count: > 0 })
        {
            foreach (var item in parsed.Output)
            {
                if (item.Content is not { Count: > 0 })
                    continue;
                foreach (var part in item.Content)
                {
                    if (string.Equals(part.Type, "refusal", StringComparison.OrdinalIgnoreCase))
                    {
                        refusal ??= part.Refusal ?? part.Text;
                        continue;
                    }
                    if (!string.IsNullOrEmpty(part.Text)
                        && (string.IsNullOrEmpty(part.Type)
                            || string.Equals(part.Type, "output_text", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase)))
                        sb.Append(part.Text);
                }
            }
        }
        if (sb.Length > 0)
            return sb.ToString();
        if (!string.IsNullOrWhiteSpace(refusal))
            throw new GuixuException($"AI 拒绝响应：{refusal}");
        if (string.Equals(parsed.Status, "incomplete", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(parsed.IncompleteDetails?.Reason))
            throw new GuixuException($"AI 响应未完成：{parsed.IncompleteDetails.Reason}");
        return null;
    }

    private static string? TryExtractApiError(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var errEl))
                {
                    if (errEl.ValueKind == JsonValueKind.Object
                        && errEl.TryGetProperty("message", out var msgEl)
                        && msgEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(msgEl.GetString()))
                        return msgEl.GetString();
                    if (errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
                        return errEl.GetString();
                }
                if (doc.RootElement.TryGetProperty("detail", out var detailEl)
                    && detailEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(detailEl.GetString()))
                    return detailEl.GetString();
                if (doc.RootElement.TryGetProperty("message", out var topMsgEl)
                    && topMsgEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(topMsgEl.GetString()))
                    return topMsgEl.GetString();
            }
        }
        catch (JsonException)
        {
        }
        var trimmed = responseText.Trim();
        return trimmed.Length == 0 ? null : trimmed.Length > 160 ? trimmed[..160] + "…" : trimmed;
    }

    internal static List<AiDecisionItem> ParseDecisions(string rawContent)
    {
        var cleaned = ThinkTag().Replace(rawContent, "").Trim();
        var fence = CodeFence().Match(cleaned);
        if (fence.Success)
            cleaned = fence.Groups[1].Value.Trim();

        // 定位最外层 JSON 对象或数组
        var objStart = cleaned.IndexOf('{');
        var arrStart = cleaned.IndexOf('[');
        if (arrStart >= 0 && (objStart < 0 || arrStart < objStart))
        {
            var arrEnd = cleaned.LastIndexOf(']');
            if (arrEnd > arrStart)
            {
                var slice = cleaned[arrStart..(arrEnd + 1)];
                var list = JsonSerializer.Deserialize(slice, GuixuJson.Compact.ListAiDecisionItem);
                if (list is not null)
                    return list;
            }
        }
        if (objStart >= 0)
        {
            var objEnd = cleaned.LastIndexOf('}');
            if (objEnd > objStart)
            {
                var slice = cleaned[objStart..(objEnd + 1)];
                var envelope = JsonSerializer.Deserialize(slice, GuixuJson.Compact.AiDecisionEnvelope);
                if (envelope?.Decisions is { Count: > 0 })
                    return envelope.Decisions;
                var single = JsonSerializer.Deserialize(slice, GuixuJson.Compact.AiDecisionItem);
                if (single is not null && (!string.IsNullOrWhiteSpace(single.TargetId) || !string.IsNullOrWhiteSpace(single.Subfolder)))
                    return [single];
            }
        }
        return [];
    }

    internal static AiFolderAnalysisReplyPayload? ParseFolderAnalysis(string rawContent)
    {
        var cleaned = ThinkTag().Replace(rawContent, "").Trim();
        var fence = CodeFence().Match(cleaned);
        if (fence.Success)
            cleaned = fence.Groups[1].Value.Trim();
        var objStart = cleaned.IndexOf('{');
        var objEnd = cleaned.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
        {
            var slice = cleaned[objStart..(objEnd + 1)];
            try
            {
                return JsonSerializer.Deserialize(slice, GuixuJson.Compact.AiFolderAnalysisReplyPayload);
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static List<AiTargetContext> BuildTargetContexts(IReadOnlyList<Profile> targets)
    {
        var list = new List<AiTargetContext>(targets.Count);
        foreach (var target in targets)
        {
            var snap = FolderStructureScanner.Scan(target.Path, maxSubfolders: 20, maxSamplesPerFolder: 5, existingSummaries: target.KnownSubfolders);
            list.Add(BuildSingleTargetContext(target, snap));
        }
        return list;
    }

    private static AiTargetContext BuildSingleTargetContext(Profile target, FolderStructureSnapshot snap)
    {
        return new AiTargetContext
        {
            Id = target.Id,
            Name = target.Name,
            Description = string.IsNullOrWhiteSpace(target.AiDescription) ? null : target.AiDescription.Trim(),
            FolderSummary = string.IsNullOrWhiteSpace(target.FolderSummary) ? snap.LocalSummary : target.FolderSummary.Trim(),
            AcceptRule = string.IsNullOrWhiteSpace(target.Accept) ? null : target.Accept.Trim(),
            Flat = target.Flat,
            PreferExistingFolders = target.EffectivePreferExistingFolders,
            Subfolders = snap.Subfolders.Count > 0 ? [.. snap.Subfolders.Select(s => s.Name)] : null,
            ExistingSubfolders = snap.Subfolders.Count > 0
                ? [.. snap.Subfolders.Select(s => new AiSubfolderContext
                {
                    Name = s.Name,
                    FileCount = s.FileCount,
                    Purpose = s.Summary,
                    DominantTypes = s.DominantTypes.Count > 0 ? s.DominantTypes : null,
                    SampleFiles = s.SampleFiles.Count > 0 ? s.SampleFiles : null,
                })]
                : null,
            SampleFiles = snap.RootSampleFiles.Count > 0 ? snap.RootSampleFiles : null,
        };
    }

    private static string BuildFingerprint(AiDispatchConfig config, IReadOnlyList<Profile> targets, IReadOnlyList<AiTargetContext> contexts)
    {
        var sb = new StringBuilder();
        sb.Append("v2|").Append(ResolveApiFormat(config.ApiFormat, config.BaseUrl)).Append('|')
          .Append(config.BaseUrl).Append('|').Append(config.Model).Append('|').Append(config.ReadSnippet);
        for (var i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            sb.Append('|').Append(t.Id).Append(':').Append(t.Name).Append(':').Append(t.AiDescription)
              .Append(':').Append(t.FolderSummary).Append(':').Append(t.Accept).Append(':').Append(t.Flat);
            if (i < contexts.Count && contexts[i].Subfolders is { Count: > 0 } subs)
                sb.Append(':').Append(string.Join(',', subs));
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..12];
    }

    private static string TryFileKey(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return $"{Paths.Key(filePath)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception)
        {
            return Paths.Key(filePath);
        }
    }

    private const string FolderAnalysisSystemPrompt = """
你是“归序”本地文件整理助手的目录结构理解引擎。
用户正在将一个文件夹设为被托管文件夹。请根据提供的根目录样本与现有子目录（含文件数、主要类型与样本文件名）以及用户已写的自然语言描述，快速理解该文件夹的内容与用户原有的组织方式。

要求：
1. 尊重并概括用户已有的子目录分类体系，不要强行建议改用“文档/图片/视频”这类泛化类型分类。
2. summary 用 1-2 句简明中文概括该文件夹的整体用途和组织结构（不超过 80 字）。
3. suggested_description 给出一句适合自动分类使用的自然语言描述建议（不超过 60 字）。
4. categories 为每个现有子目录给一句极简用途说明（不超过 24 字）。
5. 只输出合法 JSON，不要输出 Markdown 代码块或额外解释，格式如下：
{"summary":"...","suggested_description":"...","categories":[{"name":"已有子目录名","purpose":"用途说明"}]}
""";

    private const string SystemPrompt = """
你是“归序”本地文件整理助手的智能分流引擎。
根据用户配置的 targets（多个目标文件夹，含 id、name、description 用户自然语言描述、folder_summary 目录结构理解、existing_subfolders 已有分类子目录及样本文件、flat 是否直接放入根目录）和待分类的 files（含文件名、扩展名、预读内容 snippet，以及图片文件附带的实际画面）为每个文件决定去向。

严格优先级与规则：
1. 【最高优先】必须优先阅读并遵循目标文件夹的 description（用户自然语言描述）和 folder_summary。
2. 【尊重已有结构】当目标文件夹 flat=false 且存在 existing_subfolders 时，必须优先采用用户已有的分类子目录（在 subfolder 字段精确填写 existing_subfolders 中已有的 name），不要退回“文档/图片/其他”这类泛化规则。只有 flat=true 时 subfolder 填 ""。
3. 【结合预读与视觉画面】充分利用 files 中的 snippet（文档摘要/PDF标题/压缩包清单）以及附带的图片画面（image_attached=true）判断文件真实主题，不要只看扩展名。
4. 【禁止按通用图名盲猜】严禁仅因为图片文件名是 IMG_/Screenshot_/qq_pic_/微信图片 等通用拍照或截图命名、与某个目录里的照片命名相似就猜归属！必须依据画面实际内容与目标目录的 description 语义匹配；若画面与所有目录均不相关，或未提供图片画面且文件名无明确业务含义，必须返回 "stay" 且 confidence < 0.50。
5. 【不确定交用户】严禁硬猜！target_id 只能是 targets 中明确给出的 id，或 "stay"（表示没有确定去向，交由用户补充处理）。confidence 范围 0.0~1.0：非常确定 0.85~0.98，比较可能 0.60~0.84，不确定给 <0.50 或直接返回 "stay"。
6. reason 用简短中文说明判断依据（不超过 28 字）。
7. 只输出合法 JSON，不要输出额外解释或 Markdown 标记，格式：
{"decisions":[{"index":0,"target_id":"目标id或stay","subfolder":"已有子目录名或空","confidence":0.92,"reason":"简短中文理由"}]}
""";

    private const string SingleProfileSystemPrompt = """
你是“归序”本地文件整理助手的托管目录分类引擎。
给定单个被托管文件夹（含 description 用户自然语言描述、folder_summary 目录结构理解、existing_subfolders 已有分类子目录及样本文件，以及次要的 secondary_rules）和待分类的 files（含预读内容 snippet 及附带图片画面），为每个文件选择最合适的子目录。

严格优先级与规则：
1. 【最高优先】先读取文件夹的 description（用户自然语言描述）与 folder_summary，再结合 files 中的 snippet（文件预读内容）或附带的图片画面（image_attached=true）做判断。
2. 【已有目录优先】优先返回 existing_subfolders 中已经存在的子目录名（精确填写其 name）。secondary_rules 里的“文档/图片”等规则仅为次要兜底。
3. 【禁止盲猜与不确定交用户】严禁仅凭 IMG_/Screenshot_ 等通用图片命名猜测子目录，也严禁把无法确定去向的文件硬塞进“文档/其他”；无法确定时请把 subfolder 填 "stay" 且 confidence < 0.50，交由用户补充处理。
4. 只输出合法 JSON，格式：
{"decisions":[{"index":0,"subfolder":"已有子目录名或stay","confidence":0.92,"reason":"简短中文理由"}]}
""";
}

internal sealed class AiChatRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("temperature")] public double Temperature { get; set; } = 0.1;
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 1024;
    [JsonPropertyName("messages")] public List<AiChatMessage> Messages { get; set; } = [];
}

internal sealed class AiChatVisionRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("temperature")] public double Temperature { get; set; } = 0.1;
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 512;
    [JsonPropertyName("messages")] public List<AiChatVisionMessage> Messages { get; set; } = [];
}

internal sealed class AiChatVisionMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("content")] public JsonElement Content { get; set; }
}

internal sealed class AiChatContentPart
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("image_url")] public AiChatImageUrl? ImageUrl { get; set; }
}

internal sealed class AiChatImageUrl
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

internal sealed class AiChatMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
}

internal sealed class AiChatResponse
{
    [JsonPropertyName("choices")] public List<AiChatChoice>? Choices { get; set; }
    [JsonPropertyName("error")] public AiApiError? Error { get; set; }
}

internal sealed class AiChatChoice
{
    [JsonPropertyName("message")] public AiChatMessage? Message { get; set; }
}

internal sealed class AiApiError
{
    [JsonPropertyName("message")] public string? Message { get; set; }
}

internal sealed class AiResponsesRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("instructions")] public string? Instructions { get; set; }
    [JsonPropertyName("input")] public List<AiResponsesInputMessage> Input { get; set; } = [];
    [JsonPropertyName("store")] public bool? Store { get; set; }
    [JsonPropertyName("stream")] public bool Stream { get; set; }
}

internal sealed class AiResponsesInputMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = "message";
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public List<AiResponsesInputContent> Content { get; set; } = [];
}

internal sealed class AiResponsesInputContent
{
    [JsonPropertyName("type")] public string Type { get; set; } = "input_text";
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
}

internal sealed class AiResponsesResponse
{
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("output_text")] public string? OutputText { get; set; }
    [JsonPropertyName("output")] public List<AiResponsesOutputItem>? Output { get; set; }
    [JsonPropertyName("error")] public AiApiError? Error { get; set; }
    [JsonPropertyName("incomplete_details")] public AiResponsesIncompleteDetails? IncompleteDetails { get; set; }
}

internal sealed class AiResponsesIncompleteDetails
{
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

internal sealed class AiResponsesOutputItem
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("content")] public List<AiResponsesContentPart>? Content { get; set; }
}

internal sealed class AiResponsesContentPart
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("refusal")] public string? Refusal { get; set; }
}

internal sealed class AiResponsesStreamEvent
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("delta")] public string? Delta { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("error")] public AiApiError? Error { get; set; }
    [JsonPropertyName("response")] public AiResponsesResponse? Response { get; set; }
}

internal sealed class AiSubfolderContext
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("file_count")] public int FileCount { get; set; }
    [JsonPropertyName("purpose")] public string? Purpose { get; set; }
    [JsonPropertyName("dominant_types")] public List<string>? DominantTypes { get; set; }
    [JsonPropertyName("sample_files")] public List<string>? SampleFiles { get; set; }
}

internal sealed class AiTargetContext
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("folder_summary")] public string? FolderSummary { get; set; }
    [JsonPropertyName("accept_rule")] public string? AcceptRule { get; set; }
    [JsonPropertyName("flat")] public bool Flat { get; set; }
    [JsonPropertyName("prefer_existing_folders")] public bool PreferExistingFolders { get; set; }
    [JsonPropertyName("subfolders")] public List<string>? Subfolders { get; set; }
    [JsonPropertyName("existing_subfolders")] public List<AiSubfolderContext>? ExistingSubfolders { get; set; }
    [JsonPropertyName("sample_files")] public List<string>? SampleFiles { get; set; }
}

internal sealed class AiFileContext
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("ext")] public string Ext { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("source_folder")] public string SourceFolder { get; set; } = "";
    [JsonPropertyName("download_domain")] public string? DownloadDomain { get; set; }
    [JsonPropertyName("snippet")] public string? Snippet { get; set; }
    [JsonPropertyName("image_attached")] public bool? ImageAttached { get; set; }
}

internal sealed class AiPromptPayload
{
    [JsonPropertyName("targets")] public List<AiTargetContext> Targets { get; set; } = [];
    [JsonPropertyName("files")] public List<AiFileContext> Files { get; set; } = [];
}

internal sealed class AiSingleProfilePayload
{
    [JsonPropertyName("folder")] public AiTargetContext Folder { get; set; } = new();
    [JsonPropertyName("secondary_rules")] public List<string>? SecondaryRules { get; set; }
    [JsonPropertyName("files")] public List<AiFileContext> Files { get; set; } = [];
}

internal sealed class AiFolderAnalysisPayload
{
    [JsonPropertyName("folder_name")] public string FolderName { get; set; } = "";
    [JsonPropertyName("user_description")] public string? UserDescription { get; set; }
    [JsonPropertyName("root_file_count")] public int RootFileCount { get; set; }
    [JsonPropertyName("root_sample_files")] public List<string>? RootSampleFiles { get; set; }
    [JsonPropertyName("subfolders")] public List<AiSubfolderContext>? Subfolders { get; set; }
}

internal sealed class AiFolderCategoryPurpose
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("purpose")] public string? Purpose { get; set; }
}

internal sealed class AiFolderAnalysisReplyPayload
{
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("suggested_description")] public string? SuggestedDescription { get; set; }
    [JsonPropertyName("categories")] public List<AiFolderCategoryPurpose>? Categories { get; set; }
}

internal sealed class AiDecisionEnvelope
{
    [JsonPropertyName("decisions")] public List<AiDecisionItem>? Decisions { get; set; }
}

internal sealed class AiDecisionItem
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("target_id")] public string? TargetId { get; set; }
    [JsonPropertyName("subfolder")] public string? Subfolder { get; set; }
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}
