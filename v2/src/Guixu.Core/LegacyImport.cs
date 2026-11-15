using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Guixu.Core;

/// <summary>一次导入的结果。写在 2.0 数据目录的 import-1.4.json 里，也用来判断是否已经导入过。</summary>
public sealed class LegacyImportReport
{
    public string Source { get; set; } = "";
    public string Time { get; set; } = "";
    /// <summary>导入的托管库数。</summary>
    public int Profiles { get; set; }
    /// <summary>导入的监测来源数。</summary>
    public int Watches { get; set; }
    /// <summary>导入的操作记录（任务）数。</summary>
    public int Tasks { get; set; }
    /// <summary>索引里的文件记录数（含标签和收藏）。</summary>
    public int CatalogFiles { get; set; }
    public int Tags { get; set; }
    /// <summary>没有导入的部分及原因。</summary>
    public List<string> Skipped { get; set; } = [];
    /// <summary>导入后需要用户知道的事。</summary>
    public List<string> Notes { get; set; } = [];
}

/// <summary>
/// 把 1.4.0 的数据复制进 2.0 的数据目录。2.0 沿用 1.4.0 的文件格式，所以导入就是“核对后复制”：
/// 托管设置、监测设置、操作记录、索引（标签和收藏）。1.4.0 的数据目录只读不写，两个版本可以并存，也可以退回。
/// 2.0 的数据目录里已经有同名数据时不覆盖，那一项记为跳过。
/// </summary>
public static class LegacyImport
{
    public const string MarkerName = "import-1.4.json";

    /// <summary>1.4.0 安装版的数据目录。便携版的数据在程序旁边的“用户数据”文件夹，需要用户指给我们。</summary>
    public static string DefaultSource =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GuiyiOrganizer");

    /// <summary>这个目录看起来像不像 1.4.0 的数据目录。</summary>
    public static bool LooksLikeLegacyData(string folder) =>
        Directory.Exists(folder) && new[] { "managed.json", "catalog.sqlite3", Path.Combine("history", "history.sqlite3"), "watchers.json" }
            .Any(name => File.Exists(Path.Combine(folder, name)));

    /// <summary>上一次导入的结果；没有导入过时为 null。</summary>
    public static LegacyImportReport? Previous(string target)
    {
        var marker = Path.Combine(target, MarkerName);
        try
        {
            return File.Exists(marker) ? JsonSerializer.Deserialize(File.ReadAllText(marker), GuixuJson.Indented.LegacyImportReport) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static LegacyImportReport Run(string source, string target)
    {
        source = Path.GetFullPath(source);
        target = Path.GetFullPath(target);
        if (!LooksLikeLegacyData(source))
            throw new GuixuException("这个文件夹里没有找到归序 1.4.0 的数据。");
        if (Paths.IsRelativeTo(target, source) || Paths.IsRelativeTo(source, target))
            throw new GuixuException("2.0 的数据目录不能和 1.4.0 的数据目录相同或互相包含。");
        if (LegacyAppRunning(source))
            throw new GuixuException("归序 1.4.0 正在运行。请先退出它再导入，以免复制到写了一半的数据。");
        Directory.CreateDirectory(target);
        var report = new LegacyImportReport { Source = source, Time = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") };

        ImportProfiles(source, target, report);
        ImportWatches(source, target, report);
        ImportHistory(source, target, report);
        ImportCatalog(source, target, report);

        File.WriteAllText(Path.Combine(target, MarkerName), JsonSerializer.Serialize(report, GuixuJson.Indented.LegacyImportReport));
        return report;
    }

    private static void ImportProfiles(string source, string target, LegacyImportReport report)
    {
        var from = Path.Combine(source, "managed.json");
        var to = Path.Combine(target, "managed.json");
        if (!File.Exists(from))
            return;
        if (File.Exists(to))
        {
            report.Skipped.Add("托管设置：2.0 里已有托管库，未覆盖。");
            return;
        }
        // 用 2.0 自己的读取逻辑核对：结构不对时会退回 1.4.0 留下的备份，都不行则为空。
        var registry = new Registry(from);
        if (registry.Profiles.Count == 0)
        {
            report.Skipped.Add("托管设置：文件无法读取或没有托管库。");
            return;
        }
        new Registry(to).Write(registry.Profiles);
        report.Profiles = registry.Profiles.Count;
        if (registry.Warning.Length > 0)
            report.Notes.Add("托管设置：" + registry.Warning);
        foreach (var profile in registry.Profiles.Where(profile => !Directory.Exists(profile.Path)))
            report.Notes.Add($"托管库“{profile.Name}”的文件夹当前不存在：{profile.Path}");
    }

    private static void ImportWatches(string source, string target, LegacyImportReport report)
    {
        var from = Path.Combine(source, "watchers.json");
        var to = Path.Combine(target, "watchers.json");
        if (!File.Exists(from))
            return;
        if (File.Exists(to))
        {
            report.Skipped.Add("监测设置：2.0 里已有监测来源，未覆盖。");
            return;
        }
        var watches = new WatchStore(from).LoadWatches();
        if (watches.Count == 0)
        {
            report.Skipped.Add("监测设置：文件无法读取或没有监测来源。");
            return;
        }
        // 导入的来源一律先停用：自动移动文件必须由用户在 2.0 里重新确认。
        var enabled = watches.Count(watch => watch.Enabled == true);
        foreach (var watch in watches)
            watch.Enabled = false;
        new WatchStore(to).SaveWatches(watches);
        report.Watches = watches.Count;
        if (enabled > 0)
            report.Notes.Add($"有 {enabled} 个监测来源在 1.4.0 里是开启的，导入后已全部停用，需要在 2.0 里重新开启。");
    }

    private static void ImportHistory(string source, string target, LegacyImportReport report)
    {
        var from = Path.Combine(source, "history", "history.sqlite3");
        var folder = Path.Combine(target, "history");
        var to = Path.Combine(folder, "history.sqlite3");
        if (!File.Exists(from))
            return;
        if (File.Exists(to) && Count(to, "tasks") > 0)
        {
            report.Skipped.Add("操作记录：2.0 里已有记录，未合并。");
            return;
        }
        Directory.CreateDirectory(folder);
        CopyDatabase(from, to);
        var store = new HistoryStore(folder);
        var records = store.History();
        report.Tasks = records.Count;
        var open = records.Count(record => record.Items.Any(item => item.Status is ItemStatus.Pending or ItemStatus.Queued or ItemStatus.Restoring or ItemStatus.NeedsAttention));
        if (open > 0)
            report.Notes.Add($"有 {open} 条记录在 1.4.0 里没有完成，2.0 启动时会核对它们。");
    }

    private static void ImportCatalog(string source, string target, LegacyImportReport report)
    {
        var from = Path.Combine(source, "catalog.sqlite3");
        var to = Path.Combine(target, "catalog.sqlite3");
        if (!File.Exists(from))
            return;
        if (File.Exists(to) && Count(to, "files") > 0)
        {
            report.Skipped.Add("索引、标签和收藏：2.0 里已有索引，未合并。");
            return;
        }
        CopyDatabase(from, to);
        // 打开一次，确认表结构能用，并补上 2.0 需要的表。
        _ = new Catalog(to);
        report.CatalogFiles = Count(to, "files");
        report.Tags = Count(to, "tags");
    }

    /// <summary>
    /// 复制一个 SQLite 数据库而不碰源目录：先把主文件和它的日志文件原样拷到 2.0 这边的临时文件夹，
    /// 再从这份拷贝做一次在线备份，把尚未合并进主文件的写入并进去。SQLite 即使只读打开也可能在
    /// 数据库旁边创建辅助文件，所以不直接打开源文件。
    /// </summary>
    private static void CopyDatabase(string from, string to)
    {
        var staging = Path.Combine(Path.GetDirectoryName(to)!, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var staged = Path.Combine(staging, Path.GetFileName(from));
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                if (File.Exists(from + suffix))
                    File.Copy(from + suffix, staged + suffix);
            }
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(to + suffix);
            using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staged, Pooling = false }.ToString());
            using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = to, Pooling = false }.ToString());
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>1.4.0 运行时会一直锁着数据目录里的 app.lock。只读打开去试这把锁，不写任何东西。</summary>
    private static bool LegacyAppRunning(string source)
    {
        var path = Path.Combine(source, "app.lock");
        if (!File.Exists(path))
            return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Lock(0, 1);
            stream.Unlock(0, 1);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static int Count(string database, string table)
    {
        try
        {
            using var db = new Db(database);
            return Convert.ToInt32(db.Scalar($"SELECT COUNT(*) FROM {table}"));
        }
        catch (SqliteException)
        {
            return 0;
        }
    }
}
