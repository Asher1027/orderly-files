namespace Guixu.Core;

/// <summary>带某个标签的一项。Missing：找不到了（磁盘没接上，或已被删除）。</summary>
public sealed record TaggedItem(string Path, bool Folder, bool Missing, List<string> Tags);

/// <summary>
/// 文件和文件夹的标签。保存在数据目录的 tags.sqlite3，只由后台服务写。
/// 和收藏夹一样同时记路径和文件身份：在归序里移动、改名、删除到回收区时由后台服务直接改路径（<see cref="Follow"/>）；
/// 在资源管理器里改名或同盘移动的，下次读到时按文件身份找回并更新路径。标签只是视图，不改动文件本身。
/// 1.4.0 托管库索引里的标签在第一次打开时并入这里（<see cref="ImportCatalog"/>）。
/// </summary>
public sealed class FileTags
{
    public const int PerItemLimit = 20;

    private readonly Func<string, bool> _isRecycled;

    public string DatabasePath { get; }

    public FileTags(string path, Func<string, bool>? isRecycled = null)
    {
        DatabasePath = path;
        _isRecycled = isRecycled is null ? FileIdentity.InRecycle : candidate => FileIdentity.InRecycle(candidate) || isRecycled(candidate);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        // 建表不放在事务里：journal_mode 不能在事务中切换。
        using var connection = Db.Connect(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                path TEXT NOT NULL,
                pathkey TEXT NOT NULL UNIQUE,
                parentkey TEXT NOT NULL,
                folder INTEGER NOT NULL DEFAULT 0,
                volume INTEGER NOT NULL DEFAULT 0,
                id_low INTEGER NOT NULL DEFAULT 0,
                id_high INTEGER NOT NULL DEFAULT 0,
                birth INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS items_parent ON items(parentkey);
            CREATE INDEX IF NOT EXISTS items_identity ON items(volume, id_low, id_high);
            CREATE TABLE IF NOT EXISTS item_tags (
                item_id INTEGER NOT NULL,
                tagkey TEXT NOT NULL,
                tag TEXT NOT NULL,
                PRIMARY KEY (item_id, tagkey));
            CREATE INDEX IF NOT EXISTS item_tags_key ON item_tags(tagkey);
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT);
            """;
        command.ExecuteNonQuery();
    }

    private Db Open() => new(DatabasePath);

    private static string Key(string path) => Paths.Key(path).TrimEnd('\\');

    private static string ParentKey(string path) => System.IO.Path.GetDirectoryName(Key(path)) ?? "";

    // ── 读 ───────────────────────────────────────────────────

    /// <summary>
    /// 这些路径各自的标签（没有标签的不出现在结果里）。按路径找不到时再按文件身份找：
    /// 文件在资源管理器里被改名或移到这里，标签跟着过来。
    /// </summary>
    public Dictionary<string, List<string>> For(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        using var db = Open();
        var changed = false;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var row = db.First("SELECT id FROM items WHERE pathkey=?", Key(path));
            if (row is null && Files.Exists(path))
            {
                var id = FileIdentity.Of(path);
                if (id.Known)
                {
                    // 同一个身份原来记在别的路径上，而那个路径已经不在：就是它被挪到了这里。
                    row = db.Rows("SELECT id, path FROM items WHERE volume=? AND id_low=? AND id_high=? AND birth=?", id.Volume, id.IdLow, unchecked((long)id.IdHigh), id.Birth)
                        .FirstOrDefault(candidate => !Files.Exists(candidate.Text("path")));
                    if (row is not null)
                    {
                        MovePath(db, row.Long("id"), path);
                        changed = true;
                    }
                }
            }
            if (row is null)
                continue;
            var tags = TagsOf(db, row.Long("id"));
            if (tags.Count > 0)
                result[path] = tags;
        }
        if (changed)
            db.Commit();
        return result;
    }

    /// <summary>一个文件夹里直接带标签的项目：名称 → 标签。列表画标签用，只按路径查，不碰磁盘。</summary>
    public Dictionary<string, List<string>> InFolder(string folder)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        using var db = Open();
        foreach (var row in db.Rows("""
            SELECT i.path, t.tag FROM items i JOIN item_tags t ON t.item_id=i.id
            WHERE i.parentkey=? ORDER BY i.id, t.rowid
            """, Key(folder)))
        {
            var name = System.IO.Path.GetFileName(row.Text("path"));
            if (!result.TryGetValue(name, out var tags))
                result[name] = tags = [];
            tags.Add(row.Text("tag"));
        }
        return result;
    }

    /// <summary>所有标签及使用次数（不含回收区里的项目），按次数从多到少。</summary>
    public List<(string Tag, int Count)> Summary()
    {
        using var db = Open();
        var counts = new Dictionary<string, (string Label, int Count)>();
        foreach (var row in db.Rows("SELECT i.path, t.tagkey, t.tag FROM items i JOIN item_tags t ON t.item_id=i.id"))
        {
            if (_isRecycled(row.Text("path")))
                continue;
            var key = row.Text("tagkey");
            var tag = row.Text("tag");
            if (counts.TryGetValue(key, out var existing))
                counts[key] = (string.CompareOrdinal(tag, existing.Label) < 0 ? tag : existing.Label, existing.Count + 1);
            else
                counts[key] = (tag, 1);
        }
        return [.. counts.OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Value.Label, pair.Value.Count))];
    }

    /// <summary>带这个标签的项目。路径失效的按文件身份找回并更新；在回收区里的不列出。</summary>
    public List<TaggedItem> Items(string tag)
    {
        using var db = Open();
        var items = new List<TaggedItem>();
        var changed = false;
        foreach (var row in db.Rows("""
            SELECT i.* FROM items i JOIN item_tags t ON t.item_id=i.id WHERE t.tagkey=? ORDER BY i.path
            """, TextKey.Fold(tag.Trim())))
        {
            var path = row.Text("path");
            var folder = row.Flag("folder");
            if (_isRecycled(path))
                continue;
            var missing = false;
            if (!Files.Exists(path))
            {
                var identity = new FileIdentity(row.Long("volume"), row.Long("id_low"), unchecked((ulong)row.Long("id_high")), row.Long("birth"));
                if (identity.Locate(path, folder) is { } found)
                {
                    MovePath(db, row.Long("id"), found);
                    path = found;
                    changed = true;
                }
                else
                {
                    missing = true;
                }
            }
            items.Add(new TaggedItem(path, folder, missing, TagsOf(db, row.Long("id"))));
        }
        if (changed)
            db.Commit();
        return items;
    }

    /// <summary>带这个标签、现在找得到的项目路径。全局搜索的 #标签 筛选用它。</summary>
    public List<string> PathsWithTag(string tag) => [.. Items(tag).Where(item => !item.Missing).Select(item => item.Path)];

    // ── 写 ───────────────────────────────────────────────────

    /// <summary>给一批项目加上 add 里的标签、去掉 remove 里的标签。项目必须存在；没有标签了的项目不再记录。</summary>
    public void Change(IEnumerable<string> paths, IEnumerable<string> add, IEnumerable<string> remove)
    {
        var adding = Catalog.NormalizedTags(add);
        var removing = Catalog.NormalizedTags(remove).Keys.ToHashSet();
        using var db = Open();
        foreach (var raw in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = System.IO.Path.GetFullPath(raw).TrimEnd('\\');
            if (!Files.Exists(path))
                throw new GuixuException($"文件或文件夹不存在：{path}");
            if (_isRecycled(path))
                throw new GuixuException("回收区里的项目不能加标签。");
            var id = db.First("SELECT id FROM items WHERE pathkey=?", Key(path))?.Long("id") ?? Insert(db, path);
            Describe(db, id, path);
            foreach (var key in removing)
                db.Run("DELETE FROM item_tags WHERE item_id=? AND tagkey=?", id, key);
            foreach (var (key, tag) in adding)
                db.Run("INSERT OR IGNORE INTO item_tags VALUES(?,?,?)", id, key, tag);
            if (Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM item_tags WHERE item_id=?", id)) > PerItemLimit)
                throw new GuixuException($"每个项目最多 {PerItemLimit} 个标签。");
            Prune(db, id);
        }
        db.Commit();
    }

    /// <summary>在所有项目上把一个标签改名；新名字已存在时两者合并。</summary>
    public void RenameTag(string from, string to)
    {
        var target = Catalog.NormalizedTags([to]);
        if (target.Count != 1)
            throw new GuixuException("请输入新的标签名。");
        var (newKey, newTag) = target.First();
        var oldKey = TextKey.Fold(from.Trim());
        using var db = Open();
        db.Run("INSERT OR IGNORE INTO item_tags SELECT item_id, ?, ? FROM item_tags WHERE tagkey=?", newKey, newTag, oldKey);
        if (newKey != oldKey)
            db.Run("DELETE FROM item_tags WHERE tagkey=?", oldKey);
        else
            db.Run("UPDATE item_tags SET tag=? WHERE tagkey=?", newTag, newKey);
        db.Commit();
    }

    /// <summary>从所有项目上去掉一个标签。</summary>
    public void DeleteTag(string tag)
    {
        using var db = Open();
        db.Run("DELETE FROM item_tags WHERE tagkey=?", TextKey.Fold(tag.Trim()));
        db.Run("DELETE FROM items WHERE id NOT IN (SELECT item_id FROM item_tags)");
        db.Commit();
    }

    /// <summary>
    /// 归序自己移动了项目（移动、改名、删除到回收区、恢复、撤销）：把记录的路径跟过去。
    /// 文件夹里面的项目一起改前缀。跨盘移动后身份变了，这里顺带记下新身份。
    /// </summary>
    public void Follow(IEnumerable<(string From, string To)> moves)
    {
        using var db = Open();
        var touched = false;
        foreach (var (from, to) in moves)
        {
            if (from.Length == 0 || to.Length == 0 || Paths.Same(from, to) && from == to)
                continue;
            var fromKey = Key(from);
            foreach (var row in db.Rows("SELECT id, path, pathkey FROM items WHERE pathkey=? OR pathkey LIKE ? ESCAPE '|'",
                fromKey, Like(fromKey) + "\\%"))
            {
                var rest = row.Text("path")[from.TrimEnd('\\').Length..];
                var moved = to.TrimEnd('\\') + rest;
                // 目标路径上已有别的记录（极少见）：保留后来的那条。
                db.Run("DELETE FROM items WHERE pathkey=? AND id<>?", Key(moved), row.Long("id"));
                MovePath(db, row.Long("id"), moved);
                if (rest.Length == 0)
                    Describe(db, row.Long("id"), moved);
                touched = true;
            }
        }
        if (touched)
            db.Commit();
    }

    /// <summary>彻底删除或转入系统回收站后去掉记录（文件夹连同里面的记录一起去掉）。</summary>
    public void Forget(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        var key = Key(path);
        using var db = Open();
        var ids = db.Rows("SELECT id FROM items WHERE pathkey=? OR pathkey LIKE ? ESCAPE '|'", key, Like(key) + "\\%")
            .Select(row => row.Long("id")).ToList();
        if (ids.Count == 0)
            return;
        foreach (var id in ids)
        {
            db.Run("DELETE FROM item_tags WHERE item_id=?", id);
            db.Run("DELETE FROM items WHERE id=?", id);
        }
        db.Commit();
    }

    /// <summary>把 1.4.0 托管库索引里的标签并进来，只做一次。找不到文件的跳过。返回并入的项目数。</summary>
    public int ImportCatalog(Catalog catalog)
    {
        using (var check = Open())
        {
            if (check.First("SELECT value FROM meta WHERE key='catalog_imported'") is not null)
                return 0;
        }
        var byPath = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in catalog.Tags())
        {
            foreach (var path in catalog.PathsWithTag(tag))
            {
                if (!byPath.TryGetValue(path, out var tags))
                    byPath[path] = tags = [];
                tags.Add(tag);
            }
        }
        var imported = 0;
        foreach (var (path, tags) in byPath)
        {
            try
            {
                if (!Files.Exists(path))
                    continue;
                Change([path], tags.Take(PerItemLimit), []);
                imported++;
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
            }
        }
        using var db = Open();
        db.Run("INSERT OR REPLACE INTO meta VALUES('catalog_imported', ?)", DateTime.Now.ToString("s"));
        db.Commit();
        return imported;
    }

    // ── 小工具 ───────────────────────────────────────────────

    private static string Like(string text) => text.Replace("|", "||").Replace("%", "|%").Replace("_", "|_");

    private static List<string> TagsOf(Db db, long id) =>
        [.. db.Rows("SELECT tag FROM item_tags WHERE item_id=? ORDER BY rowid", id).Select(row => row.Text("tag"))];

    private static long Insert(Db db, string path)
    {
        db.Run("INSERT INTO items(path, pathkey, parentkey) VALUES(?,?,?)", path, Key(path), ParentKey(path));
        return Convert.ToInt64(db.Scalar("SELECT last_insert_rowid()"));
    }

    private static void MovePath(Db db, long id, string path) =>
        db.Run("UPDATE items SET path=?, pathkey=?, parentkey=? WHERE id=?", path, Key(path), ParentKey(path), id);

    private static void Describe(Db db, long id, string path)
    {
        var identity = FileIdentity.Of(path);
        db.Run("UPDATE items SET folder=?, volume=?, id_low=?, id_high=?, birth=? WHERE id=?",
            Directory.Exists(path) ? 1 : 0, identity.Volume, identity.IdLow, unchecked((long)identity.IdHigh), identity.Birth, id);
    }

    private static void Prune(Db db, long id) =>
        db.Run("DELETE FROM items WHERE id=? AND NOT EXISTS (SELECT 1 FROM item_tags WHERE item_id=?)", id, id);
}
