namespace Guixu.Core;

public sealed record SearchHit(string Path, string Name, bool IsFolder, long Size, long MtimeNs, bool IsRecent = false);

/// <param name="Note">这次搜索里没有生效的部分的说明，例如尚未接入的标签筛选；没有时为 null。</param>
public sealed record SearchPage(List<SearchHit> Hits, int Total, string? Note);

public enum IndexChangeKind
{
    /// <summary>新建，或内容、大小、时间有变化。</summary>
    Upsert,
    Delete,
    Rename,
}

public sealed record IndexChange(IndexChangeKind Kind, string Path, string? NewPath = null);

/// <summary>
/// 全局搜索索引：覆盖用户指定的若干根目录下的全部文件和文件夹，不限于托管库。
/// SQLite 负责持久保存（search.sqlite3），内存文件名表负责匹配、筛选和排序。
/// 这里只记录名称、大小和修改时间，扫描时不打开文件；标签和收藏仍在 <see cref="Catalog"/> 里。
/// </summary>
public sealed class SearchIndex
{
    private const int RecentLimit = 500;

    private readonly Lock _gate = new();
    private NameIndex _names = new();
    private HashSet<long> _recent = [];

    public string DatabasePath { get; }

    /// <summary>
    /// 给出带某个标签的文件路径。标签保存在托管库索引里，由宿主把两者接起来；
    /// 没有接时，输入里的 #标签 会被忽略并在结果里说明。
    /// </summary>
    public Func<string, IEnumerable<string>>? TagPaths { get; set; }

    public SearchIndex(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Db.Connect(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS roots (path TEXT PRIMARY KEY COLLATE NOCASE, scanned REAL);
            CREATE TABLE IF NOT EXISTS dirs (id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS entries (
                id INTEGER PRIMARY KEY AUTOINCREMENT, dir INTEGER NOT NULL, name TEXT NOT NULL COLLATE NOCASE,
                folder INTEGER NOT NULL, size INTEGER NOT NULL, mtime INTEGER NOT NULL, UNIQUE(dir, name));
            CREATE TABLE IF NOT EXISTS recent (path TEXT PRIMARY KEY COLLATE NOCASE, used REAL NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>内存里的条目数。</summary>
    public int Count => _names.Count;

    public long MemoryBytes => _names.UsedBytes;

    public List<string> Roots()
    {
        using var db = new Db(DatabasePath);
        return [.. db.Rows("SELECT path FROM roots ORDER BY path").Select(row => row.Text("path"))];
    }

    public double? LastScannedUnix()
    {
        using var db = new Db(DatabasePath);
        return db.First("SELECT MAX(scanned) AS last_scan FROM roots WHERE scanned IS NOT NULL")?.Real("last_scan");
    }

    /// <summary>登记一个要索引的根目录。登记后需要 <see cref="Scan"/> 才有内容。</summary>
    public void AddRoot(string path)
    {
        var root = Paths.Resolve(path, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("索引范围必须是文件夹。");
        using var db = new Db(DatabasePath);
        db.Run("INSERT OR IGNORE INTO roots(path) VALUES(?)", root);
        db.Commit();
    }

    /// <summary>取消一个根目录并删掉它的索引内容。磁盘上的文件不动。</summary>
    public void RemoveRoot(string path)
    {
        lock (_gate)
        {
            using (var db = new Db(DatabasePath))
            {
                db.Run("DELETE FROM roots WHERE path=?", path);
                RemoveTree(db, path, null);
                db.Commit();
            }
            Load();
        }
    }

    /// <summary>
    /// 完整扫描一个根目录（不给则全部），用磁盘现状替换它在索引里的内容，然后重新装载内存表。
    /// 返回索引到的条目数。被取消时不改动已有索引。
    /// </summary>
    public int Scan(string? root = null, CancellationToken stop = default)
    {
        var total = 0;
        lock (_gate)
        {
            var allRoots = Roots();
            foreach (var path in allRoots.Where(path => root is null || Paths.Same(path, root)))
            {
                var found = new List<(string Dir, FileSystemInfo Info)>();
                if (Directory.Exists(path))
                    Walk(path, found, stop, allRoots);
                if (stop.IsCancellationRequested)
                    return total;
                using var db = new Db(DatabasePath);
                RemoveTree(db, path, null);
                Insert(db, found);
                db.Run("UPDATE roots SET scanned=? WHERE path=?", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, path);
                db.Commit();
                total += found.Count;
            }
            Load();
        }
        return total;
    }

    /// <summary>从 SQLite 重建内存文件名表。启动时调用一次。</summary>
    public void Load()
    {
        lock (_gate)
        {
            using var db = new Db(DatabasePath);
            var summary = db.First("SELECT COUNT(*) AS n, COALESCE(SUM(LENGTH(CAST(name AS BLOB))),0) AS bytes FROM entries")!;
            var names = new NameIndex((int)summary.Long("n"), summary.Long("bytes"));
            db.Each("SELECT id,name,folder,size,mtime FROM entries ORDER BY id", reader =>
                names.Add(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(2) != 0));
            names.Compact();
            _names = names;
            // 最近使用的记录按路径保存；条目编号在重新扫描后会变，所以每次装载后重新对应。
            _recent = [.. db.Rows("SELECT path FROM recent ORDER BY used DESC LIMIT ?", RecentLimit)
                .Select(row => Entry(db, row.Text("path"))?.Long("id")).OfType<long>()];
        }
    }

    /// <summary>
    /// 记下一个文件或文件夹刚被打开或整理过，之后搜索时它会靠前。只保留最近的 500 条。
    /// </summary>
    public void MarkUsed(string path)
    {
        lock (_gate)
        {
            using var db = new Db(DatabasePath);
            db.Run("INSERT INTO recent VALUES(?,?) ON CONFLICT(path) DO UPDATE SET used=excluded.used",
                path, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
            db.Run("DELETE FROM recent WHERE path NOT IN (SELECT path FROM recent ORDER BY used DESC LIMIT ?)", RecentLimit);
            var id = Entry(db, path)?.Long("id");
            db.Commit();
            if (id is not null)
                _recent = [.. _recent, id.Value];
        }
    }

    /// <summary>最近打开或整理过的项目（按时间从新到旧），供全局搜索条空输入时直接展示。</summary>
    public List<SearchHit> RecentHits(int limit = 12, string? scopeFolder = null)
    {
        string? resolvedScope = null;
        if (!string.IsNullOrWhiteSpace(scopeFolder))
            resolvedScope = Paths.Resolve(scopeFolder);

        lock (_gate)
        {
            using var db = new Db(DatabasePath);
            var hits = new List<SearchHit>(limit);
            foreach (var row in db.Rows("SELECT path FROM recent ORDER BY used DESC LIMIT ?", Math.Max(limit * 3, 30)))
            {
                var path = row.Text("path");
                if (resolvedScope is not null && (!Paths.IsRelativeTo(path, resolvedScope) || Paths.Same(path, resolvedScope)))
                    continue;
                if (Entry(db, path) is { } entry)
                {
                    hits.Add(new SearchHit(path, entry.Text("name"), entry.Flag("folder"), entry.Long("size"), entry.Long("mtime"), IsRecent: true));
                }
                else if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    hits.Add(new SearchHit(fi.FullName, fi.Name, false, fi.Length, Mtime(fi), IsRecent: true));
                }
                else if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    hits.Add(new SearchHit(di.FullName, di.Name, true, 0, Mtime(di), IsRecent: true));
                }
                if (hits.Count >= limit)
                    break;
            }
            return hits;
        }
    }

    /// <summary>解析搜索条的输入（词和筛选写法）并返回排好序的结果；可限定在单个文件夹 <paramref name="scopeFolder"/> 内。</summary>
    public SearchPage Search(string text, int limit = 50, DateTime? now = null, string? scopeFolder = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            var recents = RecentHits(limit, scopeFolder);
            return new SearchPage(recents, recents.Count, null);
        }

        var query = SearchQuery.Parse(text, now);
        string? note = null;

        string? resolvedScope = null;
        if (!string.IsNullOrWhiteSpace(scopeFolder))
        {
            resolvedScope = Paths.Resolve(scopeFolder);
            var roots = Roots();
            if (!roots.Any(r => Paths.IsRelativeTo(resolvedScope, r)))
                return SearchAdHocFolder(resolvedScope, query, limit, out note);
        }

        HashSet<long>? allowed = null;
        if (query.Tag is not null)
        {
            if (TagPaths is null)
            {
                note = "标签筛选还没有接入全局搜索，已忽略 #" + query.Tag;
            }
            else
            {
                using var db = new Db(DatabasePath);
                allowed = [.. TagPaths(query.Tag).Select(path => Entry(db, path)?.Long("id")).OfType<long>()];
            }
        }
        if (resolvedScope is not null)
        {
            using var db = new Db(DatabasePath);
            var prefix = resolvedScope.TrimEnd('\\') + "\\";
            var scopedIds = db.Rows(
                "SELECT e.id FROM entries e JOIN dirs d ON d.id=e.dir WHERE d.path=? OR SUBSTR(d.path,1,?)=? COLLATE NOCASE",
                resolvedScope, prefix.Length, prefix)
                .Select(r => r.Long("id"))
                .ToHashSet();
            allowed = allowed is null ? scopedIds : [.. allowed.Where(scopedIds.Contains)];
        }

        var recentSnapshot = _recent;
        var result = _names.Search(query, limit, allowed, recentSnapshot);
        var hits = new List<SearchHit>(result.Ids.Count);
        if (result.Ids.Count > 0)
        {
            using var db = new Db(DatabasePath);
            foreach (var id in result.Ids)
            {
                // 只为最终显示的几十条去数据库取路径；匹配、筛选和排序都已在内存里完成。
                if (db.First("SELECT d.path AS dir,e.name,e.folder,e.size,e.mtime FROM entries e JOIN dirs d ON d.id=e.dir WHERE e.id=?", id) is { } row)
                    hits.Add(new SearchHit(Path.Combine(row.Text("dir"), row.Text("name")), row.Text("name"), row.Flag("folder"), row.Long("size"), row.Long("mtime"), recentSnapshot.Contains(id)));
            }
        }
        return new SearchPage(hits, result.Total, note);
    }

    private SearchPage SearchAdHocFolder(string folder, SearchQuery query, int limit, out string? note)
    {
        note = null;
        if (!Directory.Exists(folder))
            return new SearchPage([], 0, null);
        var found = new List<(string Dir, FileSystemInfo Info)>();
        Walk(folder, found, CancellationToken.None, [folder]);
        var tempIndex = new NameIndex(Math.Max(found.Count, 16));
        for (var i = 0; i < found.Count; i++)
        {
            var info = found[i].Info;
            tempIndex.Add(i, info.Name, Size(info), Mtime(info), IsFolder(info));
        }
        HashSet<long>? allowed = null;
        if (query.Tag is not null)
        {
            if (TagPaths is null)
            {
                note = "标签筛选还没有接入全局搜索，已忽略 #" + query.Tag;
            }
            else
            {
                var taggedSet = TagPaths(query.Tag).Select(Paths.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                allowed = [];
                for (var i = 0; i < found.Count; i++)
                {
                    if (taggedSet.Contains(Paths.Key(found[i].Info.FullName)))
                        allowed.Add(i);
                }
            }
        }
        var res = tempIndex.Search(query, limit, allowed);
        var hits = res.Ids.Select(id =>
        {
            var info = found[(int)id].Info;
            return new SearchHit(info.FullName, info.Name, IsFolder(info), Size(info), Mtime(info));
        }).ToList();
        return new SearchPage(hits, res.Total, note);
    }

    /// <summary>把一批磁盘变化反映到索引（来自变更通知，或归序自己的操作）。不在任何根目录内的路径被忽略。</summary>
    public void Apply(IEnumerable<IndexChange> changes)
    {
        lock (_gate)
        {
            var roots = Roots();
            using var db = new Db(DatabasePath);
            foreach (var change in changes)
            {
                try
                {
                    switch (change.Kind)
                    {
                        case IndexChangeKind.Delete:
                            Delete(db, change.Path);
                            break;
                        case IndexChangeKind.Rename when change.NewPath is not null:
                            Rename(db, roots, change.Path, change.NewPath);
                            break;
                        default:
                            Upsert(db, roots, change.Path);
                            break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 文件在通知到达前又变了：跳过，下一条通知或下次扫描会补上。
                }
            }
            db.Commit();
        }
    }

    // ── 规则 ─────────────────────────────────────────────────

    private static readonly string[] SystemDirectories = BuildSystemDirectories();

    private static string[] BuildSystemDirectories()
    {
        var list = new List<string>();
        void Add(Environment.SpecialFolder folder)
        {
            var p = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(p))
                list.Add(Paths.Resolve(p));
        }
        Add(Environment.SpecialFolder.Windows);
        Add(Environment.SpecialFolder.ProgramFiles);
        Add(Environment.SpecialFolder.ProgramFilesX86);
        Add(Environment.SpecialFolder.CommonApplicationData);
        Add(Environment.SpecialFolder.LocalApplicationData);
        Add(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            list.Add(Path.Combine(Paths.Resolve(userProfile), "AppData"));
        return [.. list.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>系统目录与程序安装目录默认排除（除非用户把该目录或其子目录显式添加为索引根）。</summary>
    public static bool ExcludedSystemDirectory(string fullPath, IReadOnlyList<string> explicitRoots)
    {
        var name = Path.GetFileName(fullPath.TrimEnd('\\'));
        if (name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
            || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Recovery", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PerfLogs", StringComparison.OrdinalIgnoreCase)
            || name.Equals(RecycleArea.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (var sysDir in SystemDirectories)
        {
            if (Paths.Same(fullPath, sysDir) || Paths.IsRelativeTo(fullPath, sysDir))
            {
                // 若用户显式把某个位于 AppData/ProgramFiles 内的目录设为索引根，则允许扫描该根。
                if (explicitRoots.Any(r => Paths.IsRelativeTo(r, sysDir)))
                    return false;
                return true;
            }
        }
        return false;
    }

    /// <summary>不进索引的名称：隐藏项、以点或美元符号开头的系统项、下载中的临时文件、链接。</summary>
    public static bool Excluded(FileSystemInfo info)
    {
        if (info.Name.StartsWith('.') || info.Name.StartsWith('$'))
            return true;
        if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0)
            return true;
        return (info.Attributes & FileAttributes.Directory) == 0
            && Files.Suffix(info.Name).ToLowerInvariant() is ".tmp" or ".part" or ".crdownload";
    }

    private static bool InRoots(List<string> roots, string path) => roots.Any(root => Paths.IsRelativeTo(path, root) && !Paths.Same(path, root));

    /// <summary>路径上从根目录往下的每一级都不能是被排除的名称或默认排除的系统目录。</summary>
    private static bool Visible(List<string> roots, string path)
    {
        var root = roots.FirstOrDefault(root => Paths.IsRelativeTo(path, root));
        if (root is null || Paths.Same(path, root))
            return false;
        for (var current = path; !Paths.Same(current, root); current = Path.GetDirectoryName(current)!)
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || Excluded(info))
                return false;
            if ((info.Attributes & FileAttributes.Directory) != 0 && ExcludedSystemDirectory(info.FullName, roots))
                return false;
        }
        return true;
    }

    private static void Walk(string directory, List<(string, FileSystemInfo)> found, CancellationToken stop, IReadOnlyList<string> explicitRoots)
    {
        if (stop.IsCancellationRequested)
            return;
        List<FileSystemInfo> children;
        try
        {
            children = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos()];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var child in children)
        {
            if (Excluded(child))
                continue;
            var isDir = (child.Attributes & FileAttributes.Directory) != 0;
            if (isDir && ExcludedSystemDirectory(child.FullName, explicitRoots))
                continue;
            found.Add((directory, child));
            if (isDir)
                Walk(child.FullName, found, stop, explicitRoots);
        }
    }

    // ── 写入 ─────────────────────────────────────────────────

    private static long Mtime(FileSystemInfo info) => SearchQuery.ToNs(info.LastWriteTimeUtc);

    private static long Size(FileSystemInfo info) => info is FileInfo file ? file.Length : 0;

    private static bool IsFolder(FileSystemInfo info) => (info.Attributes & FileAttributes.Directory) != 0;

    private static long DirId(Db db, string path, Dictionary<string, long>? cache = null)
    {
        if (cache is not null && cache.TryGetValue(path, out var known))
            return known;
        var id = db.Scalar("SELECT id FROM dirs WHERE path=?", path) is { } existing
            ? Convert.ToInt64(existing)
            : Convert.ToInt64(db.Scalar("INSERT INTO dirs(path) VALUES(?) RETURNING id", path));
        cache?.TryAdd(path, id);
        return id;
    }

    /// <summary>批量写入一批新条目（数据库和内存表）。调用方保证它们此前不在索引里。</summary>
    private void Insert(Db db, List<(string Dir, FileSystemInfo Info)> found, bool intoMemory = false)
    {
        var dirs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var insert = db.Prepare("INSERT OR IGNORE INTO entries(dir,name,folder,size,mtime) VALUES(?,?,?,?,?) RETURNING id", 5);
        foreach (var (directory, info) in found)
        {
            var folder = IsFolder(info);
            var id = insert.Scalar(DirId(db, directory, dirs), info.Name, folder ? 1 : 0, Size(info), Mtime(info));
            if (intoMemory && id is not null)
                _names.Add(Convert.ToInt64(id), info.Name, Size(info), Mtime(info), folder);
        }
    }

    /// <summary>删掉一个文件夹下面的全部条目（含各级子文件夹）；names 不为 null 时同步从内存表移除。</summary>
    private static void RemoveTree(Db db, string folder, NameIndex? names)
    {
        var prefix = folder.TrimEnd('\\') + "\\";
        var dirs = db.Rows("SELECT id FROM dirs WHERE path=? OR SUBSTR(path,1,?)=? COLLATE NOCASE", folder, prefix.Length, prefix)
            .Select(row => row.Long("id")).ToList();
        foreach (var dir in dirs)
        {
            if (names is not null)
            {
                foreach (var row in db.Rows("SELECT id FROM entries WHERE dir=?", dir))
                    names.Remove(row.Long("id"));
            }
            db.Run("DELETE FROM entries WHERE dir=?", dir);
            db.Run("DELETE FROM dirs WHERE id=?", dir);
        }
    }

    private static Row? Entry(Db db, string path) =>
        Path.GetDirectoryName(path) is { } parent
            ? db.First("SELECT e.* FROM entries e JOIN dirs d ON d.id=e.dir WHERE d.path=? AND e.name=?", parent, Path.GetFileName(path))
            : null;

    private void Delete(Db db, string path)
    {
        if (Entry(db, path) is not { } entry)
            return;
        if (entry.Flag("folder"))
            RemoveTree(db, path, _names);
        db.Run("DELETE FROM entries WHERE id=?", entry.Long("id"));
        _names.Remove(entry.Long("id"));
    }

    private void Upsert(Db db, List<string> roots, string path)
    {
        if (!Visible(roots, path))
        {
            // 不存在了，或落在被排除的位置：确保索引里也没有它。
            Delete(db, path);
            return;
        }
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (Entry(db, path) is { } entry)
        {
            if (entry.Flag("folder") == IsFolder(info))
            {
                db.Run("UPDATE entries SET size=?,mtime=? WHERE id=?", Size(info), Mtime(info), entry.Long("id"));
                _names.Touch(entry.Long("id"), Size(info), Mtime(info));
                return;
            }
            Delete(db, path);
        }
        var found = new List<(string, FileSystemInfo)> { (Path.GetDirectoryName(path)!, info) };
        // 新出现的文件夹可能是整个移进来的：连同里面的内容一起收录。
        if (IsFolder(info))
            Walk(path, found, CancellationToken.None, roots);
        Insert(db, found, intoMemory: true);
    }

    private void Rename(Db db, List<string> roots, string oldPath, string newPath)
    {
        var entry = Entry(db, oldPath);
        if (entry is null || !Visible(roots, newPath) || Entry(db, newPath) is not null)
        {
            // 原条目不在索引里、新位置不该收录、或新位置已有条目：按“旧的删除、新的重新收录”处理。
            Delete(db, oldPath);
            Upsert(db, roots, newPath);
            return;
        }
        var id = entry.Long("id");
        var name = Path.GetFileName(newPath);
        db.Run("UPDATE entries SET dir=?,name=? WHERE id=?", DirId(db, Path.GetDirectoryName(newPath)!), name, id);
        if (!string.Equals(entry.Text("name"), name, StringComparison.Ordinal))
            _names.Rename(id, name);
        if (!entry.Flag("folder"))
            return;
        // 文件夹改名或移动：里面的条目名称都没变，只需要改它们所在目录的路径。
        // 新路径下若还留着过期的目录记录，先清掉，免得和搬过来的记录冲突。
        RemoveTree(db, newPath, _names);
        var prefix = oldPath.TrimEnd('\\') + "\\";
        db.Run("UPDATE dirs SET path=? WHERE path=?", newPath, oldPath);
        db.Run("UPDATE dirs SET path=? || SUBSTR(path,?) WHERE SUBSTR(path,1,?)=? COLLATE NOCASE",
            newPath.TrimEnd('\\') + "\\", prefix.Length + 1, prefix.Length, prefix);
    }
}
