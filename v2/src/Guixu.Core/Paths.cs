using System.Runtime.InteropServices;

namespace Guixu.Core;

public static class Paths
{
    public static bool Same(string left, string right) =>
        string.Equals(Trim(left), Trim(right), StringComparison.OrdinalIgnoreCase);

    public static bool IsRelativeTo(string path, string root)
    {
        path = Trim(path);
        root = Trim(root);
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = root.EndsWith('\\') ? root : root + '\\';
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>不区分大小写的路径键，用于去重和排除清单。</summary>
    public static string Key(string path) => Path.GetFullPath(path).ToLowerInvariant();

    /// <summary>
    /// 解析链接并还原真实大小写。路径不存在时，解析到最深的已存在上级目录，其余部分原样拼接。
    /// </summary>
    public static string Resolve(string path, bool strict = false)
    {
        var current = Trim(Path.GetFullPath(path));
        var tail = new Stack<string>();
        while (true)
        {
            if (Files.Exists(current))
            {
                var resolved = FinalPath(current);
                while (tail.Count > 0)
                    resolved = Path.Combine(resolved, tail.Pop());
                return resolved;
            }
            if (strict)
                throw new FileNotFoundException($"路径不存在 ({current})", current);
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
                return Trim(Path.GetFullPath(path));
            tail.Push(Path.GetFileName(current));
            current = parent;
        }
    }

    /// <summary>
    /// 操作前的路径检查：根目录不能是链接或已变化，目标必须在根目录内，途经的目录不能是链接。
    /// </summary>
    public static void Validate(string root, string path)
    {
        if (!Same(Resolve(root), root) || Files.IsLink(root))
            throw new GuixuException("文件夹路径已变化或包含链接。");
        if (!IsRelativeTo(Resolve(path), root))
            throw new GuixuException("目标路径超出选定文件夹。");
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (Same(parent, root))
                break;
            if (Files.IsLink(parent))
                throw new GuixuException("分类目录包含链接，已停止该操作。");
        }
    }

    private static string Trim(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        return path.Length > root.Length ? path.TrimEnd('\\', '/') : path;
    }

    private static unsafe string FinalPath(string path)
    {
        using var handle = Native.CreateFile(Native.LongPath(path), 0, Native.ShareAll, 0,
            Native.OpenExisting, Native.BackupSemantics, 0);
        if (handle.IsInvalid)
            throw Native.Error(Marshal.GetLastPInvokeError(), path);
        var buffer = new char[1024];
        while (true)
        {
            uint length;
            fixed (char* pointer = buffer)
                length = Native.GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            if (length == 0)
                throw Native.Error(Marshal.GetLastPInvokeError(), path);
            if (length >= buffer.Length)
            {
                buffer = new char[length + 1];
                continue;
            }
            var result = new string(buffer, 0, (int)length);
            if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                return @"\\" + result[8..];
            return result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result[4..] : result;
        }
    }
}
