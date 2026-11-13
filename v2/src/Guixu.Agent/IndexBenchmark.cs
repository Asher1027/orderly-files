using System.Diagnostics;
using Guixu.Core;

/// <summary>
/// 内存文件名表的实测：用固定种子合成 N 个文件名，测装载时间、占用内存和几类查询的耗时。
/// 放在后台服务里，是为了在原生编译后的真实运行方式下测量。
/// </summary>
internal static class IndexBenchmark
{
    private static readonly string[] Chinese =
    [
        "合同", "发票", "报告", "会议纪要", "设计", "方案", "照片", "项目", "课程", "笔记", "预算", "总结", "计划", "截图",
        "简历", "论文", "数据", "备份", "安装包", "说明书", "采购", "报销", "年度", "季度", "终稿", "草稿", "扫描件", "证件",
    ];

    private static readonly string[] English =
    [
        "report", "invoice", "photo", "IMG", "draft", "final", "notes", "setup", "backup", "data", "project", "meeting",
        "design", "scan", "download", "Screenshot", "export", "archive", "readme", "budget",
    ];

    private static readonly string[] Extensions =
    [
        "pdf", "docx", "xlsx", "pptx", "jpg", "png", "txt", "md", "zip", "exe", "mp4", "csv",
    ];

    public static void Run(int count)
    {
        var random = new Random(20261113);
        var now = new DateTime(2026, 11, 13, 10, 0, 0);
        var nowNs = SearchQuery.ToNs(now);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var clock = Stopwatch.StartNew();
        // 真实装载时条目数来自 SQLite 的一次计数，这里同样预先给出。
        var index = new NameIndex(count);
        long characters = 0;
        for (var i = 0; i < count; i++)
        {
            var name = Name(random);
            characters += name.Length;
            index.Add(i, name, random.Next(1, 50_000_000), nowNs - random.NextInt64(0, 3 * 365L * 86_400_000_000_000));
        }
        var loadMs = clock.ElapsedMilliseconds;
        index.Compact();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var managed = GC.GetTotalMemory(forceFullCollection: true) - before;
        using var process = Process.GetCurrentProcess();

        Console.WriteLine($"条目数            {index.Count:N0}（平均名称长度 {(double)characters / count:F1} 个字符）");
        Console.WriteLine($"装载耗时          {loadMs} ms");
        Console.WriteLine($"文件名表占用      {index.UsedBytes / 1048576.0:F1} MB（每 10 万条 {index.UsedBytes / 1048576.0 / count * 100000:F1} MB）");
        Console.WriteLine($"托管堆增量        {managed / 1048576.0:F1} MB");
        Console.WriteLine($"进程工作集        {process.WorkingSet64 / 1048576.0:F1} MB");
        Console.WriteLine();
        Console.WriteLine($"{"查询",-18}{"匹配数",10}{"中位数 ms",12}{"最慢 ms",10}");
        foreach (var query in new[] { "合同", "报", "ht", "hetong", "het", "fapiao .pdf", "img_2024", "发票 pdf", "2025 设计 方案", "cgbx xlsx", "合同 .pdf >10mb 本月", ".pdf 今天", "zzzzqq", "e" })
        {
            var timings = new double[21];
            var total = 0;
            for (var run = 0; run < timings.Length; run++)
            {
                clock.Restart();
                total = index.Search(SearchQuery.Parse(query, now), 50).Total;
                timings[run] = clock.Elapsed.TotalMilliseconds;
            }
            Array.Sort(timings);
            Console.WriteLine($"{query,-20}{total,10:N0}{timings[timings.Length / 2],12:F1}{timings[^1],10:F1}");
        }
    }

    public static void MakeFiles(string directory, int count)
    {
        var random = new Random(20261113);
        for (var i = 0; i < 20; i++)
            Directory.CreateDirectory(Path.Combine(directory, $"子文件夹 {i + 1}"));
        var made = 0;
        while (made < count)
        {
            var path = Path.Combine(directory, Name(random));
            if (File.Exists(path))
                continue;
            File.WriteAllBytes(path, []);
            made++;
        }
    }

    private static string Name(Random random)
    {
        string Pick(string[] words) => words[random.Next(words.Length)];
        var date = $"{random.Next(2015, 2027)}{random.Next(1, 13):00}{random.Next(1, 29):00}";
        var stem = random.Next(6) switch
        {
            0 => $"{Pick(Chinese)}{Pick(Chinese)}_{date}",
            1 => $"{Pick(Chinese)}{random.Next(1, 500)}（{Pick(Chinese)}）",
            2 => $"IMG_{date}_{random.Next(100000, 999999)}",
            3 => $"{Pick(English)}-{Pick(English)}-v{random.Next(1, 20)}",
            4 => $"{date[..4]}年{Pick(Chinese)}{Pick(Chinese)}{Pick(English)}",
            _ => $"{Pick(English)}_{Pick(Chinese)}_{random.Next(1, 100000)}",
        };
        return $"{stem}.{Pick(Extensions)}";
    }
}
