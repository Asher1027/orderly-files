using System.Security.AccessControl;
using System.Security.Principal;

namespace Guixu.Core;

public sealed class RecycleEntry
{
    public string Id { get; init; } = "";
    /// <summary>删除前的完整路径。</summary>
    public string OriginalPath { get; init; } = "";
    /// <summary>现在放在回收区里的完整路径。</summary>
    public string StoredPath { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Folder { get; init; }
    /// <summary>字节数；文件夹是里面所有文件的合计。</summary>
    public long Size { get; init; }
    /// <summary>删除时间（Unix 秒）。</summary>
    public double Deleted { get; init; }
    /// <summary>删除它的那条操作记录。</summary>
    public string? TaskId { get; init; }

    public string OriginalFolder => Path.GetDirectoryName(OriginalPath) ?? "";
    public DateTimeOffset DeletedAt => DateTimeOffset.FromUnixTimeMilliseconds((long)(Deleted * 1000));
}

/// <summary>
/// 归序回收区：在归序里删除的文件先放到这里，可以按原位置找回。
/// 每个磁盘根目录下一个隐藏文件夹 <c>.guixu-recycle\&lt;用户 SID&gt;</c>，与被删除的文件在同一个盘上，
/// 移进来只是改名，不占双份空间；每个用户一个文件夹，只有本人、SYSTEM 和管理员能打开。
/// 条目清单保存在数据目录的 recycle.sqlite3 里。
/// </summary>
public sealed class RecycleArea
{
    public const string FolderName = ".guixu-recycle";

    /// <summary>默认保留期：到期后转入 Windows 回收站，不直接抹除。</summary>
    public static readonly TimeSpan DefaultKeep = TimeSpan.FromDays(30);

    private readonly Func<string, string> _locate;

    public string DatabasePath { get; }

    /// <param name="locate">给出某个路径所在磁盘上的回收区文件夹；不给时用磁盘根目录（测试时换成临时目录）。</param>
    public RecycleArea(string databasePath, Func<string, string>? locate = null)
    {
        DatabasePath = databasePath;
        _locate = locate ?? DefaultLocation;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var db = new Db(databasePath);
        db.Run("""
            CREATE TABLE IF NOT EXISTS entries (
                id TEXT PRIMARY KEY, original TEXT NOT NULL, stored TEXT NOT NULL, name TEXT NOT NULL,
                folder INTEGER NOT NULL, size INTEGER NOT NULL, deleted REAL NOT NULL, task TEXT)
            """);
        db.Commit();
    }

    public static string DefaultLocation(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new GuixuException("无法确定这个位置所在的磁盘。");
        using var identity = WindowsIdentity.GetCurrent();
        return Path.Combine(root, FolderName, identity.User?.Value ?? Environment.UserName);
    }

    /// <summary>
    /// 为一个要删除的项目准备存放位置：与它同盘的回收区里一个新的空文件夹。返回该文件夹和条目编号。
    /// 给出 id 时沿用它（撤销“恢复”时放回原来的条目，让那次删除仍然可以撤销）。
    /// </summary>
    public (string Slot, string Id) NewSlot(string path, string? id = null)
    {
        var folder = _locate(path);
        try
        {
            EnsureFolder(folder);
            id ??= Guid.NewGuid().ToString("N");
            var slot = Path.Combine(folder, id);
            Directory.CreateDirectory(slot);
            return (slot, id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new GuixuException($"这个位置不能使用回收区（{Path.GetPathRoot(folder)}）：{Errors.Text(exception).TrimEnd('。')}。可以改用彻底删除。");
        }
    }

    public void Add(RecycleEntry entry)
    {
        using var db = new Db(DatabasePath);
        db.Run("INSERT OR REPLACE INTO entries VALUES(?,?,?,?,?,?,?,?)",
            entry.Id, entry.OriginalPath, entry.StoredPath, entry.Name, entry.Folder ? 1 : 0, entry.Size, entry.Deleted, entry.TaskId);
        db.Commit();
    }

    public RecycleEntry? Get(string id)
    {
        using var db = new Db(DatabasePath);
        return db.Rows("SELECT * FROM entries WHERE id=?", id).Select(Read).FirstOrDefault();
    }

    /// <summary>最近删除的在前；给出 text 时按名称或原位置筛选（不区分大小写）。</summary>
    public List<RecycleEntry> List(string? text = null)
    {
        using var db = new Db(DatabasePath);
        var entries = db.Rows("SELECT * FROM entries ORDER BY deleted DESC").Select(Read);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var key = TextKey.Fold(text.Trim());
            entries = entries.Where(entry => TextKey.Fold(entry.Name).Contains(key) || TextKey.Fold(entry.OriginalPath).Contains(key));
        }
        return [.. entries];
    }

    /// <summary>从清单里去掉一项，并清理它留下的空文件夹。磁盘上的内容由调用方先处理。</summary>
    public void Remove(string id)
    {
        var entry = Get(id);
        using (var db = new Db(DatabasePath))
        {
            db.Run("DELETE FROM entries WHERE id=?", id);
            db.Commit();
        }
        if (entry is null)
            return;
        try
        {
            var slot = Path.GetDirectoryName(entry.StoredPath)!;
            if (Directory.Exists(slot) && !Directory.EnumerateFileSystemEntries(slot).Any())
                Directory.Delete(slot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public long TotalSize
    {
        get
        {
            using var db = new Db(DatabasePath);
            return Convert.ToInt64(db.Scalar("SELECT COALESCE(SUM(size),0) FROM entries"));
        }
    }

    /// <summary>超过保留期的条目。到期后转入系统回收站由后台服务处理，这里只负责找出来。</summary>
    public List<RecycleEntry> Expired(DateTimeOffset now, TimeSpan keep)
    {
        var limit = (now - keep).ToUnixTimeMilliseconds() / 1000.0;
        using var db = new Db(DatabasePath);
        return [.. db.Rows("SELECT * FROM entries WHERE deleted<? ORDER BY deleted", limit).Select(Read)];
    }

    /// <summary>文件或文件夹的大小；文件夹是里面所有文件的合计，读不到的部分不计。</summary>
    public static long SizeOf(string path)
    {
        if (File.Exists(path))
            return new FileInfo(path).Length;
        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
                .Sum(file => file.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static RecycleEntry Read(Row row) => new()
    {
        Id = row.Text("id"), OriginalPath = row.Text("original"), StoredPath = row.Text("stored"), Name = row.Text("name"),
        Folder = row.Flag("folder"), Size = row.Long("size"), Deleted = row.Real("deleted") ?? 0, TaskId = row.TextOrNull("task"),
    };

    /// <summary>
    /// 建立回收区文件夹。外层的 .guixu-recycle 设为隐藏和系统；每个用户的文件夹不继承上级权限，
    /// 只有本人、SYSTEM 和管理员可以访问。磁盘根目录默认允许所有登录用户修改子文件夹，不收紧就会互相看到对方删除的文件。
    /// </summary>
    private static void EnsureFolder(string folder)
    {
        if (Directory.Exists(folder))
            return;
        var outer = Path.GetDirectoryName(folder)!;
        if (!Directory.Exists(outer))
        {
            var created = Directory.CreateDirectory(outer);
            created.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        }
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var who in new IdentityReference[]
        {
            identity.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        new DirectoryInfo(folder).Create(security);
    }
}
