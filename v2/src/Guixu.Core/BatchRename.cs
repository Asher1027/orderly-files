using System.Globalization;
using System.Text.RegularExpressions;

namespace Guixu.Core;

public sealed class BatchRenameOptions
{
    public string Find { get; set; } = "";
    public string Replace { get; set; } = "";
    public bool UseRegex { get; set; }
    public bool IgnoreCase { get; set; } = true;

    public bool NumberEnabled { get; set; }
    public string NumberPrefix { get; set; } = "";
    public string NumberSuffix { get; set; } = "";
    public int StartNumber { get; set; } = 1;
    public int Step { get; set; } = 1;
    public int Digits { get; set; } = 2;
    /// <summary>suffix（末尾加序号）、prefix（开头加序号）、replace（整体改为主名+序号）。</summary>
    public string NumberPosition { get; set; } = "suffix";

    public bool DateEnabled { get; set; }
    public string DateFormat { get; set; } = "yyyyMMdd";
    /// <summary>modified（文件修改日期）或 today（当天日期）。</summary>
    public string DateSource { get; set; } = "modified";
    /// <summary>prefix 或 suffix。</summary>
    public string DatePosition { get; set; } = "prefix";

    /// <summary>none、lower、upper、title。</summary>
    public string CaseMode { get; set; } = "none";

    /// <summary>默认只修改主文件名，保留原扩展名。</summary>
    public bool IncludeExtension { get; set; }
}

public sealed record BatchRenameRow(
    string Source,
    string OldName,
    string NewName,
    string Target,
    string Status,
    string Note,
    long[] Signature);

/// <summary>
/// 批量重命名预览规划器：支持查找替换（含正则）、序号、日期与大小写转换，
/// 在执行前检查 Windows 非法字符、保留名与批内/磁盘目标冲突，不改动磁盘。
/// </summary>
public static class BatchRenamePlanner
{
    public static List<BatchRenameRow> Preview(IReadOnlyList<string> rawPaths, BatchRenameOptions options, DateTime? now = null)
    {
        var moment = now ?? DateTime.Now;
        var distinct = rawPaths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Regex? regex = null;
        if (!string.IsNullOrEmpty(options.Find) && options.UseRegex)
        {
            try
            {
                var flags = options.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
                regex = new Regex(options.Find, flags, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                throw new GuixuException("查找正则表达式语法无效：" + ex.Message);
            }
        }

        var sourceSet = distinct.Select(Paths.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plannedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<BatchRenameRow>(distinct.Count);

        var start = options.StartNumber;
        var step = options.Step == 0 ? 1 : options.Step;
        var digits = Math.Clamp(options.Digits, 1, 6);

        for (var i = 0; i < distinct.Count; i++)
        {
            var source = distinct[i];
            var oldName = Path.GetFileName(source);
            var parent = Path.GetDirectoryName(source) ?? "";
            var isDir = Directory.Exists(source);
            if (!isDir && !File.Exists(source))
            {
                rows.Add(new BatchRenameRow(source, oldName, oldName, source, "invalid", "文件或文件夹已不存在", []));
                continue;
            }

            var sig = Files.Signature(source);
            var ext = isDir ? "" : Path.GetExtension(oldName);
            var stem = isDir || options.IncludeExtension ? oldName : Path.GetFileNameWithoutExtension(oldName);
            var keptExt = isDir || options.IncludeExtension ? "" : ext;

            var next = stem;

            // 1. 查找替换
            if (!string.IsNullOrEmpty(options.Find))
            {
                if (regex is not null)
                {
                    try
                    {
                        next = regex.Replace(next, options.Replace ?? "");
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        rows.Add(new BatchRenameRow(source, oldName, oldName, source, "invalid", "正则匹配超时", sig));
                        continue;
                    }
                }
                else
                {
                    next = next.Replace(options.Find, options.Replace ?? "",
                        options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                }
            }

            // 2. 大小写转换
            next = options.CaseMode switch
            {
                "lower" => next.ToLowerInvariant(),
                "upper" => next.ToUpperInvariant(),
                "title" => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(next.ToLowerInvariant()),
                _ => next,
            };

            // 3. 日期
            if (options.DateEnabled)
            {
                var dt = options.DateSource == "today"
                    ? moment
                    : (isDir ? Directory.GetLastWriteTime(source) : File.GetLastWriteTime(source));
                var fmt = string.IsNullOrWhiteSpace(options.DateFormat) ? "yyyyMMdd" : options.DateFormat.Trim();
                string dateText;
                try { dateText = dt.ToString(fmt, CultureInfo.InvariantCulture); }
                catch (FormatException) { dateText = dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture); }
                next = options.DatePosition == "suffix" ? $"{next}_{dateText}" : $"{dateText}_{next}";
            }

            // 4. 序号
            if (options.NumberEnabled)
            {
                var seq = (start + i * step).ToString($"D{digits}", CultureInfo.InvariantCulture);
                var pre = options.NumberPrefix ?? "";
                var suf = options.NumberSuffix ?? "";
                next = options.NumberPosition switch
                {
                    "prefix" => $"{pre}{seq}{suf}{next}",
                    "replace" => $"{pre}{seq}{suf}",
                    _ => $"{next}{pre}{seq}{suf}",
                };
            }

            var newName = next + keptExt;
            if (string.Equals(newName, oldName, StringComparison.Ordinal))
            {
                rows.Add(new BatchRenameRow(source, oldName, newName, source, "unchanged", "名称无变化", sig));
                continue;
            }

            try
            {
                Names.Check(newName);
            }
            catch (GuixuException ex)
            {
                rows.Add(new BatchRenameRow(source, oldName, newName, source, "invalid", ex.Message, sig));
                continue;
            }

            var target = Path.Combine(parent, newName);
            var targetKey = Paths.Key(target);
            if (!plannedTargets.Add(targetKey))
            {
                rows.Add(new BatchRenameRow(source, oldName, newName, target, "conflict", "与本批其他项目重名", sig));
                continue;
            }
            // 目标已存在且不属于本批内部互换来源（也不只是改大小写）
            if (Files.Exists(target) && !Paths.Same(source, target) && !sourceSet.Contains(targetKey))
            {
                rows.Add(new BatchRenameRow(source, oldName, newName, target, "conflict", "同目录已有同名项", sig));
                continue;
            }

            rows.Add(new BatchRenameRow(source, oldName, newName, target, "ready", "将重命名", sig));
        }

        return rows;
    }
}
