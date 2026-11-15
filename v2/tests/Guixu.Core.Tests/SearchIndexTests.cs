using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>全局搜索索引：扫描范围、全拼、筛选写法、排序、增量更新和变更通知。</summary>
public sealed class SearchIndexTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 13, 10, 0, 0);

    private readonly TempDir _temp = new();
    private readonly string _root;
    private readonly SearchIndex _index;

    public SearchIndexTests()
    {
        _root = _temp.Dir("用户文件");
        _index = new SearchIndex(_temp.At("data", "search.sqlite3"));
        _index.AddRoot(_root);
    }

    public void Dispose() => _temp.Dispose();

    private string PutAt(string name, string content = "x", DateTime? modified = null)
    {
        var path = Put(_root, name, content);
        File.SetLastWriteTime(path, modified ?? Now.AddDays(-400));
        return path;
    }

    private List<string> Names(string query, int limit = 50) => [.. _index.Search(query, limit, Now).Hits.Select(hit => hit.Name)];

    private static void Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "等待超时：" + what);
            Thread.Sleep(50);
        }
    }

    [Fact]
    public void Query_parser_separates_terms_and_filters()
    {
        var query = SearchQuery.Parse("发票 .PDF .xlsx >100MB <=2gb 上月 #报销 REPORT", Now);
        Assert.Equal(["发票", "report"], query.Terms);
        Assert.Equal(["pdf", "xlsx"], query.Extensions.Order());
        Assert.Equal(100L * 1024 * 1024 + 1, query.MinSize);
        Assert.Equal(2L * 1024 * 1024 * 1024, query.MaxSize);
        Assert.Equal(SearchQuery.ToNs(new DateTime(2026, 10, 1)), query.Since);
        Assert.Equal(SearchQuery.ToNs(new DateTime(2026, 11, 1)), query.Until);
        Assert.Equal("报销", query.Tag);
        // 2026-11-13 是星期五：本周从 11-09（星期一）开始。
        Assert.Equal(SearchQuery.ToNs(new DateTime(2026, 11, 9)), SearchQuery.Parse("本周", Now).Since);
        // 不符合筛选写法的照常当作词。
        Assert.Equal([">abc", ".", "#"], SearchQuery.Parse(">abc . #", Now).Terms);
    }

    [Fact]
    public void Pinyin_helpers()
    {
        Assert.Equal("hetong2026pdf", TextKey.FullPinyin(TextKey.Fold("合同2026.PDF")));
        Assert.Equal(["ht"], TextKey.PinyinInitialSequences("hetong"));
        Assert.Equal(["ht"], TextKey.PinyinInitialSequences("het"));
        Assert.Contains("fp", TextKey.PinyinInitialSequences("fapiao"));
        Assert.Contains("xa", TextKey.PinyinInitialSequences("xian"));
        Assert.Contains("x", TextKey.PinyinInitialSequences("xian"));
        Assert.Empty(TextKey.PinyinInitialSequences("ht"));
        Assert.Empty(TextKey.PinyinInitialSequences("img"));
    }

    [Fact]
    public void Scan_covers_files_and_folders_and_skips_hidden_and_temporary()
    {
        PutAt("工作资料/合同/采购合同.pdf");
        PutAt("工作资料/.git/config");
        PutAt("下载/setup.exe.crdownload");
        PutAt("下载/$缓存/x.txt");
        var hidden = PutAt("下载/隐藏.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        Assert.Equal(4, _index.Scan());
        Assert.Equal(4, _index.Count);
        Assert.Equal(["合同", "采购合同.pdf"], Names("合同"));
        Assert.Equal(["工作资料"], Names("工作"));
        Assert.Empty(Names("config"));
        Assert.Empty(Names("setup"));
        Assert.Empty(Names("隐藏"));
        var hit = _index.Search("采购", 10, Now).Hits.Single();
        Assert.Equal(Path.Combine(_root, "工作资料", "合同", "采购合同.pdf"), hit.Path);
        Assert.False(hit.IsFolder);
        Assert.Equal(1, hit.Size);
    }

    [Fact]
    public void Full_pinyin_initials_and_mixed_terms()
    {
        PutAt("采购合同2026.pdf");
        PutAt("会议纪要.docx");
        PutAt("hetong-notes.txt");
        _index.Scan();
        Assert.Equal(["hetong-notes.txt", "采购合同2026.pdf"], Names("hetong"));
        Assert.Equal(["采购合同2026.pdf"], Names("caigouhetong"));
        Assert.Equal(["采购合同2026.pdf"], Names("caigouhet"));
        Assert.Equal(["采购合同2026.pdf"], Names("cght"));
        Assert.Equal(["会议纪要.docx"], Names("huiyi docx"));
        Assert.Equal(["采购合同2026.pdf"], Names("hetong 2026"));
        Assert.Empty(Names("hetang"));
    }

    [Fact]
    public void Filters_by_extension_size_and_time()
    {
        PutAt("发票一.pdf", new string('a', 3000), Now.AddHours(-2));
        PutAt("发票二.pdf", "small", Now.AddDays(-3));
        PutAt("发票三.xlsx", new string('a', 3000), new DateTime(2026, 10, 20));
        PutAt("发票四.pdf", "old", new DateTime(2025, 6, 1));
        PutAt("发票/readme.txt");
        // 文件夹的修改时间是创建它的那一刻，拨回去，免得它落进按时间的筛选。
        Directory.SetLastWriteTime(Path.Combine(_root, "发票"), Now.AddDays(-400));
        _index.Scan();
        Assert.Equal(5, _index.Search("发票", 50, Now).Total);
        Assert.Equal(["发票一.pdf", "发票二.pdf", "发票四.pdf"], Names("发票 .pdf").Order(StringComparer.Ordinal));
        Assert.Equal(["发票一.pdf", "发票三.xlsx"], Names("发票 >1kb").Order(StringComparer.Ordinal));
        Assert.Equal(["发票一.pdf"], Names("发票 今天"));
        Assert.Equal(["发票一.pdf", "发票二.pdf"], Names("fp 本周").Order(StringComparer.Ordinal));
        Assert.Equal(["发票三.xlsx"], Names("上月"));
        Assert.Equal(["发票四.pdf"], Names("去年 .pdf"));
        // 只有筛选没有词：按修改时间从新到旧。
        Assert.Equal(["发票一.pdf", "发票二.pdf", "发票四.pdf"], Names(".pdf"));
        Assert.Equal(["发票一.pdf"], Names(".pdf", limit: 1));
        var tagged = _index.Search("发票 #报销", 50, Now);
        Assert.Equal(5, tagged.Total);
        Assert.Contains("标签", tagged.Note);
    }

    [Fact]
    public void Ranking_prefers_exact_then_prefix_then_folders_and_recent()
    {
        PutAt("年度报告汇总.docx");
        PutAt("报告.docx");
        PutAt("2025 报告.docx");
        PutAt("报告模板.docx");
        PutAt("报告/说明.txt");
        PutAt("旧报告.docx");
        PutAt("新报告.docx", modified: Now.AddDays(-1));
        _index.Scan();
        var names = Names("报告");
        Assert.Equal(7, names.Count);
        Assert.Equal(["报告", "报告.docx"], names.Take(2));
        Assert.Equal("报告模板.docx", names[2]);
        Assert.Equal("2025 报告.docx", names[3]);
        Assert.True(names.IndexOf("新报告.docx") < names.IndexOf("旧报告.docx"));
        Assert.Equal("年度报告汇总.docx", names[^1]);
        // 名称里直接出现的排在只靠拼音命中的前面。
        PutAt("bg.txt");
        _index.Scan();
        Assert.Equal("bg.txt", Names("bg")[0]);
    }

    [Fact]
    public void Tag_filter_uses_labels_from_the_library_catalog()
    {
        var contract = PutAt("工作/采购合同.pdf");
        PutAt("工作/租赁合同.pdf");
        var notes = PutAt("工作/会议纪要.docx");
        _index.Scan();
        var catalog = new Catalog(_temp.At("data", "catalog.sqlite3"));
        catalog.SyncLibraries([new Profile { Id = "a", Name = "用户文件", Path = _root }]);
        catalog.Scan();
        long Id(string path) => catalog.Query(new CatalogQuery { Text = Path.GetFileName(path) }).Rows.Single().Id;
        catalog.SetLabels([Id(contract), Id(notes)], tags: "重要, Work");
        _index.TagPaths = catalog.PathsWithTag;

        Assert.Equal(["采购合同.pdf"], Names("合同 #重要"));
        Assert.Equal(["会议纪要.docx", "采购合同.pdf"], Names("#work").Order(StringComparer.Ordinal));
        Assert.Equal(["采购合同.pdf"], Names("#重要 .pdf"));
        Assert.Empty(Names("合同 #没有这个标签"));
        Assert.Null(_index.Search("合同 #重要", 10, Now).Note);
        // 标签去掉之后不再命中。
        catalog.SetLabels([Id(contract)], tags: "");
        Assert.Empty(Names("合同 #重要"));
    }

    [Fact]
    public void Recently_used_items_rank_higher_and_survive_restart_and_rescan()
    {
        PutAt("报告模板.docx");
        var used = PutAt("归档/2024 年度报告.docx");
        _index.Scan();
        Assert.Equal("报告模板.docx", Names("报告")[0]);
        _index.MarkUsed(used);
        Assert.Equal("2024 年度报告.docx", Names("报告")[0]);
        // 不在索引里的路径记下来也不出错。
        _index.MarkUsed(_temp.At("别处", "不在索引里.txt"));

        var resumed = new SearchIndex(_index.DatabasePath);
        resumed.Load();
        Assert.Equal("2024 年度报告.docx", resumed.Search("报告", 10, Now).Hits[0].Name);
        resumed.Scan();
        Assert.Equal("2024 年度报告.docx", resumed.Search("报告", 10, Now).Hits[0].Name);
    }

    [Fact]
    public void Index_survives_restart()
    {
        PutAt("资料/年度总结.docx");
        _index.Scan();
        var resumed = new SearchIndex(_index.DatabasePath);
        Assert.Equal(0, resumed.Count);
        resumed.Load();
        Assert.Equal(2, resumed.Count);
        Assert.Equal("年度总结.docx", resumed.Search("ndzj", 10, Now).Hits.Single().Name);
        Assert.Equal([_root], resumed.Roots());
    }

    [Fact]
    public void Applies_create_change_rename_and_delete()
    {
        var kept = PutAt("保留.txt");
        _index.Scan();
        var created = PutAt("新建文档.txt", "12345");
        _index.Apply([new IndexChange(IndexChangeKind.Upsert, created)]);
        Assert.Equal(5, _index.Search("新建", 10, Now).Hits.Single().Size);

        File.WriteAllText(created, "1234567890");
        _index.Apply([new IndexChange(IndexChangeKind.Upsert, created)]);
        Assert.Equal(10, _index.Search("新建", 10, Now).Hits.Single().Size);
        Assert.Equal(2, _index.Count);

        var renamed = Path.Combine(_root, "改名之后.txt");
        File.Move(created, renamed);
        _index.Apply([new IndexChange(IndexChangeKind.Rename, created, renamed)]);
        Assert.Empty(Names("新建"));
        Assert.Equal(renamed, _index.Search("gmzh", 10, Now).Hits.Single().Path);

        File.Delete(renamed);
        _index.Apply([new IndexChange(IndexChangeKind.Delete, renamed)]);
        Assert.Empty(Names("改名"));
        Assert.Equal(["保留.txt"], Names("保留"));

        // 索引范围之外、以及被排除的名称，都不会进索引。
        var outside = Put(_temp.Dir("别处"), "外面.txt");
        var temporary = PutAt("下载中.part");
        _index.Apply([new IndexChange(IndexChangeKind.Upsert, outside), new IndexChange(IndexChangeKind.Upsert, temporary)]);
        Assert.Equal(1, _index.Count);
        // 下载完成：临时文件改名成正式文件后进入索引。
        var finished = Path.Combine(_root, "下载完成.zip");
        File.Move(temporary, finished);
        _index.Apply([new IndexChange(IndexChangeKind.Rename, temporary, finished)]);
        Assert.Equal(["下载完成.zip"], Names("xzwc"));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void Folder_rename_move_in_and_delete_follow_their_contents()
    {
        PutAt("项目甲/设计/方案.pptx");
        PutAt("项目甲/预算.xlsx");
        _index.Scan();
        Assert.Equal(4, _index.Count);

        var oldFolder = Path.Combine(_root, "项目甲");
        var newFolder = Path.Combine(_root, "项目乙");
        Directory.Move(oldFolder, newFolder);
        _index.Apply([new IndexChange(IndexChangeKind.Rename, oldFolder, newFolder)]);
        Assert.Equal(4, _index.Count);
        Assert.Empty(Names("项目甲"));
        Assert.Equal(Path.Combine(newFolder, "设计", "方案.pptx"), _index.Search("方案", 10, Now).Hits.Single().Path);
        Assert.Equal(Path.Combine(newFolder, "预算.xlsx"), _index.Search("预算", 10, Now).Hits.Single().Path);

        // 从索引范围之外整个移进来的文件夹：连同内容一起收录。
        var incoming = _temp.Dir("别处", "归档");
        Put(incoming, "旧合同.pdf");
        Put(incoming, "子目录/旧发票.pdf");
        var moved = Path.Combine(_root, "归档");
        Directory.Move(incoming, moved);
        _index.Apply([new IndexChange(IndexChangeKind.Upsert, moved)]);
        Assert.Equal(8, _index.Count);
        Assert.Equal(Path.Combine(moved, "子目录", "旧发票.pdf"), _index.Search("jfp", 10, Now).Hits.Single().Path);

        Directory.Delete(newFolder, recursive: true);
        _index.Apply([new IndexChange(IndexChangeKind.Delete, newFolder)]);
        Assert.Equal(4, _index.Count);
        Assert.Empty(Names("方案"));
        Assert.Equal(["旧合同.pdf"], Names("合同"));

        // 重新扫描的结果与增量维护出来的一致。
        var incremental = Names("pdf").Order().ToList();
        Assert.Equal(4, _index.Scan());
        Assert.Equal(incremental, Names("pdf").Order());
    }

    [Fact]
    public void Removing_a_root_drops_its_entries_only()
    {
        var second = _temp.Dir("第二个范围");
        Put(second, "另一份合同.pdf");
        PutAt("合同.pdf");
        _index.AddRoot(second);
        _index.Scan();
        Assert.Equal(2, _index.Search("合同", 10, Now).Total);
        _index.RemoveRoot(second);
        Assert.Equal(["合同.pdf"], Names("合同"));
        Assert.Equal([_root], _index.Roots());
        Assert.True(File.Exists(Path.Combine(second, "另一份合同.pdf")));
    }

    [Fact]
    public void Watcher_keeps_index_current_from_real_change_notifications()
    {
        PutAt("原有.txt");
        _index.Scan();
        using var watcher = new IndexWatcher(_index, TimeSpan.FromMilliseconds(100));
        watcher.Start();

        var created = Put(_root, "监听/新下载的发票.pdf", "pdf");
        Eventually(() => Names("xzdfp").Count == 1, "新建的文件进入索引");
        Assert.Equal(["监听"], Names("监听"));

        var renamed = Path.Combine(_root, "监听", "已归档的发票.pdf");
        File.Move(created, renamed);
        Eventually(() => Names("ygd").Count == 1 && Names("新下载").Count == 0, "改名反映到索引");

        File.WriteAllText(renamed, new string('p', 4096));
        Eventually(() => _index.Search("已归档", 10, Now).Hits.Single().Size == 4096, "大小变化反映到索引");

        File.Delete(renamed);
        Eventually(() => Names("已归档").Count == 0, "删除反映到索引");
        Assert.Equal(["原有.txt"], Names("原有"));
        Assert.True(watcher.Applied > 0);
    }
}
