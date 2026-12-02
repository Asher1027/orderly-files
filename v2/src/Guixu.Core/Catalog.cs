namespace Guixu.Core;

public sealed class Library
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool Favorite { get; init; }
    /// <summary>上次完成扫描的时间（Unix 秒）；从未扫描时为 null。</summary>
    public double? Scanned { get; init; }
    public string Error { get; init; } = "";
}

public sealed class CatalogFile
{
    public long Id { get; init; }
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Extension { get; init; } = "";
    public long Size { get; init; }
    /// <summary>修改时间，Unix 纪元起的纳秒数。</summary>
    public long Mtime { get; init; }
    public long Birth { get; init; }
    public bool Present { get; init; }
    public bool Favorite { get; init; }
    public List<string> Tags { get; init; } = [];
}

public sealed record CatalogQuery
{
    public string Text { get; init; } = "";
    public string? LibraryId { get; init; }
    /// <summary>逗号分隔的扩展名。</summary>
    public string Extension { get; init; } = "";
    public string Tag { get; init; } = "";
    public bool Favorites { get; init; }
    public bool IncludeMissing { get; init; }
    public long? Since { get; init; }
    public long? MinSize { get; init; }
    public long? MaxSize { get; init; }
    /// <summary>name、size、modified 或 type。</summary>
    public string Sort { get; init; } = "name";
    public bool Descending { get; init; }
    public int Limit { get; init; } = 200;
    public int Offset { get; init; }
}

public sealed record CatalogPage(List<CatalogFile> Rows, long Total);

public sealed record ScanReport(string Id, int Count, List<string> Errors);

/// <summary>
/// 本机元数据索引：名称、属性、标签、收藏和文件身份。不读文件内容，不改动任何文件。
/// 表结构与 1.4.0 的 catalog.sqlite3 相同，旧索引库可以直接打开。移植自 1.4.0 的 catalog.py。
/// </summary>
public sealed class Catalog
{
    private const string MemberInsert =
        "INSERT INTO membership VALUES(?,?,1) ON CONFLICT(library_id,file_id) DO UPDATE SET present=1";

    public string DatabasePath { get; }

    public Catalog(string path)
    {
        DatabasePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var connection = Db.Connect(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS libraries (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL,
                    active INTEGER NOT NULL DEFAULT 1, favorite INTEGER NOT NULL DEFAULT 0,
                    scanned REAL, error TEXT NOT NULL DEFAULT '');
                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY, path TEXT NOT NULL, pathkey TEXT UNIQUE,
                    name TEXT NOT NULL, namekey TEXT NOT NULL, extension TEXT NOT NULL,
                    size INTEGER NOT NULL, mtime INTEGER NOT NULL, device TEXT NOT NULL,
                    inode TEXT NOT NULL, birth INTEGER NOT NULL, present INTEGER NOT NULL,
                    favorite INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX IF NOT EXISTS file_identity ON files(device, inode, birth);
                CREATE INDEX IF NOT EXISTS file_name ON files(namekey);
                CREATE INDEX IF NOT EXISTS file_type ON files(extension);
                CREATE TABLE IF NOT EXISTS membership (
                    library_id TEXT NOT NULL, file_id INTEGER NOT NULL, present INTEGER NOT NULL,
                    PRIMARY KEY(library_id, file_id));
                CREATE INDEX IF NOT EXISTS member_file ON membership(file_id);
                CREATE TABLE IF NOT EXISTS tags (
                    file_id INTEGER NOT NULL, tagkey TEXT NOT NULL, tag TEXT NOT NULL,
                    PRIMARY KEY(file_id, tagkey));
                CREATE INDEX IF NOT EXISTS tag_lookup ON tags(tagkey, file_id);
                CREATE TABLE IF NOT EXISTS file_sequence (
                    id INTEGER PRIMARY KEY CHECK(id=1), next_id INTEGER NOT NULL);
                -- 文件编号只增不减：合并或删除过的编号不会再分配给别的文件。
                INSERT INTO file_sequence VALUES(1,COALESCE((SELECT MAX(id) FROM files),0)+1)
                    ON CONFLICT(id) DO UPDATE SET next_id=MAX(next_id,excluded.next_id);
                """;
            command.ExecuteNonQuery();
        }
    }

    private Db Open() => new(DatabasePath);

    /// <summary>把托管库清单同步进索引；不创建也不移动任何文件夹。清单里没有的库只是停用，文件记录保留。</summary>
    public void SyncLibraries(IEnumerable<Profile> profiles)
    {
        using var db = Open();
        db.Run("UPDATE libraries SET active=0");
        foreach (var profile in profiles)
        {
            db.Run("""
                INSERT INTO libraries(id,name,path) VALUES(?,?,?)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name,path=excluded.path,active=1
                """, profile.Id, profile.Name, profile.Path);
        }
        db.Commit();
    }

    public List<Library> Libraries()
    {
        using var db = Open();
        return [.. db.Rows("SELECT * FROM libraries WHERE active=1 ORDER BY favorite DESC, name COLLATE NOCASE").Select(row => new Library
        {
            Id = row.Text("id"), Name = row.Text("name"), Path = row.Text("path"),
            Favorite = row.Flag("favorite"), Scanned = row.Real("scanned"), Error = row.Text("error"),
        })];
    }

    public void FavoriteLibrary(string libraryId, bool favorite)
    {
        using var db = Open();
        db.Run("UPDATE libraries SET favorite=? WHERE id=?", favorite ? 1 : 0, libraryId);
        db.Commit();
    }

    /// <summary>
    /// 扫描资料库并更新索引。扫描不完整（有读取错误、磁盘离线或被取消）时保留原有记录，
    /// 这样一块暂时连不上的磁盘不会抹掉标签和收藏。
    /// </summary>
    public List<ScanReport> Scan(string? libraryId = null, CancellationToken stop = default, Action<string, int>? progress = null)
    {
        using var guard = new ProcessLock(Path.ChangeExtension(DatabasePath, ".scan.lock"));
        var reports = new List<ScanReport>();
        foreach (var library in Libraries().Where(library => libraryId is null || library.Id == libraryId))
        {
            var root = library.Path;
            var entries = new List<(string Path, FileStat Stat)>();
            var issues = new List<string>();
            try
            {
                if (Files.IsLink(root) || !Directory.Exists(root))
                    throw new IOException("资料库不存在、包含链接或磁盘未连接。");
                if (!Walk(root, entries, issues, stop, () => progress?.Invoke(library.Name, entries.Count)) || stop.IsCancellationRequested)
                    return reports;
                using var db = Open();
                if (db.Scalar("SELECT path FROM libraries WHERE id=? AND active=1", library.Id) as string != root)
                    continue;
                var seen = new HashSet<long>();
                foreach (var (path, observed) in entries)
                {
                    if (stop.IsCancellationRequested)
                    {
                        db.Commit();
                        return reports;
                    }
                    try
                    {
                        var current = Files.Stat(path);
                        if (current.IsDirectory || current.IsReparsePoint || current.Identity != observed.Identity)
                        {
                            issues.Add("扫描期间文件发生变化：" + path);
                            continue;
                        }
                        var fileId = Upsert(db, path, current);
                        seen.Add(fileId);
                        db.Run(MemberInsert, library.Id, fileId);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        issues.Add(exception.Message);
                    }
                }
                if (issues.Count == 0)
                {
                    var gone = db.Rows("SELECT file_id FROM membership WHERE library_id=? AND present=1", library.Id)
                        .Select(row => row.Long("file_id")).Where(id => !seen.Contains(id)).ToList();
                    foreach (var fileId in gone)
                    {
                        db.Run("UPDATE membership SET present=0 WHERE library_id=? AND file_id=?", library.Id, fileId);
                        if (db.Scalar("SELECT 1 FROM membership WHERE file_id=? AND present=1", fileId) is null)
                            db.Run("UPDATE files SET present=0 WHERE id=?", fileId);
                    }
                }
                db.Run("UPDATE libraries SET scanned=?,error=? WHERE id=?",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, string.Join('\n', issues.Take(5)), library.Id);
                db.Commit();
                reports.Add(new ScanReport(library.Id, seen.Count, issues));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                using var db = Open();
                db.Run("UPDATE libraries SET error=? WHERE id=?", exception.Message, library.Id);
                db.Commit();
                reports.Add(new ScanReport(library.Id, 0, [exception.Message]));
            }
        }
        return reports;
    }

    public CatalogPage Query(CatalogQuery? query = null)
    {
        query ??= new CatalogQuery();
        var presentOnly = query.IncludeMissing ? "" : " AND m.present=1";
        var conditions = new List<string>
        {
            "EXISTS(SELECT 1 FROM membership m JOIN libraries l ON l.id=m.library_id WHERE m.file_id=f.id AND l.active=1" + presentOnly + ")",
        };
        var values = new List<object?>();
        if (!query.IncludeMissing)
            conditions.Add("f.present=1");
        if (!string.IsNullOrEmpty(query.LibraryId))
        {
            conditions.Add("EXISTS(SELECT 1 FROM membership m WHERE m.file_id=f.id AND m.library_id=?" + presentOnly + ")");
            values.Add(query.LibraryId);
        }
        if (query.Text.Trim().Length > 0)
        {
            var escaped = TextKey.Fold(query.Text.Trim()).Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            conditions.Add(@"f.namekey LIKE ? ESCAPE '\'");
            values.Add("%" + escaped + "%");
        }
        var extensions = query.Extension.Replace('，', ',').Split(',')
            .Select(value => TextKey.Fold(value.Trim().TrimStart('.'))).Where(value => value.Length > 0).ToList();
        if (extensions.Count > 0)
        {
            conditions.Add("f.extension IN (" + string.Join(',', extensions.Select(_ => "?")) + ")");
            values.AddRange(extensions);
        }
        if (query.Tag.Trim().Length > 0)
        {
            conditions.Add("EXISTS(SELECT 1 FROM tags t WHERE t.file_id=f.id AND t.tagkey=?)");
            values.Add(TextKey.Fold(query.Tag.Trim()));
        }
        if (query.Favorites)
            conditions.Add("f.favorite=1");
        foreach (var (value, condition) in new[] { (query.Since, "f.mtime>=?"), (query.MinSize, "f.size>=?"), (query.MaxSize, "f.size<=?") })
        {
            if (value is not null)
            {
                conditions.Add(condition);
                values.Add(value);
            }
        }
        // 排序列只从固定的几个名字里选，不拼接调用方给的文本。
        var order = query.Sort switch { "size" => "size", "modified" => "mtime", "type" => "extension", _ => "namekey" };
        var where = string.Join(" AND ", conditions);
        using var db = Open();
        var total = Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM files f WHERE " + where, [.. values]));
        var rows = db.Rows(
            $"SELECT f.* FROM files f WHERE {where} ORDER BY f.{order} {(query.Descending ? "DESC" : "ASC")},f.id LIMIT ? OFFSET ?",
            [.. values, Math.Clamp(query.Limit, 1, 500), Math.Max(0, query.Offset)]);
        return new CatalogPage([.. rows.Select(row => new CatalogFile
        {
            Id = row.Long("id"), Path = row.Text("path"), Name = row.Text("name"), Extension = row.Text("extension"),
            Size = row.Long("size"), Mtime = row.Long("mtime"), Birth = row.Long("birth"),
            Present = row.Flag("present"), Favorite = row.Flag("favorite"),
            Tags = [.. db.Rows("SELECT tag FROM tags WHERE file_id=? ORDER BY tagkey", row.Long("id")).Select(tag => tag.Text("tag"))],
        })], total);
    }

    public List<string> Tags()
    {
        using var db = Open();
        return [.. db.Rows("""
            SELECT MIN(t.tag) AS tag FROM tags t WHERE EXISTS
                (SELECT 1 FROM membership m JOIN libraries l ON l.id=m.library_id WHERE m.file_id=t.file_id AND l.active=1)
            GROUP BY t.tagkey ORDER BY t.tagkey
            """).Select(row => row.Text("tag"))];
    }

    /// <summary>带某个标签、当前存在的文件的路径。全局搜索的标签筛选用它。</summary>
    public List<string> PathsWithTag(string tag)
    {
        using var db = Open();
        return [.. db.Rows("""
            SELECT f.path FROM files f JOIN tags t ON t.file_id=f.id
            WHERE t.tagkey=? AND f.present=1 AND EXISTS
                (SELECT 1 FROM membership m JOIN libraries l ON l.id=m.library_id WHERE m.file_id=f.id AND l.active=1 AND m.present=1)
            """, TextKey.Fold(tag.Trim())).Select(row => row.Text("path"))];
    }

    /// <summary>当前存在的文件的编号和名称，用来装载内存文件名表。</summary>
    public List<(long Id, string Name)> PresentNames()
    {
        using var db = Open();
        return [.. db.Rows("SELECT id,name FROM files WHERE present=1 ORDER BY id").Select(row => (row.Long("id"), row.Text("name")))];
    }

    public static Dictionary<string, string> NormalizedTags(string text) =>
        NormalizedTags(text.Replace('，', ',').Replace('；', ',').Replace(';', ',').Split(','));

    /// <summary>去掉空白和重复（不区分大小写，保留先出现的写法）。返回 比较键 → 标签。</summary>
    public static Dictionary<string, string> NormalizedTags(IEnumerable<string> parts)
    {
        var result = new Dictionary<string, string>();
        foreach (var part in parts)
        {
            var tag = part.Trim();
            if (tag.Length == 0)
                continue;
            if (tag.Length > 40 || tag.Any(c => c < 32))
                throw new GuixuException("每个标签最多 40 个字，不能包含换行。");
            result.TryAdd(TextKey.Fold(tag), tag);
        }
        if (result.Count > 20)
            throw new GuixuException("每个文件最多设置 20 个标签。");
        return result;
    }

    /// <summary>设置标签或收藏。文件的位置或身份与索引不一致时拒绝，避免把标签写到同一路径上的另一个文件。</summary>
    public void SetLabels(IEnumerable<long> fileIds, string? tags = null, bool? favorite = null)
    {
        var labels = tags is null ? null : NormalizedTags(tags);
        using var db = Open();
        foreach (var fileId in fileIds)
        {
            var row = db.First("SELECT * FROM files WHERE id=?", fileId)
                ?? throw new GuixuException("文件记录不存在，请刷新资料库。");
            var path = row.Text("path");
            if (!row.Flag("present") || !File.Exists(path) || !Files.IsRegular(path) || !SameIdentity(row, Files.Stat(path)))
                throw new GuixuException("文件位置或身份已变化，请刷新后重新选择。");
            if (favorite is not null)
                db.Run("UPDATE files SET favorite=? WHERE id=?", favorite.Value ? 1 : 0, fileId);
            if (labels is not null)
            {
                db.Run("DELETE FROM tags WHERE file_id=?", fileId);
                foreach (var (key, label) in labels)
                    db.Run("INSERT INTO tags VALUES(?,?,?)", fileId, key, label);
            }
        }
        db.Commit();
    }

    /// <summary>给预览里的每一行记下索引编号，移动之后凭它把标签带过去。</summary>
    public OrganizePlan AnnotatePlan(OrganizePlan plan)
    {
        using var db = Open();
        foreach (var item in plan.Rows)
        {
            try
            {
                var row = db.First("SELECT * FROM files WHERE pathkey=?", Paths.Key(item.Source));
                if (row is null || !File.Exists(item.Source))
                    continue;
                var stat = Files.Stat(item.Source);
                if (!stat.IsDirectory && !stat.IsReparsePoint && SameIdentity(row, stat) && Files.SameSignature(stat.Signature, item.Signature))
                    item.CatalogId = row.Long("id");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        return plan;
    }

    /// <summary>
    /// 把一条操作记录里已成功的移动或撤销反映到索引：文件编号不变，标签和收藏跟着走（含跨盘）。
    /// 可以重复调用；与磁盘现状对不上的条目一律跳过。
    /// </summary>
    public void ApplyRecord(TaskRecord record)
    {
        using var db = Open();
        foreach (var item in record.Items)
        {
            if (item.Status is not (ItemStatus.Moved or ItemStatus.Undone))
                continue;
            var moved = item.Status == ItemStatus.Moved;
            var destination = moved ? item.Target : item.Source;
            var expectedPath = moved ? item.Source : item.Target;
            try
            {
                if (!File.Exists(destination) || !Files.IsRegular(destination))
                    continue;
                var old = db.First("SELECT * FROM files WHERE id=?", item.CatalogId ?? -1);
                if (old is not null && Paths.Key(old.Text("path")) is var known && known != Paths.Key(expectedPath) && known != Paths.Key(destination))
                    continue;
                if (!Files.SameSignature(Files.Signature(destination), moved ? item.TargetSignature : item.RestoredSignature))
                    continue;
                if (old is null && item.CatalogId is not null)
                    continue;
                var fileId = Upsert(db, destination, Files.Stat(destination), old?.Long("id"));
                Link(db, fileId, destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        db.Commit();
    }

    private static bool SameIdentity(Row row, FileStat stat)
    {
        var (device, inode, birth) = stat.Identity;
        return row.Text("device") == device && row.Text("inode") == inode && row.Long("birth") == birth;
    }

    private static long Upsert(Db db, string path, FileStat stat, long? forcedId = null)
    {
        var key = Paths.Key(path);
        var (device, inode, birth) = stat.Identity;
        var old = db.First("SELECT * FROM files WHERE pathkey=?", key);
        if (old is not null && !SameIdentity(old, stat))
        {
            // 同一路径换成了另一个文件：旧记录让出路径，新文件不继承它的标签。
            db.Run("UPDATE files SET pathkey=NULL,present=0 WHERE id=?", old.Long("id"));
            db.Run("UPDATE membership SET present=0 WHERE file_id=?", old.Long("id"));
            old = null;
        }
        if (forcedId is { } forced)
        {
            if (old is not null && old.Long("id") != forced)
            {
                // 扫描可能先于操作记录发现了这个已移动的文件：合并两边的标签，哪一边都不丢。
                var duplicate = old.Long("id");
                db.Run("INSERT OR IGNORE INTO tags SELECT ?,tagkey,tag FROM tags WHERE file_id=?", forced, duplicate);
                db.Run("UPDATE files SET favorite=MAX(favorite,?) WHERE id=?", old.Long("favorite"), forced);
                db.Run("DELETE FROM membership WHERE file_id=?", duplicate);
                db.Run("DELETE FROM tags WHERE file_id=?", duplicate);
                db.Run("DELETE FROM files WHERE id=?", duplicate);
            }
            old = db.First("SELECT * FROM files WHERE id=?", forced);
        }
        if (old is null && birth != 0)
        {
            // 在归序之外的同盘改名：只有身份唯一、且原路径确实消失时才认作同一个文件。
            var matches = db.Rows("SELECT * FROM files WHERE device=? AND inode=? AND birth=?", device, inode, birth);
            if (matches.Count == 1 && !Files.Exists(matches[0].Text("path")))
                old = matches[0];
        }
        var name = Path.GetFileName(path);
        object?[] values =
        [
            path, key, name, TextKey.Fold(name), TextKey.Fold(Files.Suffix(name).TrimStart('.')),
            stat.Size, stat.MtimeNs, device, inode, birth,
        ];
        if (old is not null)
        {
            var id = old.Long("id");
            if (Paths.Key(old.Text("path")) != key)
                db.Run("UPDATE membership SET present=0 WHERE file_id=?", id);
            db.Run("UPDATE files SET path=?,pathkey=?,name=?,namekey=?,extension=?,size=?,mtime=?,device=?,inode=?,birth=?,present=1 WHERE id=?", [.. values, id]);
            return id;
        }
        var fileId = Convert.ToInt64(db.Scalar("UPDATE file_sequence SET next_id=next_id+1 WHERE id=1 RETURNING next_id-1"));
        db.Run("INSERT INTO files(id,path,pathkey,name,namekey,extension,size,mtime,device,inode,birth,present) VALUES(?,?,?,?,?,?,?,?,?,?,?,1)", [fileId, .. values]);
        return fileId;
    }

    private static void Link(Db db, long fileId, string path)
    {
        db.Run("UPDATE membership SET present=0 WHERE file_id=?", fileId);
        foreach (var library in db.Rows("SELECT id,path FROM libraries WHERE active=1"))
        {
            if (Paths.IsRelativeTo(path, library.Text("path")))
                db.Run(MemberInsert, library.Text("id"), fileId);
        }
    }

    /// <summary>递归收集普通文件；跳过隐藏名称、临时文件和链接目录。被取消时返回 false。</summary>
    private static bool Walk(string directory, List<(string, FileStat)> entries, List<string> issues, CancellationToken stop, Action report)
    {
        if (stop.IsCancellationRequested)
            return false;
        List<string> files, folders;
        try
        {
            files = [.. Directory.EnumerateFiles(directory)];
            folders = [.. Directory.EnumerateDirectories(directory)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            issues.Add(exception.Message);
            return true;
        }
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith('.') || Files.Suffix(name).ToLowerInvariant() is ".tmp" or ".part" or ".crdownload")
                continue;
            try
            {
                var stat = Files.Stat(path);
                if (!stat.IsDirectory && !stat.IsReparsePoint)
                    entries.Add((path, stat));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                issues.Add(exception.Message);
            }
        }
        report();
        foreach (var folder in folders)
        {
            if (Path.GetFileName(folder).StartsWith('.') || Files.IsLink(folder))
                continue;
            if (!Walk(folder, entries, issues, stop, report))
                return false;
        }
        return true;
    }
}
