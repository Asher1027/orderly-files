using System.IO.Compression;

namespace Guixu.Core;

/// <summary>统一操作引擎的操作类型。</summary>
public static class OpKind
{
    public const string Move = "move";
    public const string Copy = "copy";
    public const string Rename = "rename";
    public const string BatchRename = "batch_rename";
    public const string NewFolder = "new_folder";
    public const string NewFile = "new_file";
    public const string Compress = "compress";
    public const string Extract = "extract";
    /// <summary>删除到回收区。</summary>
    public const string Delete = "delete";
    /// <summary>从回收区恢复。</summary>
    public const string Restore = "restore";
    /// <summary>彻底删除，不能撤销。</summary>
    public const string Purge = "purge";
    /// <summary>按预览整理（原位整理或整理到指定目标库），整批可撤销。</summary>
    public const string Organize = "organize";
    /// <summary>回收区里到期的项目转入 Windows 回收站（整条记录的类型）。</summary>
    public const string Expire = "expire";
    /// <summary>单项：放进 Windows 回收站。归序回收区在那个位置不能用时的删除，以及到期转出。在归序里不能撤销，要到 Windows 回收站还原。</summary>
    public const string SystemBin = "system_bin";

    public static string Label(string? kind) => kind switch
    {
        Move => "移动", Copy => "复制", Rename => "重命名", BatchRename => "批量重命名", NewFolder => "新建文件夹", NewFile => "新建文件",
        Compress => "压缩", Extract => "解压",
        Delete => "删除", Restore => "恢复", Purge => "彻底删除", Organize => "整理", Expire => "到期转出", SystemBin => "移入 Windows 回收站", _ => "整理",
    };
}

/// <summary>
/// Windows 回收站。核心库只定义接口，实现调用外壳，放在后台服务里。
/// 放进 Windows 回收站之前必须先问 <see cref="Refusal"/>：有的磁盘没有回收站、设成了“直接删除”，或者文件超过回收站容量，
/// 这时系统会悄悄改成彻底删除，归序不允许这样。
/// </summary>
public interface ISystemRecycleBin
{
    /// <summary>不能放进 Windows 回收站的原因；可以时返回 null。</summary>
    string? Refusal(string path, long size);

    void Send(string path);
}

public static class OpStatus
{
    public const string Done = "done";
    public const string Skipped = "skipped";
}

/// <summary>目标位置已有同名项时怎么办。</summary>
public enum Collision
{
    /// <summary>保留两者，新的一个加编号，例如“报告 (2).pdf”。默认。</summary>
    KeepBoth,
    /// <summary>跳过这一项。</summary>
    Skip,
}

/// <summary>
/// 统一操作引擎：移动、复制、重命名、新建、删除到回收区、从回收区恢复、彻底删除。
/// 每次操作是一条记录，逐项先写日志再执行；除彻底删除外都有逆操作，撤销时按相反顺序执行。
/// 记录保存在数据目录的 operations 子目录，与整理任务的日志分开，格式相同。
/// 安全规则沿用整理引擎：不覆盖同名项；跨盘先复制、核对内容后再删源；中断后启动时核对；拿不准就两处都保留。
/// </summary>
public sealed class OperationEngine
{
    public const string DefaultFolderName = "新建文件夹";

    private readonly FileOps _ops;
    private readonly string _lockPath;
    private readonly ISystemRecycleBin? _systemBin;
    private readonly FileTags? _tags;

    public HistoryStore Store { get; }
    public RecycleArea Recycle { get; }
    /// <summary>新建文件时使用的模板文件夹：按扩展名找同名模板，没有时建空文件。</summary>
    public string TemplatesFolder { get; }
    /// <summary>撤销恢复回原位置的路径通知：供自动监测把被用户撤回的文件加入排除清单，避免再次自动移走。</summary>
    public Action<IReadOnlyList<string>>? OnUndone { get; set; }
    /// <summary>一条操作或撤销完成后的通知（第二个参数为是否撤销）：供全局搜索立即更新路径并给刚整理过的文件加分。</summary>
    public Action<TaskRecord, bool>? OnTaskFinished { get; set; }

    /// <param name="dataDirectory">数据目录：操作日志、回收区清单和模板都在这里。</param>
    /// <param name="recycleLocator">回收区位置；不给时用每个磁盘根目录（测试时换成临时目录）。</param>
    /// <param name="systemBin">Windows 回收站；不给时不做到期转出，归序回收区不能用的位置也不退而用它。</param>
    /// <param name="tags">标签库；给出后移动、改名、整理、删除到回收区和恢复时自动带着标签走。</param>
    public OperationEngine(string dataDirectory, FileOps? ops = null, Func<string, string>? recycleLocator = null, ISystemRecycleBin? systemBin = null, FileTags? tags = null)
    {
        _systemBin = systemBin;
        _tags = tags;
        var journal = Path.Combine(dataDirectory, "operations");
        Store = new HistoryStore(journal);
        Recycle = new RecycleArea(Path.Combine(dataDirectory, "recycle.sqlite3"), recycleLocator);
        TemplatesFolder = Path.Combine(dataDirectory, "templates");
        _lockPath = Path.Combine(journal, "operation.lock");
        _ops = ops ?? FileOps.Default;
    }

    public List<TaskRecord> History() => Store.History();

    public TaskRecord? Find(string id) => History().FirstOrDefault(record => record.Id == id);

    // ── 发起操作 ─────────────────────────────────────────────

    /// <summary>在 parent 里新建文件夹。名称已被占用时自动编号。</summary>
    public TaskRecord NewFolder(string parent, string? name = null)
    {
        var folder = ExistingFolder(parent);
        var target = Files.FreeTarget(folder, Names.Check(name ?? DefaultFolderName), new HashSet<string>(), out _);
        return Run(OpKind.NewFolder, folder, [Item(OpKind.NewFolder, "", target, folder: true)], (_, _, item) =>
        {
            if (Files.Exists(item.Target))
                throw Errors.Exists(item.Target);
            Directory.CreateDirectory(item.Target);
        });
    }

    /// <summary>在 parent 里新建文件。模板文件夹里有同扩展名的模板就复制它，否则建空文件。名称已被占用时自动编号。</summary>
    public TaskRecord NewFile(string parent, string name)
    {
        var folder = ExistingFolder(parent);
        var target = Files.FreeTarget(folder, Names.Check(name), new HashSet<string>(), out _);
        return Run(OpKind.NewFile, folder, [Item(OpKind.NewFile, "", target, folder: false)], (record, index, item) =>
        {
            var template = Template(Files.Extension(Path.GetFileName(item.Target)));
            if (template is null)
            {
                using (new FileStream(item.Target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }
                return;
            }
            var context = Context(record, index, null);
            var temporary = Temporary(item.Target, context.Token);
            context.Journal("copying", temporary);
            _ops.CopyFileVerified(template, temporary, context);
            context.Journal("verified", temporary);
            _ops.RenameExclusive(temporary, item.Target);
            context.Journal("published", temporary);
        });
    }

    /// <summary>
    /// 改名。新名称已被占用时失败而不编号（和资源管理器一样，由用户另取）；只改大小写可以。
    /// </summary>
    public TaskRecord Rename(string path, string newName)
    {
        var source = ExistingEntry(path);
        var name = Names.Check(newName);
        var target = Path.Combine(Path.GetDirectoryName(source)!, name);
        var item = Item(OpKind.Rename, source, target, Directory.Exists(source), Files.Signature(source));
        if (string.Equals(Path.GetFileName(source), name, StringComparison.Ordinal))
            Skip(item, "名称没有变化。");
        else if (Files.Exists(target) && !Paths.Same(source, target))
            throw new GuixuException($"这个位置已经有名为“{name}”的文件或文件夹。");
        return Run(OpKind.Rename, Path.GetDirectoryName(source)!, [item], (record, index, current) => MoveEntry(record, index, current.Source, current.Target, null));
    }

    /// <summary>
    /// 批量重命名：先记录一条统一日志（整批可按 Ctrl+Z 撤销），遇到批内目标与来源交叉（如 a↔b 或 1→2→3）时自动两阶段经临时名中转，避免假冲突。
    /// </summary>
    public TaskRecord BatchRename(IReadOnlyList<BatchRenameRow> rows, string? origin = null)
    {
        var ready = rows.Where(r => r.Status == "ready").ToList();
        var items = new List<TaskItem>(ready.Count);
        foreach (var row in ready)
        {
            var source = Path.GetFullPath(row.Source);
            var target = Path.GetFullPath(row.Target);
            var isFolder = Directory.Exists(source);
            var item = Item(OpKind.Rename, source, target, isFolder, row.Signature.Length == 4 ? row.Signature : (Files.Exists(source) ? Files.Signature(source) : []));
            if (!Files.Exists(source))
                Skip(item, "文件或文件夹已不存在。");
            else if (string.Equals(Path.GetFileName(source), Path.GetFileName(target), StringComparison.Ordinal))
                Skip(item, "名称没有变化。");
            items.Add(item);
        }

        // 若某一项的目标恰好是另一项的来源（例如 1->2, 2->3 或 a->b, b->a），先把这些来源全部改到同目录唯一临时名，再逐一落到最终名。
        var active = items.Where(i => i.Status != OpStatus.Skipped).ToList();
        var sourceKeys = active.Select(i => Paths.Key(i.Source)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var needsStaging = active.Any(i => sourceKeys.Contains(Paths.Key(i.Target)) && !Paths.Same(i.Source, i.Target));
        var staged = new Dictionary<int, string>();
        if (needsStaging)
        {
            for (var idx = 0; idx < items.Count; idx++)
            {
                var cur = items[idx];
                if (cur.Status == OpStatus.Skipped)
                    continue;
                if (cur.Signature.Length == 4 && !Files.SameSignature(Files.Signature(cur.Source), cur.Signature))
                    continue;
                var dir = Path.GetDirectoryName(cur.Source)!;
                var tempPath = Path.Combine(dir, $".guixu-ren-{Guid.NewGuid():N}");
                _ops.RenameExclusive(cur.Source, tempPath);
                staged[idx] = tempPath;
            }
        }

        var parentRoot = items.FirstOrDefault()?.Source is { Length: > 0 } first ? Path.GetDirectoryName(first) ?? "" : "";
        return Run(OpKind.BatchRename, parentRoot, items, (record, index, current) =>
        {
            if (staged.TryGetValue(index, out var tempSource))
            {
                if (Files.Exists(current.Target))
                    throw Errors.Exists(current.Target);
                MoveEntry(record, index, tempSource, current.Target, null);
                FollowTags(current.Source, current.Target);
                return;
            }
            if (current.Signature.Length == 4 && !Files.SameSignature(Files.Signature(current.Source), current.Signature))
                throw new GuixuException("项目在预览之后发生了变化，未处理。");
            if (Files.Exists(current.Target) && !Paths.Same(current.Source, current.Target))
                throw new GuixuException($"目标位置已有名为“{Path.GetFileName(current.Target)}”的项目。");
            MoveEntry(record, index, current.Source, current.Target, null);
        }, origin: origin);
    }

    /// <summary>把一批文件和文件夹移到 destination。同盘只是改位置，跨盘先复制核对再删源。</summary>
    public TaskRecord Move(IEnumerable<string> paths, string destination, Collision collision = Collision.KeepBoth,
        Action<int, int, string>? progress = null, TaskControl? control = null, PhaseCallback? phase = null, string? origin = null) =>
        Transfer(OpKind.Move, paths, destination, collision, progress, control, phase, origin);

    /// <summary>把一批文件和文件夹复制到 destination。副本先写成临时文件，核对内容后才出现在目标名称下。</summary>
    public TaskRecord Copy(IEnumerable<string> paths, string destination, Collision collision = Collision.KeepBoth,
        Action<int, int, string>? progress = null, TaskControl? control = null, PhaseCallback? phase = null) =>
        Transfer(OpKind.Copy, paths, destination, collision, progress, control, phase, null);

    /// <summary>
    /// 将选中的文件或文件夹压缩为 ZIP 归档。写入临时 .part 文件后以不覆盖方式发布；重名自动编号，支持 Ctrl+Z 撤销。
    /// </summary>
    public TaskRecord CompressZip(IEnumerable<string> paths, string? destinationFolder = null, string? archiveName = null)
    {
        var sources = Distinct(paths).Where(Files.Exists).ToList();
        if (sources.Count == 0)
            throw new GuixuException("没有可以压缩的文件或文件夹。");
        var destination = ExistingFolder(string.IsNullOrWhiteSpace(destinationFolder)
            ? (Path.GetDirectoryName(sources[0]) ?? throw new GuixuException("无法确定压缩包保存位置。"))
            : destinationFolder);
        string rawName;
        if (!string.IsNullOrWhiteSpace(archiveName))
        {
            rawName = archiveName.Trim();
            if (!rawName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                rawName += ".zip";
        }
        else if (sources.Count == 1)
        {
            var only = Path.GetFileName(sources[0]);
            var stem = Directory.Exists(sources[0]) ? only : (Files.Stem(only) is { Length: > 0 } s ? s : only);
            rawName = stem + ".zip";
        }
        else
        {
            var folderName = Path.GetFileName(destination.TrimEnd('\\', '/'));
            rawName = (string.IsNullOrWhiteSpace(folderName) ? "归档" : folderName) + ".zip";
        }
        var target = Files.FreeTarget(destination, Names.Check(rawName), new HashSet<string>(), out _);
        var item = Item(OpKind.Compress, sources[0], target, folder: false);
        return Run(OpKind.Compress, destination, [item], (record, index, current) =>
        {
            var context = Context(record, index, null);
            var temporary = Temporary(current.Target, context.Token);
            context.Journal("copying", temporary);
            var created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    created = true;
                    var usedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var source in sources)
                        AddPathToZip(archive, source, "", usedEntries, temporary, current.Target);
                }
                context.Journal("verified", temporary);
                _ops.RenameExclusive(temporary, current.Target);
                context.Journal("published", temporary);
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                if (created && File.Exists(temporary))
                {
                    try { _ops.Delete(temporary); }
                    catch (Exception cleanup) when (Errors.IsExpected(cleanup)) { }
                }
                throw;
            }
        });
    }

    /// <summary>
    /// 安全解压 ZIP 文件：严格拦截 Zip Slip 路径穿越，不静默覆盖已有文件，支持整批撤销。
    /// intoSubfolder 为 true 时解压到以压缩包主名命名的全新子文件夹（重名自动编号）。
    /// </summary>
    public TaskRecord ExtractZip(string archivePath, string? destinationFolder = null, bool intoSubfolder = true)
    {
        var archive = ExistingEntry(archivePath);
        if (Directory.Exists(archive))
            throw new GuixuException("只能解压压缩文件。");
        var baseFolder = ExistingFolder(string.IsNullOrWhiteSpace(destinationFolder)
            ? (Path.GetDirectoryName(archive) ?? throw new GuixuException("无法确定解压目录。"))
            : destinationFolder);
        if (Files.IsLink(baseFolder))
            throw new GuixuException("目标文件夹是链接，已拒绝解压。");
        var resolvedBase = Paths.Resolve(baseFolder, strict: true);

        // 先整体预检所有条目路径，防止路径穿越（Zip Slip）或非法文件名。
        var plannedEntries = new List<(int EntryIndex, string RelativePath, bool IsDirectory)>();
        try
        {
            using var inspect = ZipFile.OpenRead(archive);
            for (var i = 0; i < inspect.Entries.Count; i++)
            {
                var raw = inspect.Entries[i].FullName;
                if (string.IsNullOrEmpty(raw))
                    continue;
                var isDir = raw.EndsWith('/') || raw.EndsWith('\\');
                var normalized = NormalizeSafeZipRelativePath(raw, isDir);
                if (normalized.Length == 0)
                    continue;
                plannedEntries.Add((i, normalized, isDir));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new GuixuException("压缩包已损坏或使用了不受支持的格式。");
        }

        if (intoSubfolder)
        {
            var stem = Files.Stem(Path.GetFileName(archive));
            if (string.IsNullOrWhiteSpace(stem))
                stem = "解压结果";
            var extractRoot = Files.FreeTarget(baseFolder, Names.Check(stem), new HashSet<string>(), out _);
            var item = Item(OpKind.Extract, archive, extractRoot, folder: true);
            return Run(OpKind.Extract, baseFolder, [item], (record, index, current) =>
            {
                var context = Context(record, index, null);
                var temporary = Temporary(current.Target, context.Token);
                context.Journal("copying", temporary);
                try
                {
                    Directory.CreateDirectory(temporary);
                    ZipArchive zip;
                    try
                    {
                        zip = ZipFile.OpenRead(archive);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        throw new GuixuException("压缩包已损坏或使用了不受支持的格式。");
                    }
                    using (zip)
                    {
                        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (entryIndex, relPath, isDir) in plannedEntries)
                        {
                            var dest = Path.GetFullPath(Path.Combine(temporary, relPath));
                            if (!Paths.IsRelativeTo(dest, temporary))
                                throw new GuixuException("压缩包包含不安全的路径，已拒绝解压。");
                            if (isDir)
                            {
                                Directory.CreateDirectory(dest);
                                continue;
                            }
                            if (entryIndex >= zip.Entries.Count)
                                continue;
                            var entry = zip.Entries[entryIndex];
                            var parentDir = Path.GetDirectoryName(dest)!;
                            Directory.CreateDirectory(parentDir);
                            var safeDest = Files.FreeTarget(parentDir, Path.GetFileName(dest), reserved, out _);
                            ExtractZipEntryExclusive(entry, safeDest);
                        }
                    }
                    context.Journal("verified", temporary);
                    _ops.RenameExclusive(temporary, current.Target);
                    context.Journal("published", temporary);
                }
                catch (Exception exception) when (Errors.IsExpected(exception))
                {
                    if (Directory.Exists(temporary))
                    {
                        try { _ops.DeleteTree(temporary); }
                        catch (Exception cleanup) when (Errors.IsExpected(cleanup)) { }
                    }
                    throw;
                }
            });
        }

        // 解压到当前文件夹：先校验路径中不含已存在的符号链接/联接，再将本次需新建的目录按深度升序排在文件之前；
        // 每个文件通过独立 .part 临时文件写入再原子发布，绝不残留半截损坏文件且撤销顺序严格安全。
        var reservedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plannedFiles = new List<(int EntryIndex, string TargetPath)>();
        foreach (var (entryIndex, relPath, isDir) in plannedEntries)
        {
            var dest = Path.GetFullPath(Path.Combine(baseFolder, relPath));
            if (!Paths.IsRelativeTo(dest, baseFolder) || Paths.Same(dest, baseFolder))
                throw new GuixuException("压缩包包含不安全的路径，已拒绝解压。");
            EnsureNoLinksInExtractPath(dest, baseFolder, resolvedBase);

            var dirToTrack = isDir ? dest : Path.GetDirectoryName(dest)!;
            for (var cur = dirToTrack;
                 !string.IsNullOrEmpty(cur) && !Paths.Same(cur, baseFolder) && Paths.IsRelativeTo(cur, baseFolder);
                 cur = Path.GetDirectoryName(cur))
            {
                if (!Directory.Exists(cur))
                    newDirs.Add(cur);
            }

            if (!isDir)
            {
                var parentDir = Path.GetDirectoryName(dest)!;
                var safeDest = Files.FreeTarget(parentDir, Path.GetFileName(dest), reservedFiles, out _);
                plannedFiles.Add((entryIndex, safeDest));
            }
        }

        var orderedDirs = newDirs
            .OrderBy(d => d.Count(c => c is '\\' or '/'))
            .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var flatItems = new List<TaskItem>(orderedDirs.Count + plannedFiles.Count);
        var flatEntryMap = new List<(int EntryIndex, bool IsDirectory)>(orderedDirs.Count + plannedFiles.Count);
        foreach (var dir in orderedDirs)
        {
            flatItems.Add(Item(OpKind.Extract, archive, dir, folder: true));
            flatEntryMap.Add((-1, true));
        }
        foreach (var (entryIndex, targetPath) in plannedFiles)
        {
            flatItems.Add(Item(OpKind.Extract, archive, targetPath, folder: false));
            flatEntryMap.Add((entryIndex, false));
        }

        if (flatItems.Count == 0)
            throw new GuixuException("压缩包里没有可解压的内容。");

        ZipArchive openArchive;
        try
        {
            openArchive = ZipFile.OpenRead(archive);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new GuixuException("压缩包已损坏或使用了不受支持的格式。");
        }
        using (openArchive)
        {
            return Run(OpKind.Extract, baseFolder, flatItems, (record, index, current) =>
            {
                var (entryIndex, isDir) = flatEntryMap[index];
                EnsureNoLinksInExtractPath(current.Target, baseFolder, resolvedBase);
                if (isDir)
                {
                    Directory.CreateDirectory(current.Target);
                    return;
                }
                if (entryIndex < 0 || entryIndex >= openArchive.Entries.Count)
                    throw new GuixuException("压缩包条目已不存在。");
                var entry = openArchive.Entries[entryIndex];
                var parentDir = Path.GetDirectoryName(current.Target)!;
                Directory.CreateDirectory(parentDir);
                EnsureNoLinksInExtractPath(current.Target, baseFolder, resolvedBase);

                var context = Context(record, index, null);
                var temporary = Temporary(current.Target, context.Token);
                context.Journal("copying", temporary);
                try
                {
                    ExtractZipEntryExclusive(entry, temporary);
                    context.Journal("verified", temporary);
                    _ops.RenameExclusive(temporary, current.Target);
                    context.Journal("published", temporary);
                }
                catch (Exception exception) when (Errors.IsExpected(exception))
                {
                    if (File.Exists(temporary))
                    {
                        try { _ops.Delete(temporary); }
                        catch (Exception cleanup) when (Errors.IsExpected(cleanup)) { }
                    }
                    throw;
                }
            });
        }
    }

    /// <summary>
    /// 执行一份确认过的整理预览（原位整理、整理到目标库，或分流规则跨多个目标库）。走同一套操作日志和撤销通道，
    /// 预览之后源文件有变动则跳过该项，目标位置出现同名文件时不覆盖而是自动编号。
    /// </summary>
    public TaskRecord Organize(OrganizePlan plan, Action<int, int, string>? progress = null, TaskControl? control = null,
        PhaseCallback? phase = null, string? origin = null)
    {
        var root = string.IsNullOrWhiteSpace(plan.Root) ? "" : Path.GetFullPath(plan.Root);
        var reserved = new HashSet<string>();
        var items = new List<TaskItem>();
        foreach (var row in plan.Rows)
        {
            var source = Path.GetFullPath(row.Source);
            var target = Path.GetFullPath(row.Target);
            var item = Item(OpKind.Move, source, target, folder: false, signature: row.Signature);
            item.Size = row.Size;
            item.SourceRoot = row.SourceRoot;
            item.Reason = row.Reason;
            item.Conflict = row.Conflict;
            item.CatalogId = row.CatalogId;
            items.Add(item);
            if (!Files.Exists(source) || Directory.Exists(source))
            {
                Skip(item, "文件已不存在或不再是普通文件。");
                continue;
            }
            if (Files.IsLink(source))
            {
                Skip(item, "链接未处理。");
                continue;
            }
            if (root.Length > 0)
                Paths.Validate(root, target);
            else if (!Path.IsPathFullyQualified(target))
                throw new GuixuException($"目标路径无效：{target}");
            if (Paths.Same(source, target))
            {
                Skip(item, "已经在目标位置。");
                continue;
            }
            var folder = Path.GetDirectoryName(target)!;
            var name = Path.GetFileName(target);
            if (Files.Exists(target) || reserved.Contains(target.ToLowerInvariant()))
            {
                item.Target = Files.FreeTarget(folder, name, reserved, out _);
                item.Conflict = "重名，已编号";
            }
            else
            {
                reserved.Add(target.ToLowerInvariant());
            }
            if (item.Signature.Length != 4)
                item.Signature = Files.Signature(source);
        }
        return Run(OpKind.Organize, root, items, (record, index, item) =>
        {
            if (!Files.SameSignature(Files.Signature(item.Source), item.Signature))
                throw new GuixuException("文件在预览之后发生了变化，未处理。");
            Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
            if (Files.Exists(item.Target))
                throw Errors.Exists(item.Target);
            MoveEntry(record, index, item.Source, item.Target, phase);
        }, progress, control, origin);
    }

    /// <summary>删除到回收区：移进同盘的回收区文件夹，按原位置记录，可以撤销或在回收区里找回。</summary>
    public TaskRecord Delete(IEnumerable<string> paths, Action<int, int, string>? progress = null, TaskControl? control = null)
    {
        var items = new List<TaskItem>();
        foreach (var path in Distinct(paths))
        {
            var item = Item(OpKind.Delete, path, "", Directory.Exists(path));
            if (!Files.Exists(path))
                Skip(item, "已经不存在。");
            else if (Path.GetPathRoot(path) is { } root && Paths.Same(root, path))
                Skip(item, "不能删除整个磁盘。");
            else if (path.Split(Path.DirectorySeparatorChar).Contains(RecycleArea.FolderName, StringComparer.OrdinalIgnoreCase))
                Skip(item, "这是回收区里的内容，请在回收区里处理。");
            else
                item.Signature = Files.Signature(path);
            items.Add(item);
        }
        var parent = items.Count > 0 ? Path.GetDirectoryName(items[0].Source) ?? "" : "";
        return Run(OpKind.Delete, parent, items, (record, index, item) => MoveToRecycle(record, index, item), progress, control);
    }

    /// <summary>从回收区恢复到原位置；原位置已被占用时恢复为带编号的名称，原文件夹不在了就重建。</summary>
    public TaskRecord Restore(IEnumerable<string> recycleIds)
    {
        var items = new List<TaskItem>();
        var reserved = new HashSet<string>();
        foreach (var id in recycleIds.Distinct())
        {
            var entry = Recycle.Get(id);
            if (entry is null)
            {
                items.Add(Skip(Item(OpKind.Restore, "", "", false), "回收区里已经没有这一项。"));
                continue;
            }
            var target = Files.FreeTarget(entry.OriginalFolder, entry.Name, reserved, out var renamed);
            var item = Item(OpKind.Restore, entry.StoredPath, target, entry.Folder);
            item.RecycleId = id;
            if (renamed)
                item.Conflict = "原位置已有同名项，已编号";
            if (Files.Exists(entry.StoredPath))
                item.Signature = Files.Signature(entry.StoredPath);
            else
                Skip(item, "回收区里的内容已不在，无法恢复。");
            items.Add(item);
        }
        var parent = items.FirstOrDefault(item => item.Target.Length > 0) is { } first ? Path.GetDirectoryName(first.Target)! : "";
        return Run(OpKind.Restore, parent, items, (record, index, item) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
            MoveEntry(record, index, item.Source, item.Target, null);
            Recycle.Remove(item.RecycleId!);
        });
    }

    /// <summary>彻底删除磁盘上的文件和文件夹。不能撤销，调用方必须先让用户单独确认。</summary>
    public TaskRecord Purge(IEnumerable<string> paths)
    {
        var items = new List<TaskItem>();
        foreach (var path in Distinct(paths))
        {
            var item = Item(OpKind.Purge, path, "", Directory.Exists(path));
            if (!Files.Exists(path))
                Skip(item, "已经不存在。");
            else if (Path.GetPathRoot(path) is { } root && Paths.Same(root, path))
                Skip(item, "不能删除整个磁盘。");
            items.Add(item);
        }
        var parent = items.Count > 0 ? Path.GetDirectoryName(items[0].Source) ?? "" : "";
        return Run(OpKind.Purge, parent, items, (_, _, item) => DeleteForever(item.Source));
    }

    /// <summary>从回收区里彻底删除（清空回收区或删除其中几项）。不能撤销。</summary>
    public TaskRecord PurgeRecycled(IEnumerable<string> recycleIds)
    {
        var items = new List<TaskItem>();
        foreach (var id in recycleIds.Distinct())
        {
            var entry = Recycle.Get(id);
            var item = Item(OpKind.Purge, entry?.StoredPath ?? "", "", entry?.Folder ?? false);
            item.RecycleId = id;
            if (entry is null)
                Skip(item, "回收区里已经没有这一项。");
            items.Add(item);
        }
        return Run(OpKind.Purge, "", items, (_, _, item) =>
        {
            if (Files.Exists(item.Source))
                DeleteForever(item.Source);
            Recycle.Remove(item.RecycleId!);
        });
    }

    /// <summary>
    /// 回收区里超过保留期的项目转入 Windows 回收站，不直接抹除。Windows 回收站收不了的（例如移动磁盘、超过容量）
    /// 留在归序回收区，下次再试；内容已经不在的条目从清单里去掉。没有可转出的项目时返回 null，不留记录。
    /// </summary>
    public TaskRecord? ExpireRecycled(DateTimeOffset now, TimeSpan keep)
    {
        if (_systemBin is null)
            return null;
        var items = new List<TaskItem>();
        foreach (var entry in Recycle.Expired(now, keep))
        {
            if (!Files.Exists(entry.StoredPath))
            {
                Recycle.Remove(entry.Id);
                continue;
            }
            if (_systemBin.Refusal(entry.StoredPath, entry.Size) is not null)
                continue;
            var item = Item(OpKind.SystemBin, entry.StoredPath, "", entry.Folder);
            item.RecycleId = entry.Id;
            items.Add(item);
        }
        if (items.Count == 0)
            return null;
        return Run(OpKind.Expire, "", items, (_, _, item) =>
        {
            _systemBin.Send(item.Source);
            if (Files.Exists(item.Source))
                throw new GuixuException("Windows 回收站没有收下，已保留在归序回收区。");
            Recycle.Remove(item.RecycleId!);
            ForgetTags(item.Source);
        });
    }

    // ── 撤销 ─────────────────────────────────────────────────

    /// <summary>撤销最近一条还能撤销的操作（Ctrl+Z）。</summary>
    public UndoResult UndoLatest()
    {
        var record = History().FirstOrDefault(CanUndo)
            ?? throw new GuixuException("没有可以撤销的操作。");
        return Undo(record);
    }

    /// <summary>只看记录本身：不是彻底删除或到期转出，并且还有已完成、没撤销过、在归序里能撤销的项。</summary>
    public static bool Undoable(TaskRecord record) =>
        record.Kind is not (OpKind.Purge or OpKind.Expire) && record.Items.Any(item => item.Status == OpStatus.Done && item.Op != OpKind.SystemBin);

    /// <summary>
    /// 在 <see cref="Undoable"/> 之外再看现状：操作的结果还在不在。删除记录看回收区里的条目（可能已经恢复或清掉），
    /// 其他记录看结果路径（可能之后又被改名、移走或删除）。一项都不在时撤销没有意义：Ctrl+Z 跳过它，时间线上也不显示“撤销”。
    /// 只抽查前 20 项，大批量的记录也不会拖慢时间线。
    /// </summary>
    public bool CanUndo(TaskRecord record)
    {
        if (!Undoable(record))
            return false;
        var done = record.Items.Where(item => item.Status == OpStatus.Done && item.Op != OpKind.SystemBin).Take(20);
        return record.Kind == OpKind.Delete
            ? done.Any(item => item.RecycleId is { } id && Recycle.Get(id) is not null)
            : done.Any(item => item.Target.Length == 0 || Files.Exists(item.Target));
    }

    /// <summary>
    /// 撤销一条操作记录里已完成的各项（按相反顺序），或只撤销指定下标的一项（<paramref name="itemIndex"/>）。
    /// 某一项的现状与记录对不上时保留现状并说明原因，其余照常撤销。
    /// </summary>
    public UndoResult Undo(TaskRecord record, int? itemIndex = null)
    {
        if (record.Kind == OpKind.Purge)
            return new UndoResult(0, ["彻底删除无法撤销。"]);
        if (record.Kind == OpKind.Expire)
            return new UndoResult(0, ["到期转出的项目在 Windows 回收站里，请从那里还原。"]);
        var restored = 0;
        var errors = new List<string>();
        var restoredPaths = new List<string>();
        using (new ProcessLock(_lockPath))
        {
            // 批量重命名存在环状或链式互换（例如 a↔b）时，撤销前先把各目标暂存到同目录临时名，再逐一还原。
            Dictionary<int, string>? undoStaged = null;
            if (record.Kind == OpKind.BatchRename && itemIndex is null)
            {
                var doneItems = record.Items.Select((it, idx) => (it, idx)).Where(x => x.it.Status == OpStatus.Done && x.it.Op == OpKind.Rename).ToList();
                var targetKeys = doneItems.Select(x => Paths.Key(x.it.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (doneItems.Any(x => targetKeys.Contains(Paths.Key(x.it.Source)) && !Paths.Same(x.it.Source, x.it.Target)))
                {
                    undoStaged = new Dictionary<int, string>();
                    foreach (var (it, idx) in doneItems)
                    {
                        if (!Files.Exists(it.Target) || !SameEntry(it.Target, it.TargetSignature, it.Folder == true))
                            continue;
                        var temp = Path.Combine(Path.GetDirectoryName(it.Target)!, $".guixu-unren-{Guid.NewGuid():N}");
                        _ops.RenameExclusive(it.Target, temp);
                        undoStaged[idx] = temp;
                    }
                }
            }

            for (var index = record.Items.Count - 1; index >= 0; index--)
            {
                if (itemIndex is not null && index != itemIndex.Value)
                    continue;
                var item = record.Items[index];
                if (item.Status != OpStatus.Done)
                    continue;
                try
                {
                    string? backPath;
                    if (undoStaged is not null && undoStaged.TryGetValue(index, out var tempSource))
                    {
                        if (Files.Exists(item.Source))
                            throw new GuixuException("原位置已有同名项，未覆盖。");
                        MoveEntry(record, index, tempSource, item.Source, null);
                        FollowTags(item.Target, item.Source);
                        item.RestoredSignature = Files.Signature(item.Source);
                        backPath = item.Source;
                    }
                    else
                    {
                        backPath = UndoItem(record, index, item);
                    }
                    item.Status = ItemStatus.Undone;
                    restored++;
                    if (!string.IsNullOrEmpty(backPath))
                        restoredPaths.Add(backPath);
                }
                catch (Exception exception) when (Errors.IsExpected(exception))
                {
                    item.Error = Errors.Text(exception);
                    errors.Add($"{DisplayName(item)}：{item.Error}");
                }
                Store.Save(record, index);
            }
            record.Status = StatusOf(record);
            Store.Save(record);
        }
        if (restoredPaths.Count > 0)
            OnUndone?.Invoke(restoredPaths);
        if (restored > 0)
            OnTaskFinished?.Invoke(record, true);
        return new UndoResult(restored, errors);
    }

    private string? UndoItem(TaskRecord record, int index, TaskItem item)
    {
        switch (item.Op)
        {
            case OpKind.Move or OpKind.Rename:
                if (!Files.Exists(item.Target))
                    throw new GuixuException("已不在移动后的位置，未撤销。");
                if (!SameEntry(item.Target, item.TargetSignature, item.Folder == true))
                    throw new GuixuException("移动之后已被修改，保留现状。");
                if (Files.Exists(item.Source) && !Paths.Same(item.Source, item.Target))
                    throw new GuixuException("原位置已有同名项，未覆盖。");
                Directory.CreateDirectory(Path.GetDirectoryName(item.Source)!);
                MoveEntry(record, index, item.Target, item.Source, null);
                item.RestoredSignature = Files.Signature(item.Source);
                return item.Source;
            case OpKind.Copy:
                if (!Files.Exists(item.Target))
                    throw new GuixuException("副本已不在原处。");
                if (!SameEntry(item.Target, item.TargetSignature, item.Folder == true))
                    throw new GuixuException("副本已被修改，保留现状。");
                // 撤销复制不直接删副本，而是放进回收区，万一撤错了还能找回。
                item.RecycleId = RecycleEntryFor(record, index, item.Target).Id;
                return null;
            case OpKind.NewFolder:
                if (!Directory.Exists(item.Target))
                    throw new GuixuException("文件夹已不在原处。");
                if (Directory.EnumerateFileSystemEntries(item.Target).Any())
                    throw new GuixuException("文件夹里已有内容，保留。");
                Directory.Delete(item.Target);
                return null;
            case OpKind.NewFile or OpKind.Compress:
                if (!File.Exists(item.Target))
                    throw new GuixuException("文件已不在原处。");
                if (!SameEntry(item.Target, item.TargetSignature, false))
                    throw new GuixuException("文件已被修改，保留。");
                _ops.Delete(item.Target);
                return null;
            case OpKind.Extract:
                if (item.Folder == true)
                {
                    if (!Directory.Exists(item.Target))
                        throw new GuixuException("解压目录已不在原处。");
                    if (!SameEntry(item.Target, item.TargetSignature, true))
                        throw new GuixuException("解压目录已发生变化，保留现状。");
                    if (!Directory.EnumerateFileSystemEntries(item.Target).Any())
                    {
                        Directory.Delete(item.Target);
                        return null;
                    }
                    // 仅对“解压到子文件夹”整体发布的目录移入回收区；扁平解压新建的子目录若仍有保留文件则不回收。
                    if (!string.IsNullOrEmpty(item.TransferToken))
                    {
                        item.RecycleId = RecycleEntryFor(record, index, item.Target).Id;
                        return null;
                    }
                    throw new GuixuException("解压目录里仍有内容，保留现状。");
                }
                if (!File.Exists(item.Target))
                    throw new GuixuException("解压文件已不在原处。");
                if (!SameEntry(item.Target, item.TargetSignature, false))
                    throw new GuixuException("解压后的文件已被修改，保留现状。");
                _ops.Delete(item.Target);
                return null;
            case OpKind.Delete:
                var entry = Recycle.Get(item.RecycleId ?? "") ?? throw new GuixuException("回收区里已经没有这一项。");
                var back = Files.FreeTarget(Path.GetDirectoryName(item.Source)!, Path.GetFileName(item.Source), new HashSet<string>(), out var renamed);
                Directory.CreateDirectory(Path.GetDirectoryName(back)!);
                MoveEntry(record, index, entry.StoredPath, back, null);
                Recycle.Remove(entry.Id);
                item.RestoredSignature = Files.Signature(back);
                if (renamed)
                    item.Error = $"原位置已被占用，已恢复为“{Path.GetFileName(back)}”。";
                return back;
            case OpKind.Restore:
                if (!Files.Exists(item.Target))
                    throw new GuixuException("已不在恢复后的位置。");
                if (!SameEntry(item.Target, item.TargetSignature, item.Folder == true))
                    throw new GuixuException("恢复之后已被修改，保留现状。");
                // 放回原来的回收区条目：当初那次删除又可以撤销了，Ctrl+Z 一步步退回去的结果和直觉一致。
                item.RecycleId = RecycleEntryFor(record, index, item.Target, item.RecycleId).Id;
                return null;
            case OpKind.SystemBin:
                throw new GuixuException("已在 Windows 回收站里，请从那里还原。");
            default:
                throw new GuixuException("这一项不能撤销。");
        }
    }

    // ── 中断后的核对 ─────────────────────────────────────────

    /// <summary>启动时核对上次中断的操作。拿不准的标记为需要核对，现有文件全部保留。</summary>
    public List<TaskRecord> Recover()
    {
        var reports = new List<TaskRecord>();
        using var guard = new ProcessLock(_lockPath);
        foreach (var record in History())
        {
            var changed = false;
            for (var index = 0; index < record.Items.Count; index++)
            {
                var item = record.Items[index];
                if (item.Status == ItemStatus.Queued)
                {
                    item.Status = ItemStatus.Cancelled;
                    item.Error = "上次退出时尚未处理。";
                }
                else if (item.Status == ItemStatus.Pending)
                {
                    Settle(item, null);
                }
                else
                {
                    continue;
                }
                changed = true;
                Store.Save(record, index);
            }
            if (!changed)
                continue;
            record.Status = StatusOf(record);
            Store.Save(record);
            reports.Add(record);
        }
        return reports;
    }

    // ── 执行框架 ─────────────────────────────────────────────

    private delegate void Perform(TaskRecord record, int index, TaskItem item);

    private TaskRecord Run(string kind, string root, List<TaskItem> items, Perform perform,
        Action<int, int, string>? progress = null, TaskControl? control = null, string? origin = null)
    {
        using var guard = new ProcessLock(_lockPath);
        var record = new TaskRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Time = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Root = root,
            Kind = kind,
            Origin = origin,
            Status = "running",
            Items = items,
        };
        Store.Save(record);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.Status == OpStatus.Skipped)
                continue;
            if (control is not null && !Continue(control))
            {
                foreach (var remaining in items.Skip(index).Where(rest => rest.Status == ItemStatus.Queued))
                {
                    remaining.Status = ItemStatus.Cancelled;
                    remaining.Error = "用户取消，尚未处理。";
                }
                break;
            }
            progress?.Invoke(index, items.Count, DisplayName(item));
            item.Status = ItemStatus.Pending;
            Store.Save(record, index);
            try
            {
                perform(record, index, item);
                item.Status = OpStatus.Done;
                item.Stage = "done";
                if (item.Op is not OpKind.Purge && Files.Exists(item.Target))
                    item.TargetSignature = Files.Signature(item.Target);
            }
            catch (Exception exception) when (Errors.IsExpected(exception))
            {
                Settle(item, exception);
            }
            Store.Save(record, index);
            progress?.Invoke(index + 1, items.Count, DisplayName(item));
        }
        record.Status = StatusOf(record);
        Store.Save(record);
        OnTaskFinished?.Invoke(record, false);
        return record;
    }

    /// <summary>
    /// 一项操作出错（或中断）后，按磁盘现状判断它到底做到了哪一步：已完成、没做成（清理自己的临时文件），
    /// 还是两处都有、需要人工核对。
    /// </summary>
    private void Settle(TaskItem item, Exception? exception)
    {
        var error = exception is null ? "上次操作中断，" : "";
        string Text(string fallback) => exception is null ? error + fallback : Errors.Text(exception);
        switch (item.Op)
        {
            case OpKind.NewFolder or OpKind.NewFile:
                if (exception is null && Files.Exists(item.Target))
                    Done(item);
                else
                    Fail(item, Text("没有建成。"));
                break;
            case OpKind.Purge or OpKind.SystemBin:
                if (!Files.Exists(item.Source))
                {
                    if (item.RecycleId is not null)
                        Recycle.Remove(item.RecycleId);
                    Done(item);
                }
                else
                {
                    Fail(item, Text(item.Op == OpKind.SystemBin ? "没有放进 Windows 回收站，原处保留。" : "没有删除。"));
                }
                break;
            case OpKind.Copy or OpKind.Compress:
                if (item.Stage is "published" && Files.Exists(item.Target))
                {
                    Done(item);
                }
                else
                {
                    RemoveOwnPartial(item);
                    Fail(item, Text(item.Op == OpKind.Compress ? "压缩没有完成，已清理临时文件。" : "没有复制完成，已清理未完成的副本。"));
                }
                break;
            case OpKind.Extract:
                if (item.Folder == true && string.IsNullOrEmpty(item.TransferToken))
                {
                    if (exception is null && Directory.Exists(item.Target))
                        Done(item);
                    else
                        Fail(item, Text("解压目录没有建成。"));
                }
                else if (item.Stage is "published" && Files.Exists(item.Target))
                {
                    Done(item);
                }
                else
                {
                    RemoveOwnPartial(item);
                    Fail(item, Text("解压没有完成，已清理临时文件。"));
                }
                break;
            default:
                // 移动、改名、删除到回收区、恢复：都是把 Source 挪到 Target。
                var sourceExists = Files.Exists(item.Source);
                var targetExists = item.Target.Length > 0 && Files.Exists(item.Target);
                if (sourceExists && targetExists && Paths.Same(item.Source, item.Target))
                {
                    // 只改大小写的改名：两边是同一个文件，看名称现在是哪一个。
                    var actual = new DirectoryInfo(Path.GetDirectoryName(item.Target)!).EnumerateFileSystemInfos(Path.GetFileName(item.Target)).FirstOrDefault()?.Name;
                    if (actual == Path.GetFileName(item.Target))
                        Done(item);
                    else
                        Fail(item, Text("没有改名。"));
                }
                else if (!sourceExists && targetExists)
                {
                    Done(item);
                }
                else if (sourceExists && !targetExists)
                {
                    RemoveOwnPartial(item);
                    Fail(item, Text("原文件保留，可以重试。"));
                }
                else if (sourceExists && targetExists)
                {
                    item.Status = ItemStatus.NeedsAttention;
                    item.Error = Text("两处都有内容，均已保留，请核对。");
                }
                else
                {
                    item.Status = ItemStatus.NeedsAttention;
                    item.Error = Text("两处都找不到，请检查磁盘是否已断开。");
                }
                if (item.Op == OpKind.Delete && item.RecycleId is not null)
                {
                    // 回收区清单要和磁盘一致：移进去了就要有条目，没移进去就不能有。
                    if (item.Status == OpStatus.Done)
                        EnsureRecycleEntry(item);
                    else if (item.Status == ItemStatus.Failed)
                        Recycle.Remove(item.RecycleId);
                }
                if (item.Op == OpKind.Restore && item.Status == OpStatus.Done && item.RecycleId is not null)
                    Recycle.Remove(item.RecycleId);
                break;
        }

        void Done(TaskItem done)
        {
            done.Status = OpStatus.Done;
            done.Stage = "done";
            done.Error = exception is null ? "已核对中断的操作。" : "";
            if (done.Target.Length > 0 && Files.Exists(done.Target))
                done.TargetSignature = Files.Signature(done.Target);
        }

        static void Fail(TaskItem failed, string message)
        {
            failed.Status = ItemStatus.Failed;
            failed.Error = message;
        }
    }

    public static string StatusOf(TaskRecord record)
    {
        var states = record.Items.Select(item => item.Status).ToHashSet();
        if (states.Overlaps([ItemStatus.Pending, ItemStatus.Queued]))
            return "interrupted";
        if (states.Contains(ItemStatus.NeedsAttention))
            return "needs_attention";
        var acted = states.Where(state => state is not OpStatus.Skipped).ToHashSet();
        if (acted.Count == 0)
            return "skipped";
        if (acted.SetEquals([ItemStatus.Undone]))
            return "undone";
        if (acted.Contains(ItemStatus.Failed) || acted.Contains(ItemStatus.Cancelled))
            return acted.Overlaps([OpStatus.Done, ItemStatus.Undone]) ? "partial" : "failed";
        return "completed";
    }

    // ── 具体动作 ─────────────────────────────────────────────

    private TaskRecord Transfer(string kind, IEnumerable<string> paths, string destination, Collision collision,
        Action<int, int, string>? progress, TaskControl? control, PhaseCallback? phase, string? origin)
    {
        var folder = ExistingFolder(destination);
        var reserved = new HashSet<string>();
        var items = new List<TaskItem>();
        foreach (var path in Distinct(paths))
        {
            var isFolder = Directory.Exists(path);
            var name = Path.GetFileName(path);
            var item = Item(kind, path, Path.Combine(folder, name), isFolder);
            items.Add(item);
            if (!Files.Exists(path))
            {
                Skip(item, "已经不存在。");
                continue;
            }
            if (isFolder && !Files.IsLink(path) && Paths.IsRelativeTo(folder, path))
            {
                Skip(item, "不能把文件夹放进它自己里面。");
                continue;
            }
            if (kind == OpKind.Move && Paths.Same(Path.GetDirectoryName(path)!, folder))
            {
                Skip(item, "已经在这个文件夹里。");
                continue;
            }
            if (Files.Exists(item.Target) || reserved.Contains(item.Target.ToLowerInvariant()))
            {
                if (collision == Collision.Skip)
                {
                    Skip(item, "目标位置已有同名项，已跳过。");
                    continue;
                }
                item.Target = Files.FreeTarget(folder, name, reserved, out _);
                item.Conflict = "重名，已编号";
            }
            else
            {
                reserved.Add(item.Target.ToLowerInvariant());
            }
            item.Signature = Files.Signature(path);
        }
        return Run(kind, folder, items, (record, index, item) =>
        {
            // 预览之后源头又被改过：不动它。
            if (item.Folder != true && !Files.SameSignature(Files.Signature(item.Source), item.Signature))
                throw new GuixuException("文件在操作开始后发生了变化，未处理。");
            if (Files.Exists(item.Target))
                throw Errors.Exists(item.Target);
            if (kind == OpKind.Move)
                MoveEntry(record, index, item.Source, item.Target, phase);
            else
                CopyEntry(record, index, item.Source, item.Target, phase);
        }, progress, control, origin);
    }

    /// <summary>
    /// 把文件或文件夹从 source 挪到 target（target 不能已存在）。同盘直接改位置；跨盘时文件走整理引擎的复制核对流程，
    /// 文件夹先整个复制到目标旁边的临时文件夹、逐个文件核对，再改名发布，最后删除源文件夹。
    /// </summary>
    private void MoveEntry(TaskRecord record, int index, string source, string target, PhaseCallback? phase)
    {
        MoveEntryCore(record, index, source, target, phase);
        FollowTags(source, target);
    }

    private void MoveEntryCore(TaskRecord record, int index, string source, string target, PhaseCallback? phase)
    {
        var context = Context(record, index, phase);
        if (Files.IsLink(source))
        {
            try
            {
                _ops.RenameExclusive(source, target);
            }
            catch (CrossVolumeException)
            {
                throw new GuixuException("链接不能跨盘移动。");
            }
            return;
        }
        if (!Directory.Exists(source))
        {
            _ops.MoveExclusive(source, target, context);
            return;
        }
        try
        {
            _ops.RenameExclusive(source, target);
        }
        catch (CrossVolumeException)
        {
            RefuseLinksInside(source);
            var temporary = Temporary(target, context.Token);
            context.Journal("copying", temporary);
            CopyTree(source, temporary, context);
            context.Journal("verified", temporary);
            _ops.RenameExclusive(temporary, target);
            context.Journal("published", temporary);
            _ops.DeleteTree(source);
            context.Journal("source_removed", temporary);
        }
    }

    private void CopyEntry(TaskRecord record, int index, string source, string target, PhaseCallback? phase)
    {
        if (Files.IsLink(source))
            throw new GuixuException("链接没有复制。");
        var context = Context(record, index, phase);
        var temporary = Temporary(target, context.Token);
        context.Journal("copying", temporary);
        if (Directory.Exists(source))
        {
            RefuseLinksInside(source);
            CopyTree(source, temporary, context);
        }
        else
        {
            _ops.CopyFileVerified(source, temporary, context);
        }
        context.Journal("verified", temporary);
        _ops.RenameExclusive(temporary, target);
        context.Journal("published", temporary);
    }

    /// <summary>逐个文件复制整个文件夹并核对；任何一个文件出错都删掉已经复制的部分。</summary>
    private void CopyTree(string source, string destination, TransferContext context)
    {
        if (Files.Exists(destination))
            throw Errors.Exists(destination);
        try
        {
            CopyTreeInto(source, destination, context);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            try
            {
                if (Directory.Exists(destination))
                    _ops.DeleteTree(destination);
            }
            catch (Exception cleanup) when (Errors.IsExpected(cleanup))
            {
            }
            throw;
        }
    }

    private void CopyTreeInto(string source, string destination, TransferContext context)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            _ops.CopyFileVerified(file, Path.Combine(destination, Path.GetFileName(file)), context);
        foreach (var folder in Directory.EnumerateDirectories(source))
            CopyTreeInto(folder, Path.Combine(destination, Path.GetFileName(folder)), context);
        Directory.SetLastWriteTimeUtc(destination, Directory.GetLastWriteTimeUtc(source));
    }

    /// <summary>跨盘移动或复制文件夹时，里面的链接没有安全的处理办法（跟随会复制别处的内容，不跟随会丢失），所以整体拒绝。</summary>
    private static void RefuseLinksInside(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        if (new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).Any(entry => (entry.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new GuixuException("文件夹里有链接，跨盘移动或复制时没有处理。");
    }

    private void MoveToRecycle(TaskRecord record, int index, TaskItem item)
    {
        string slot, id;
        try
        {
            (slot, id) = Recycle.NewSlot(item.Source);
        }
        catch (GuixuException unusable) when (_systemBin is not null)
        {
            // 这个位置建不了归序回收区（例如磁盘根目录不允许写入）：退而放进 Windows 回收站，仍能在那里还原。
            // Windows 回收站也收不了时不删，说明原因，由用户决定是否彻底删除。
            if (_systemBin.Refusal(item.Source, RecycleArea.SizeOf(item.Source)) is { } refusal)
                throw new GuixuException($"{unusable.Message.TrimEnd('。')}；Windows 回收站也不能用：{refusal}");
            item.Op = OpKind.SystemBin;
            Store.Save(record, index);
            _systemBin.Send(item.Source);
            if (Files.Exists(item.Source))
                throw new GuixuException("Windows 回收站没有收下，原处保留。");
            ForgetTags(item.Source);
            return;
        }
        item.RecycleId = id;
        item.Target = Path.Combine(slot, Path.GetFileName(item.Source));
        // 先登记条目再移动：中断后核对时按磁盘现状决定留下还是去掉这个条目。
        Recycle.Add(EntryFor(item, record.Id, RecycleArea.SizeOf(item.Source)));
        Store.Save(record, index);
        MoveEntry(record, index, item.Source, item.Target, null);
    }

    /// <summary>把 path 放进回收区并返回条目（撤销复制、撤销恢复时用）。reuseId 不为空且回收区里没有这一条时沿用它。</summary>
    private RecycleEntry RecycleEntryFor(TaskRecord record, int index, string path, string? reuseId = null)
    {
        var (slot, id) = Recycle.NewSlot(path, reuseId is not null && Recycle.Get(reuseId) is null ? reuseId : null);
        var stored = Path.Combine(slot, Path.GetFileName(path));
        var entry = new RecycleEntry
        {
            Id = id, OriginalPath = path, StoredPath = stored, Name = Path.GetFileName(path), Folder = Directory.Exists(path),
            Size = RecycleArea.SizeOf(path), Deleted = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, TaskId = record.Id,
        };
        Recycle.Add(entry);
        try
        {
            MoveEntry(record, index, path, stored, null);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (Files.Exists(path) && !Files.Exists(stored))
                Recycle.Remove(id);
            throw;
        }
        return entry;
    }

    private void EnsureRecycleEntry(TaskItem item)
    {
        if (Recycle.Get(item.RecycleId!) is null)
            Recycle.Add(EntryFor(item, null, RecycleArea.SizeOf(item.Target)));
    }

    private static RecycleEntry EntryFor(TaskItem item, string? taskId, long size) => new()
    {
        Id = item.RecycleId!, OriginalPath = item.Source, StoredPath = item.Target, Name = Path.GetFileName(item.Source),
        Folder = item.Folder == true, Size = size, Deleted = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, TaskId = taskId,
    };

    private void DeleteForever(string path)
    {
        if (Directory.Exists(path) && !Files.IsLink(path))
            _ops.DeleteTree(path);
        else if (Directory.Exists(path))
            Directory.Delete(path);
        else
            _ops.Delete(path);
        ForgetTags(path);
    }

    private void FollowTags(string source, string target)
    {
        if (_tags is null)
            return;
        try
        {
            _tags.Follow([(source, target)]);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
        }
    }

    private void ForgetTags(string path)
    {
        if (_tags is null)
            return;
        try
        {
            _tags.Forget(path);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
        }
    }

    /// <summary>只清理这一项自己留下的临时文件或文件夹，同目录下别的 .part 不动。</summary>
    private void RemoveOwnPartial(TaskItem item)
    {
        var temporary = item.Temporary;
        if (string.IsNullOrEmpty(temporary) || string.IsNullOrEmpty(item.TransferToken))
            return;
        if (Path.GetFileName(temporary) != $".guixu-{item.TransferToken}.part")
            return;
        try
        {
            if (Directory.Exists(temporary))
                _ops.DeleteTree(temporary);
            else if (File.Exists(temporary))
                _ops.Delete(temporary);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
        }
    }

    // ── 小工具 ───────────────────────────────────────────────

    private string? Template(string extension)
    {
        if (extension.Length == 0 || !Directory.Exists(TemplatesFolder))
            return null;
        return Directory.EnumerateFiles(TemplatesFolder).FirstOrDefault(file => Files.Extension(Path.GetFileName(file)) == extension);
    }

    private static string Temporary(string target, string token) => Path.Combine(Path.GetDirectoryName(target)!, $".guixu-{token}.part");

    private TransferContext Context(TaskRecord record, int index, PhaseCallback? phase)
    {
        var item = record.Items[index];
        var token = Guid.NewGuid().ToString("N");
        item.TransferToken = token;
        return new TransferContext(token, (stage, temporary) =>
        {
            item.Stage = stage;
            item.Temporary = temporary;
            Store.Save(record, index);
        }, phase, digest => item.Digest = digest);
    }

    /// <summary>文件比完整签名（大小、时间、身份）；文件夹只比身份，里面的内容变了也算同一个文件夹。</summary>
    private static bool SameEntry(string path, long[]? expected, bool folder)
    {
        if (expected is null || expected.Length != 4)
            return false;
        var stat = Files.Stat(path);
        if (folder)
            return stat.IsDirectory && stat.Device == expected[2] && stat.FileId == expected[3];
        return !stat.IsDirectory && Files.SameSignature(stat.Signature, expected);
    }

    private static TaskItem Item(string op, string source, string target, bool folder, long[]? signature = null) => new()
    {
        Op = op, Source = source, Target = target, Folder = folder, Signature = signature ?? [], Status = ItemStatus.Queued,
    };

    private static TaskItem Skip(TaskItem item, string reason)
    {
        item.Status = OpStatus.Skipped;
        item.Error = reason;
        return item;
    }

    private static string DisplayName(TaskItem item) =>
        Path.GetFileName(item.Source.Length > 0 ? item.Source : item.Target);

    private static IEnumerable<string> Distinct(IEnumerable<string> paths) =>
        paths.Select(path => Path.GetFullPath(path).TrimEnd('\\')).DistinctBy(path => path.ToLowerInvariant());

    private static string ExistingFolder(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
            throw new GuixuException($"文件夹不存在：{full}");
        return full;
    }

    private static string ExistingEntry(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (!Files.Exists(full))
            throw new GuixuException($"文件或文件夹不存在：{full}");
        return full;
    }

    private static bool Continue(TaskControl control)
    {
        try
        {
            control.Checkpoint();
            return true;
        }
        catch (TaskCancelledException)
        {
            return false;
        }
    }

    private static void AddPathToZip(
        ZipArchive archive,
        string sourcePath,
        string prefix,
        HashSet<string> usedEntries,
        string skipTempPath,
        string skipTargetPath)
    {
        if (Files.IsLink(sourcePath))
            return;
        if (Paths.Same(sourcePath, skipTempPath) || Paths.Same(sourcePath, skipTargetPath))
            return;

        var name = Path.GetFileName(sourcePath.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(name))
            return;

        var entryName = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
        if (Directory.Exists(sourcePath))
        {
            var hasChildren = false;
            foreach (var child in Directory.EnumerateFileSystemEntries(sourcePath))
            {
                hasChildren = true;
                AddPathToZip(archive, child, entryName, usedEntries, skipTempPath, skipTargetPath);
            }
            if (!hasChildren)
            {
                var dirEntry = entryName + "/";
                if (usedEntries.Add(dirEntry))
                    archive.CreateEntry(dirEntry);
            }
            return;
        }

        if (!File.Exists(sourcePath))
            return;
        var uniqueEntry = entryName;
        var suffix = 2;
        while (!usedEntries.Add(uniqueEntry))
        {
            var dirPart = Path.GetDirectoryName(entryName)?.Replace('\\', '/');
            var filePart = Path.GetFileName(entryName);
            var numbered = $"{Files.Stem(filePart)} ({suffix++}){Files.Suffix(filePart)}";
            uniqueEntry = string.IsNullOrEmpty(dirPart) ? numbered : $"{dirPart}/{numbered}";
        }
        var entry = archive.CreateEntry(uniqueEntry, CompressionLevel.Optimal);
        try
        {
            entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTimeUtc(sourcePath), TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
        }
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = entry.Open();
        input.CopyTo(output);
    }

    private static string NormalizeSafeZipRelativePath(string rawEntryName, bool isDirectory)
    {
        if (Path.IsPathRooted(rawEntryName) || rawEntryName.StartsWith('/') || rawEntryName.StartsWith('\\'))
            throw new GuixuException("压缩包包含绝对路径，已拒绝解压。");
        var parts = rawEntryName.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return "";
        var clean = new List<string>(parts.Length);
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part is "." or ".." || part.Contains(':'))
                throw new GuixuException("压缩包包含不安全的路径（可能存在路径穿越），已拒绝解压。");
            clean.Add(Names.Check(part));
        }
        return Path.Combine([.. clean]);
    }

    private static void EnsureNoLinksInExtractPath(string targetPath, string baseFolder, string resolvedBase)
    {
        for (var cur = targetPath;
             !string.IsNullOrEmpty(cur) && !Paths.Same(cur, baseFolder) && Paths.IsRelativeTo(cur, baseFolder);
             cur = Path.GetDirectoryName(cur))
        {
            if (Files.Exists(cur) && Files.IsLink(cur))
                throw new GuixuException("目标路径包含链接，已拒绝解压。");
        }
        var resolved = Paths.Resolve(targetPath);
        if (!Paths.IsRelativeTo(resolved, resolvedBase))
            throw new GuixuException("目标路径超出选定文件夹（包含链接），已拒绝解压。");
    }

    private static void ExtractZipEntryExclusive(ZipArchiveEntry entry, string targetPath)
    {
        try
        {
            using var input = entry.Open();
            using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new GuixuException("压缩包条目损坏或使用了不受支持的加密/压缩格式。");
        }
        if (entry.LastWriteTime.Year >= 1980)
        {
            try { File.SetLastWriteTimeUtc(targetPath, entry.LastWriteTime.UtcDateTime); }
            catch (Exception) { }
        }
    }
}
