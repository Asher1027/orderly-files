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

public sealed class SearchRequest
{
    /// <summary>搜索条里的原始输入，词和筛选写法都在里面。</summary>
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("limit")] public int Limit { get; set; } = 50;
}

public sealed class SearchHitDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folder")] public bool Folder { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    /// <summary>修改时间，Unix 纪元起的纳秒数。</summary>
    [JsonPropertyName("mtime")] public long Mtime { get; set; }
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
