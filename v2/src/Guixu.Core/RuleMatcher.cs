using System.Globalization;
using System.Text.RegularExpressions;

namespace Guixu.Core;

/// <summary>
/// 统一条件匹配器：供分流规则和托管库组合规则共用。
/// 支持八类条件（分号分隔，同时满足；同一条件内逗号分隔为任一满足）：
///   类型=图片,文档   扩展名=pdf,docx   关键词=合同,发票   月份=2026-11
///   大小=>100MB / &lt;10MB / 1MB..50MB    来源=github.com,mail
///   存放=>30d / &gt;7天                   正则=^IMG_\d+
/// </summary>
public static partial class RuleMatcher
{
    public static readonly IReadOnlyList<string> ConditionKeys =
        ["关键词", "扩展名", "类型", "月份", "大小", "来源", "存放", "正则"];

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthFormat();

    [GeneratedRegex(@"^(?<op>>=|<=|>|<)?\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>b|kb|mb|gb|k|m|g)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeExpr();

    [GeneratedRegex(@"^(?<low>\d+(?:\.\d+)?)\s*(?<u1>b|kb|mb|gb|k|m|g)?\s*\.\.\s*(?<high>\d+(?:\.\d+)?)\s*(?<u2>b|kb|mb|gb|k|m|g)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRangeExpr();

    [GeneratedRegex(@"^(?<op>>=|<=|>|<)?\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>d|day|days|天|h|hour|hours|小时|m|min|分钟)?$", RegexOptions.IgnoreCase)]
    private static partial Regex AgeExpr();

    /// <summary>校验条件表达式语法，不合法时抛出可直接展示给用户的 <see cref="GuixuException"/>。</summary>
    public static List<(string Key, string Value)> Parse(string expression)
    {
        var clauses = new List<(string Key, string Value)>();
        var seen = new HashSet<string>();
        foreach (var raw in expression.Split([';', '；', '\n']))
        {
            var segment = raw.Trim();
            if (segment.Length == 0)
                continue;
            var eq = segment.IndexOf('=');
            if (eq <= 0)
                throw new GuixuException("组合条件格式示例：关键词=合同,协议;扩展名=pdf,docx");
            var key = segment[..eq].Trim();
            var value = segment[(eq + 1)..].Trim();
            if (!ConditionKeys.Contains(key) || value.Length == 0 || !seen.Add(key))
                throw new GuixuException($"不支持或重复的条件“{key}”。可用条件：{string.Join("、", ConditionKeys)}");
            ValidateClause(key, value);
            clauses.Add((key, value));
        }
        if (clauses.Count == 0)
            throw new GuixuException("规则至少需要填写一个条件。");
        return clauses;
    }

    public static bool Matches(string filePath, string expression, DateTimeOffset? now = null)
    {
        var clauses = Parse(expression);
        var name = Path.GetFileName(filePath);
        var lowered = name.ToLowerInvariant();
        var ext = Files.Extension(name);
        var group = FileGroups.Of(ext);
        long? lazySize = null;
        DateTimeOffset? lazyWrite = null;
        string? lazyOrigin = null;
        var originLoaded = false;
        var current = now ?? DateTimeOffset.UtcNow;

        long Size() => lazySize ??= new FileInfo(filePath).Length;
        DateTimeOffset WriteTime() => lazyWrite ??= new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);
        string Origin()
        {
            if (!originLoaded)
            {
                lazyOrigin = ZoneIdentifier.Read(filePath)?.Raw.ToLowerInvariant() ?? "";
                originLoaded = true;
            }
            return lazyOrigin!;
        }

        foreach (var (key, value) in clauses)
        {
            var matched = key switch
            {
                "关键词" => Split(value).Any(lowered.Contains),
                "扩展名" => Split(value).Select(term => term.TrimStart('.')).Contains(ext),
                "类型" => Split(value).Any(term => string.Equals(term, group, StringComparison.OrdinalIgnoreCase)),
                "月份" => Split(value).Contains(File.GetLastWriteTime(filePath).ToString("yyyy-MM")),
                "大小" => MatchSize(Size(), value),
                "来源" => Origin() is { Length: > 0 } src && Split(value).Any(src.Contains),
                "存放" => MatchAge(current - WriteTime(), value),
                "正则" => MatchRegex(name, value),
                _ => false,
            };
            if (!matched)
                return false;
        }
        return true;
    }

    private static List<string> Split(string value) =>
        [.. value.Split([',', '，']).Select(part => part.Trim().ToLowerInvariant()).Where(part => part.Length > 0)];

    private static void ValidateClause(string key, string value)
    {
        switch (key)
        {
            case "关键词" or "扩展名" or "类型" or "来源":
                if (Split(value).Count == 0)
                    throw new GuixuException($"请填写“{key}”的匹配内容。");
                break;
            case "月份":
                var months = Split(value);
                if (months.Count == 0 || months.Any(m => !MonthFormat().IsMatch(m)))
                    throw new GuixuException("月份请填写 YYYY-MM，例如 2026-11。");
                break;
            case "大小":
                _ = MatchSize(0, value);
                break;
            case "存放":
                _ = MatchAge(TimeSpan.Zero, value);
                break;
            case "正则":
                try
                {
                    _ = new Regex(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
                }
                catch (ArgumentException exception)
                {
                    throw new GuixuException($"正则表达式无效：{exception.Message}");
                }
                break;
        }
    }

    public static bool MatchSize(long bytes, string expr)
    {
        var trimmed = expr.Trim();
        if (SizeRangeExpr().Match(trimmed) is { Success: true } range)
        {
            var low = ToBytes(range.Groups["low"].Value, range.Groups["u1"].Value);
            var high = ToBytes(range.Groups["high"].Value, range.Groups["u2"].Value);
            return bytes >= low && bytes <= high;
        }
        var match = SizeExpr().Match(trimmed);
        if (!match.Success)
            throw new GuixuException("大小条件示例：>100MB、<500KB 或 1MB..50MB。");
        var threshold = ToBytes(match.Groups["num"].Value, match.Groups["unit"].Value);
        return match.Groups["op"].Value switch
        {
            ">" => bytes > threshold,
            ">=" => bytes >= threshold,
            "<" => bytes < threshold,
            "<=" => bytes <= threshold,
            _ => bytes >= threshold,
        };
    }

    private static long ToBytes(string number, string unit)
    {
        var value = double.Parse(number, CultureInfo.InvariantCulture);
        var scale = unit.ToLowerInvariant() switch
        {
            "g" or "gb" => 1024.0 * 1024 * 1024,
            "m" or "mb" => 1024.0 * 1024,
            "k" or "kb" => 1024.0,
            _ => 1.0,
        };
        return (long)(value * scale);
    }

    public static bool MatchAge(TimeSpan age, string expr)
    {
        var match = AgeExpr().Match(expr.Trim());
        if (!match.Success)
            throw new GuixuException("存放时长示例：>30天、>7d 或 <24小时。");
        var value = double.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        var threshold = unit switch
        {
            "m" or "min" or "分钟" => TimeSpan.FromMinutes(value),
            "h" or "hour" or "hours" or "小时" => TimeSpan.FromHours(value),
            _ => TimeSpan.FromDays(value),
        };
        return match.Groups["op"].Value switch
        {
            "<" => age < threshold,
            "<=" => age <= threshold,
            ">=" => age >= threshold,
            _ => age > threshold,
        };
    }

    private static bool MatchRegex(string fileName, string pattern)
    {
        try
        {
            return Regex.IsMatch(fileName, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
