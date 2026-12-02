using System.Globalization;
using System.Text.RegularExpressions;

namespace Guixu.Core;

/// <summary>
/// 搜索条里的一行输入，拆成“词”和“筛选”。词之间为同时满足；筛选写法：
///   .pdf            扩展名（可写多个，满足其一）
///   >100MB  &lt;=2kb   大小
///   今天 昨天 本周 上周 本月 上月 今年 去年   修改时间
///   #标签名         标签
/// </summary>
public sealed partial class SearchQuery
{
    private static readonly DateTime Epoch = DateTime.UnixEpoch;

    /// <summary>已转成比较键的词。</summary>
    public List<string> Terms { get; } = [];
    public HashSet<string> Extensions { get; } = [];
    public long? MinSize { get; private set; }
    public long? MaxSize { get; private set; }
    /// <summary>修改时间下限（含），Unix 纪元起的纳秒数。</summary>
    public long? Since { get; private set; }
    /// <summary>修改时间上限（不含）。</summary>
    public long? Until { get; private set; }
    public string? Tag { get; private set; }
    /// <summary>“现在”，用于给最近修改的文件加分；0 表示不考虑时间。</summary>
    public long NowNs { get; private set; }

    public bool HasFilters => Extensions.Count > 0 || MinSize is not null || MaxSize is not null || Since is not null || Until is not null;

    [GeneratedRegex(@"^(>=|<=|>|<)(\d+(?:\.\d+)?)(b|kb?|mb?|gb?)?$")]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"^\.[\p{L}\p{N}]{1,16}$")]
    private static partial Regex ExtensionPattern();

    /// <summary>只按词匹配，不解析筛选写法。</summary>
    public static SearchQuery Plain(string text)
    {
        var query = new SearchQuery();
        foreach (var token in TextKey.Fold(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            query.AddTerm(token);
        return query;
    }

    public static SearchQuery Parse(string text, DateTime? now = null)
    {
        var moment = now ?? DateTime.Now;
        var query = new SearchQuery { NowNs = ToNs(moment) };
        foreach (var token in TextKey.Fold(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length > 1 && token[0] == '#')
                query.Tag = token[1..];
            else if (ExtensionPattern().IsMatch(token))
                query.Extensions.Add(token[1..]);
            else if (SizePattern().Match(token) is { Success: true } size)
                query.AddSize(size);
            else if (Period(token, moment) is { } period)
                (query.Since, query.Until) = (ToNs(period.From), ToNs(period.To));
            else
                query.AddTerm(token);
        }
        return query;
    }

    public static long ToNs(DateTime time) => (time.ToUniversalTime() - Epoch).Ticks * 100;

    private void AddTerm(string term)
    {
        if (!Terms.Contains(term))
            Terms.Add(term);
    }

    private void AddSize(Match match)
    {
        var unit = match.Groups[3].Value switch
        {
            "k" or "kb" => 1024L,
            "m" or "mb" => 1024L * 1024,
            "g" or "gb" => 1024L * 1024 * 1024,
            _ => 1L,
        };
        var bytes = (long)(double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * unit);
        switch (match.Groups[1].Value)
        {
            case ">": MinSize = bytes + 1; break;
            case ">=": MinSize = bytes; break;
            case "<": MaxSize = bytes - 1; break;
            default: MaxSize = bytes; break;
        }
    }

    private static (DateTime From, DateTime To)? Period(string token, DateTime now)
    {
        var today = now.Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateTime(today.Year, today.Month, 1);
        var year = new DateTime(today.Year, 1, 1);
        return token switch
        {
            "今天" => (today, today.AddDays(1)),
            "昨天" => (today.AddDays(-1), today),
            "本周" => (monday, monday.AddDays(7)),
            "上周" => (monday.AddDays(-7), monday),
            "本月" => (month, month.AddMonths(1)),
            "上月" => (month.AddMonths(-1), month),
            "今年" => (year, year.AddYears(1)),
            "去年" => (year.AddYears(-1), year),
            _ => null,
        };
    }
}
