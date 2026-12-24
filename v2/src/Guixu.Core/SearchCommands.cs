namespace Guixu.Core;

public sealed record SearchCommandHit(string Id, string Title, string Subtitle, string GlyphKey);

/// <summary>
/// 全局快速搜索条兼作命令入口：支持中文、关键词、拼音首字母和完整拼音匹配，也支持以 &gt; 开头列出全部命令。
/// </summary>
public static class SearchCommands
{
    private sealed record CommandSpec(string Id, string Title, string Subtitle, string GlyphKey, string[] Keywords);

    private static readonly CommandSpec[] Specs =
    [
        new("organize_downloads", "立即整理下载", "一键按分流规则整理下载文件夹，可撤销", "wand", ["整理下载", "立即整理下载", "一键整理下载", "下载整理"]),
        new("toggle_pause", "暂停自动整理", "暂停后台自动整理 1 小时", "pause", ["暂停自动整理", "暂停监测", "暂停整理", "恢复自动整理"]),
        new("open_recycle", "打开回收区", "查看已删除的文件并按原位置找回", "recycle", ["打开回收区", "回收区", "已删除文件", "找回删除"]),
        new("open_suggestions", "查看待处理建议", "打开建议中心逐条确认或忽略", "automation", ["查看建议", "建议中心", "待处理建议"]),
        new("open_timeline", "打开操作时间线", "查看全部操作记录与单文件撤销", "clock", ["打开时间线", "操作时间线", "时间线", "历史记录"]),
        new("undo_latest", "撤销上一步操作", "撤回最近一次整理或文件操作（Ctrl+Z）", "undo", ["撤销", "撤销上一步", "撤回"]),
        new("toggle_ball", "显示 / 隐藏悬浮球", "切换桌面边缘快捷投放悬浮球", "ball", ["悬浮球", "显示悬浮球", "隐藏悬浮球"]),
        new("open_main", "打开归序工作台", "唤起归序主窗口浏览和管理文件", "folder", ["打开工作台", "归序工作台", "主窗口"]),
        new("open_settings", "打开设置", "管理后台常驻、搜索热键、索引范围与数据迁移", "settings", ["打开设置", "设置", "热键设置", "索引设置"]),
    ];

    public static List<SearchCommandHit> Match(string? rawInput, bool paused = false, int pendingSuggestions = 0, bool ballVisible = false)
    {
        var trimmed = (rawInput ?? "").Trim();
        var commandPrefix = trimmed.StartsWith('>');
        var text = commandPrefix ? trimmed[1..].Trim() : trimmed;

        if (!commandPrefix)
        {
            if (text.Length == 0)
                return [];
            var parsed = SearchQuery.Parse(text);
            if (parsed.HasFilters || parsed.Tag is not null || parsed.Terms.Count == 0)
                return [];
        }

        var terms = TextKey.Fold(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<(int Score, SearchCommandHit Hit)>();

        foreach (var spec in Specs)
        {
            var hit = Resolve(spec, paused, pendingSuggestions, ballVisible);
            if (terms.Length == 0)
            {
                hits.Add((100, hit));
                continue;
            }
            var candidates = spec.Keywords.Append(hit.Title).ToArray();
            var matchedAll = true;
            var bestScore = 0;
            foreach (var term in terms)
            {
                var termScore = ScoreTerm(candidates, term);
                if (termScore <= 0)
                {
                    matchedAll = false;
                    break;
                }
                bestScore += termScore;
            }
            if (matchedAll)
                hits.Add((bestScore, hit));
        }

        return [.. hits.OrderByDescending(x => x.Score).Select(x => x.Hit)];
    }

    private static SearchCommandHit Resolve(CommandSpec spec, bool paused, int pendingSuggestions, bool ballVisible) => spec.Id switch
    {
        "toggle_pause" when paused => new(spec.Id, "恢复自动整理", "当前已暂停，点击立即恢复后台监测", spec.GlyphKey),
        "open_suggestions" when pendingSuggestions > 0 => new(spec.Id, $"查看待处理建议（{pendingSuggestions} 项）", spec.Subtitle, spec.GlyphKey),
        "toggle_ball" => new(spec.Id, ballVisible ? "隐藏悬浮球" : "显示悬浮球", spec.Subtitle, spec.GlyphKey),
        _ => new(spec.Id, spec.Title, spec.Subtitle, spec.GlyphKey),
    };

    private static int ScoreTerm(string[] candidates, string term)
    {
        var best = 0;
        var ascii = TextKey.IsAsciiAlphanumeric(term);
        foreach (var raw in candidates)
        {
            var folded = TextKey.Fold(raw);
            if (folded == term)
                best = Math.Max(best, 100);
            else if (folded.StartsWith(term, StringComparison.Ordinal))
                best = Math.Max(best, 80);
            else if (folded.Contains(term, StringComparison.Ordinal))
                best = Math.Max(best, 60);
            else if (ascii)
            {
                var initials = TextKey.Initials(folded);
                if (initials == term)
                    best = Math.Max(best, 75);
                else if (initials.StartsWith(term, StringComparison.Ordinal))
                    best = Math.Max(best, 55);
                else if (initials.Contains(term, StringComparison.Ordinal))
                    best = Math.Max(best, 40);
                else if (TextKey.FullPinyin(folded).Contains(term, StringComparison.Ordinal))
                    best = Math.Max(best, 50);
            }
        }
        return best;
    }
}
