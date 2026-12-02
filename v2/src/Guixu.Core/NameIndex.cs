using System.Text;

namespace Guixu.Core;

public sealed record NameSearchResult(List<long> Ids, int Total);

/// <summary>
/// 内存文件名表：全局搜索的匹配层。所有名称的比较键以 UTF-8 连续存放、用换行分隔，
/// 另有一份拼音首字母表，以及每个条目的大小、修改时间和是否为文件夹。
/// 搜索就是在整块内存上做向量化的子串查找，因此支持名称任意位置匹配，
/// 也没有“至少 3 个字符”的限制；筛选和排序都在内存里完成，不查数据库。
/// 持久数据在 SQLite 里（<see cref="SearchIndex"/>），这张表在启动时装载、随变更增量维护。
/// </summary>
public sealed class NameIndex
{
    private const byte Separator = (byte)'\n';
    private const long Day = 86_400_000_000_000;

    private readonly Lock _gate = new();
    private byte[] _names;
    private byte[] _initials;
    private int[] _nameStart;
    private int[] _initialStart;
    private long[] _ids;
    private long[] _sizes;
    private long[] _mtimes;
    private bool[] _folders;
    private bool[] _removed;
    private int _namesLength, _initialsLength, _count, _live;

    /// <param name="expectedCount">预计条目数。批量装载前给出，可以避免数组反复扩容留下大量空闲内存。</param>
    /// <param name="expectedNameBytes">预计名称总字节数（UTF-8）；不清楚时留 0，按每条 40 字节估。</param>
    public NameIndex(int expectedCount = 1024, long expectedNameBytes = 0)
    {
        expectedCount = Math.Max(expectedCount, 16);
        if (expectedNameBytes <= 0)
            expectedNameBytes = expectedCount * 40L;
        _names = new byte[Math.Min(Array.MaxLength, expectedNameBytes + expectedCount)];
        _initials = new byte[Math.Min(Array.MaxLength, expectedNameBytes / 2 + expectedCount)];
        _nameStart = new int[expectedCount];
        _initialStart = new int[expectedCount];
        _ids = new long[expectedCount];
        _sizes = new long[expectedCount];
        _mtimes = new long[expectedCount];
        _folders = new bool[expectedCount];
        _removed = new bool[expectedCount];
    }

    /// <summary>未被移除的条目数。</summary>
    public int Count => _live;

    /// <summary>名称表、首字母表和属性实际占用的字节数，不含数组的预留容量。</summary>
    public long UsedBytes => _namesLength + _initialsLength + (long)_count * (sizeof(int) * 2 + sizeof(long) * 3 + sizeof(bool) * 2);

    public void Add(long id, string name, long size = 0, long mtimeNs = 0, bool folder = false)
    {
        var folded = TextKey.Fold(name).Replace('\n', ' ');
        var initials = TextKey.Initials(folded);
        lock (_gate)
        {
            if (_count == _ids.Length)
            {
                var capacity = Math.Max(_count * 2, 16);
                Array.Resize(ref _ids, capacity);
                Array.Resize(ref _sizes, capacity);
                Array.Resize(ref _mtimes, capacity);
                Array.Resize(ref _folders, capacity);
                Array.Resize(ref _removed, capacity);
                Array.Resize(ref _nameStart, capacity);
                Array.Resize(ref _initialStart, capacity);
            }
            _ids[_count] = id;
            _sizes[_count] = size;
            _mtimes[_count] = mtimeNs;
            _folders[_count] = folder;
            _removed[_count] = false;
            _nameStart[_count] = _namesLength;
            _initialStart[_count] = _initialsLength;
            Append(ref _names, ref _namesLength, folded);
            Append(ref _initials, ref _initialsLength, initials);
            _count++;
            _live++;
        }
    }

    /// <summary>移除一个编号的所有条目。空间在下次 <see cref="Compact"/> 时回收。</summary>
    public bool Remove(long id)
    {
        lock (_gate)
        {
            var found = false;
            for (var entry = Find(id, 0); entry >= 0; entry = Find(id, entry + 1))
            {
                if (_removed[entry])
                    continue;
                _removed[entry] = true;
                _live--;
                found = true;
            }
            return found;
        }
    }

    /// <summary>改名：移除旧条目并追加新名称，大小、时间等属性保留。</summary>
    public void Rename(long id, string name)
    {
        long size = 0, mtime = 0;
        var folder = false;
        lock (_gate)
        {
            for (var entry = Find(id, 0); entry >= 0; entry = Find(id, entry + 1))
            {
                if (!_removed[entry])
                    (size, mtime, folder) = (_sizes[entry], _mtimes[entry], _folders[entry]);
            }
        }
        Remove(id);
        Add(id, name, size, mtime, folder);
    }

    /// <summary>文件内容变了：只更新大小和修改时间。</summary>
    public void Touch(long id, long size, long mtimeNs)
    {
        lock (_gate)
        {
            for (var entry = Find(id, 0); entry >= 0; entry = Find(id, entry + 1))
            {
                if (!_removed[entry])
                    (_sizes[entry], _mtimes[entry]) = (size, mtimeNs);
            }
        }
    }

    /// <summary>丢弃已移除的条目并收紧数组。批量装载之后或移除较多时调用。</summary>
    public void Compact()
    {
        lock (_gate)
        {
            var live = Math.Max(_live, 1);
            var names = new byte[Math.Max(_namesLength, 1)];
            var initials = new byte[Math.Max(_initialsLength, 1)];
            var nameStart = new int[live];
            var initialStart = new int[live];
            var ids = new long[live];
            var sizes = new long[live];
            var mtimes = new long[live];
            var folders = new bool[live];
            int namesLength = 0, initialsLength = 0, count = 0;
            for (var entry = 0; entry < _count; entry++)
            {
                if (_removed[entry])
                    continue;
                var name = Entry(_names, _nameStart, _namesLength, entry, withSeparator: true);
                var initial = Entry(_initials, _initialStart, _initialsLength, entry, withSeparator: true);
                (ids[count], sizes[count], mtimes[count], folders[count]) = (_ids[entry], _sizes[entry], _mtimes[entry], _folders[entry]);
                nameStart[count] = namesLength;
                initialStart[count] = initialsLength;
                name.CopyTo(names.AsSpan(namesLength));
                initial.CopyTo(initials.AsSpan(initialsLength));
                namesLength += name.Length;
                initialsLength += initial.Length;
                count++;
            }
            Array.Resize(ref names, Math.Max(namesLength, 1));
            Array.Resize(ref initials, Math.Max(initialsLength, 1));
            (_names, _initials, _nameStart, _initialStart) = (names, initials, nameStart, initialStart);
            (_ids, _sizes, _mtimes, _folders) = (ids, sizes, mtimes, folders);
            (_namesLength, _initialsLength, _count) = (namesLength, initialsLength, count);
            _removed = new bool[live];
        }
    }

    /// <summary>只按词匹配（不解析筛选写法）。</summary>
    public NameSearchResult Search(string query, int limit = 50) => Search(SearchQuery.Plain(query), limit);

    /// <summary>
    /// 多个词须同时满足。每个词匹配名称的任意位置；只含英文字母和数字的词还可以匹配拼音首字母（ht → 合同），
    /// 纯字母的词还可以匹配完整拼音（hetong、het → 合同）。
    /// 返回得分最高的前 <paramref name="limit"/> 个编号和匹配总数。只有筛选没有词时按修改时间从新到旧。
    /// </summary>
    /// <param name="allowed">不为 null 时只在这些编号里找（标签筛选用）。</param>
    /// <param name="recent">最近打开或整理过的编号，命中时加分。</param>
    public NameSearchResult Search(SearchQuery query, int limit = 50, IReadOnlySet<long>? allowed = null, IReadOnlySet<long>? recent = null)
    {
        if (query.Terms.Count == 0 && !query.HasFilters && allowed is null)
            return new NameSearchResult([], 0);
        var terms = query.Terms.Select(text => new Term(text)).ToArray();
        var extensions = query.Extensions.Select(extension => Encoding.UTF8.GetBytes("." + extension)).ToArray();
        lock (_gate)
        {
            IEnumerable<int> candidates;
            if (terms.Length == 0)
            {
                candidates = Enumerable.Range(0, _count);
            }
            else
            {
                var primary = terms.MaxBy(term => term.Bytes.Length)!;
                var hits = Scan(_names, _nameStart, _namesLength, primary.Bytes);
                if (primary.Phonetic)
                    hits = Union(hits, Scan(_initials, _initialStart, _initialsLength, primary.Bytes));
                foreach (var sequence in primary.Sequences)
                    hits = Union(hits, Scan(_initials, _initialStart, _initialsLength, sequence));
                candidates = hits;
            }

            var best = new PriorityQueue<int, (long Score, int Order)>();
            var total = 0;
            foreach (var entry in candidates)
            {
                if (_removed[entry] || !PassesFilters(entry, query, extensions))
                    continue;
                if (allowed is not null && !allowed.Contains(_ids[entry]))
                    continue;
                long score;
                if (terms.Length == 0)
                {
                    score = _mtimes[entry];
                }
                else
                {
                    var name = Entry(_names, _nameStart, _namesLength, entry);
                    var matched = true;
                    foreach (var term in terms)
                    {
                        if (!Matches(entry, name, term))
                        {
                            matched = false;
                            break;
                        }
                    }
                    if (!matched)
                        continue;
                    score = Score(entry, name, terms, query.NowNs);
                    // 最近打开或整理过的：排在“以输入开头”之前，仅次于名称完全相同。
                    if (recent is not null && recent.Contains(_ids[entry]))
                        score += 250;
                }
                total++;
                // 小顶堆只留得分最高的 limit 个；得分相同时先加入的排前面。
                best.Enqueue(entry, (score, -entry));
                if (best.Count > limit)
                    best.Dequeue();
            }
            var ids = new long[best.Count];
            for (var i = ids.Length - 1; i >= 0; i--)
                ids[i] = _ids[best.Dequeue()];
            return new NameSearchResult([.. ids], total);
        }
    }

    private sealed class Term
    {
        public Term(string text)
        {
            Text = text;
            Bytes = Encoding.UTF8.GetBytes(text);
            Phonetic = TextKey.IsAsciiAlphanumeric(text);
            Sequences = [.. TextKey.PinyinInitialSequences(text).Select(Encoding.UTF8.GetBytes)];
        }

        public string Text { get; }
        public byte[] Bytes { get; }
        /// <summary>可以匹配拼音首字母。</summary>
        public bool Phonetic { get; }
        /// <summary>按音节切分后的首字母串；非空表示可以匹配完整拼音。</summary>
        public byte[][] Sequences { get; }
    }

    private bool Matches(int entry, ReadOnlySpan<byte> name, Term term)
    {
        if (name.IndexOf(term.Bytes) >= 0)
            return true;
        if (!term.Phonetic)
            return false;
        var initials = Entry(_initials, _initialStart, _initialsLength, entry);
        if (initials.IndexOf(term.Bytes) >= 0)
            return true;
        foreach (var sequence in term.Sequences)
        {
            // 首字母对得上，再把名称转成完整拼音核对。
            if (initials.IndexOf(sequence) >= 0)
                return TextKey.FullPinyin(Encoding.UTF8.GetString(name)).Contains(term.Text, StringComparison.Ordinal);
        }
        return false;
    }

    private bool PassesFilters(int entry, SearchQuery query, byte[][] extensions)
    {
        if (!query.HasFilters)
            return true;
        if (query.Since is { } since && _mtimes[entry] < since)
            return false;
        if (query.Until is { } until && _mtimes[entry] >= until)
            return false;
        if (query.MinSize is not null || query.MaxSize is not null || extensions.Length > 0)
        {
            // 大小和扩展名只对文件有意义。
            if (_folders[entry])
                return false;
            if (query.MinSize is { } min && _sizes[entry] < min)
                return false;
            if (query.MaxSize is { } max && _sizes[entry] > max)
                return false;
            if (extensions.Length > 0)
            {
                var name = Entry(_names, _nameStart, _namesLength, entry);
                var any = false;
                foreach (var extension in extensions)
                    any |= name.EndsWith(extension);
                if (!any)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 排序依据：名称与输入完全相同最高，其次是以输入开头、在分隔符之后出现；
    /// 文件夹、名称里直接出现（而不是只靠拼音命中）、最近修改过的加分；名称越短越靠前。
    /// </summary>
    private long Score(int entry, ReadOnlySpan<byte> name, Term[] terms, long nowNs)
    {
        long score = 0;
        var first = terms[0].Bytes;
        var index = name.IndexOf(first);
        if (index >= 0)
        {
            score += 60;
            var stem = name;
            if (!_folders[entry] && name.LastIndexOf((byte)'.') is > 0 and var dot)
                stem = name[..dot];
            if (terms.Length == 1 && stem.SequenceEqual(first))
                score += 400;
            else if (index == 0)
                score += 200;
            else if (" _-.()[]"u8.IndexOf(name[index - 1]) >= 0 || (name[index - 1] >= 0x80) != (first[0] >= 0x80))
                // 在分隔符之后，或在中文与英文数字的交界处：算一个词的开头。
                score += 120;
        }
        if (_folders[entry])
            score += 80;
        if (nowNs > 0 && _mtimes[entry] > 0)
        {
            var age = nowNs - _mtimes[entry];
            score += age < 7 * Day ? 50 : age < 30 * Day ? 25 : 0;
        }
        return score - Math.Min(name.Length / 4, 30);
    }

    private int Find(long id, int from)
    {
        if (from >= _count)
            return -1;
        var index = _ids.AsSpan(from, _count - from).IndexOf(id);
        return index < 0 ? -1 : from + index;
    }

    /// <summary>在整块缓冲区里找出包含 needle 的条目下标（升序）。每个条目只记一次。</summary>
    private List<int> Scan(byte[] buffer, int[] starts, int length, byte[] needle)
    {
        var hits = new List<int>();
        var span = buffer.AsSpan(0, length);
        int position = 0, entry = 0;
        while (position < length)
        {
            var index = span[position..].IndexOf(needle);
            if (index < 0)
                break;
            var hit = position + index;
            while (entry + 1 < _count && starts[entry + 1] <= hit)
                entry++;
            hits.Add(entry);
            position = entry + 1 < _count ? starts[entry + 1] : length;
        }
        return hits;
    }

    private ReadOnlySpan<byte> Entry(byte[] buffer, int[] starts, int length, int entry, bool withSeparator = false)
    {
        var end = entry + 1 < _count ? starts[entry + 1] : length;
        return buffer.AsSpan(starts[entry], end - starts[entry] - (withSeparator ? 0 : 1));
    }

    private static List<int> Union(List<int> left, List<int> right)
    {
        if (right.Count == 0)
            return left;
        if (left.Count == 0)
            return right;
        var merged = new List<int>(left.Count + right.Count);
        int i = 0, j = 0;
        while (i < left.Count || j < right.Count)
        {
            if (j >= right.Count || (i < left.Count && left[i] < right[j]))
                merged.Add(left[i++]);
            else if (i >= left.Count || right[j] < left[i])
                merged.Add(right[j++]);
            else
            {
                merged.Add(left[i++]);
                j++;
            }
        }
        return merged;
    }

    private static void Append(ref byte[] buffer, ref int length, string text)
    {
        var needed = length + Encoding.UTF8.GetMaxByteCount(text.Length) + 1;
        if (needed > buffer.Length)
            Array.Resize(ref buffer, (int)Math.Min(Array.MaxLength, Math.Max((long)buffer.Length * 2, needed)));
        length += Encoding.UTF8.GetBytes(text, buffer.AsSpan(length));
        buffer[length++] = Separator;
    }
}
