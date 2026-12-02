namespace Guixu.Core;

public static class FileGroups
{
    public static readonly IReadOnlyList<(string Name, string[] Extensions)> Groups =
    [
        ("图片", "jpg jpeg png gif webp bmp svg ico heic tif tiff avif".Split(' ')),
        ("文档", "pdf doc docx txt md rtf odt epub typ tex".Split(' ')),
        ("表格", "xls xlsx csv tsv ods".Split(' ')),
        ("演示文稿", "ppt pptx odp".Split(' ')),
        ("视频", "mp4 mov avi mkv webm wmv m4v".Split(' ')),
        ("音频", "mp3 wav flac aac m4a ogg opus".Split(' ')),
        ("压缩包", "zip rar 7z tar gz bz2 xz".Split(' ')),
        ("代码", "py js ts jsx tsx html css json yaml yml toml ipynb c cpp h java rs go sql".Split(' ')),
        ("安装程序", "exe msi msix appx".Split(' ')),
    ];

    private static readonly Dictionary<string, string> ByExtension =
        Groups.SelectMany(group => group.Extensions.Select(extension => (extension, group.Name)))
            .ToDictionary(pair => pair.extension, pair => pair.Name);

    public static string Of(string extension) =>
        ByExtension.TryGetValue(extension, out var group) ? group : extension.Length > 0 ? "其他文件" : "无扩展名";
}

/// <summary>原位整理的预览：只读磁盘，不做任何改动。</summary>
public static class InPlacePlanner
{
    /// <param name="mode">type 按类型，date 按月份，type_date 先类型后月份。</param>
    /// <param name="extensions">逗号分隔的扩展名筛选，留空表示全部。</param>
    public static OrganizePlan Plan(string folder, string mode = "type", string extensions = "")
    {
        var root = Paths.Resolve(folder, strict: true);
        if (!Directory.Exists(root))
            throw new GuixuException("请选择一个文件夹。");
        var allowed = extensions.Replace('，', ',').Split(',')
            .Select(value => value.Trim().ToLowerInvariant().TrimStart('.'))
            .Where(value => value.Length > 0).ToHashSet();
        var rows = new List<PlanRow>();
        var skipped = new List<SkippedItem>();
        var reserved = new HashSet<string>();
        foreach (var source in Directory.EnumerateFileSystemEntries(root).OrderBy(path => Path.GetFileName(path).ToLowerInvariant(), StringComparer.Ordinal))
        {
            try
            {
                var reason = Files.SkipReason(source, allowed);
                if (reason.Length > 0)
                {
                    skipped.Add(new SkippedItem { Source = source, Reason = reason });
                    continue;
                }
                var name = Path.GetFileName(source);
                var signature = Files.Signature(source);
                var month = File.GetLastWriteTime(source).ToString("yyyy-MM");
                var category = mode == "date" ? month : FileGroups.Of(Files.Extension(name));
                if (mode == "type_date")
                    category = Path.Combine(category, month);
                var target = Files.FreeTarget(Path.Combine(root, category), name, reserved, out _);
                rows.Add(new PlanRow { Source = source, Target = target, Signature = signature, Size = signature[0] });
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                skipped.Add(new SkippedItem { Source = source, Reason = Errors.Text(exception) });
            }
        }
        return new OrganizePlan { Root = root, Rows = rows, SkippedItems = skipped };
    }
}
