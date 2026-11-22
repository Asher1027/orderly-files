using System.Text;
using Microsoft.Data.Sqlite;

namespace Guixu.Core;

internal sealed class Row(Dictionary<string, object?> values)
{
    public long Long(string key) => Convert.ToInt64(values[key]);
    public string Text(string key) => (string)values[key]!;
    public string? TextOrNull(string key) => values[key] as string;
    public bool Flag(string key) => Convert.ToInt64(values[key]) != 0;
    public double? Real(string key) => values[key] is null ? null : Convert.ToDouble(values[key]);
}

/// <summary>一个连接加一个事务。没有调用 <see cref="Commit"/> 就释放时回滚。SQL 里的 ? 按顺序绑定参数。</summary>
internal sealed class Db : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private bool _finished;

    public Db(string path, int timeoutSeconds = 30)
    {
        _connection = Connect(path, timeoutSeconds);
        _transaction = _connection.BeginTransaction();
    }

    public static SqliteConnection Connect(string path, int timeoutSeconds = 30)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            DefaultTimeout = timeoutSeconds,
        }.ToString());
        connection.Open();
        return connection;
    }

    public int Run(string sql, params object?[] arguments)
    {
        using var command = Command(sql, arguments);
        return command.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params object?[] arguments)
    {
        using var command = Command(sql, arguments);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public List<Row> Rows(string sql, params object?[] arguments)
    {
        using var command = Command(sql, arguments);
        using var reader = command.ExecuteReader();
        var rows = new List<Row>();
        while (reader.Read())
        {
            var values = new Dictionary<string, object?>(reader.FieldCount);
            for (var i = 0; i < reader.FieldCount; i++)
                values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(new Row(values));
        }
        return rows;
    }

    public Row? First(string sql, params object?[] arguments) => Rows(sql, arguments).FirstOrDefault();

    /// <summary>逐行读取，不把结果全部留在内存里（装载上百万行时用）。</summary>
    public void Each(string sql, Action<SqliteDataReader> visit, params object?[] arguments)
    {
        using var command = Command(sql, arguments);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            visit(reader);
    }

    /// <summary>预编译一条要反复执行的语句（批量写入用）。</summary>
    public Prepared Prepare(string sql, int parameters) => new(Command(sql, new object?[parameters]));

    internal sealed class Prepared(SqliteCommand command) : IDisposable
    {
        public int Run(params object?[] arguments)
        {
            Bind(arguments);
            return command.ExecuteNonQuery();
        }

        public object? Scalar(params object?[] arguments)
        {
            Bind(arguments);
            var value = command.ExecuteScalar();
            return value is DBNull ? null : value;
        }

        public void Dispose() => command.Dispose();

        private void Bind(object?[] arguments)
        {
            for (var i = 0; i < arguments.Length; i++)
                command.Parameters[i].Value = arguments[i] ?? DBNull.Value;
        }
    }

    public void Commit()
    {
        _transaction.Commit();
        _finished = true;
    }

    public void Dispose()
    {
        if (!_finished)
            _transaction.Rollback();
        _transaction.Dispose();
        _connection.Dispose();
    }

    private SqliteCommand Command(string sql, object?[] arguments)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        var text = new StringBuilder(sql.Length + arguments.Length * 3);
        var index = 0;
        foreach (var c in sql)
        {
            if (c == '?')
                text.Append("$p").Append(index++);
            else
                text.Append(c);
        }
        command.CommandText = text.ToString();
        for (var i = 0; i < arguments.Length; i++)
            command.Parameters.AddWithValue("$p" + i, arguments[i] ?? DBNull.Value);
        return command;
    }
}
