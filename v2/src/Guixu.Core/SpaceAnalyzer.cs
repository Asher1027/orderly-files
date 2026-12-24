namespace Guixu.Core;

public sealed record SpaceBucket(string Name, string Path, long Bytes, int FileCount, double Ratio);

public sealed record CleanupCandidate(string Path, string Name, string Folder, long Size, DateTime Modified, string Category, string Reason);

public sealed record SpaceAnalysisResult(
    string Root,
    long TotalBytes,
    int FileCount,
    int FolderCount,
    List<SpaceBucket> TopFolders,
    List<SpaceBucket> Categories,
    List<CleanupCandidate> LargeFiles,
    List<CleanupCandidate> StaleDownloads,
    List<CleanupCandidate> OldInstallers);

/// <summary>
/// 空间分析与清理建议引擎：统计文件夹占用排行、八大文件类别占比，
/// 并识别大文件（默认 >= 50 MB）、超过 90 天未动的下载文件与旧安装包。全部只读扫描，清理均走回收区。
/// </summary>
public static class SpaceAnalyzer
{
    public const long DefaultLargeThreshold = 50L * 1024 * 1024;
    private static readonly HashSet<string> InstallerExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "msi", "msix", "msixbundle", "iso", "cab",
    };

    public static SpaceAnalysisResult Analyze(
        string rootFolder,
        string? downloadsFolder = null,
        long largeThresholdBytes = DefaultLargeThreshold,
        int staleDownloadDays = 90,
        int oldInstallerDays = 30,
        DateTime? now = null,
        CancellationToken cancellation = default)
    {
        var root = Paths.Resolve(rootFolder, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("要分析的文件夹不存在。");

        var moment = now ?? DateTime.Now;
        var resolvedDownloads = !string.IsNullOrWhiteSpace(downloadsFolder) && Directory.Exists(downloadsFolder)
            ? Paths.Resolve(downloadsFolder) : null;

        long totalBytes = 0;
        int totalFiles = 0, totalFolders = 0;

        var childBuckets = new Dictionary<string, (string Path, long Bytes, int Files)>(StringComparer.OrdinalIgnoreCase);
        var categoryTotals = new Dictionary<string, (long Bytes, int Files)>(StringComparer.OrdinalIgnoreCase);
        var largeFiles = new List<CleanupCandidate>();
        var staleDownloads = new List<CleanupCandidate>();
        var oldInstallers = new List<CleanupCandidate>();

        void RecordFile(FileInfo file, string topBucketName, string topBucketPath)
        {
            var len = file.Length;
            totalBytes += len;
            totalFiles++;

            if (childBuckets.TryGetValue(topBucketName, out var existing))
                childBuckets[topBucketName] = (existing.Path, existing.Bytes + len, existing.Files + 1);
            else
                childBuckets[topBucketName] = (topBucketPath, len, 1);

            var ext = Files.Extension(file.Name);
            var cat = FileGroups.Of(ext);
            if (categoryTotals.TryGetValue(cat, out var curCat))
                categoryTotals[cat] = (curCat.Bytes + len, curCat.Files + 1);
            else
                categoryTotals[cat] = (len, 1);

            var ageDays = Math.Max(0, (int)(moment - file.LastWriteTime).TotalDays);
            var folder = Path.GetDirectoryName(file.FullName) ?? root;

            if (len >= largeThresholdBytes)
                largeFiles.Add(new CleanupCandidate(file.FullName, file.Name, folder, len, file.LastWriteTime, "large", $"体积较大（{ageDays} 天前修改）"));

            if (InstallerExts.Contains(ext) && ageDays >= oldInstallerDays)
                oldInstallers.Add(new CleanupCandidate(file.FullName, file.Name, folder, len, file.LastWriteTime, "installer", $"安装包已存放 {ageDays} 天"));

            if (resolvedDownloads is not null && Paths.IsRelativeTo(file.FullName, resolvedDownloads) && ageDays >= staleDownloadDays)
                staleDownloads.Add(new CleanupCandidate(file.FullName, file.Name, folder, len, file.LastWriteTime, "stale_download", $"下载已超过 {ageDays} 天未变动"));
        }

        void Walk(string dir, string bucketName, string bucketPath)
        {
            if (cancellation.IsCancellationRequested)
                return;
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

            foreach (var entry in entries)
            {
                if (cancellation.IsCancellationRequested)
                    return;
                if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                    continue;
                if (entry.Name.Equals(RecycleArea.FolderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    totalFolders++;
                    var nextBucketName = Paths.Same(dir, root) ? entry.Name : bucketName;
                    var nextBucketPath = Paths.Same(dir, root) ? entry.FullName : bucketPath;
                    Walk(entry.FullName, nextBucketName, nextBucketPath);
                }
                else if (entry is FileInfo fi)
                {
                    RecordFile(fi, bucketName, bucketPath);
                }
            }
        }

        Walk(root, "当前目录文件", root);

        // 如果用户分析的不是下载目录本身，也顺带检查下载目录里的 90 天未动下载和旧安装包供清理建议参考
        if (resolvedDownloads is not null && !Paths.IsRelativeTo(resolvedDownloads, root) && !Paths.Same(resolvedDownloads, root))
        {
            try
            {
                foreach (var fi in new DirectoryInfo(resolvedDownloads).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                        continue;
                    var ageDays = Math.Max(0, (int)(moment - fi.LastWriteTime).TotalDays);
                    var ext = Files.Extension(fi.Name);
                    if (ageDays >= staleDownloadDays)
                        staleDownloads.Add(new CleanupCandidate(fi.FullName, fi.Name, resolvedDownloads, fi.Length, fi.LastWriteTime, "stale_download", $"下载已超过 {ageDays} 天未变动"));
                    if (InstallerExts.Contains(ext) && ageDays >= oldInstallerDays)
                        oldInstallers.Add(new CleanupCandidate(fi.FullName, fi.Name, resolvedDownloads, fi.Length, fi.LastWriteTime, "installer", $"下载目录旧安装包（{ageDays} 天）"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var denom = Math.Max(1.0, totalBytes);
        var topFolders = childBuckets
            .Select(kv => new SpaceBucket(kv.Key, kv.Value.Path, kv.Value.Bytes, kv.Value.Files, kv.Value.Bytes / denom))
            .OrderByDescending(b => b.Bytes)
            .Take(12)
            .ToList();

        var categories = categoryTotals
            .Select(kv => new SpaceBucket(kv.Key, "", kv.Value.Bytes, kv.Value.Files, kv.Value.Bytes / denom))
            .OrderByDescending(b => b.Bytes)
            .ToList();

        return new SpaceAnalysisResult(
            root,
            totalBytes,
            totalFiles,
            totalFolders,
            topFolders,
            categories,
            [.. largeFiles.OrderByDescending(f => f.Size).Take(50)],
            [.. staleDownloads.OrderByDescending(f => f.Size).Take(50)],
            [.. oldInstallers.OrderByDescending(f => f.Size).Take(50)]);
    }
}
