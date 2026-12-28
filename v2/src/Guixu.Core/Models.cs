using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guixu.Core;

// 字段名与 1.4.0 的日志和配置保持一致，旧数据可以直接读取。

public sealed class SkippedItem
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

/// <summary>预览中的一行：一个文件将从哪里移到哪里。</summary>
public sealed class PlanRow
{
    public required string Source { get; init; }
    public required string Target { get; set; }
    public required long[] Signature { get; init; }
    public long Size { get; init; }
    public string? SourceRoot { get; init; }
    public string? Reason { get; init; }
    public string? Conflict { get; set; }
    /// <summary>索引中的文件编号；移动后凭它把标签和收藏带到新位置。</summary>
    public long? CatalogId { get; set; }
}

public sealed class OrganizePlan
{
    public required string Root { get; init; }
    public List<PlanRow> Rows { get; init; } = [];
    public List<SkippedItem> SkippedItems { get; init; } = [];
    public string? RetryOf { get; init; }
    public int Skipped => SkippedItems.Count;
}

public sealed class TaskItem
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("signature"), JsonConverter(typeof(SignatureConverter))] public long[] Signature { get; set; } = [];
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("source_root")] public string? SourceRoot { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("conflict")] public string? Conflict { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("stage")] public string? Stage { get; set; }
    [JsonPropertyName("transfer_token")] public string? TransferToken { get; set; }
    [JsonPropertyName("temporary")] public string? Temporary { get; set; }
    [JsonPropertyName("digest")] public string? Digest { get; set; }
    [JsonPropertyName("target_signature"), JsonConverter(typeof(SignatureConverter))] public long[]? TargetSignature { get; set; }
    [JsonPropertyName("restored_signature"), JsonConverter(typeof(SignatureConverter))] public long[]? RestoredSignature { get; set; }
    [JsonPropertyName("recovery_state")] public string? RecoveryState { get; set; }
    [JsonPropertyName("catalog_id")] public long? CatalogId { get; set; }
    /// <summary>统一操作引擎的操作类型（见 <see cref="OpKind"/>）；1.4.0 的整理记录里没有这一项。</summary>
    [JsonPropertyName("op")] public string? Op { get; set; }
    [JsonPropertyName("folder")] public bool? Folder { get; set; }
    /// <summary>删除时放进回收区的条目编号。</summary>
    [JsonPropertyName("recycle_id")] public string? RecycleId { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public static TaskItem FromRow(PlanRow row) => new()
    {
        CatalogId = row.CatalogId,
        Source = row.Source,
        Target = row.Target,
        Signature = row.Signature,
        Size = row.Size,
        SourceRoot = row.SourceRoot,
        Reason = row.Reason,
        Conflict = row.Conflict,
        Status = ItemStatus.Queued,
    };
}

public sealed class TaskRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("retry_of")] public string? RetryOf { get; set; }
    /// <summary>统一操作引擎的记录类型（见 <see cref="OpKind"/>）；整理任务没有这一项。</summary>
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    /// <summary>操作来源：手动操作为空；自动或快捷入口填“下载监测”“文件夹托管”“建议中心”“拖入分类”等。</summary>
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("skipped_items")] public List<SkippedItem>? SkippedItems { get; set; }
    [JsonPropertyName("items")] public List<TaskItem> Items { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public static class ItemStatus
{
    public const string Queued = "queued";
    public const string Pending = "pending";
    public const string Moved = "moved";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Restoring = "restoring";
    public const string Undone = "undone";
    public const string NeedsAttention = "needs_attention";
}

/// <summary>文件编号可能超过有符号 64 位的范围，读取 1.4.0 写入的数值时按位转换。</summary>
public sealed class SignatureConverter : JsonConverter<long[]>
{
    public override long[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("signature 应为数组。");
        var values = new List<long>(4);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number)
                throw new JsonException("signature 应为整数数组。");
            if (reader.TryGetInt64(out var value))
                values.Add(value);
            else if (reader.TryGetUInt64(out var unsigned))
                values.Add(unchecked((long)unsigned));
            else
            {
                // 128 位文件编号（如 ReFS）：只保留低 64 位，与 Files.Stat 的取值一致。
                var text = System.Text.Encoding.ASCII.GetString(reader.HasValueSequence ? System.Buffers.BuffersExtensions.ToArray(reader.ValueSequence) : reader.ValueSpan);
                var big = System.Numerics.BigInteger.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
                values.Add(unchecked((long)(ulong)(big & ulong.MaxValue)));
            }
        }
        return [.. values];
    }

    public override void Write(Utf8JsonWriter writer, long[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var number in value)
            writer.WriteNumberValue(number);
        writer.WriteEndArray();
    }
}

[JsonSerializable(typeof(TaskRecord))]
[JsonSerializable(typeof(TaskItem))]
[JsonSerializable(typeof(List<Profile>))]
[JsonSerializable(typeof(List<WatchConfig>))]
[JsonSerializable(typeof(LegacyImportReport))]
[JsonSerializable(typeof(FavoriteList))]
[JsonSerializable(typeof(TabState))]
[JsonSerializable(typeof(BallPlacement))]
[JsonSerializable(typeof(SmartFolderList))]
[JsonSerializable(typeof(ConfigExportBundle))]
[JsonSerializable(typeof(AutomationSettings))]
[JsonSerializable(typeof(AiChatRequest))]
[JsonSerializable(typeof(AiChatVisionRequest))]
[JsonSerializable(typeof(List<AiChatContentPart>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(AiChatResponse))]
[JsonSerializable(typeof(AiResponsesRequest))]
[JsonSerializable(typeof(AiResponsesResponse))]
[JsonSerializable(typeof(AiResponsesStreamEvent))]
[JsonSerializable(typeof(AiPromptPayload))]
[JsonSerializable(typeof(AiSingleProfilePayload))]
[JsonSerializable(typeof(AiFolderAnalysisPayload))]
[JsonSerializable(typeof(AiFolderAnalysisReplyPayload))]
[JsonSerializable(typeof(AiDecisionEnvelope))]
[JsonSerializable(typeof(AiDecisionItem))]
[JsonSerializable(typeof(List<AiDecisionItem>))]
[JsonSerializable(typeof(FolderCategoryInfo))]
[JsonSerializable(typeof(FolderStructureSnapshot))]
internal sealed partial class GuixuJsonContext : JsonSerializerContext;

internal static class GuixuJson
{
    private static JsonSerializerOptions Options(bool indented) => new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indented,
    };

    internal static readonly GuixuJsonContext Compact = new(Options(false));
    internal static readonly GuixuJsonContext Indented = new(Options(true));
}
