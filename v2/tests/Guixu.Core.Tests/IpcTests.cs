using System.Text.Json;
using Guixu.Ipc;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>后台服务与界面进程之间的管道协议。</summary>
public sealed class IpcTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Framing_round_trips_and_reports_clean_close()
    {
        using var stream = new MemoryStream();
        var payload = IpcJson.Element(new PingReply { Protocol = 1, Version = "测试", ProcessId = 7 }, IpcJson.Default.PingReply);
        await Framing.WriteAsync(stream, IpcMessage.Request(42, Methods.Ping, payload));
        stream.Position = 0;
        var message = await Framing.ReadAsync(stream);
        Assert.Equal(42, message!.Id);
        Assert.Equal("request", message.Kind);
        Assert.Equal("测试", message.Payload!.Value.GetProperty("version").GetString());
        Assert.Null(await Framing.ReadAsync(stream));
    }

    [Fact]
    public async Task Framing_rejects_oversized_and_truncated_frames()
    {
        using var oversized = new MemoryStream(BitConverter.GetBytes(Framing.MaxMessageBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => Framing.ReadAsync(oversized));
        using var truncated = new MemoryStream([8, 0, 0, 0, (byte)'{']);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Framing.ReadAsync(truncated));
    }

    [Fact]
    public async Task Client_reaches_engine_through_pipe_and_shutdown_stops_server()
    {
        var source = _temp.Dir("source");
        Put(source, "a.txt");
        var organizer = new Organizer(_temp.At("history"));
        var record = organizer.Execute(InPlacePlanner.Plan(source));
        var server = new AgentServer(organizer, PipeNames.ForCurrentUser("test-" + Guid.NewGuid().ToString("N")), "2.0.0-test", recovered: 0);
        var running = server.RunAsync();

        await using (var client = await AgentClient.ConnectAsync(server.PipeName))
        {
            var ping = await client.SendAsync(Methods.Ping);
            Assert.Null(ping.Error);
            Assert.Equal(Environment.ProcessId, ping.Payload!.Value.GetProperty("pid").GetInt32());
            Assert.Equal(IpcMessage.ProtocolVersion, ping.Payload.Value.GetProperty("protocol").GetInt32());

            var history = await client.SendAsync(Methods.HistoryList);
            var summary = history.Payload!.Value.EnumerateArray().Single();
            Assert.Equal(record.Id, summary.GetProperty("id").GetString());
            Assert.Equal("completed", summary.GetProperty("status").GetString());
            Assert.Equal(1, summary.GetProperty("items").GetInt32());

            Assert.Contains("未知请求", (await client.SendAsync("no.such.method")).Error);
        }

        // 第二个连接：服务端同时接受多个界面进程。
        await using (var client = await AgentClient.ConnectAsync(server.PipeName))
            Assert.Null((await client.SendAsync(Methods.Shutdown)).Error);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => AgentClient.ConnectAsync(server.PipeName, 300));
    }

    [Fact]
    public async Task Search_and_index_management_work_through_the_pipe()
    {
        var folder = _temp.Dir("用户文件");
        Put(folder, "工作/采购合同.pdf");
        Put(folder, "工作/会议纪要.docx");
        using var host = new IndexHost(_temp.At("data", "search.sqlite3"), TimeSpan.FromMilliseconds(100));
        host.Start();
        var server = new AgentServer(new Organizer(_temp.At("history")), PipeNames.ForCurrentUser("test-" + Guid.NewGuid().ToString("N")), "2.0.0-test", 0, host);
        var running = server.RunAsync();
        await using var client = await AgentClient.ConnectAsync(server.PipeName);

        async Task<IndexStatus> Status(string method = Methods.IndexStatus, string? path = null)
        {
            var reply = await client.SendAsync(method, path is null ? null : IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(IpcJson.Default.IndexStatus)!;
        }

        async Task<SearchReply> Search(string text)
        {
            var reply = await client.SendAsync(Methods.Search, IpcJson.Element(new SearchRequest { Text = text }, IpcJson.Default.SearchRequest));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(IpcJson.Default.SearchReply)!;
        }

        async Task Eventually(Func<Task<bool>> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "等待超时：" + what);
                await Task.Delay(50);
            }
        }

        Assert.Empty((await Status()).Roots);
        Assert.Empty((await Search("合同")).Hits);

        // 加入范围立即返回，扫描在后台进行。
        Assert.Equal([folder], (await Status(Methods.IndexAddRoot, folder)).Roots);
        await Eventually(async () => await Status() is { Scanning: false, Count: 3 }, "后台扫描完成");

        var found = await Search("caigouhetong .pdf");
        var hit = Assert.Single(found.Hits);
        Assert.Equal(Path.Combine(folder, "工作", "采购合同.pdf"), hit.Path);
        Assert.False(hit.Folder);
        Assert.Equal(1, found.Total);
        Assert.Contains("标签", (await Search("合同 #重要")).Note);

        // 之后磁盘上的变化由变更通知带进索引，不需要再扫描。
        Put(folder, "下载/新发票.xlsx");
        await Eventually(async () => (await Search("xfp")).Total == 1, "新文件经变更通知进入索引");

        Assert.Contains("文件夹", (await client.SendAsync(Methods.IndexAddRoot)).Error);
        Assert.NotNull((await client.SendAsync(Methods.IndexAddRoot, IpcJson.Element(new PathRequest { Path = _temp.At("不存在") }, IpcJson.Default.PathRequest))).Error);

        Assert.Empty((await Status(Methods.IndexRemoveRoot, folder)).Roots);
        Assert.Empty((await Search("合同")).Hits);
        Assert.True(File.Exists(Path.Combine(folder, "工作", "采购合同.pdf")));

        server.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void File_operations_and_undo_work_through_the_server()
    {
        var work = _temp.Dir("工作区");
        Put(work, "a.txt", "a");
        var recycle = _temp.Dir("回收区");
        var operations = new OperationEngine(_temp.At("data"), recycleLocator: _ => recycle);
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0, operations: operations);
        long id = 0;

        IpcMessage Call(string method, OpRequest? args = null) =>
            server.Handle(IpcMessage.Request(++id, method, args is null ? null : IpcJson.Element(args, IpcJson.Default.OpRequest)));
        OpReply Done(string method, OpRequest? args = null)
        {
            var reply = Call(method, args);
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(IpcJson.Default.OpReply)!;
        }

        var renamed = Done(OpMethods.Rename, new OpRequest { Path = Path.Combine(work, "a.txt"), Name = "合同.txt" });
        Assert.Equal("已重命名为“合同.txt”", renamed.Message);
        Assert.True(renamed.Undoable);
        Assert.Equal(Path.Combine(work, "合同.txt"), Assert.Single(renamed.Items).Target);

        var deleted = Done(OpMethods.Delete, new OpRequest { Paths = [Path.Combine(work, "合同.txt")] });
        Assert.Equal("delete", deleted.Kind);
        var listing = Call(OpMethods.RecycleList).Payload!.Value.Deserialize(IpcJson.Default.RecycleReply)!;
        Assert.Equal("合同.txt", Assert.Single(listing.Entries).Name);
        Assert.Equal(1, listing.TotalSize);

        // 不给 taskId 时撤销最近一条：先撤销删除，再撤销重命名。
        Assert.Equal("已撤销删除", Done(OpMethods.Undo).Message);
        Assert.Equal("已撤销重命名", Done(OpMethods.Undo).Message);
        Assert.Equal("a", File.ReadAllText(Path.Combine(work, "a.txt")));
        Assert.Contains("没有可以撤销", Call(OpMethods.Undo).Error);

        var history = Call(OpMethods.History).Payload!.Value.Deserialize(IpcJson.Default.ListOpHistoryEntry)!;
        Assert.Equal(["delete", "rename"], history.Select(entry => entry.Kind));
        Assert.All(history, entry => Assert.False(entry.Undoable));

        Assert.Contains("不能包含", Call(OpMethods.Rename, new OpRequest { Path = Path.Combine(work, "a.txt"), Name = "a?.txt" }).Error);
        Assert.Contains("没有给出要处理的文件", Call(OpMethods.Delete, new OpRequest()).Error);
        Assert.Contains("未知请求", Call("op.nothing").Error);
    }

    [Fact]
    public void Search_without_index_is_refused_with_a_clear_message()
    {
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", recovered: 0);
        Assert.Contains("没有启用", server.Handle(IpcMessage.Request(1, Methods.Search)).Error);
    }

    [Fact]
    public void Version_mismatch_is_refused_with_a_clear_message()
    {
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", recovered: 0);
        var request = IpcMessage.Request(1, Methods.Ping);
        request.Version = IpcMessage.ProtocolVersion + 1;
        var reply = server.Handle(request);
        Assert.Contains("协议版本不一致", reply.Error);
        Assert.Null(reply.Payload);
    }

    /// <summary>
    /// 用 1.4.0 发布包里的真实日志库验证格式兼容。发布目录不在版本库里，找不到时直接返回。
    /// 只读取复制到临时目录的副本，不碰原文件。
    /// </summary>
    [Fact]
    public void Reads_history_written_by_1_4_0_when_available()
    {
        string? original = null;
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null && original is null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, "release", "v1.4.0", "归序-便携版", "用户数据", "history");
            if (File.Exists(Path.Combine(candidate, "history.sqlite3")))
                original = candidate;
        }
        if (original is null)
            return;
        var copy = _temp.Dir("legacy-history");
        foreach (var file in Directory.GetFiles(original, "history.sqlite3*"))
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        var store = new HistoryStore(copy);
        var records = store.History();
        Assert.Empty(store.Warnings);
        Assert.All(records, record =>
        {
            Assert.NotEmpty(record.Id);
            Assert.All(record.Items, item => Assert.Equal(4, item.Signature.Length));
            Assert.Equal(JsonValueKind.Object, JsonSerializer.SerializeToElement(record, GuixuJson.Compact.TaskRecord).ValueKind);
        });
    }

    [Fact]
    public void Places_tags_organize_and_tabs_work_through_the_server()
    {
        var work = _temp.Dir("工作区");
        var libDir = _temp.Dir("目标库");
        var a = Put(work, "合同.pdf", "pdf");
        var b = Put(work, "照片.jpg", "jpg");
        var data = _temp.Dir("data");
        var recycle = _temp.Dir("recycle");
        var tags = new FileTags(Path.Combine(data, "tags.sqlite3"));
        var operations = new OperationEngine(data, recycleLocator: _ => recycle, tags: tags);
        var favorites = new Favorites(Path.Combine(data, "favorites.json"));
        var registry = new Registry(Path.Combine(data, "managed.json"));
        var tabs = new TabSession(Path.Combine(data, "tabs.json"));
        var server = new AgentServer(new Organizer(_temp.At("history")), "unused", "2.0.0-test", 0,
            operations: operations, favorites: favorites, tags: tags, registry: registry, tabs: tabs);
        long id = 0;

        T Call<T>(string method, JsonElement? payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        {
            var reply = server.Handle(IpcMessage.Request(++id, method, payload));
            Assert.Null(reply.Error);
            return reply.Payload!.Value.Deserialize(info)!;
        }

        // 收藏夹：固定、列表、调整顺序、取消固定。
        var pinned = Call(PlaceMethods.Pin, IpcJson.Element(new PlaceRequest { Path = work }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        Assert.True(pinned.Initialized);
        Assert.True(Paths.Same(work, Assert.Single(pinned.Items).Path));

        // 标签：打标签、按文件夹读、按标签列出。
        var summary = Call(TagMethods.Change, IpcJson.Element(new TagRequest { Paths = [a], Add = ["重要", "合同"] }, IpcJson.Default.TagRequest), IpcJson.Default.TagSummaryReply);
        Assert.Equal(2, summary.Tags.Count);
        var inFolder = Call(TagMethods.InFolder, IpcJson.Element(new TagRequest { Path = work }, IpcJson.Default.TagRequest), IpcJson.Default.FolderTagsReply);
        Assert.Equal(["重要", "合同"], inFolder.Items["合同.pdf"]);

        // 托管库与指定目标整理预览 + 排除一项 + 确认执行 + 撤销。
        var libs = Call(OrganizeMethods.CreateLibrary, IpcJson.Element(new CreateLibraryRequest { Name = "办公资料", Path = libDir, Standard = Standards.FileType }, IpcJson.Default.CreateLibraryRequest), IpcJson.Default.LibrariesReply);
        var lib = Assert.Single(libs.Libraries);
        var preview = Call(OrganizeMethods.Preview, IpcJson.Element(new OrganizePreviewRequest { Kind = "library", ProfileId = lib.Id, Paths = [a, b] }, IpcJson.Default.OrganizePreviewRequest), IpcJson.Default.OrganizePreviewReply);
        Assert.Equal(2, preview.Rows.Count);

        // 用户只勾选合同.pdf，排除照片.jpg。
        var onlyPdf = preview.Rows.Where(row => Path.GetFileName(row.Source) == "合同.pdf").ToList();
        var applied = Call(OrganizeMethods.Apply, IpcJson.Element(new OrganizeApplyRequest { Root = preview.Root, Rows = onlyPdf }, IpcJson.Default.OrganizeApplyRequest), IpcJson.Default.OpReply);
        Assert.Equal("organize", applied.Kind);
        Assert.True(applied.Undoable);
        Assert.True(File.Exists(onlyPdf[0].Target));
        Assert.True(File.Exists(b));
        // 标签自动跟随移动后的文件。
        var tagged = Call(TagMethods.Items, IpcJson.Element(new TagRequest { Tag = "重要" }, IpcJson.Default.TagRequest), IpcJson.Default.TagItemsReply);
        Assert.True(Paths.Same(onlyPdf[0].Target, Assert.Single(tagged.Items).Path));

        // 撤销整理：文件回到工作区，标签随之回去。
        var undone = Call(OpMethods.Undo, IpcJson.Element(new OpRequest { TaskId = applied.TaskId }, IpcJson.Default.OpRequest), IpcJson.Default.OpReply);
        Assert.Contains("已撤销整理", undone.Message);
        Assert.True(File.Exists(a));

        // 标签页会话保存与恢复。
        var saved = server.Handle(IpcMessage.Request(++id, SessionMethods.TabsSave, IpcJson.Element(new TabStateDto
        {
            Active = 1,
            Tabs = [new TabEntryDto { Folder = work }, new TabEntryDto { Tag = "重要" }],
        }, IpcJson.Default.TabStateDto)));
        Assert.Null(saved.Error);
        var restoredTabs = Call(SessionMethods.TabsGet, null, IpcJson.Default.TabStateDto);
        Assert.Equal(1, restoredTabs.Active);
        Assert.Equal(2, restoredTabs.Tabs.Count);
        Assert.Equal("重要", restoredTabs.Tabs[1].Tag);
    }
}
