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

/// <summary>内置 AI 服务商一键预设（均兼容 OpenAI Chat Completions 接口）。</summary>
public sealed record AiProviderPreset(
    string Id,
    string Label,
    string BaseUrl,
    string DefaultModel,
    bool RequiresApiKey,
    string Note);

/// <summary>AI 智能分流配置，保存在 automation.json 中；API Key 仅以 Windows DPAPI 密文存放。</summary>
public sealed class AiDispatchConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    /// <summary>hybrid：规则优先，未命中交 AI；ai_first：AI 优先，不可用或未命中时回退规则。</summary>
    [JsonPropertyName("strategy")] public string Strategy { get; set; } = "hybrid";
    [JsonPropertyName("provider")] public string Provider { get; set; } = "deepseek";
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

/// <summary>单条 AI 分流结果。</summary>
public sealed record AiFileDecision(
    string FilePath,
    string TargetLibraryId,
    double Confidence,
    string Reason);

public sealed record AiTestOutcome(bool Ok, int LatencyMs, string Message);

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

/// <summary>只读轻量摘要提取：仅读前几百字纯文本或 Office OpenXML 正文，共享读不锁文件。</summary>
public static partial class AiSnippetExtractor
{
    private const long MaxFileBytes = 20L * 1024 * 1024;
    private static readonly HashSet<string> PlainTextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "csv", "tsv", "json", "xml", "yaml", "yml",
        "ini", "cfg", "conf", "log", "cs", "py", "js", "ts", "jsx", "tsx",
        "html", "htm", "css", "sql", "sh", "ps1", "bat", "java", "c", "cpp", "h", "go", "rs",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();

    public static string? Read(string filePath, int maxChars = 600)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                return null;
            var ext = Files.Extension(info.Name);
            if (PlainTextExts.Contains(ext))
                return ReadPlainText(filePath, maxChars);
            if (ext is "docx" or "pptx" or "xlsx")
                return ReadOpenXml(filePath, ext, maxChars);
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadPlainText(string filePath, int maxChars)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[Math.Min(4096, stream.Length)];
        var read = stream.Read(buf, 0, buf.Length);
        if (read <= 0)
            return null;
        // 二进制探测：前 512 字节含 NUL 说明不是纯文本
        var probe = Math.Min(read, 512);
        for (var i = 0; i < probe; i++)
        {
            if (buf[i] == 0)
                return null;
        }
        var text = Encoding.UTF8.GetString(buf, 0, read);
        return Clean(text, maxChars);
    }

    private static string? ReadOpenXml(string filePath, string ext, int maxChars)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var sb = new StringBuilder(maxChars + 64);
        var entryNames = ext switch
        {
            "docx" => new[] { "word/document.xml" },
            "xlsx" => new[] { "xl/sharedStrings.xml" },
            "pptx" => [.. zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Select(e => e.FullName)],
            _ => Array.Empty<string>(),
        };

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true };
        foreach (var name in entryNames)
        {
            var entry = zip.GetEntry(name);
            if (entry is null || entry.Length > 8 * 1024 * 1024)
                continue;
            using var entryStream = entry.Open();
            using var reader = XmlReader.Create(entryStream, settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(reader.Value))
                {
                    if (sb.Length > 0)
                        sb.Append(' ');
                    sb.Append(reader.Value.Trim());
                    if (sb.Length >= maxChars * 2)
                        break;
                }
            }
            if (sb.Length >= maxChars * 2)
                break;
        }
        return Clean(sb.ToString(), maxChars);
    }

    private static string? Clean(string raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var compact = MultiSpace().Replace(raw, " ").Trim();
        if (compact.Length == 0)
            return null;
        return compact.Length <= maxChars ? compact : compact[..maxChars];
    }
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
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4o-mini", true, "OpenAI 官方接口"),
        new("custom", "自定义接口", "", "", false, "任意兼容 /chat/completions 的服务"),
    ];

    private readonly Func<HttpMessageHandler>? _handlerFactory;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, (AiFileDecision Decision, DateTimeOffset ExpiresUtc)> _cache = new(StringComparer.OrdinalIgnoreCase);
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
            _cache.Clear();
    }

    public static string NormalizeEndpoint(string baseUrl)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            throw new GuixuException("请先填写 AI 接口地址（Base URL）。");
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed + "/chat/completions";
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
        var isLocal = config.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || config.BaseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && string.IsNullOrWhiteSpace(config.ApiKeyProtected))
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
            var endpoint = NormalizeEndpoint(config.BaseUrl);
            if (string.IsNullOrWhiteSpace(config.Model))
                return new AiTestOutcome(false, 0, "请填写模型名称。");
            var apiKey = !string.IsNullOrWhiteSpace(overridePlainApiKey)
                ? overridePlainApiKey.Trim()
                : AiSecretStore.Unprotect(config.ApiKeyProtected);

            var req = new AiChatRequest
            {
                Model = config.Model.Trim(),
                Temperature = 0.0,
                MaxTokens = 16,
                Messages =
                [
                    new AiChatMessage { Role = "user", Content = "只回复OK" },
                ],
            };
            var content = SendChat(endpoint, apiKey, req, Math.Clamp(config.TimeoutSeconds, 5, 60));
            sw.Stop();
            LastError = null;
            var preview = string.IsNullOrWhiteSpace(content) ? "连接正常" : content.Trim();
            if (preview.Length > 40)
                preview = preview[..40] + "…";
            return new AiTestOutcome(true, (int)sw.ElapsedMilliseconds, $"连接成功（{(int)sw.ElapsedMilliseconds}ms），模型回复：{preview}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            LastError = ex.Message;
            return new AiTestOutcome(false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>批量分析多个文件并分配到已设定的多个目标文件夹；自带签名缓存与批量合并请求。</summary>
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
        var endpoint = NormalizeEndpoint(config.BaseUrl);
        var fingerprint = BuildFingerprint(config, validTargets);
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

        var targetContexts = BuildTargetContexts(validTargets);
        var validIds = validTargets.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 每次最多批量发 15 个文件，既节省 token 又防止单次上下文过长
        const int batchSize = 15;
        for (var offset = 0; offset < toQuery.Count; offset += batchSize)
        {
            var chunk = toQuery.GetRange(offset, Math.Min(batchSize, toQuery.Count - offset));
            try
            {
                var fileContexts = new List<AiFileContext>(chunk.Count);
                for (var i = 0; i < chunk.Count; i++)
                {
                    var fp = chunk[i].Path;
                    var info = new FileInfo(fp);
                    var ext = Files.Extension(info.Name);
                    fileContexts.Add(new AiFileContext
                    {
                        Index = i,
                        Name = info.Name,
                        Ext = ext,
                        Type = FileGroups.Of(ext),
                        SizeBytes = info.Exists ? info.Length : 0,
                        SourceFolder = Path.GetFileName(Path.GetDirectoryName(fp)?.TrimEnd('\\') ?? "") ?? "",
                        DownloadDomain = ZoneIdentifier.Read(fp)?.Domain,
                        Snippet = config.ReadSnippet ? AiSnippetExtractor.Read(fp) : null,
                    });
                }

                var payloadObj = new AiPromptPayload { Targets = targetContexts, Files = fileContexts };
                var payloadJson = JsonSerializer.Serialize(payloadObj, GuixuJson.Compact.AiPromptPayload);
                var req = new AiChatRequest
                {
                    Model = config.Model.Trim(),
                    Temperature = 0.1,
                    MaxTokens = Math.Clamp(chunk.Count * 110 + 256, 512, 2400),
                    Messages =
                    [
                        new AiChatMessage { Role = "system", Content = SystemPrompt },
                        new AiChatMessage { Role = "user", Content = payloadJson },
                    ],
                };
                var replyText = SendChat(endpoint, apiKey, req, Math.Clamp(config.TimeoutSeconds, 5, 90));
                var parsed = ParseDecisions(replyText);
                LastError = null;

                var byIndex = new Dictionary<int, AiDecisionItem>();
                foreach (var item in parsed)
                    byIndex[item.Index] = item;

                for (var i = 0; i < chunk.Count; i++)
                {
                    var (fp, cacheKey) = chunk[i];
                    AiFileDecision decision;
                    if (byIndex.TryGetValue(i, out var item))
                    {
                        var chosen = (item.TargetId ?? "").Trim();
                        var conf = double.IsNaN(item.Confidence) ? 0 : Math.Clamp(item.Confidence, 0.0, 1.0);
                        var reason = string.IsNullOrWhiteSpace(item.Reason) ? "AI 语义匹配" : item.Reason.Trim();
                        if (string.Equals(chosen, StayTarget, StringComparison.OrdinalIgnoreCase) || !validIds.Contains(chosen))
                            decision = new AiFileDecision(fp, StayTarget, conf, reason);
                        else
                        {
                            var canonicalId = validTargets.First(t => string.Equals(t.Id, chosen, StringComparison.OrdinalIgnoreCase)).Id;
                            decision = new AiFileDecision(fp, canonicalId, conf, reason);
                        }
                    }
                    else
                    {
                        decision = new AiFileDecision(fp, StayTarget, 0, "AI 未返回该文件的分类结果");
                    }
                    result[fp] = decision;
                    lock (_cacheGate)
                    {
                        if (_cache.Count > 2000)
                            _cache.Clear();
                        _cache[cacheKey] = (decision, nowUtc.AddMinutes(10));
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                // 单批失败时优雅降级，不抛异常阻塞文件监控，也不写入长期缓存便于稍后重试
            }
        }
        return result;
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

    private static string? TryExtractApiError(string responseText)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(responseText, GuixuJson.Compact.AiChatResponse);
            if (!string.IsNullOrWhiteSpace(parsed?.Error?.Message))
                return parsed.Error.Message;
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
                if (single is not null && !string.IsNullOrWhiteSpace(single.TargetId))
                    return [single];
            }
        }
        return [];
    }

    private static List<AiTargetContext> BuildTargetContexts(IReadOnlyList<Profile> targets)
    {
        var list = new List<AiTargetContext>(targets.Count);
        foreach (var target in targets)
        {
            var sampleFiles = new List<string>();
            var subfolders = new List<string>();
            try
            {
                var dir = new DirectoryInfo(target.Path);
                foreach (var sub in dir.EnumerateDirectories().Where(d => !d.Name.StartsWith('.')).Take(6))
                    subfolders.Add(sub.Name);
                foreach (var f in dir.EnumerateFiles().Where(f => !f.Name.StartsWith('.')).OrderByDescending(f => f.LastWriteTimeUtc).Take(6))
                    sampleFiles.Add(f.Name);
            }
            catch (Exception)
            {
            }
            list.Add(new AiTargetContext
            {
                Id = target.Id,
                Name = target.Name,
                Description = string.IsNullOrWhiteSpace(target.AiDescription) ? null : target.AiDescription.Trim(),
                AcceptRule = string.IsNullOrWhiteSpace(target.Accept) ? null : target.Accept.Trim(),
                Subfolders = subfolders.Count > 0 ? subfolders : null,
                SampleFiles = sampleFiles.Count > 0 ? sampleFiles : null,
            });
        }
        return list;
    }

    private static string BuildFingerprint(AiDispatchConfig config, IReadOnlyList<Profile> targets)
    {
        var sb = new StringBuilder();
        sb.Append(config.BaseUrl).Append('|').Append(config.Model).Append('|').Append(config.ReadSnippet);
        foreach (var t in targets)
            sb.Append('|').Append(t.Id).Append(':').Append(t.Name).Append(':').Append(t.AiDescription).Append(':').Append(t.Accept);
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

    private const string SystemPrompt = """
你是“归序”本地文件整理助手的智能分流引擎。
根据用户配置的 targets（多个目标文件夹，含 id、name、description 自然语言说明、accept_rule、现有子目录与示例文件）和待分类的 files 列表，为每个文件选择最合适的一个目标文件夹。

严格规则：
1. target_id 只能填写 targets 中明确给出的 id，或填 "stay"（表示没有明显匹配的目标文件夹，应留在原处）。禁止编造不存在的 id。
2. 优先遵循目标文件夹的 description（用户自然语言说明）与名称语义；也可以参考该目标文件夹已有的 sample_files 和 subfolders。
3. confidence 取值 0.0 到 1.0：非常确定给 0.85~0.98，比较可能给 0.60~0.84，不确定给 <0.50 或直接返回 "stay"。
4. reason 用简短中文说明判断依据（不超过 24 个字）。
5. 只输出合法 JSON，不要输出任何额外解释或 Markdown 标记，格式如下：
{"decisions":[{"index":0,"target_id":"目标id或stay","confidence":0.92,"reason":"简短中文理由"}]}
""";
}

internal sealed class AiChatRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("temperature")] public double Temperature { get; set; } = 0.1;
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 1024;
    [JsonPropertyName("messages")] public List<AiChatMessage> Messages { get; set; } = [];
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

internal sealed class AiTargetContext
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("accept_rule")] public string? AcceptRule { get; set; }
    [JsonPropertyName("subfolders")] public List<string>? Subfolders { get; set; }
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
}

internal sealed class AiPromptPayload
{
    [JsonPropertyName("targets")] public List<AiTargetContext> Targets { get; set; } = [];
    [JsonPropertyName("files")] public List<AiFileContext> Files { get; set; } = [];
}

internal sealed class AiDecisionEnvelope
{
    [JsonPropertyName("decisions")] public List<AiDecisionItem>? Decisions { get; set; }
}

internal sealed class AiDecisionItem
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("target_id")] public string? TargetId { get; set; }
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}
