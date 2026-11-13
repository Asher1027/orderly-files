using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Guixu.Core;

/// <summary>
/// 逐文件的持久日志。表结构与 1.4.0 的 history.sqlite3 相同，旧记录可以直接读取。
/// </summary>
public sealed class HistoryStore
{
    public string Folder { get; }
    public string DatabasePath { get; }
    public List<string> Warnings { get; } = [];

    public HistoryStore(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        DatabasePath = Path.Combine(folder, "history.sqlite3");
        using (var db = Open())
        {
            Execute(db, "PRAGMA journal_mode=WAL");
            Execute(db, "CREATE TABLE IF NOT EXISTS tasks (id TEXT PRIMARY KEY, time TEXT NOT NULL, data TEXT NOT NULL)");
            Execute(db, "CREATE TABLE IF NOT EXISTS items (task_id TEXT NOT NULL, ordinal INTEGER NOT NULL, data TEXT NOT NULL, PRIMARY KEY(task_id, ordinal))");
        }
        ImportLegacyJson();
    }

    public static bool Valid(JsonNode? node)
    {
        if (node is not JsonObject record || !IsString(record["id"]) || !IsString(record["time"]) || !IsString(record["root"]))
            return false;
        if (record["items"] is not JsonArray items)
            return false;
        foreach (var entry in items)
        {
            if (entry is not JsonObject item || !IsString(item["source"]) || !IsString(item["target"]) || !IsString(item["status"]))
                return false;
            if (item["signature"] is not JsonArray { Count: 4 })
                return false;
        }
        return true;
    }

    public void Save(TaskRecord record, int? itemIndex = null)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (itemIndex is null)
        {
            var meta = JsonSerializer.SerializeToNode(record, GuixuJson.Compact.TaskRecord)!.AsObject();
            meta.Remove("items");
            Execute(db, "INSERT INTO tasks VALUES ($id, $time, $data) ON CONFLICT(id) DO UPDATE SET time=excluded.time,data=excluded.data",
                transaction, ("$id", record.Id), ("$time", record.Time), ("$data", meta.ToJsonString(GuixuJson.Compact.Options)));
            Execute(db, "DELETE FROM items WHERE task_id=$id AND ordinal>=$count",
                transaction, ("$id", record.Id), ("$count", record.Items.Count));
        }
        var first = itemIndex ?? 0;
        var last = itemIndex ?? record.Items.Count - 1;
        for (var ordinal = first; ordinal <= last; ordinal++)
        {
            Execute(db, "INSERT INTO items VALUES ($id, $ordinal, $data) ON CONFLICT(task_id,ordinal) DO UPDATE SET data=excluded.data",
                transaction, ("$id", record.Id), ("$ordinal", ordinal),
                ("$data", JsonSerializer.Serialize(record.Items[ordinal], GuixuJson.Compact.TaskItem)));
        }
        transaction.Commit();
    }

    /// <summary>全部任务，最新的在前。</summary>
    public List<TaskRecord> History()
    {
        using var db = Open();
        var records = new List<TaskRecord>();
        using (var tasks = db.CreateCommand())
        {
            tasks.CommandText = "SELECT data FROM tasks ORDER BY time DESC, rowid DESC";
            using var reader = tasks.ExecuteReader();
            while (reader.Read())
            {
                var record = JsonSerializer.Deserialize(reader.GetString(0), GuixuJson.Compact.TaskRecord)!;
                record.Items = [];
                records.Add(record);
            }
        }
        foreach (var record in records)
        {
            using var items = db.CreateCommand();
            items.CommandText = "SELECT data FROM items WHERE task_id=$id ORDER BY ordinal";
            items.Parameters.AddWithValue("$id", record.Id);
            using var reader = items.ExecuteReader();
            while (reader.Read())
                record.Items.Add(JsonSerializer.Deserialize(reader.GetString(0), GuixuJson.Compact.TaskItem)!);
        }
        return records;
    }

    /// <summary>导入 1.1 之前留在数据目录里的单文件 JSON 记录。只读，不改动原文件，已导入的不重复导入。</summary>
    private void ImportLegacyJson()
    {
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                if (!Valid(node))
                    throw new GuixuException("记录结构无效");
                var record = node!.Deserialize(GuixuJson.Compact.TaskRecord)!;
                if (!Contains(record.Id))
                    Save(record);
            }
            catch (Exception exception) when (Errors.IsExpected(exception) || exception is JsonException)
            {
                Warnings.Add($"{Path.GetFileName(path)} 未导入：{exception.Message}");
            }
        }
    }

    private bool Contains(string id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM tasks WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is not null;
    }

    private SqliteConnection Open()
    {
        // 不使用连接池：每次保存后立即释放文件句柄，数据目录可以被移动或删除。
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        db.Open();
        Execute(db, "PRAGMA synchronous=FULL");
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, SqliteTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;
}
