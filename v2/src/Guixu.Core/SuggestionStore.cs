namespace Guixu.Core;

public sealed record SuggestionItem(
    string Id,
    string SourcePath,
    string Origin,
    string? LibraryId,
    string TargetLabel,
    string TargetRoot,
    string TargetPath,
    long Size,
    string Reason,
    double CreatedUnix,
    bool NeedsTarget = false,
    string? Snippet = null);

/// <summary>用户多次做同一归类后浮现的规则生成提示（如“你已经 3 次把含‘发票’的文件归入 工作资料 › 发票”）。</summary>
public sealed record HabitHint(
    string PatternKey,
    string Keyword,
    string LibraryId,
    string LibraryName,
    string Subfolder,
    int Count);

/// <summary>
/// 建议中心数据库（suggestions.sqlite3）。所有“先建议”模式的命中结果都写入这里，重启后不丢失。
/// 被用户点“忽略”的文件按签名记住，原文件没变时不再重复弹出建议。
/// </summary>
public sealed class SuggestionStore
{
    public string DatabasePath { get; }

    public SuggestionStore(string path)
    {
        DatabasePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Db.Connect(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS suggestions (
                id TEXT PRIMARY KEY,
                source TEXT NOT NULL,
                sourcekey TEXT NOT NULL UNIQUE,
                signature TEXT NOT NULL,
                origin TEXT NOT NULL,
                library_id TEXT,
                target_label TEXT NOT NULL,
                target_root TEXT NOT NULL,
                target TEXT NOT NULL,
                size INTEGER NOT NULL DEFAULT 0,
                reason TEXT NOT NULL,
                created REAL NOT NULL,
                status TEXT NOT NULL,
                needs_target INTEGER NOT NULL DEFAULT 0,
                snippet TEXT);
            CREATE INDEX IF NOT EXISTS suggestions_status ON suggestions(status, created DESC);
            CREATE TABLE IF NOT EXISTS habits (
                pattern_key TEXT PRIMARY KEY,
                keyword TEXT NOT NULL,
                library_id TEXT NOT NULL,
                library_name TEXT NOT NULL,
                subfolder TEXT NOT NULL,
                count INTEGER NOT NULL DEFAULT 0,
                dismissed INTEGER NOT NULL DEFAULT 0);
            """;
        command.ExecuteNonQuery();
        EnsureColumns(connection);
    }

    private static void EnsureColumns(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(suggestions)";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                existing.Add(reader.GetString(1));
        }
        if (!existing.Contains("needs_target"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE suggestions ADD COLUMN needs_target INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        if (!existing.Contains("snippet"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE suggestions ADD COLUMN snippet TEXT";
            alter.ExecuteNonQuery();
        }
    }

    private Db Open() => new(DatabasePath);

    private static string Key(string path) => Paths.Key(path).TrimEnd('\\');

    private static string SignatureText(long[] sig) => string.Join(':', sig);

    /// <summary>
    /// 写入或刷新一条待处理建议。如果同一个文件（同一签名）之前已经被用户忽略，则跳过不打扰；
    /// 返回是否新增了待处理项。
    /// </summary>
    public bool UpsertPending(
        string sourcePath,
        string origin,
        string? libraryId,
        string targetLabel,
        string targetRoot,
        string targetPath,
        string reason,
        bool needsTarget = false,
        string? snippet = null)
    {
        if (!File.Exists(sourcePath) || Files.IsLink(sourcePath))
            return false;
        var sig = Files.Signature(sourcePath);
        var sigText = SignatureText(sig);
        var key = Key(sourcePath);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var needsInt = needsTarget ? 1 : 0;
        using var db = Open();
        var existing = db.First("SELECT id, signature, status FROM suggestions WHERE sourcekey=?", key);
        if (existing is not null)
        {
            if (existing.Text("status") == "ignored" && existing.Text("signature") == sigText)
                return false;
            var wasPending = existing.Text("status") == "pending";
            db.Run("""
                UPDATE suggestions SET source=?, signature=?, origin=?, library_id=?, target_label=?, target_root=?, target=?, size=?, reason=?, created=?, status='pending', needs_target=?, snippet=?
                WHERE sourcekey=?
                """, sourcePath, sigText, origin, libraryId, targetLabel, targetRoot, targetPath, sig[0], reason, now, needsInt, snippet, key);
            db.Commit();
            return !wasPending;
        }
        db.Run("INSERT INTO suggestions(id, source, sourcekey, signature, origin, library_id, target_label, target_root, target, size, reason, created, status, needs_target, snippet) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,'pending',?,?)",
            Guid.NewGuid().ToString("N")[..16], sourcePath, key, sigText, origin, libraryId, targetLabel, targetRoot, targetPath, sig[0], reason, now, needsInt, snippet);
        db.Commit();
        return true;
    }

    /// <summary>列出待处理建议（按时间从新到旧）。磁盘上已经不在的源文件顺手清掉。</summary>
    public List<SuggestionItem> ListPending(string? originFilter = null)
    {
        using var db = Open();
        var rows = string.IsNullOrWhiteSpace(originFilter)
            ? db.Rows("SELECT * FROM suggestions WHERE status='pending' ORDER BY created DESC")
            : db.Rows("SELECT * FROM suggestions WHERE status='pending' AND origin=? ORDER BY created DESC", originFilter);
        var items = new List<SuggestionItem>();
        var stale = new List<string>();
        foreach (var row in rows)
        {
            var source = row.Text("source");
            if (!File.Exists(source))
            {
                stale.Add(row.Text("id"));
                continue;
            }
            items.Add(new SuggestionItem(
                row.Text("id"),
                source,
                row.Text("origin"),
                row.TextOrNull("library_id"),
                row.Text("target_label"),
                row.Text("target_root"),
                row.Text("target"),
                row.Long("size"),
                row.Text("reason"),
                row.Real("created") ?? 0,
                row.Flag("needs_target"),
                row.TextOrNull("snippet")));
        }
        if (stale.Count > 0)
        {
            foreach (var id in stale)
                db.Run("DELETE FROM suggestions WHERE id=?", id);
            db.Commit();
        }
        return items;
    }

    public int PendingCount() => ListPending().Count;

    /// <summary>接受一批建议并经统一操作引擎移动文件（可改目标文件夹）。返回操作记录，支持 Ctrl+Z 撤销。</summary>
    public TaskRecord Accept(IEnumerable<string> ids, OperationEngine engine, IReadOnlyList<Profile>? profiles = null, string? customTargetFolder = null)
    {
        var selected = new List<SuggestionItem>();
        using (var db = Open())
        {
            foreach (var id in ids.Distinct())
            {
                var row = db.First("SELECT * FROM suggestions WHERE id=? AND status='pending'", id);
                if (row is null)
                    continue;
                selected.Add(new SuggestionItem(
                    row.Text("id"), row.Text("source"), row.Text("origin"), row.TextOrNull("library_id"),
                    row.Text("target_label"), row.Text("target_root"), row.Text("target"),
                    row.Long("size"), row.Text("reason"), row.Real("created") ?? 0,
                    row.Flag("needs_target"), row.TextOrNull("snippet")));
            }
        }
        if (selected.Count == 0)
            throw new GuixuException("没有可接受的建议，可能文件已被移走。");

        string? overriddenDir = null;
        if (!string.IsNullOrWhiteSpace(customTargetFolder))
        {
            var trimmedDest = customTargetFolder.Trim();
            if (!Path.IsPathFullyQualified(trimmedDest))
                throw new GuixuException("目标文件夹路径必须是完整的绝对路径。");
            overriddenDir = Path.GetFullPath(trimmedDest);
            if (File.Exists(overriddenDir))
                throw new GuixuException("指定的目标路径是一个文件，请选择文件夹。");
            if (Directory.Exists(overriddenDir) && Files.IsLink(overriddenDir))
                throw new GuixuException("不支持把文件移动到目录链接中，请选择真实文件夹。");
            Directory.CreateDirectory(overriddenDir);
        }

        if (overriddenDir is null && selected.Any(i => i.NeedsTarget || string.IsNullOrWhiteSpace(i.TargetPath)))
            throw new GuixuException("存在尚未确定去向的文件，请先点击“指定去向”为其选择目标文件夹。");

        var planRows = new List<PlanRow>();
        var reserved = new HashSet<string>();
        foreach (var item in selected)
        {
            if (!File.Exists(item.SourcePath))
                continue;
            var name = Path.GetFileName(item.SourcePath);
            var sourceDir = Path.GetDirectoryName(Path.GetFullPath(item.SourcePath))!;
            var dir = overriddenDir ?? Path.GetDirectoryName(item.TargetPath)!;
            if (Paths.Same(sourceDir, dir))
                throw new GuixuException($"目标文件夹与“{name}”当前所在目录相同，请选择具体的子目录或其他目标文件夹。");
            var target = Files.FreeTarget(dir, name, reserved, out var renamed);
            var sig = Files.Signature(item.SourcePath);
            planRows.Add(new PlanRow
            {
                Source = item.SourcePath,
                SourceRoot = sourceDir,
                Target = target,
                Signature = sig,
                Size = sig[0],
                Reason = item.Reason,
                Conflict = renamed ? "重名，已编号" : null,
            });
        }
        if (planRows.Count == 0)
            throw new GuixuException("建议对应的源文件已不存在。");

        var record = engine.Organize(new OrganizePlan { Root = "", Rows = planRows }, origin: "建议中心");
        using (var db = Open())
        {
            foreach (var item in selected)
                db.Run("UPDATE suggestions SET status='accepted' WHERE id=?", item.Id);
            db.Commit();
        }
        if (profiles is not null)
        {
            foreach (var done in record.Items.Where(i => i.Status == OpStatus.Done))
                ObserveHabit(done.Source, done.Target, profiles);
        }
        return record;
    }

    /// <summary>忽略一批建议：记下当前文件签名，除非文件内容改过，否则不再提醒。返回被忽略的源路径。</summary>
    public List<string> Ignore(IEnumerable<string> ids)
    {
        var paths = new List<string>();
        using var db = Open();
        foreach (var id in ids.Distinct())
        {
            var row = db.First("SELECT source FROM suggestions WHERE id=?", id);
            if (row is null)
                continue;
            var source = row.Text("source");
            paths.Add(source);
            var sig = File.Exists(source) ? SignatureText(Files.Signature(source)) : "";
            db.Run("UPDATE suggestions SET status='ignored', signature=? WHERE id=?", sig, id);
        }
        db.Commit();
        return paths;
    }

    /// <summary>记录一次归类习惯；同一词根累计 3 次归入同一库的子目录后，可在建议中心一键生成规则。</summary>
    public void ObserveHabit(string sourcePath, string targetPath, IReadOnlyList<Profile> profiles)
    {
        var library = profiles.FirstOrDefault(p => Paths.IsRelativeTo(targetPath, p.Path));
        if (library is null)
            return;
        var relative = Path.GetRelativePath(library.Path, targetPath);
        var subfolder = relative.Split(Path.DirectorySeparatorChar)[0];
        if (string.IsNullOrWhiteSpace(subfolder) || subfolder == relative)
            return;
        var keyword = ExtractKeyword(Path.GetFileNameWithoutExtension(sourcePath));
        if (keyword is null)
            return;
        var key = $"{TextKey.Fold(keyword)}|{library.Id}|{TextKey.Fold(subfolder)}";
        using var db = Open();
        var existing = db.First("SELECT count, dismissed FROM habits WHERE pattern_key=?", key);
        if (existing is null)
            db.Run("INSERT INTO habits VALUES(?,?,?,?,?,1,0)", key, keyword, library.Id, library.Name, subfolder);
        else
            db.Run("UPDATE habits SET count=count+1, library_name=? WHERE pattern_key=?", library.Name, key);
        db.Commit();
    }

    public HabitHint? TopHabit()
    {
        using var db = Open();
        var row = db.First("SELECT * FROM habits WHERE count>=3 AND dismissed=0 ORDER BY count DESC LIMIT 1");
        return row is null
            ? null
            : new HabitHint(row.Text("pattern_key"), row.Text("keyword"), row.Text("library_id"), row.Text("library_name"), row.Text("subfolder"), (int)row.Long("count"));
    }

    public void DismissHabit(string patternKey)
    {
        using var db = Open();
        db.Run("UPDATE habits SET dismissed=1 WHERE pattern_key=?", patternKey);
        db.Commit();
    }

    private static string? ExtractKeyword(string stem)
    {
        // 提取前段有意义的中文或英文词（去掉日期和纯数字后缀）。
        try
        {
            var tokens = System.Text.RegularExpressions.Regex.Split(
                    stem,
                    @"[\s_\-\(\)（）\[\]\d]+",
                    System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromMilliseconds(200))
                .Select(t => t.Trim()).Where(t => t.Length is >= 2 and <= 12).ToList();
            return tokens.FirstOrDefault();
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
