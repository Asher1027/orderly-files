using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>内存文件名表：任意位置匹配、拼音首字母、多词同时满足、增量维护。</summary>
public sealed class NameIndexTests
{
    private static NameIndex Sample()
    {
        var index = new NameIndex();
        string[] names =
        [
            "采购合同2026.pdf", "发票_三月.xlsx", "会议纪要.docx", "IMG_2024_0815.JPG",
            "Straße Plan.txt", "项目方案（终稿）.pptx", "合同模板.docx", "readme.md",
        ];
        for (var i = 0; i < names.Length; i++)
            index.Add(i + 1, names[i]);
        return index;
    }

    [Fact]
    public void Fold_and_initials()
    {
        Assert.Equal("strasse.txt", TextKey.Fold("Straße.TXT"));
        Assert.Equal("ht2026pdf", TextKey.Initials(TextKey.Fold("合同2026.PDF")));
        Assert.Equal("cgfp", TextKey.Initials("采购发票"));
        Assert.Equal("", TextKey.Initials("（）—·"));
    }

    [Fact]
    public void Matches_anywhere_including_two_character_queries()
    {
        var index = Sample();
        Assert.Equal([1, 7], index.Search("合同").Ids.Order());
        Assert.Equal([3], index.Search("纪").Ids);
        Assert.Equal([4], index.Search("0815").Ids);
        Assert.Equal([5], index.Search("STRASSE").Ids);
        Assert.Empty(index.Search("不存在的名字").Ids);
        Assert.Empty(index.Search("   ").Ids);
    }

    [Fact]
    public void Pinyin_initials_match_only_for_plain_letters()
    {
        var index = Sample();
        Assert.Equal([1, 7], index.Search("ht").Ids.Order());
        Assert.Equal([3], index.Search("hyjy").Ids);
        Assert.Equal([6], index.Search("xmfa").Ids);
        Assert.Equal([8], index.Search("readme").Ids);
    }

    [Fact]
    public void All_terms_must_match_and_limit_keeps_total()
    {
        var index = Sample();
        Assert.Equal([1], index.Search("合同 pdf").Ids);
        Assert.Equal([7], index.Search("ht docx").Ids);
        Assert.Empty(index.Search("合同 xlsx").Ids);
        var limited = index.Search("d", limit: 2);
        Assert.Equal(2, limited.Ids.Count);
        Assert.Equal(4, limited.Total);
    }

    [Fact]
    public void Remove_rename_and_compact_keep_results_consistent()
    {
        var index = Sample();
        Assert.True(index.Remove(1));
        Assert.False(index.Remove(1));
        index.Rename(7, "协议模板.docx");
        Assert.Empty(index.Search("合同").Ids);
        Assert.Equal([7], index.Search("xymb").Ids);
        Assert.Equal(7, index.Count);
        var before = index.Search("docx").Ids;
        index.Compact();
        Assert.Equal(7, index.Count);
        Assert.Equal(before.Order(), index.Search("docx").Ids.Order());
        index.Add(99, "新增文件.txt");
        Assert.Equal([99], index.Search("xzwj").Ids);
    }

    [Fact]
    public void Search_agrees_with_a_naive_scan()
    {
        var random = new Random(7);
        string[] words = ["合同", "发票", "报告", "img", "final", "设计", "2025", "备份", "a", "方案"];
        var names = Enumerable.Range(0, 5000)
            .Select(_ => string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => words[random.Next(words.Length)])) + ".txt").ToList();
        var index = new NameIndex();
        for (var i = 0; i < names.Count; i++)
            index.Add(i, names[i]);
        foreach (var query in new[] { "合同", "img", "a", "bg", "2025 设计", "final 发票 fa", "fapiao", "baog", "sheji 2025" })
        {
            var terms = query.Split(' ');
            var expected = Enumerable.Range(0, names.Count).Where(i => terms.All(term =>
                names[i].Contains(term)
                || (TextKey.IsAsciiAlphanumeric(term) && TextKey.Initials(names[i]).Contains(term))
                || (TextKey.PinyinInitialSequences(term).Any(TextKey.Initials(names[i]).Contains) && TextKey.FullPinyin(names[i]).Contains(term)))).Select(i => (long)i).ToList();
            var actual = index.Search(query, limit: int.MaxValue);
            Assert.Equal(expected, actual.Ids.Order());
            Assert.Equal(expected.Count, actual.Total);
        }
    }

    [Fact]
    public void Loads_names_from_catalog()
    {
        using var temp = new TempDir();
        var library = temp.Dir("资料");
        Put(library, "年度总结.docx");
        Put(library, "子目录/采购合同.pdf");
        var catalog = new Catalog(temp.At("data", "catalog.sqlite3"));
        catalog.SyncLibraries([new Profile { Id = "a", Name = "资料", Path = library }]);
        catalog.Scan();
        var index = new NameIndex();
        foreach (var (id, name) in catalog.PresentNames())
            index.Add(id, name);
        var found = Assert.Single(index.Search("cght").Ids);
        Assert.Equal("采购合同.pdf", catalog.Query(new CatalogQuery { Text = "采购" }).Rows.Single(row => row.Id == found).Name);
    }
}
