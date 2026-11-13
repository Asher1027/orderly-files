using System.Text;

namespace Guixu.Core;

/// <summary>名称的比较键和拼音。</summary>
public static class TextKey
{
    private static readonly string?[] SyllableOf = BuildSyllables();
    private static readonly HashSet<string> Syllables = [.. PinyinTable.Syllables];
    private static readonly HashSet<string> SyllablePrefixes = [.. PinyinTable.Syllables.SelectMany(s => Enumerable.Range(1, s.Length).Select(n => s[..n]))];

    /// <summary>
    /// 不区分大小写的比较键。在小写的基础上展开常见的多字符折叠（ß → ss、连字 ﬁ → fi 等），
    /// 使 “STRASSE” 能找到 “Straße”。
    /// </summary>
    public static string Fold(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.AsSpan().IndexOfAny("ßſςŉﬀﬁﬂﬃﬄﬅﬆ") < 0)
            return lower;
        var builder = new StringBuilder(lower.Length + 4);
        foreach (var c in lower)
        {
            builder.Append(c switch
            {
                'ß' => "ss",
                'ſ' => "s",
                'ς' => "σ",
                'ŉ' => "ʼn",
                'ﬀ' => "ff",
                'ﬁ' => "fi",
                'ﬂ' => "fl",
                'ﬃ' => "ffi",
                'ﬄ' => "ffl",
                'ﬅ' or 'ﬆ' => "st",
                _ => c.ToString(),
            });
        }
        return builder.ToString();
    }

    /// <summary>一个汉字的拼音音节（不带声调，多音字只有一个读音）；不是汉字或没有数据时为 null。</summary>
    public static string? Syllable(char c) =>
        c >= PinyinTable.First && c - PinyinTable.First < PinyinTable.Count ? SyllableOf[c - PinyinTable.First] : null;

    /// <summary>
    /// 拼音首字母串：汉字取首字母，英文字母和数字原样保留，其余字符丢弃。
    /// “合同2026.pdf” → “ht2026pdf”。输入应当已经过 <see cref="Fold"/>。
    /// </summary>
    public static string Initials(ReadOnlySpan<char> folded)
    {
        var builder = new StringBuilder(folded.Length);
        foreach (var c in folded)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                builder.Append(c);
            else if (Syllable(c) is { } syllable)
                builder.Append(syllable[0]);
        }
        return builder.ToString();
    }

    /// <summary>完整拼音串：“合同2026.pdf” → “hetong2026pdf”。</summary>
    public static string FullPinyin(ReadOnlySpan<char> folded)
    {
        var builder = new StringBuilder(folded.Length * 3);
        foreach (var c in folded)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                builder.Append(c);
            else if (Syllable(c) is { } syllable)
                builder.Append(syllable);
        }
        return builder.ToString();
    }

    public static bool IsAsciiAlphanumeric(string text) =>
        text.Length > 0 && text.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');

    public static bool IsAsciiLetters(string text) => text.Length > 0 && text.All(c => c is >= 'a' and <= 'z');

    /// <summary>
    /// 把一串字母按拼音音节切分，返回每种切法对应的首字母串。前面的段必须是完整音节，
    /// 最后一段可以只打了一半（“het” → he + t → “ht”），这样边输入边搜也能命中。
    /// 不能切分时返回空集合；最多返回 16 种切法。
    /// </summary>
    public static List<string> PinyinInitialSequences(string letters)
    {
        var results = new List<string>();
        if (letters.Length is < 2 or > 48 || !IsAsciiLetters(letters))
            return results;
        var initials = new StringBuilder();
        void Walk(int start)
        {
            if (results.Count >= 16)
                return;
            for (var length = Math.Min(6, letters.Length - start); length >= 1; length--)
            {
                var segment = letters.Substring(start, length);
                var last = start + length == letters.Length;
                if (!(last ? SyllablePrefixes.Contains(segment) : Syllables.Contains(segment)))
                    continue;
                initials.Append(segment[0]);
                if (last)
                {
                    // 整串只有一段时，必须是完整音节才算（“he”算，“h”“zh”不算：那是首字母匹配的事）。
                    if (initials.Length > 1 || Syllables.Contains(segment))
                        results.Add(initials.ToString());
                }
                else
                {
                    Walk(start + length);
                }
                initials.Length--;
            }
        }
        Walk(0);
        return [.. results.Distinct()];
    }

    private static string?[] BuildSyllables()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz012345";
        var table = new string?[PinyinTable.Count];
        for (var i = 0; i < table.Length; i++)
        {
            var index = alphabet.IndexOf(PinyinTable.Encoded[i * 2]) * 32 + alphabet.IndexOf(PinyinTable.Encoded[i * 2 + 1]);
            table[i] = index == PinyinTable.None ? null : PinyinTable.Syllables[index];
        }
        return table;
    }
}
