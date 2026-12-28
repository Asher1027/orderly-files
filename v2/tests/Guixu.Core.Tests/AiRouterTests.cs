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
        private readonly Lock _lock = new();
        public int CallCount { get; private set; }
        public List<string> Bodies { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? "";
            lock (_lock)
            {
                CallCount++;
                Bodies.Add(body);
            }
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

        // 低置信度（0.58 < 0.75）进建议中心确认；无确定结果的 stay 文件同样进入建议中心交用户补充去向，原文件均不擅自移动
        Assert.True(File.Exists(vague));
        Assert.True(File.Exists(unknown));
        var pendingList = auto.Suggestions.ListPending();
        Assert.Equal(2, pendingList.Count);
        var vagueSug = Assert.Single(pendingList, s => s.SourcePath == vague);
        Assert.False(vagueSug.NeedsTarget);
        Assert.Contains("AI（58%）", vagueSug.Reason);
        Assert.Contains("今天随便记点东西", vagueSug.Snippet ?? "");
        var unknownSug = Assert.Single(pendingList, s => s.SourcePath == unknown);
        Assert.True(unknownSug.NeedsTarget);
        Assert.Equal("待补充去向", unknownSug.TargetLabel);
        // 未指定目标时直接接受待补充项应报错，不会盲目移动
        Assert.Throws<GuixuException>(() => auto.Suggestions.Accept([unknownSug.Id], ops, registry.Profiles));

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

    [Fact]
    public void Folder_scan_discovers_existing_subfolders_ai_analyzes_structure_and_save_preserves_disk()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var workDir = _temp.Dir("我的项目资料");
        Put(Path.Combine(workDir, "合同协议"), "2026_采购框架合同.pdf", "pdf");
        Put(Path.Combine(workDir, "财务发票"), "差旅报销发票.pdf", "pdf");
        Put(Path.Combine(workDir, "技术方案"), "系统架构设计.md", "# 架构");

        var capturedBodies = new List<string>();
        var aiRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            capturedBodies.Add(body);
            return JsonReply(JsonSerializer.Serialize(new
            {
                summary = "按业务模块划分为合同协议、财务发票与技术方案三个分类目录。",
                suggested_description = "合同协议放客户与采购合同，财务发票放报销凭证，技术方案放架构文档。",
                categories = new[]
                {
                    new { name = "合同协议", purpose = "存放采购与客户合作合同" },
                    new { name = "财务发票", purpose = "存放报销与电子发票" },
                    new { name = "技术方案", purpose = "存放架构与设计文档" },
                },
            }));
        }));

        var registry = new Registry(Path.Combine(data, "managed.json"));
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1, aiRouter: aiRouter);
        var settings = auto.SettingsStore.Load();
        settings.Ai.Enabled = true;
        settings.Ai.BaseUrl = "http://localhost:11434/v1";
        settings.Ai.Model = "qwen2.5:7b";
        auto.SettingsStore.Save(settings);

        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);

        // 1. 扫描文件夹结构并让 AI 理解已有子目录
        var scanMsg = server.Handle(IpcMessage.Request(1, OrganizeMethods.ScanFolder,
            IpcJson.Element(new FolderScanRequest { Path = workDir, UseAi = true }, IpcJson.Default.FolderScanRequest)));
        Assert.Null(scanMsg.Error);
        var scan = scanMsg.Payload!.Value.Deserialize(IpcJson.Default.FolderScanReply)!;
        Assert.True(scan.UsedAi);
        Assert.True(scan.HasExistingCategories);
        Assert.Equal(3, scan.Subfolders.Count);
        Assert.Contains("合同协议", scan.AiSummary ?? "");
        Assert.Contains("报销凭证", scan.SuggestedDescription ?? "");
        Assert.Equal("存放采购与客户合作合同", scan.Subfolders.Single(s => s.Name == "合同协议").Summary);
        Assert.Single(capturedBodies);
        Assert.Contains("2026_采购框架合同.pdf", capturedBodies[0]);

        // 2. 保存托管库：必须优先沿用已有子目录，绝不在磁盘创建“文档/图片/其他”空目录
        var saveMsg = server.Handle(IpcMessage.Request(2, OrganizeMethods.SaveLibrary,
            IpcJson.Element(new CreateLibraryRequest
            {
                Name = "我的项目资料",
                Path = workDir,
                AiDescription = scan.SuggestedDescription,
                FolderSummary = scan.AiSummary,
                PreferExistingFolders = true,
                KnownSubfolders = scan.Subfolders,
                Flat = false,
            }, IpcJson.Default.CreateLibraryRequest)));
        Assert.Null(saveMsg.Error);
        var libs = saveMsg.Payload!.Value.Deserialize(IpcJson.Default.LibrariesReply)!;
        var saved = Assert.Single(libs.Libraries);
        Assert.True(saved.PreferExistingFolders);
        Assert.Equal(0, saved.Rules);
        Assert.Equal(3, saved.KnownSubfolders.Count);
        Assert.False(Directory.Exists(Path.Combine(workDir, "文档")));
        Assert.False(Directory.Exists(Path.Combine(workDir, "图片")));
        Assert.False(Directory.Exists(Path.Combine(workDir, "其他")));
    }

    [Fact]
    public void File_pre_reader_reads_pdf_zip_and_png_and_ai_routes_to_existing_subfolder()
    {
        var dir = _temp.Dir("preread");
        var pdf = Path.Combine(dir, "未命名_01.pdf");
        File.WriteAllText(pdf, "%PDF-1.4\n1 0 obj << /Title (2026 Supplier Purchase Contract) /Author (Legal) >> endobj\n%%EOF", Encoding.Latin1);
        var pdfHint = FilePreReader.Read(pdf);
        Assert.NotNull(pdfHint);
        Assert.Contains("2026 Supplier Purchase Contract", pdfHint);

        var zipPath = Path.Combine(dir, "归档包.zip");
        using (var zf = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var w1 = new StreamWriter(zf.CreateEntry("实验报告.docx").Open()))
                w1.Write("x");
            using (var w2 = new StreamWriter(zf.CreateEntry("数据.csv").Open()))
                w2.Write("a,b");
        }
        var zipHint = FilePreReader.Read(zipPath);
        Assert.NotNull(zipHint);
        Assert.Contains("实验报告.docx", zipHint);
        Assert.Contains("数据.csv", zipHint);

        // 构造合法 PNG IHDR 头（1920x1080）
        var pngPath = Path.Combine(dir, "截图.png");
        var pngHeader = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        sig.CopyTo(pngHeader, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(16, 4), 1920);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(20, 4), 1080);
        File.WriteAllBytes(pngPath, pngHeader);
        var pngHint = FilePreReader.Read(pngPath);
        Assert.NotNull(pngHint);
        Assert.Contains("1920x1080", pngHint);

        // 验证 AI 优先读取自然语言描述 + 已有子目录，并将文件直接归入用户已有子目录“合同协议”而非“文档”
        var targetRoot = _temp.Dir("业务库");
        Directory.CreateDirectory(Path.Combine(targetRoot, "合同协议"));
        Directory.CreateDirectory(Path.Combine(targetRoot, "设计素材"));
        Put(Path.Combine(targetRoot, "合同协议"), "旧合同.pdf", "old");

        string? capturedPayload = null;
        var aiRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            using var reqDoc = JsonDocument.Parse(body);
            capturedPayload = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
            return JsonReply("""{"decisions":[{"index":0,"target_id":"biz","subfolder":"合同协议","confidence":0.95,"reason":"PDF标题为采购合同，匹配已有目录合同协议"}]}""");
        }));

        var profile = new Profile
        {
            Id = "biz",
            Name = "业务库",
            Path = targetRoot,
            Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType),
            Fallback = "其他",
            AiDescription = "所有合同和法律文件放进合同协议目录",
            PreferExistingFolders = true,
            Flat = false,
        };
        var settings = new AutomationSettings
        {
            DownloadMode = "auto",
            Ai = new AiDispatchConfig
            {
                Enabled = true,
                Strategy = "ai_first",
                BaseUrl = "http://localhost:11434/v1",
                Model = "qwen2.5:7b",
                ReadSnippet = true,
                ConfidenceThreshold = 0.75,
            },
        };

        var decisions = DispatchPlanner.EvaluateBatch([pdf], settings, [profile], aiRouter);
        var d = decisions[pdf];
        Assert.Equal("auto", d.Action);
        Assert.Equal(Path.Combine(targetRoot, "合同协议"), d.TargetDirectory);
        Assert.NotNull(capturedPayload);
        Assert.Contains("所有合同和法律文件放进合同协议目录", capturedPayload);
        Assert.Contains("existing_subfolders", capturedPayload);
        Assert.Contains("2026 Supplier Purchase Contract", capturedPayload);
    }

    [Fact]
    public void Single_library_hosting_prioritizes_description_and_existing_folders_and_hands_uncertain_to_user()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var hostedRoot = _temp.Dir("个人资料库");
        Directory.CreateDirectory(Path.Combine(hostedRoot, "课程笔记"));
        Directory.CreateDirectory(Path.Combine(hostedRoot, "报销凭证"));
        Put(Path.Combine(hostedRoot, "报销凭证"), "上月差旅报销.txt", "报销");

        var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var registry = new Registry(Path.Combine(data, "managed.json"));
        registry.Save(new Profile
        {
            Id = "hosted-1",
            Name = "个人资料库",
            Path = hostedRoot,
            Standard = Standards.FileType,
            Rules = ManagedRules.Preset(Standards.FileType),
            Fallback = "其他",
            Hosting = "auto",
            AiDescription = "课堂记录和实验放到课程笔记，发票和报销单据放到报销凭证",
            PreferExistingFolders = true,
            Flat = false,
        });

        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 1.0, clock: () => now);

        // 文件名不含关键字，但预读内容含“报销单据与餐饮发票” → 命中自然语言描述 + 已有子目录“报销凭证”（而非“文档”）
        var clearFile = Put(hostedRoot, "2026_未命名_01.txt", "本次差旅报销单据与餐饮发票清单 金额 380 元");
        // 内容与描述及已有目录均无关 → 不擅自移入“文档”或“其他”，留在原处并交由建议中心让用户补充去向
        var uncertainFile = Put(hostedRoot, "2026_未命名_02.txt", "周末去公园散步顺便买杯咖啡");

        auto.Tick();
        now = now.AddSeconds(2);
        auto.Tick();

        Assert.True(File.Exists(Path.Combine(hostedRoot, "报销凭证", "2026_未命名_01.txt")));
        Assert.False(File.Exists(clearFile));
        Assert.False(Directory.Exists(Path.Combine(hostedRoot, "文档")));
        Assert.False(Directory.Exists(Path.Combine(hostedRoot, "其他")));

        Assert.True(File.Exists(uncertainFile));
        var pending = Assert.Single(auto.Suggestions.ListPending());
        Assert.Equal(uncertainFile, pending.SourcePath);
        Assert.True(pending.NeedsTarget);
        Assert.Contains("周末去公园散步", pending.Snippet ?? "");

        // 用户补充指定去向为“课程笔记”后正常移入并清除待处理项
        var customDest = Path.Combine(hostedRoot, "课程笔记");
        auto.Suggestions.Accept([pending.Id], ops, registry.Profiles, customTargetFolder: customDest);
        Assert.True(File.Exists(Path.Combine(customDest, "2026_未命名_02.txt")));
        Assert.Empty(auto.Suggestions.ListPending());
    }

    [Fact]
    public void Single_library_ai_blocks_path_traversal_subfolder_and_hands_to_user()
    {
        var targetRoot = _temp.Dir("安全库");
        Directory.CreateDirectory(Path.Combine(targetRoot, "合同"));
        var file = Put(targetRoot, "未知文件.txt", "hello world");

        var aiRouter = new AiRouter(() => new StubHttpHandler((_, _) =>
            JsonReply("""{"decisions":[{"index":0,"subfolder":"../../outside","confidence":0.99,"reason":"恶意路径测试"}]}""")));

        var profile = new Profile
        {
            Id = "sec",
            Name = "安全库",
            Path = targetRoot,
            Standard = Standards.FileType,
            Rules = [],
            Fallback = "其他",
            AiDescription = "合同放合同目录",
            PreferExistingFolders = true,
            Flat = false,
        };
        var settings = new AutomationSettings
        {
            Ai = new AiDispatchConfig
            {
                Enabled = true,
                BaseUrl = "http://localhost:11434/v1",
                Model = "qwen2.5:7b",
            },
        };

        var decisions = DispatchPlanner.EvaluateForProfileBatch([file], profile, settings, "auto", aiRouter);
        var d = decisions[file];
        Assert.Equal("needs_user", d.Action);
        Assert.True(d.NeedsUserInput);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void SuggestionStore_rejects_same_directory_and_relative_target_and_migrates_legacy_db()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var srcDir = _temp.Dir("src");
        var file = Put(srcDir, "待补充.txt", "hello");

        // 1. 构造不含 needs_target / snippet 列的旧版 suggestions.sqlite3，验证无损 ALTER TABLE 迁移
        var dbPath = Path.Combine(data, "suggestions.sqlite3");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE suggestions (
                    id TEXT PRIMARY KEY, source TEXT NOT NULL, sourcekey TEXT NOT NULL UNIQUE,
                    signature TEXT NOT NULL, origin TEXT NOT NULL, library_id TEXT,
                    target_label TEXT NOT NULL, target_root TEXT NOT NULL, target TEXT NOT NULL,
                    size INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL, created REAL NOT NULL, status TEXT NOT NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        var store = new SuggestionStore(dbPath);
        Assert.True(store.UpsertPending(file, "测试", null, "待补充去向", srcDir, "", "无确定分类", needsTarget: true, snippet: "hello"));
        var item = Assert.Single(store.ListPending());
        Assert.True(item.NeedsTarget);
        Assert.Equal("hello", item.Snippet);

        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        // 2. 同目录目标必须拒绝，绝不能把原文件原地改成 “待补充 (2).txt”
        Assert.Throws<GuixuException>(() => store.Accept([item.Id], ops, customTargetFolder: srcDir));
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(srcDir, "待补充 (2).txt")));

        // 3. 相对路径必须拒绝
        Assert.Throws<GuixuException>(() => store.Accept([item.Id], ops, customTargetFolder: "relative/dir"));

        // 4. 合法独立目录正常移动
        var destDir = _temp.Dir("dest");
        store.Accept([item.Id], ops, customTargetFolder: destDir);
        Assert.True(File.Exists(Path.Combine(destDir, "待补充.txt")));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void PreReader_bounds_oversized_openxml_reads_gbk_and_tail_pdf_and_single_subfolder_json()
    {
        var dir = _temp.Dir("edge");

        // 1. 高压缩比超大 OpenXML（约 2MB 重复 XML 压缩后仅几 KB）：有界流应在上限处安全截断，返回前段文本且不 OOM
        var bigDocx = Path.Combine(dir, "huge.docx");
        using (var zf = ZipFile.Open(bigDocx, ZipArchiveMode.Create))
        {
            using var sw = new StreamWriter(zf.CreateEntry("word/document.xml").Open(), Encoding.UTF8);
            sw.Write("<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>");
            sw.Write("<w:p><w:r><w:t>关键合同正文摘要</w:t></w:r></w:p>");
            var filler = new string('A', 4096);
            for (var i = 0; i < 600; i++)
                sw.Write("<w:p><w:r><w:t>" + filler + "</w:t></w:r></w:p>");
            sw.Write("</w:body></w:document>");
        }
        var bigText = FilePreReader.Read(bigDocx);
        Assert.NotNull(bigText);
        Assert.Contains("关键合同正文摘要", bigText);

        // 2. 超过 200KB 的 PDF，/Info 位于文件尾部
        var bigPdf = Path.Combine(dir, "tail.pdf");
        var bodyPad = new string(' ', 210 * 1024);
        File.WriteAllText(bigPdf, "%PDF-1.7\n" + bodyPad + "\n9 0 obj << /Title (Tail Metadata Invoice 2026) >> endobj\n%%EOF", Encoding.Latin1);
        var tailHint = FilePreReader.Read(bigPdf);
        Assert.NotNull(tailHint);
        Assert.Contains("Tail Metadata Invoice 2026", tailHint);

        // 3. GBK（CP936）中文纯文本（"报销发票" GBK 字节：B1 A8 CF FA B7 A2 C6 B1）
        var gbkTxt = Path.Combine(dir, "gbk.txt");
        File.WriteAllBytes(gbkTxt, [0xB1, 0xA8, 0xCF, 0xFA, 0xB7, 0xA2, 0xC6, 0xB1]);
        var gbkText = FilePreReader.Read(gbkTxt);
        Assert.NotNull(gbkText);
        Assert.Contains("报销发票", gbkText);

        // 4. 单对象 JSON 响应只有 subfolder 字段（无 target_id）也能正确解析
        var parsedSingle = AiRouter.ParseDecisions("""{"index":0,"subfolder":"合同协议","confidence":0.91,"reason":"单对象返回"}""");
        var single = Assert.Single(parsedSingle);
        Assert.Equal("合同协议", single.Subfolder);
    }

    [Fact]
    public void Ball_drop_library_and_organize_preview_library_use_smart_flow_and_ai_hallucinated_generic_folder_is_blocked()
    {
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var libDir = _temp.Dir("结构库");
        var inbox = _temp.Dir("外部待整理");
        Directory.CreateDirectory(Path.Combine(libDir, "合同协议"));
        Directory.CreateDirectory(Path.Combine(libDir, "财务发票"));

        var clearFile = Put(inbox, "未命名1.txt", "甲方乙方采购合同协议");
        var vagueFile = Put(inbox, "未命名2.txt", "今天天气不错");

        var aiRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            // AI 故意幻觉返回泛化目录“文档”，应被拦截并交由用户补充处理
            return JsonReply("""{"decisions":[{"index":0,"subfolder":"文档","confidence":0.95,"reason":"普通文本"}]}""");
        }));

        var registry = new Registry(Path.Combine(data, "managed.json"));
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1, aiRouter: aiRouter);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);

        // 保存托管库（Rules 为空，优先已有目录）
        var saveReply = server.Handle(IpcMessage.Request(1, OrganizeMethods.SaveLibrary,
            IpcJson.Element(new CreateLibraryRequest
            {
                Id = "smart-lib",
                Name = "结构库",
                Path = libDir,
                AiDescription = "合作协议放合同协议，发票和报销放财务发票",
                PreferExistingFolders = true,
                Flat = false,
            }, IpcJson.Default.CreateLibraryRequest)));
        Assert.Null(saveReply.Error);

        // 1. 整理预览（kind: "library"）：匹配文件进“合同协议”，不确定文件进 skipped，绝不创建“其他”
        var prevMsg = server.Handle(IpcMessage.Request(2, OrganizeMethods.Preview,
            IpcJson.Element(new OrganizePreviewRequest { Kind = "library", ProfileId = "smart-lib", Paths = [clearFile, vagueFile] }, IpcJson.Default.OrganizePreviewRequest)));
        Assert.Null(prevMsg.Error);
        var prev = prevMsg.Payload!.Value.Deserialize(IpcJson.Default.OrganizePreviewReply)!;
        var row = Assert.Single(prev.Rows);
        Assert.Equal(Path.Combine(libDir, "合同协议", "未命名1.txt"), row.Target);
        Assert.Single(prev.Skipped, s => s.Source == vagueFile);
        Assert.False(Directory.Exists(Path.Combine(libDir, "其他")));

        // 2. 悬浮球直接投放到该托管库：匹配文件直接移入“合同协议”，不确定文件进建议中心且 NeedsConfirm=true
        var ballOutcome = auto.ExecuteBallDrop([clearFile, vagueFile], zone: "library", libraryId: "smart-lib");
        Assert.Equal(1, ballOutcome.MovedCount);
        Assert.Equal(1, ballOutcome.SuggestedCount);
        Assert.True(ballOutcome.NeedsConfirm);
        Assert.True(File.Exists(Path.Combine(libDir, "合同协议", "未命名1.txt")));
        Assert.True(File.Exists(vagueFile));
        Assert.False(Directory.Exists(Path.Combine(libDir, "其他")));
        var pending = Assert.Single(auto.Suggestions.ListPending());
        Assert.True(pending.NeedsTarget);

        // 3. 开启 AI 后若模型幻觉返回“文档”，必须拦截并降级为 needs_user
        var settings = new AutomationSettings
        {
            Ai = new AiDispatchConfig { Enabled = true, BaseUrl = "http://localhost:11434/v1", Model = "qwen2.5:7b", ReadSnippet = false },
        };
        var aiDecisions = DispatchPlanner.EvaluateForProfileBatch([vagueFile], registry.Profiles[0], settings, "auto", aiRouter);
        Assert.Equal("needs_user", aiDecisions[vagueFile].Action);
        Assert.Null(aiDecisions[vagueFile].PreReadSnippet); // ReadSnippet=false 时不预读

        // 4. 编辑托管库更换路径时，必须清空旧路径的 KnownSubfolders / FolderSummary 并扫描新路径
        var newLibDir = _temp.Dir("新路径库");
        Directory.CreateDirectory(Path.Combine(newLibDir, "设计原稿"));
        var updateMsg = server.Handle(IpcMessage.Request(3, OrganizeMethods.SaveLibrary,
            IpcJson.Element(new CreateLibraryRequest
            {
                Id = "smart-lib",
                Name = "结构库",
                Path = newLibDir,
                AiDescription = "存放设计原稿",
                FolderSummary = "旧路径摘要不应保留",
                PreferExistingFolders = true,
                Flat = false,
            }, IpcJson.Default.CreateLibraryRequest)));
        Assert.Null(updateMsg.Error);
        var updatedLib = Assert.Single(updateMsg.Payload!.Value.Deserialize(IpcJson.Default.LibrariesReply)!.Libraries);
        Assert.Single(updatedLib.KnownSubfolders, s => s.Name == "设计原稿");
        Assert.DoesNotContain("旧路径摘要", updatedLib.FolderSummary ?? "");
    }

    [Fact]
    public void Responses_api_endpoint_normalization_json_output_and_classify_work_end_to_end()
    {
        Assert.Equal("https://api.openai.com/v1/responses", AiRouter.NormalizeEndpoint("https://api.openai.com/v1", AiApiFormats.Responses));
        Assert.Equal("https://api.openai.com/v1/responses", AiRouter.NormalizeEndpoint("https://api.openai.com/v1/responses/", AiApiFormats.ChatCompletions));
        Assert.Equal(AiApiFormats.Responses, AiRouter.ResolveApiFormat(AiApiFormats.ChatCompletions, "https://proxy.example.com/v1/responses?api-version=2025-03-01-preview"));
        Assert.Equal("https://proxy.example.com/v1/responses?api-version=2025-03-01-preview",
            AiRouter.NormalizeEndpoint("https://proxy.example.com/v1?api-version=2025-03-01-preview", AiApiFormats.Responses));
        Assert.Equal("https://api.deepseek.com/v1/chat/completions", AiRouter.NormalizeEndpoint("https://api.deepseek.com/v1", AiApiFormats.ChatCompletions));

        var seenUrls = new List<string>();
        var stub = new StubHttpHandler((req, body) =>
        {
            seenUrls.Add(req.RequestUri!.ToString());
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("gpt-4.1-mini", doc.RootElement.GetProperty("model").GetString());
            Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
            Assert.False(doc.RootElement.TryGetProperty("max_output_tokens", out _));
            Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
            Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("input").ValueKind);
            var userText = doc.RootElement.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString() ?? "";

            string outputJson;
            if (userText == "只回复OK")
                outputJson = "OK";
            else if (userText.Contains("\"folder_name\"", StringComparison.Ordinal))
                outputJson = """{"summary":"项目研发资料库","suggested_description":"按现有项目目录归类","categories":[{"name":"合同与报价","purpose":"商务合同"}]}""";
            else
                outputJson = """{"decisions":[{"index":0,"subfolder":"合同与报价","confidence":0.93,"reason":"合同PDF"}]}""";

            // 包含 reasoning 前置项与标准 message/output_text 输出
            var payload = JsonSerializer.Serialize(new
            {
                id = "resp_test_1",
                status = "completed",
                output = new object[]
                {
                    new { type = "reasoning", summary = Array.Empty<object>() },
                    new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[] { new { type = "output_text", text = outputJson } },
                    },
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        });

        var router = new AiRouter(() => stub);
        var cfg = new AiDispatchConfig
        {
            Enabled = true,
            Provider = "openai_responses",
            ApiFormat = AiApiFormats.Responses,
            BaseUrl = "https://upstream.example.com/v1",
            Model = "gpt-4.1-mini",
            ApiKeyProtected = AiSecretStore.Protect("sk-responses-test-12345678"),
        };

        var testOutcome = router.TestConnection(cfg);
        Assert.True(testOutcome.Ok, testOutcome.Message);
        Assert.Contains("Responses API", testOutcome.Message);
        Assert.Contains("OK", testOutcome.Message);

        var libDir = _temp.Dir("resp_lib");
        Put(Path.Combine(libDir, "合同与报价"), "2025合同.txt", "甲方乙方服务协议");
        var incoming = _temp.Dir("resp_in");
        var f = Put(incoming, "项目合作合同.txt", "甲方与乙方签署正式合作协议");

        var analysis = router.AnalyzeFolder(libDir, cfg);
        Assert.True(analysis.UsedAi);
        Assert.Equal("项目研发资料库", analysis.Snapshot.AiSummary);

        var profile = new Profile
        {
            Id = "p-resp",
            Name = "项目库",
            Path = libDir,
            AiDescription = "按已有业务子目录存放",
            PreferExistingFolders = true,
        };
        var decisions = router.ClassifyIntoProfileBatch([f], profile, cfg);
        Assert.True(decisions.TryGetValue(f, out var decision));
        Assert.Equal("p-resp", decision.TargetLibraryId);
        Assert.Equal("合同与报价", decision.TargetSubfolder);
        Assert.Equal(3, seenUrls.Count);
        Assert.All(seenUrls, u => Assert.Equal("https://upstream.example.com/v1/responses", u));
    }

    [Fact]
    public void Responses_api_retries_on_stream_required_and_unsupported_store_and_parses_sse_and_ipc()
    {
        var attempt = 0;
        var stub = new StubHttpHandler((req, body) =>
        {
            attempt++;
            using var doc = JsonDocument.Parse(body);
            var hasStore = doc.RootElement.TryGetProperty("store", out _);
            var stream = doc.RootElement.GetProperty("stream").GetBoolean();

            if (hasStore)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported parameter: 'store' is not supported"}}""", Encoding.UTF8, "application/json"),
                };
            }
            if (!stream)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Stream must be set to true"}}""", Encoding.UTF8, "application/json"),
                };
            }

            const string sse = """
event: response.created
data: {"type":"response.created","response":{"id":"resp_sse_1","status":"in_progress"}}

event: response.output_text.delta
data: {"type":"response.output_text.delta","delta":"O"}

event: response.output_text.delta
data: {"type":"response.output_text.delta","delta":"K"}

event: response.completed
data: {"type":"response.completed","response":{"id":"resp_sse_1","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"OK-SSE"}]}]}}

data: [DONE]
""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        });

        var router = new AiRouter(() => stub);
        var cfg = new AiDispatchConfig
        {
            Enabled = true,
            Provider = "custom",
            ApiFormat = AiApiFormats.Responses,
            BaseUrl = "https://codex-relay.example.com/v1/responses",
            Model = "gpt-5-codex",
        };
        var outcome = router.TestConnection(cfg);
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal(3, attempt);
        Assert.Contains("OK-SSE", outcome.Message);

        // SSE 内部失败事件与 incomplete 终态事件必须明确报错，不伪装成功或丢失原因
        const string failedSse = """
event: response.failed
data: {"type":"response.failed","response":{"status":"failed","error":{"message":"invalid_model"}}}
""";
        var ex = Assert.Throws<GuixuException>(() => AiRouter.ExtractResponsesText(failedSse, "text/event-stream"));
        Assert.Contains("invalid_model", ex.Message);

        const string incompleteSse = """
event: response.incomplete
data: {"type":"response.incomplete","response":{"status":"incomplete","output":[],"incomplete_details":{"reason":"max_output_tokens"}}}
""";
        var incompleteEx = Assert.Throws<GuixuException>(() => AiRouter.ExtractResponsesText(incompleteSse, "text/event-stream"));
        Assert.Contains("max_output_tokens", incompleteEx.Message);

        // 含 "upstream" / "keystore" 的 400 错误不得被误判为 stream/store 降级重试，且须保留原始报错
        var noRetryAttempts = 0;
        var noRetryRouter = new AiRouter(() => new StubHttpHandler((_, _) =>
        {
            noRetryAttempts++;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Upstream error: model is required (keystore invalid)"}}""", Encoding.UTF8, "application/json"),
            };
        }));
        var noRetryOutcome = noRetryRouter.TestConnection(cfg);
        Assert.False(noRetryOutcome.Ok);
        Assert.Equal(1, noRetryAttempts);
        Assert.Contains("Upstream error: model is required", noRetryOutcome.Message);

        // IPC 保存、读取与 TestAi 传参 apiFormat 完整往返
        var data = _temp.Dir("ipc_resp_data");
        var recycle = _temp.Dir("ipc_resp_recycle");
        var registry = new Registry(Path.Combine(data, "managed.json"));
        var ops = new OperationEngine(data, recycleLocator: _ => recycle);
        var ipcRouter = new AiRouter(() => new StubHttpHandler((req, _) =>
        {
            Assert.Equal("https://my-responses.example.com/v1/responses", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"completed","output_text":"OK-IPC"}""", Encoding.UTF8, "application/json"),
            };
        }));
        using var auto = new AutomationEngine(data, ops, registry, settleSeconds: 0.1, aiRouter: ipcRouter);
        var server = new AgentServer(new Organizer(_temp.At("history_resp")), "unused", "2.0.0-test", 0,
            operations: ops, registry: registry, automation: auto, dataDirectory: data);

        var saveResp = server.Handle(IpcMessage.Request(1, AutomationMethods.SaveSettings, IpcJson.Element(new AutomationSettingsDto
        {
            Ai = new AiConfigDto
            {
                Enabled = true,
                Strategy = "ai_first",
                Provider = "openai_responses",
                ApiFormat = AiApiFormats.Responses,
                BaseUrl = "https://my-responses.example.com/v1",
                Model = "gpt-4.1-mini",
                ApiKey = "sk-ipc-test-key-123456",
            },
        }, IpcJson.Default.AutomationSettingsDto)));
        Assert.Null(saveResp.Error);
        var status = saveResp.Payload!.Value.Deserialize(IpcJson.Default.AutomationStatusReply)!;
        Assert.NotNull(status.Settings.Ai);
        Assert.Equal(AiApiFormats.Responses, status.Settings.Ai!.ApiFormat);
        Assert.True(status.Settings.Ai.Ready);

        var testResp = server.Handle(IpcMessage.Request(2, AutomationMethods.TestAi, IpcJson.Element(new AiTestRequest
        {
            ApiFormat = AiApiFormats.Responses,
            BaseUrl = "https://my-responses.example.com/v1",
            Model = "gpt-4.1-mini",
        }, IpcJson.Default.AiTestRequest)));
        Assert.Null(testResp.Error);
        var testReply = testResp.Payload!.Value.Deserialize(IpcJson.Default.AiTestReply)!;
        Assert.True(testReply.Ok, testReply.Message);
        Assert.Contains("OK-IPC", testReply.Message);
    }

    private static byte[] MakeTestBmp(int width, int height)
    {
        // 生成标准 24bpp Windows BMP（>200KB 时会触发 GDI+ 缩放转 JPEG 路径）
        var stride = ((width * 3 + 3) / 4) * 4;
        var pixelBytes = stride * height;
        var fileSize = 54 + pixelBytes;
        var buf = new byte[fileSize];
        buf[0] = (byte)'B'; buf[1] = (byte)'M';
        BitConverter.TryWriteBytes(buf.AsSpan(2, 4), fileSize);
        BitConverter.TryWriteBytes(buf.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(buf.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(buf.AsSpan(18, 4), width);
        BitConverter.TryWriteBytes(buf.AsSpan(22, 4), height);
        BitConverter.TryWriteBytes(buf.AsSpan(26, 2), (short)1);
        BitConverter.TryWriteBytes(buf.AsSpan(28, 2), (short)24);
        BitConverter.TryWriteBytes(buf.AsSpan(34, 4), pixelBytes);
        for (var y = 0; y < height; y++)
        {
            var row = 54 + y * stride;
            for (var x = 0; x < width; x++)
            {
                buf[row + x * 3] = (byte)(x & 0xFF);
                buf[row + x * 3 + 1] = (byte)(y & 0xFF);
                buf[row + x * 3 + 2] = 0x40;
            }
        }
        return buf;
    }

    [Fact]
    public void Multimodal_vision_encodes_thumbnail_for_responses_and_chat_and_guards_blind_image_guesses()
    {
        var dir = _temp.Dir("vision_src");
        var libRef = _temp.Dir("参考资料");
        var libPsy = _temp.Dir("心理课作业");
        Directory.CreateDirectory(Path.Combine(libRef, "硬件调试"));
        Directory.CreateDirectory(Path.Combine(libPsy, "picture"));

        // 1. 大 BMP 触发 GDI+ 缩放并输出合法 JPEG Data URL（以 FF D8 开头、FF D9 结尾）
        var bigBmp = Path.Combine(dir, "IMG_20261225_195236.bmp");
        File.WriteAllBytes(bigBmp, MakeTestBmp(900, 600));
        var dataUrl = FilePreReader.TryReadImageDataUrl(bigBmp, maxSide: 512);
        Assert.NotNull(dataUrl);
        Assert.StartsWith("data:image/jpeg;base64,", dataUrl);
        var jpegBytes = Convert.FromBase64String(dataUrl["data:image/jpeg;base64,".Length..]);
        Assert.True(jpegBytes.Length > 100 && jpegBytes.Length < 100 * 1024);
        Assert.Equal(0xFF, jpegBytes[0]);
        Assert.Equal(0xD8, jpegBytes[1]);
        Assert.Equal(0xFF, jpegBytes[^2]);
        Assert.Equal(0xD9, jpegBytes[^1]);

        Assert.True(FilePreReader.IsGenericImageFileName("IMG_20261225_195236.jpg"));
        Assert.True(FilePreReader.IsGenericImageFileName("Screenshot_20261220_174522.jpg"));
        Assert.True(FilePreReader.IsGenericImageFileName("qq_pic_merged_1798021919252.jpg"));
        Assert.False(FilePreReader.IsGenericImageFileName("飞控电路板调试.jpg"));

        var profiles = new List<Profile>
        {
            new() { Id = "ref", Name = "参考资料", Path = libRef, AiDescription = "飞控硬件与电路调试资料", PreferExistingFolders = true },
            new() { Id = "psy", Name = "心理课作业", Path = libPsy, AiDescription = "心理课作业视频与剧本素材", PreferExistingFolders = true },
        };

        // 2. Responses API 发送 input_image；视觉识别成功时允许按画面内容路由
        var sawResponsesImage = false;
        var respRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("input")[0].GetProperty("content");
            Assert.Equal(2, content.GetArrayLength());
            Assert.Equal("input_text", content[0].GetProperty("type").GetString());
            Assert.Equal("input_image", content[1].GetProperty("type").GetString());
            Assert.StartsWith("data:image/jpeg;base64,", content[1].GetProperty("image_url").GetString());
            sawResponsesImage = true;
            var payload = """{"status":"completed","output_text":"{\"decisions\":[{\"index\":0,\"target_id\":\"ref\",\"subfolder\":\"硬件调试\",\"confidence\":0.91,\"reason\":\"画面为电路板与直流电源\"}]}"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }));
        var respCfg = new AiDispatchConfig
        {
            Enabled = true,
            ApiFormat = AiApiFormats.Responses,
            BaseUrl = "https://vision.example.com/v1",
            Model = "deepseek-v4.1-flash",
            ApiKeyProtected = AiSecretStore.Protect("sk-vision-123456"),
        };
        var respRes = respRouter.ClassifyBatch([bigBmp], profiles, respCfg);
        Assert.True(sawResponsesImage);
        Assert.True(respRes[bigBmp].VisionUsed);
        Assert.Equal("ref", respRes[bigBmp].TargetLibraryId);
        Assert.Equal("硬件调试", respRes[bigBmp].TargetSubfolder);

        // 3. Chat Completions 发送 image_url；若模型不支持视觉，自动降级纯文本且通用图名绝不盲猜进心理课作业
        var sawChatImageUrl = false;
        var chatCalls = 0;
        var textOnlyRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            chatCalls++;
            using var doc = JsonDocument.Parse(body);
            var userContent = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
            if (userContent.ValueKind == JsonValueKind.Array)
            {
                sawChatImageUrl = userContent[1].GetProperty("type").GetString() == "image_url";
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"This model does not support image_url"}}""", Encoding.UTF8, "application/json"),
                };
            }
            // 纯文本模型盲猜通用图名去心理课 picture，应被防盲猜护栏拦截成 stay
            return JsonReply("""{"decisions":[{"index":0,"target_id":"psy","subfolder":"picture","confidence":0.88,"reason":"与心理课截图命名一致"}]}""");
        }));
        var chatCfg = new AiDispatchConfig
        {
            Enabled = true,
            ApiFormat = AiApiFormats.ChatCompletions,
            BaseUrl = "https://textonly.example.com/v1",
            Model = "text-only-model",
            ApiKeyProtected = AiSecretStore.Protect("sk-textonly-123456"),
        };
        var shot2 = Path.Combine(dir, "Screenshot_20261220_174522.bmp");
        File.WriteAllBytes(shot2, MakeTestBmp(120, 90));
        var fallbackRes = textOnlyRouter.ClassifyBatch([bigBmp], profiles, chatCfg);
        Assert.True(sawChatImageUrl);
        Assert.Equal(2, chatCalls); // 1次多模态400 + 1次自动纯文本降级
        Assert.False(fallbackRes[bigBmp].VisionUsed);
        Assert.Equal(AiRouter.StayTarget, fallbackRes[bigBmp].TargetLibraryId);

        // 第二张图因已缓存不支持视觉，不再发多模态请求（只加 1 次纯文本请求）
        var fallbackRes2 = textOnlyRouter.ClassifyBatch([shot2], profiles, chatCfg);
        Assert.Equal(3, chatCalls);
        Assert.Equal(AiRouter.StayTarget, fallbackRes2[shot2].TargetLibraryId);

        // 4. 伪造扩展名/损坏图片（文本冒充 .jpg）必须被魔数校验拦截返回 null，且单图格式报错不得毒化视觉缓存
        var fakeJpg = Put(dir, "corrupt_fake.jpg", "not a real jpeg");
        Assert.Null(FilePreReader.TryReadImageDataUrl(fakeJpg));

        var badSingleCalls = 0;
        var singleBadRouter = new AiRouter(() => new StubHttpHandler((_, body) =>
        {
            badSingleCalls++;
            if (badSingleCalls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Invalid image data: failed to decode image format"}}""", Encoding.UTF8, "application/json"),
                };
            }
            using var doc = JsonDocument.Parse(body);
            // 第二张正常图片必须仍然走多模态 input_image（未被单图错误毒化缓存）
            var content = doc.RootElement.GetProperty("input")[0].GetProperty("content");
            Assert.Equal("input_image", content[1].GetProperty("type").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"completed","output_text":"{\"decisions\":[{\"index\":0,\"target_id\":\"ref\",\"subfolder\":\"硬件调试\",\"confidence\":0.9,\"reason\":\"正常看图\"}]}"}""", Encoding.UTF8, "application/json"),
            };
        }));
        var resBad1 = singleBadRouter.ClassifyBatch([bigBmp], profiles, respCfg, bypassCache: true);
        Assert.Empty(resBad1); // 单图失败不写入成功结果
        var resGood2 = singleBadRouter.ClassifyBatch([shot2], profiles, respCfg, bypassCache: true);
        Assert.True(resGood2[shot2].VisionUsed);
        Assert.Equal("ref", resGood2[shot2].TargetLibraryId);

        // 5. 宽屏 16:9 通用照片在未看图且单库内存在「截图」子目录时，固定尺寸模板词“桌面截图”不得在 LocalSmartClassifier 计分绕过护栏
        var wideBmp = Path.Combine(dir, "IMG_20261225_200000.bmp");
        File.WriteAllBytes(wideBmp, MakeTestBmp(320, 180)); // 16:9 -> ReadImageHeader 返回“图片尺寸 320x180（宽屏/桌面截图比例）”
        Directory.CreateDirectory(Path.Combine(libPsy, "截图"));
        var psyProfile = new Profile { Id = "psy", Name = "心理课作业", Path = libPsy, AiDescription = "存放截图与视频素材", PreferExistingFolders = true };
        var singleEval = DispatchPlanner.EvaluateForProfileBatch([wideBmp], psyProfile, new AutomationSettings { Ai = chatCfg }, "auto", textOnlyRouter, bypassAiCache: true);
        Assert.Equal("needs_user", singleEval[wideBmp].Action);
    }

    [Fact]
    public void Ai_first_does_not_hijack_to_first_broad_type_library_and_skips_system_temp_files_and_decodes_utf16_pdf()
    {
        // 1. 系统文件与 Office 临时锁文件必须被忽略
        Assert.True(Files.IsIgnoredSystemOrTemp("desktop.ini"));
        Assert.True(Files.IsIgnoredSystemOrTemp("Thumbs.db"));
        Assert.True(Files.IsIgnoredSystemOrTemp("~$面试打分表.xlsx"));
        Assert.True(Files.IsIgnoredSystemOrTemp(".DS_Store"));
        Assert.False(Files.IsIgnoredSystemOrTemp("ICM-42688-P_规格书.pdf"));

        // 2. PDF 字面量 UTF-16BE BOM（\xFE\xFF）标题正确解码（含低字节 0x0A='上'、0x08='师'、0x29='天' 转义 \)），不截断不乱码
        var pdfDir = _temp.Dir("pdf_utf16");
        var pdfPath = Path.Combine(pdfDir, "sensor.pdf");
        var header = Encoding.Latin1.GetBytes("%PDF-1.7\n1 0 obj\n<< /Title (");
        var bom = new byte[] { 0xFE, 0xFF };
        var rawUtf16 = Encoding.BigEndianUnicode.GetBytes("上海师天 Product");
        var escaped = new List<byte>();
        foreach (var b in rawUtf16)
        {
            if (b is (byte)'(' or (byte)')' or (byte)'\\')
                escaped.Add((byte)'\\');
            escaped.Add(b);
        }
        var footer = Encoding.Latin1.GetBytes(") >>\nendobj\n%%EOF\n");
        using (var fs = File.Create(pdfPath))
        {
            fs.Write(header); fs.Write(bom); fs.Write(escaped.ToArray()); fs.Write(footer);
        }
        var snippet = FilePreReader.Read(pdfPath);
        Assert.NotNull(snippet);
        Assert.Contains("上海师天 Product", snippet);
        Assert.DoesNotContain("þÿ", snippet);

        // 3. 两个托管库都写了 Accept="类型=文档" 且各有自然语言描述：AI 返回 stay 或超时时绝不抢塞给第一个库
        var dl = _temp.Dir("dl_hijack");
        var libCourse = _temp.Dir("大二上课程资料");
        var libFlight = _temp.Dir("参考资料");
        Directory.CreateDirectory(Path.Combine(libCourse, "信号与系统"));
        Directory.CreateDirectory(Path.Combine(libFlight, "传感器手册"));

        var chipPdf = Put(dl, "C1850418_姿态传感器_ICM-42688-P_规格书.pdf", "datasheet");
        Put(dl, "desktop.ini", "[.ShellClassInfo]");
        Put(dl, "~$面试打分表.xlsx", "lock");

        var profiles = new List<Profile>
        {
            new() { Id = "course", Name = "大二上课程资料", Path = libCourse, Accept = "类型=文档", AiDescription = "存放大二上课程复习资料", PreferExistingFolders = true },
            new() { Id = "flight", Name = "参考资料", Path = libFlight, Accept = "类型=文档", AiDescription = "存放飞控相关开发的参考资料", PreferExistingFolders = true },
        };

        var stayRouter = new AiRouter(() => new StubHttpHandler((_, _) =>
            JsonReply("""{"decisions":[{"index":0,"target_id":"stay","confidence":0.2,"reason":"无法确定归属"}]}""")));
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

        // Simulate 必须跳过 desktop.ini 和 ~$面试打分表.xlsx，且 chipPdf 不被大二上课程资料的 类型=文档 劫持
        var simRows = DispatchPlanner.Simulate(dl, settings, profiles, aiRouter: stayRouter, useAi: true);
        Assert.DoesNotContain(simRows, r => Path.GetFileName(r.Source).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(simRows, r => Path.GetFileName(r.Source).StartsWith("~$", StringComparison.Ordinal));
        var chipRow = Assert.Single(simRows, r => Paths.Same(r.Source, chipPdf));
        Assert.Equal("needs_user", chipRow.Action);
        Assert.DoesNotContain("大二上课程资料", chipRow.TargetLabel);

        // AI 超时失败（HTTP 500）时：能命中自然语言/已有子目录（传感器手册）的进“参考资料”，无语义文件则进 needs_user，绝不按顺序塞进第一个“大二上课程资料”
        var vaguePdf = Put(dl, "scan_20261225.pdf", "misc");
        var failRouter = new AiRouter(() => new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var failMap = DispatchPlanner.EvaluateBatch([chipPdf, vaguePdf], settings, profiles, failRouter, bypassAiCache: true);
        Assert.Equal("flight", failMap[chipPdf].Library?.Id);
        Assert.Equal(Path.Combine(libFlight, "传感器手册"), failMap[chipPdf].TargetDirectory);
        Assert.Equal("needs_user", failMap[vaguePdf].Action);
        Assert.Null(failMap[vaguePdf].Library);

        // 4. 存在 1 个“类型 = 图片”库 + 1 个“*”兜底库时，兜底库不得与宽泛类型库互相抵消失效
        var libOnlyImg = _temp.Dir("唯一图片库");
        var libCatchAll = _temp.Dir("总兜底库");
        var catchAllProfiles = new List<Profile>
        {
            new() { Id = "img-only", Name = "唯一图片库", Path = libOnlyImg, Accept = "类型 = 图片", AiDescription = "保存设计图", Flat = true },
            new() { Id = "catch-all", Name = "总兜底库", Path = libCatchAll, Accept = "*", Flat = true },
        };
        var designImg = Put(dl, "poster.png", "png");
        var otherBin = Put(dl, "archive.dat", "dat");
        var imgEval = DispatchPlanner.Evaluate(designImg, new AutomationSettings(), catchAllProfiles);
        var binEval = DispatchPlanner.Evaluate(otherBin, new AutomationSettings(), catchAllProfiles);
        Assert.Equal("img-only", imgEval.Library?.Id);
        Assert.Equal("catch-all", binEval.Library?.Id);
    }
}
