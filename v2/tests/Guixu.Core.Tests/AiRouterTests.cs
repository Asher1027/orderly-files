using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Guixu.Ipc;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>
/// AI 智能分流测试：DPAPI 密钥加密与导出脱敏、文本/Office 只读摘要、思考标签/代码块 JSON 解析、
/// 多监控目录 × 多目标文件夹混合/AI 优先分流、低置信度进建议中心、撤销防重与失败降级。
/// </summary>
public sealed class AiRouterTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public List<string> Bodies { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            var body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? "";
            Bodies.Add(body);
            return responder(request, body);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private static HttpResponseMessage JsonReply(string assistantContent)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = assistantContent } } },
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public void Dpapi_secret_roundtrip_mask_and_config_export_strips_key()
    {
        const string plain = "sk-test-secret-1234567890abcd";
        var cipher = AiSecretStore.Protect(plain);
        Assert.NotEqual(plain, cipher);
        Assert.DoesNotContain("secret", cipher, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(plain, AiSecretStore.Unprotect(cipher));
        Assert.Equal("sk-****abcd", AiSecretStore.Mask(plain));

        // 导出配置时必须剥离加密密钥，绝不写入备份 JSON
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var registry = new Registry(Path.Combine(data, "managed.json"));
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1);
        var settings = auto.SettingsStore.Load();
        settings.Ai.Enabled = true;
        settings.Ai.ApiKeyProtected = cipher;
        settings.Ai.ApiKeyHint = AiSecretStore.Mask(plain);
        auto.SettingsStore.Save(settings);

        var favs = new Favorites(Path.Combine(data, "favorites.json"));
        var smart = new SmartFolderStore(Path.Combine(data, "smart.json"));
        var exportFile = _temp.At("backup.json");
        ConfigPortability.ExportToFile(exportFile, registry, auto, favs, smart);
        var exportedText = File.ReadAllText(exportFile);
        Assert.DoesNotContain(cipher, exportedText, StringComparison.Ordinal);
        Assert.DoesNotContain(plain, exportedText, StringComparison.Ordinal);
    }

    [Fact]
    public void Snippet_extractor_reads_text_and_docx_and_parser_handles_think_tags()
    {
        var dir = _temp.Dir("snippets");
        var md = Put(dir, "实验报告.md", "# 数字信号处理\n\n本次实验实现快速傅里叶变换 FFT。");
        var mdSnippet = AiSnippetExtractor.Read(md);
        Assert.NotNull(mdSnippet);
        Assert.Contains("快速傅里叶变换", mdSnippet);

        var docx = Path.Combine(dir, "方案.docx");
        using (var zip = ZipFile.Open(docx, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>2026年智慧校园项目报价单</w:t></w:r></w:p></w:body></w:document>");
        }
        var docxSnippet = AiSnippetExtractor.Read(docx);
        Assert.NotNull(docxSnippet);
        Assert.Contains("智慧校园项目报价单", docxSnippet);

        // 兼容思考模型 <think>...</think> 和 ```json 代码块
        const string wrapped = """
<think>用户的文件看起来像课程作业，应进入 t-course。</think>
```json
{"decisions":[{"index":0,"target_id":"t-course","confidence":0.93,"reason":"正文为数字信号处理实验报告"}]}
```
""";
        var parsed = AiRouter.ParseDecisions(wrapped);
        var item = Assert.Single(parsed);
        Assert.Equal("t-course", item.TargetId);
        Assert.Equal(0.93, item.Confidence, 2);
    }

    [Fact]
    public void Multi_watch_multi_target_hybrid_ai_routes_high_conf_auto_and_low_conf_suggest_with_undo()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var monDesktop = _temp.Dir("监控_桌面");
        var monWeChat = _temp.Dir("监控_微信");
        var targetPics = _temp.Dir("目标_图片");
        var targetCourse = _temp.Dir("目标_课程作业");
        var targetBills = _temp.Dir("目标_财务票据");

        var now = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        var registry = new Registry(Path.Combine(data, "managed.json"));
        registry.Save(new Profile
        {
            Id = "t-pics", Name = "图片收藏", Path = targetPics, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他",
            Accept = "类型=图片", AiDescription = "各类截图、照片与设计图片", Flat = true,
        });
        registry.Save(new Profile
        {
            Id = "t-course", Name = "课程作业", Path = targetCourse, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他",
            Accept = null, AiDescription = "存放大学课程PPT、实验报告、课后作业", Flat = true,
        });
        registry.Save(new Profile
        {
            Id = "t-bills", Name = "财务票据", Path = targetBills, Standard = Standards.Keyword,
            Rules = [new Rule { Name = "发票", Match = "发票,回单,收据" }], Fallback = "其他",
            Accept = null, AiDescription = "存放报销发票、电子回单、财务收据与合同", Flat = false,
        });

        var callCount = 0;
        var classifiedByAi = new List<string>();
        var aiRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            callCount++;
            // 解析发送给 AI 的 files 列表，按文件名返回不同决策
            using var doc = JsonDocument.Parse(body);
            var userContent = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var payload = JsonDocument.Parse(userContent);
            var decisions = new List<object>();
            foreach (var f in payload.RootElement.GetProperty("files").EnumerateArray())
            {
                var idx = f.GetProperty("index").GetInt32();
                var name = f.GetProperty("name").GetString()!;
                classifiedByAi.Add(name);
                var snippet = f.TryGetProperty("snippet", out var sn) ? sn.GetString() ?? "" : "";
                if (name.Contains("信号处理") || snippet.Contains("傅里叶"))
                    decisions.Add(new { index = idx, target_id = "t-course", confidence = 0.94, reason = "内容为课程实验报告" });
                else if (name.Contains("顺丰回单"))
                    decisions.Add(new { index = idx, target_id = "t-bills", confidence = 0.88, reason = "属于电子财务回单" });
                else if (name.Contains("模糊笔记"))
                    decisions.Add(new { index = idx, target_id = "t-course", confidence = 0.58, reason = "可能是课堂随笔，建议确认" });
                else
                    decisions.Add(new { index = idx, target_id = "stay", confidence = 0.2, reason = "与现有目标目录均不匹配" });
            }
            return JsonReply(JsonSerializer.Serialize(new { decisions }));
        }));

        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 2.0, clock: () => now, aiRouter: aiRouter);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);
        long reqId = 0;
        T Call<T>(string method, JsonElement? payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        {
            var reply = server.Handle(IpcMessage.Request(++reqId, method, payload));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(info)!;
        }

        // 1. 开启混合模式 AI + 读取轻量摘要 + 0.75 置信度阈值
        var st = Call(AutomationMethods.Status, null, IpcJson.Default.AutomationStatusReply);
        st.Settings.Ai = new AiConfigDto
        {
            Enabled = true,
            Strategy = "hybrid",
            Provider = "deepseek",
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-chat",
            ApiKey = "sk-mock-valid-key-9999",
            ReadSnippet = true,
            ConfidenceThreshold = 0.75,
        };
        st = Call(AutomationMethods.SaveSettings, IpcJson.Element(st.Settings, IpcJson.Default.AutomationSettingsDto), IpcJson.Default.AutomationStatusReply);
        Assert.True(st.Settings.Ai!.Enabled);
        Assert.True(st.Settings.Ai.HasApiKey);
        Assert.Null(st.Settings.Ai.ApiKey); // IPC 响应不回传明文密钥

        // 2. 添加两个监控文件夹（桌面 + 微信），均自动分流到全部目标文件夹
        Call(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto { Source = monDesktop, NewOnly = true }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);
        Call(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto { Source = monWeChat, NewOnly = true }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);

        // 3. 在两个监控文件夹中分别落入新文件
        var pic = Put(monDesktop, "桌面截图.png", "png");
        var report = Put(monDesktop, "2026_未命名文档.txt", "数字信号处理课程实验报告：快速傅里叶变换验证");
        var bill = Put(monWeChat, "顺丰回单_SF01.txt", "快递运费电子回单 金额 28 元");
        var vague = Put(monWeChat, "模糊笔记.txt", "今天随便记点东西");
        var unknown = Put(monWeChat, "杂项readme.bin", "binary");

        auto.Tick();
        now = now.AddSeconds(3);
        auto.Tick();

        // 规则直接命中图片；AI 批量分析高置信度文件自动移入对应目标文件夹（含摘要语义识别！）
        Assert.True(File.Exists(Path.Combine(targetPics, "桌面截图.png")));
        Assert.True(File.Exists(Path.Combine(targetCourse, "2026_未命名文档.txt")));
        Assert.True(File.Exists(Path.Combine(targetBills, "发票", "顺丰回单_SF01.txt")));
        Assert.False(File.Exists(pic));
        Assert.False(File.Exists(report));
        Assert.False(File.Exists(bill));

        // 确认图片已由规则秒分，没有作为待分类文件浪费 token 发给 AI
        Assert.DoesNotContain("桌面截图.png", classifiedByAi);

        // 低置信度（0.58 < 0.75）进建议中心确认，原文件不擅自移动；stay 文件留在原处
        Assert.True(File.Exists(vague));
        Assert.True(File.Exists(unknown));
        var pending = Assert.Single(auto.Suggestions.ListPending());
        Assert.Equal(vague, pending.SourcePath);
        Assert.Contains("AI（58%）", pending.Reason);

        // 再次 Tick：stay 的文件命中签名缓存，不重复调用 HTTP
        var callsAfterFirst = callCount;
        now = now.AddSeconds(5);
        auto.Tick();
        Assert.Equal(callsAfterFirst, callCount);

        // 撤销 AI 自动归位的文件：文件回到原监控目录且加入排除清单不再被移走
        var movedCoursePath = Path.Combine(targetCourse, "2026_未命名文档.txt");
        var courseTask = ops.History().First(t => t.Items.Any(i => Paths.Same(i.Target, movedCoursePath)));
        ops.Undo(courseTask);
        Assert.True(File.Exists(report));
        now = now.AddSeconds(5);
        auto.Tick();
        now = now.AddSeconds(5);
        auto.Tick();
        Assert.True(File.Exists(report));

        // 试运行接口（Simulate）展示 AI 标记与置信度且不移动文件
        var sim = Call(AutomationMethods.Simulate, IpcJson.Element(new SimulateRequest { Folder = monWeChat, UseAi = true }, IpcJson.Default.SimulateRequest), IpcJson.Default.SimulateReply);
        Assert.Contains(sim.Rows, r => r.Source == vague && r.ByAi && r.Action == "suggest" && r.Confidence is >= 0.57 and <= 0.59);
    }

    [Fact]
    public void Ai_first_falls_back_gracefully_to_rules_on_http_error_and_test_connection_works()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var mon = _temp.Dir("监控");
        var targetPics = _temp.Dir("目标图片");

        var registry = new Registry(Path.Combine(data, "managed.json"));
        registry.Save(new Profile
        {
            Id = "p1", Name = "图片库", Path = targetPics, Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType), Fallback = "其他",
            Accept = "类型=图片", Flat = true,
        });

        var failMode = true;
        var aiRouter = new AiRouter(() => new StubHttpHandler((_, _) =>
            failMode
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":{"message":"upstream overloaded"}}""", Encoding.UTF8, "application/json") }
                : JsonReply("OK")));

        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1, aiRouter: aiRouter);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);

        // AI 优先模式但服务端 500：优雅降级走固定规则，绝不崩且图片依然命中目标
        var settings = new AutomationSettings
        {
            DownloadMode = "auto",
            Ai = new AiDispatchConfig
            {
                Enabled = true,
                Strategy = "ai_first",
                BaseUrl = "http://localhost:11434/v1",
                Model = "qwen2.5:7b",
            },
        };
        var img = Put(mon, "风景.jpg", "jpg");
        var decisions = DispatchPlanner.EvaluateBatch([img], settings, registry.Profiles, aiRouter);
        Assert.Equal("auto", decisions[img].Action);
        Assert.Equal("p1", decisions[img].Library?.Id);
        Assert.Contains("upstream overloaded", aiRouter.LastError ?? "");

        // 恢复正常后测试连通性接口返回 ok=true
        failMode = false;
        var testReply = server.Handle(IpcMessage.Request(1, AutomationMethods.TestAi, IpcJson.Element(new AiTestRequest
        {
            BaseUrl = "http://localhost:11434/v1",
            Model = "qwen2.5:7b",
        }, IpcJson.Default.AiTestRequest)));
        Assert.Null(testReply.Error);
        var result = testReply.Payload!.Value.Deserialize(IpcJson.Default.AiTestReply)!;
        Assert.True(result.Ok);
        Assert.Contains("连接成功", result.Message);
    }
}
