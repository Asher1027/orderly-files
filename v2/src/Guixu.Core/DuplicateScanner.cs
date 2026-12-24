using System.Security.Cryptography;

namespace Guixu.Core;

public sealed record DuplicateFileItem(string Path, string Name, string Folder, long Size, DateTime Modified, bool SuggestedKeep);

public sealed record DuplicateGroup(string Hash, long Size, long ReclaimableBytes, List<DuplicateFileItem> Files);

public sealed record DuplicateScanResult(
    int ScannedFiles,
    int GroupCount,
    int DuplicateFileCount,
    long ReclaimableBytes,
    List<DuplicateGroup> Groups);

/// <summary>
/// 重复文件检查器：先按文件大小分组过滤，再做头尾 16 KB 快速指纹预筛，最后全量 SHA-256 精确核对。
/// 只列出结果并标注建议保留的一份，绝不自动删除；用户勾选删除后统一经操作引擎进入回收区。
/// </summary>
public static class DuplicateScanner
{
    private const int PartialBlockBytes = 16 * 1024;

    public static DuplicateScanResult Scan(IEnumerable<string> roots, long minSizeBytes = 1, CancellationToken cancellation = default)
    {
        var validRoots = roots
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Select(r => Paths.Resolve(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bySize = new Dictionary<long, List<FileInfo>>();
        var scanned = 0;

        foreach (var root in validRoots)
        {
            WalkFiles(root, file =>
            {
                scanned++;
                if (file.Length < minSizeBytes)
                    return;
                if (!bySize.TryGetValue(file.Length, out var list))
                {
                    list = [];
                    bySize[file.Length] = list;
                }
                list.Add(file);
            }, cancellation);
        }

        var groups = new List<DuplicateGroup>();
        foreach (var (size, sameSizeFiles) in bySize)
        {
            if (cancellation.IsCancellationRequested)
                break;
            if (sameSizeFiles.Count < 2)
                continue;

            // 先去重相同物理路径
            var unique = sameSizeFiles
                .GroupBy(f => Paths.Key(f.FullName), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            if (unique.Count < 2)
                continue;

            // 大于 32 KB 的文件先用头尾 16 KB 局部摘要快速剔除不同文件
            IEnumerable<List<FileInfo>> candidates;
            if (size > PartialBlockBytes * 2)
            {
                var partial = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                foreach (var f in unique)
                {
                    if (cancellation.IsCancellationRequested)
                        break;
                    var key = TryPartialHash(f.FullName, size);
                    if (key is null)
                        continue;
                    if (!partial.TryGetValue(key, out var bucket))
                    {
                        bucket = [];
                        partial[key] = bucket;
                    }
                    bucket.Add(f);
                }
                candidates = partial.Values.Where(b => b.Count >= 2);
            }
            else
            {
                candidates = [unique];
            }

            foreach (var bucket in candidates)
            {
                var fullHashes = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                foreach (var f in bucket)
                {
                    if (cancellation.IsCancellationRequested)
                        break;
                    var hash = TryFullSha256(f.FullName);
                    if (hash is null)
                        continue;
                    if (!fullHashes.TryGetValue(hash, out var list))
                    {
                        list = [];
                        fullHashes[hash] = list;
                    }
                    list.Add(f);
                }

                foreach (var (hash, matched) in fullHashes)
                {
                    if (matched.Count < 2)
                        continue;
                    // 优先保留最早修改且路径最短的那一份
                    var ordered = matched
                        .OrderBy(f => f.LastWriteTimeUtc)
                        .ThenBy(f => f.FullName.Length)
                        .ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var items = ordered.Select((f, idx) => new DuplicateFileItem(
                        f.FullName,
                        f.Name,
                        Path.GetDirectoryName(f.FullName) ?? "",
                        f.Length,
                        f.LastWriteTime,
                        SuggestedKeep: idx == 0)).ToList();
                    groups.Add(new DuplicateGroup(hash, size, size * (items.Count - 1L), items));
                }
            }
        }

        groups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        var dupFiles = groups.Sum(g => g.Files.Count - 1);
        var reclaimable = groups.Sum(g => g.ReclaimableBytes);
        return new DuplicateScanResult(scanned, groups.Count, dupFiles, reclaimable, groups);
    }

    private static void WalkFiles(string dir, Action<FileInfo> visit, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return;
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(dir).EnumerateFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var entry in entries)
        {
            if (cancellation.IsCancellationRequested)
                return;
            if (entry.Name.StartsWith('.') || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                continue;
            if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                if (entry.Name.Equals(RecycleArea.FolderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                WalkFiles(entry.FullName, visit, cancellation);
            }
            else if (entry is FileInfo fi)
            {
                visit(fi);
            }
        }
    }

    private static string? TryPartialHash(string path, long size)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[PartialBlockBytes * 2];
            var head = stream.ReadAtLeast(buf.AsSpan(0, PartialBlockBytes), PartialBlockBytes, throwOnEndOfStream: false);
            stream.Seek(Math.Max(0, size - PartialBlockBytes), SeekOrigin.Begin);
            var tail = stream.ReadAtLeast(buf.AsSpan(PartialBlockBytes, PartialBlockBytes), PartialBlockBytes, throwOnEndOfStream: false);
            if (head == 0 && tail == 0)
                return null;
            return Convert.ToHexString(SHA256.HashData(buf));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryFullSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
