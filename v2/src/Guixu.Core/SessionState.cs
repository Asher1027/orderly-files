using System.Text.Json;
using System.Text.Json.Nodes;

namespace Guixu.Core;

/// <summary>
/// 原子写入的本机配置文件，并保留一份通过校验的上次有效备份。
/// 读取失败时原文件不动；下次保存前把损坏的文件另存为 .damaged。
/// </summary>
public class SessionState
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private readonly Func<JsonNode?, bool> _validator;

    public string FilePath { get; }
    public string Warning { get; private set; } = "";

    public SessionState(string path, Func<JsonNode?, bool>? validator = null)
    {
        FilePath = path;
        _validator = validator ?? (value => value is JsonObject);
    }

    private string BackupPath => FilePath + ".bak";

    public JsonNode? Read(JsonNode? fallback, Func<JsonNode?, bool>? validator = null)
    {
        var check = validator ?? _validator;
        Warning = "";
        foreach (var candidate in new[] { FilePath, BackupPath })
        {
            try
            {
                var data = JsonNode.Parse(File.ReadAllText(candidate));
                if (!check(data))
                    continue;
                if (candidate != FilePath)
                    Warning = $"{Path.GetFileName(FilePath)} 无法读取，已使用上次有效的配置。";
                return data;
            }
            catch (Exception exception) when (Errors.IsExpected(exception) || exception is JsonException)
            {
            }
        }
        if (File.Exists(FilePath))
            Warning = $"{Path.GetFileName(FilePath)} 无法读取；原文件保留，请检查数据目录。";
        return fallback;
    }

    /// <summary>读取界面会话状态；paths 中的非字符串项被丢弃。</summary>
    public JsonObject Load()
    {
        if (Read(null, value => value is JsonObject) is not JsonObject data || data.Count == 0)
            return [];
        var paths = new JsonArray();
        if (data["paths"] is JsonArray existing)
        {
            foreach (var entry in existing)
            {
                if (entry is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                    paths.Add((JsonNode?)JsonValue.Create(value.GetValue<string>()));
            }
        }
        data["paths"] = paths;
        return data;
    }

    public void Save(JsonNode data)
    {
        if (!_validator(data))
            throw new GuixuException("配置结构无效，未保存。");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var token = Guid.NewGuid().ToString("N");
        var temporary = $"{FilePath}.{token}.tmp";
        var backupTemporary = $"{FilePath}.{token}.bak.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = WriteOptions.Encoder, Indented = true }))
                    data.WriteTo(writer, WriteOptions);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath))
            {
                if (PreviousIsValid())
                {
                    File.Copy(FilePath, backupTemporary, overwrite: true);
                    File.Move(backupTemporary, BackupPath, overwrite: true);
                }
                else
                {
                    File.Copy(FilePath, $"{FilePath}.{token}.damaged");
                }
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(backupTemporary);
        }
    }

    private bool PreviousIsValid()
    {
        try
        {
            return _validator(JsonNode.Parse(File.ReadAllText(FilePath)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    protected static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    protected static bool IsBoolean(JsonNode? node) => node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
}
