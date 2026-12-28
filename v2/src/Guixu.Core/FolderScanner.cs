using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Guixu.Core;

/// <summary>被托管文件夹内已有的一个用户分类子目录及其内容概况。</summary>
public sealed class FolderCategoryInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("file_count")] public int FileCount { get; set; }
    [JsonPropertyName("sample_files")] public List<string> SampleFiles { get; set; } = [];
    [JsonPropertyName("dominant_types")] public List<string> DominantTypes { get; set; } = [];
    [JsonPropertyName("summary")] public string? Summary { get; set; }

    public FolderCategoryInfo Clone() => new()
    {
        Name = Name,
        FileCount = FileCount,
        SampleFiles = [.. SampleFiles],
        DominantTypes = [.. DominantTypes],
        Summary = Summary,
    };
}

/// <summary>对某个文件夹执行只读结构扫描后的快照：记录已有分类子目录、代表文件、类型分布与 AI 理解摘要。</summary>
public sealed class FolderStructureSnapshot
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("scanned_at")] public string ScannedAt { get; set; } = "";
    [JsonPropertyName("has_existing_categories")] public bool HasExistingCategories { get; set; }
    [JsonPropertyName("root_file_count")] public int RootFileCount { get; set; }
    [JsonPropertyName("total_file_count")] public int TotalFileCount { get; set; }
    [JsonPropertyName("root_sample_files")] public List<string> RootSampleFiles { get; set; } = [];
    [JsonPropertyName("subfolders")] public List<FolderCategoryInfo> Subfolders { get; set; } = [];
    [JsonPropertyName("local_summary")] public string LocalSummary { get; set; } = "";
    [JsonPropertyName("ai_summary")] public string? AiSummary { get; set; }
    [JsonPropertyName("suggested_description")] public string? SuggestedDescription { get; set; }
    [JsonPropertyName("used_ai")] public bool UsedAi { get; set; }
}

/// <summary>
/// 文件夹只读结构扫描器：设置被托管文件夹或自动分类前，先扫描目录里已有的子文件夹与文件组织结构，
/// 优先识别并保留用户既有的分类方式（不改动磁盘，不跨目录链接）。
/// </summary>
public static class FolderStructureScanner
{
    private const int MaxFilesPerSubtree = 1500;

    public static FolderStructureSnapshot Scan(
        string folderPath,
        int maxSubfolders = 24,
        int maxSamplesPerFolder = 6,
        IReadOnlyList<FolderCategoryInfo>? existingSummaries = null)
    {
        var resolved = Path.GetFullPath(folderPath);
        var snapshot = new FolderStructureSnapshot
        {
            Path = resolved,
            ScannedAt = DateTime.Now.ToString("O"),
        };
        if (!Directory.Exists(resolved))
        {
            snapshot.LocalSummary = "目标文件夹当前尚未创建，保存后将按你的描述与规则组织。";
            return snapshot;
        }

        var summaryMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (existingSummaries is not null)
        {
            foreach (var item in existingSummaries)
            {
                if (!string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.Summary))
                    summaryMap[item.Name] = item.Summary.Trim();
            }
        }

        var rootDir = new DirectoryInfo(resolved);
        var rootFiles = new List<FileInfo>();
        try
        {
            foreach (var f in rootDir.EnumerateFiles())
            {
                if (IsIgnoredEntry(f.Name, f.Attributes))
                    continue;
                rootFiles.Add(f);
            }
        }
        catch (Exception ex) when (Errors.IsExpected(ex))
        {
        }

        snapshot.RootFileCount = rootFiles.Count;
        snapshot.RootSampleFiles = [.. rootFiles.OrderByDescending(f => f.LastWriteTimeUtc).Take(8).Select(f => f.Name)];

        var totalFiles = rootFiles.Count;
        var subfolders = new List<FolderCategoryInfo>();
        try
        {
            var topDirs = rootDir.EnumerateDirectories()
                .Where(d => !IsIgnoredEntry(d.Name, d.Attributes))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Take(maxSubfolders)
                .ToList();

            foreach (var sub in topDirs)
            {
                var cat = ScanCategory(sub, maxSamplesPerFolder);
                if (summaryMap.TryGetValue(cat.Name, out var savedSummary))
                    cat.Summary = savedSummary;
                subfolders.Add(cat);
                totalFiles += cat.FileCount;
            }
        }
        catch (Exception ex) when (Errors.IsExpected(ex))
        {
        }

        snapshot.Subfolders = subfolders;
        snapshot.HasExistingCategories = subfolders.Count > 0;
        snapshot.TotalFileCount = totalFiles;
        snapshot.LocalSummary = BuildLocalSummary(snapshot);
        return snapshot;
    }

    private static FolderCategoryInfo ScanCategory(DirectoryInfo dir, int maxSamples)
    {
        var count = 0;
        var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var samples = new List<(string Name, DateTime Mtime)>();
        var queue = new Queue<(DirectoryInfo Dir, int Depth)>();
        queue.Enqueue((dir, 0));

        while (queue.Count > 0 && count < MaxFilesPerSubtree)
        {
            var (current, depth) = queue.Dequeue();
            try
            {
                foreach (var f in current.EnumerateFiles())
                {
                    if (IsIgnoredEntry(f.Name, f.Attributes))
                        continue;
                    count++;
                    var group = FileGroups.Of(Files.Extension(f.Name));
                    typeCounts[group] = typeCounts.TryGetValue(group, out var c) ? c + 1 : 1;
                    if (samples.Count < maxSamples * 4)
                        samples.Add((f.Name, f.LastWriteTimeUtc));
                    if (count >= MaxFilesPerSubtree)
                        break;
                }
                if (depth < 2 && count < MaxFilesPerSubtree)
                {
                    foreach (var child in current.EnumerateDirectories().Take(20))
                    {
                        if (!IsIgnoredEntry(child.Name, child.Attributes))
                            queue.Enqueue((child, depth + 1));
                    }
                }
            }
            catch (Exception ex) when (Errors.IsExpected(ex))
            {
            }
        }

        var topTypes = typeCounts.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key).ToList();
        var topSamples = samples.OrderByDescending(s => s.Mtime).Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(maxSamples).ToList();
        return new FolderCategoryInfo
        {
            Name = dir.Name,
            FileCount = count,
            SampleFiles = topSamples,
            DominantTypes = topTypes,
        };
    }

    private static bool IsIgnoredEntry(string name, FileAttributes attrs) =>
        Files.IsIgnoredSystemOrTemp(name)
        || name.StartsWith(".guixu-", StringComparison.OrdinalIgnoreCase)
        || (attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0;

    private static string BuildLocalSummary(FolderStructureSnapshot snap)
    {
        if (snap.Subfolders.Count == 0)
        {
            return snap.RootFileCount == 0
                ? "空文件夹，尚无已有分类子目录；可根据你的自然语言描述或规则建立分类。"
                : $"根目录现有 {snap.RootFileCount} 个文件，暂无子目录；建议填写自然语言描述指导分类。";
        }
        var preview = string.Join("、", snap.Subfolders.Take(6).Select(s => $"{s.Name}（{s.FileCount}项）"));
        var more = snap.Subfolders.Count > 6 ? $" 等 {snap.Subfolders.Count} 个" : "";
        return $"已识别 {snap.Subfolders.Count} 个现有分类目录：{preview}{more}（共 {snap.TotalFileCount} 个文件），将优先沿用已有目录结构。";
    }
}

/// <summary>
/// 文件只读预读取器：在自动分类前安全预读文本/代码、Office OpenXML、PDF 标题与文本、图片尺寸与 ZIP 目录清单，
/// 共享读不锁文件，帮助 AI 与本地匹配器结合内容而非仅凭文件名做判断。
/// </summary>
public static partial class FilePreReader
{
    private const long MaxFileBytes = 25L * 1024 * 1024;
    private static readonly HashSet<string> PlainTextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "csv", "tsv", "json", "xml", "yaml", "yml",
        "ini", "cfg", "conf", "log", "cs", "py", "js", "ts", "jsx", "tsx",
        "html", "htm", "css", "sql", "sh", "ps1", "bat", "java", "c", "cpp", "h", "go", "rs",
        "tex", "typ", "toml",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();

    [GeneratedRegex(@"/(Title|Subject|Author|Keywords)\s*(?:\(((?:\\.|[^)\\]){1,240})\)|<([0-9A-Fa-f]{4,480})>)", RegexOptions.CultureInvariant)]
    private static partial Regex PdfInfoField();

    [GeneratedRegex(@"\(([^()\\\r\n]{3,160})\)\s*Tj", RegexOptions.CultureInvariant)]
    private static partial Regex PdfTextOperator();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int MultiByteToWideChar(uint codePage, uint dwFlags, byte* lpMultiByteStr, int cbMultiByte, char* lpWideCharStr, int cchWideChar);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _remaining = maxBytes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0)
                return 0;
            var toRead = (int)Math.Min(count, _remaining);
            var n = inner.Read(buffer, offset, toRead);
            _remaining -= n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
                return 0;
            var slice = buffer.Length > _remaining ? buffer[..(int)_remaining] : buffer;
            var n = inner.Read(slice);
            _remaining -= n;
            return n;
        }
    }

    public static string? Read(string filePath, int maxChars = 600)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                return null;
            var ext = Files.Extension(info.Name);
            if (PlainTextExts.Contains(ext))
                return ReadPlainText(filePath, maxChars);
            if (ext is "docx" or "pptx" or "xlsx")
                return ReadOpenXml(filePath, ext, maxChars);
            if (ext == "pdf")
                return ReadPdfHint(filePath, maxChars);
            if (ext == "zip")
                return ReadZipManifest(filePath, maxChars);
            if (ext is "png" or "jpg" or "jpeg" or "gif" or "bmp" or "webp")
                return ReadImageHeader(filePath, ext);
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? ReadPreviewTag(string filePath, int maxChars = 140)
    {
        var full = Read(filePath, maxChars + 20);
        if (string.IsNullOrWhiteSpace(full))
            return null;
        return full.Length <= maxChars ? full : full[..maxChars] + "…";
    }

    private static string? ReadPlainText(string filePath, int maxChars)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[Math.Min(6144, stream.Length)];
        var read = stream.Read(buf, 0, buf.Length);
        if (read <= 0)
            return null;

        // UTF-16 BOM 支持
        if (read >= 2 && buf[0] == 0xFF && buf[1] == 0xFE)
            return Clean(Encoding.Unicode.GetString(buf, 2, read - 2), maxChars);
        if (read >= 2 && buf[0] == 0xFE && buf[1] == 0xFF)
            return Clean(Encoding.BigEndianUnicode.GetString(buf, 2, read - 2), maxChars);

        var start = read >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF ? 3 : 0;
        var probe = Math.Min(read, 512);
        for (var i = start; i < probe; i++)
        {
            if (buf[i] == 0)
                return null;
        }
        var len = read - start;
        if (len <= 0)
            return null;
        string text;
        try
        {
            text = StrictUtf8.GetString(buf, start, len);
        }
        catch (DecoderFallbackException)
        {
            // 中文 Windows 常见 GBK/CP936 文本：经 Win32 MultiByteToWideChar 原生解码（AOT 零依赖）
            text = DecodeCodePage(936, buf.AsSpan(start, len)) ?? Encoding.UTF8.GetString(buf, start, len);
        }
        return Clean(text, maxChars);
    }

    private static unsafe string? DecodeCodePage(uint codePage, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return null;
        fixed (byte* pSrc = bytes)
        {
            var needed = MultiByteToWideChar(codePage, 0, pSrc, bytes.Length, null, 0);
            if (needed <= 0)
                return null;
            var chars = new char[needed];
            fixed (char* pDst = chars)
            {
                var written = MultiByteToWideChar(codePage, 0, pSrc, bytes.Length, pDst, chars.Length);
                return written > 0 ? new string(chars, 0, written) : null;
            }
        }
    }

    private static string? ReadOpenXml(string filePath, string ext, int maxChars)
    {
        const long maxWorkbookBytes = 256 * 1024;
        const long maxEntryBytes = 512 * 1024;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var sb = new StringBuilder(maxChars + 64);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = 512 * 1024,
            MaxCharactersFromEntities = 1024,
        };
        if (ext == "xlsx" && zip.GetEntry("xl/workbook.xml") is { Length: <= 2 * 1024 * 1024 } wb)
        {
            var sheets = new List<string>();
            try
            {
                using var ws = wb.Open();
                using var boundedWb = new BoundedReadStream(ws, maxWorkbookBytes);
                using var wr = XmlReader.Create(boundedWb, settings);
                var wbNodes = 0;
                while (wbNodes < 5000 && sheets.Count < 8 && wr.Read())
                {
                    wbNodes++;
                    if (wr.NodeType == XmlNodeType.Element && wr.LocalName == "sheet")
                    {
                        var name = wr.GetAttribute("name");
                        if (!string.IsNullOrWhiteSpace(name))
                            sheets.Add(name.Trim());
                    }
                }
            }
            catch (XmlException)
            {
            }
            if (sheets.Count > 0)
                sb.Append("工作表：").Append(string.Join("、", sheets)).Append("；");
        }

        var entryNames = ext switch
        {
            "docx" => new[] { "word/document.xml" },
            "xlsx" => new[] { "xl/sharedStrings.xml" },
            "pptx" => [.. zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .Select(e => e.FullName)],
            _ => Array.Empty<string>(),
        };

        foreach (var name in entryNames)
        {
            var entry = zip.GetEntry(name);
            if (entry is null || entry.Length > 8 * 1024 * 1024)
                continue;
            try
            {
                using var entryStream = entry.Open();
                using var bounded = new BoundedReadStream(entryStream, maxEntryBytes);
                using var reader = XmlReader.Create(bounded, settings);
                var nodes = 0;
                while (nodes < 20000 && reader.Read())
                {
                    nodes++;
                    if (reader.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(reader.Value))
                    {
                        if (sb.Length > 0)
                            sb.Append(' ');
                        sb.Append(reader.Value.Trim());
                        if (sb.Length >= maxChars * 2)
                            break;
                    }
                }
            }
            catch (XmlException)
            {
                // 有界流在达到上限处截断 XML 时保留已提取到的前段摘要文本
            }
            if (sb.Length >= maxChars * 2)
                break;
        }
        return Clean(sb.ToString(), maxChars);
    }

    private static string? ReadPdfHint(string filePath, int maxChars)
    {
        const int headSize = 128 * 1024;
        const int tailSize = 64 * 1024;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var headBuf = new byte[Math.Min(headSize, stream.Length)];
        var headRead = stream.Read(headBuf, 0, headBuf.Length);
        if (headRead < 5 || headBuf[0] != '%' || headBuf[1] != 'P' || headBuf[2] != 'D' || headBuf[3] != 'F')
            return null;

        var latin = Encoding.Latin1.GetString(headBuf, 0, headRead);
        if (stream.Length > headSize)
        {
            var tailLen = (int)Math.Min(tailSize, stream.Length - headSize);
            stream.Seek(-tailLen, SeekOrigin.End);
            var tailBuf = new byte[tailLen];
            var tailRead = stream.Read(tailBuf, 0, tailBuf.Length);
            if (tailRead > 0)
                latin += "\n" + Encoding.Latin1.GetString(tailBuf, 0, tailRead);
        }

        var parts = new List<string>();
        foreach (Match m in PdfInfoField().Matches(latin))
        {
            var key = m.Groups[1].Value;
            var val = m.Groups[2].Success ? UnescapePdfLiteral(m.Groups[2].Value) : DecodePdfHex(m.Groups[3].Value);
            if (!string.IsNullOrWhiteSpace(val))
                parts.Add($"{key}:{val.Trim()}");
            if (parts.Count >= 4)
                break;
        }
        if (parts.Count == 0)
        {
            foreach (Match m in PdfTextOperator().Matches(latin))
            {
                var val = UnescapePdfLiteral(m.Groups[1].Value).Trim();
                if (val.Length >= 3)
                    parts.Add(val);
                if (parts.Count >= 12)
                    break;
            }
        }
        return parts.Count == 0 ? null : Clean(string.Join(" | ", parts), maxChars);
    }

    private static string UnescapePdfLiteral(string raw)
    {
        var bytes = new List<byte>(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                var next = raw[++i];
                switch (next)
                {
                    case 'n': bytes.Add(0x0A); break;
                    case 'r': bytes.Add(0x0D); break;
                    case 't': bytes.Add(0x09); break;
                    case 'b': bytes.Add(0x08); break;
                    case 'f': bytes.Add(0x0C); break;
                    case '(': case ')': case '\\': bytes.Add((byte)next); break;
                    case '\r':
                        if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                        break;
                    case '\n': break;
                    default:
                        if (next >= '0' && next <= '7')
                        {
                            var val = next - '0';
                            for (var d = 0; d < 2 && i + 1 < raw.Length && raw[i + 1] >= '0' && raw[i + 1] <= '7'; d++)
                                val = val * 8 + (raw[++i] - '0');
                            bytes.Add((byte)(val & 0xFF));
                        }
                        else
                        {
                            bytes.Add((byte)(next & 0xFF));
                        }
                        break;
                }
            }
            else
            {
                bytes.Add((byte)(ch & 0xFF));
            }
        }
        if (bytes.Count == 0)
            return "";
        var arr = bytes.ToArray();
        string decoded;
        if (arr.Length >= 2 && arr[0] == 0xFE && arr[1] == 0xFF)
            decoded = Encoding.BigEndianUnicode.GetString(arr, 2, arr.Length - 2);
        else if (arr.Length >= 2 && arr[0] == 0xFF && arr[1] == 0xFE)
            decoded = Encoding.Unicode.GetString(arr, 2, arr.Length - 2);
        else
        {
            var filtered = arr.Where(b => b != 0).ToArray();
            if (filtered.Length == 0)
                return "";
            try
            {
                decoded = StrictUtf8.GetString(filtered);
            }
            catch (DecoderFallbackException)
            {
                decoded = DecodeCodePage(936, filtered) ?? Encoding.Latin1.GetString(filtered);
            }
        }
        return NormalizeDecodedPdfText(decoded);
    }

    private static string NormalizeDecodedPdfText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\0')
                continue;
            sb.Append(ch < 0x20 ? ' ' : ch);
        }
        return sb.ToString();
    }

    private static string DecodePdfHex(string hex)
    {
        if (hex.Length % 2 != 0)
            hex += "0";
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), System.Globalization.NumberStyles.HexNumber, null, out bytes[i]))
                return "";
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? ReadZipManifest(string filePath, int maxChars)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName).Take(12).ToList();
        if (files.Count == 0)
            return null;
        return Clean($"压缩包共 {zip.Entries.Count} 项，内含：{string.Join("、", files)}", maxChars);
    }

    private static string? ReadImageHeader(string filePath, string ext)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[Math.Min(64 * 1024, stream.Length)];
        var read = stream.Read(buf, 0, buf.Length);
        int width = 0, height = 0;
        if (ext == "png" && read >= 24 && buf[0] == 0x89 && buf[1] == 0x50 && buf[2] == 0x4E && buf[3] == 0x47)
        {
            width = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(20, 4));
        }
        else if (ext == "gif" && read >= 10 && buf[0] == 'G' && buf[1] == 'I' && buf[2] == 'F')
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(8, 2));
        }
        else if (ext == "bmp" && read >= 26 && buf[0] == 'B' && buf[1] == 'M')
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(18, 4));
            height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(22, 4)));
        }
        else if (ext is "jpg" or "jpeg" && read >= 4 && buf[0] == 0xFF && buf[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < read)
            {
                if (buf[i] != 0xFF)
                    break;
                var marker = buf[i + 1];
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    height = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(i + 5, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(i + 7, 2));
                    break;
                }
                var segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(i + 2, 2));
                if (segLen < 2)
                    break;
                i += 2 + segLen;
            }
        }
        if (width <= 0 || height <= 0)
            return null;
        var ratio = (double)width / height;
        var shape = ratio >= 1.55 ? "宽屏/桌面截图比例" : ratio <= 0.65 ? "竖屏/手机截图比例" : "常规比例";
        return $"图片尺寸 {width}x{height}（{shape}）";
    }

    private static string? Clean(string raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var compact = MultiSpace().Replace(raw, " ").Trim();
        if (compact.Length == 0)
            return null;
        return compact.Length <= maxChars ? compact : compact[..maxChars];
    }

    private static readonly HashSet<string> VisionImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "webp", "gif", "bmp", "tif", "tiff",
    };

    private static readonly string[] GenericImagePrefixes =
    [
        "screenshot", "screen_shot", "videoshot", "wechatimg", "wx_camera", "mmexport",
        "qq_pic_merged", "qq_pic", "mvimg", "clipboard", "untitled", "snapseed", "picture",
        "微信图片", "微信截图", "qq图片", "qq截图", "屏幕截图", "截屏", "截图", "未命名",
        "camera", "screen", "image", "photo", "dcim", "img", "dsc", "pxl", "vid", "pic",
    ];

    public static bool IsVisionImageFile(string filePath) =>
        VisionImageExts.Contains(Files.Extension(Path.GetFileName(filePath)));

    /// <summary>
    /// 判断图片文件名是否属于无业务语义的通用拍照/截图/聊天软件默认命名（如 IMG_20261223_195236、Screenshot_xxx、qq_pic_merged_xxx）。
    /// 当未经过视觉看图识别时，这类文件严禁仅凭命名模式自动归入某个目录。
    /// </summary>
    public static bool IsGenericImageFileName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? "").Trim();
        if (stem.Length == 0)
            return true;

        var lowered = stem.ToLowerInvariant();
        foreach (var prefix in GenericImagePrefixes)
        {
            if (lowered.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = lowered[prefix.Length..];
                if (rest.Length == 0 || !char.IsLetter(rest[0]))
                {
                    lowered = rest;
                    break;
                }
            }
        }

        // 去掉常见无语义后缀词（merged / copy / edit / hd / ori / raw）和时间戳/编号字符
        var stripped = lowered
            .Replace("merged", "")
            .Replace("edited", "")
            .Replace("edit", "")
            .Replace("copy", "")
            .Replace("thumb", "");

        var meaningfulChars = 0;
        foreach (var ch in stripped)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
                meaningfulChars += 2;
            else if (char.IsAsciiLetter(ch))
                meaningfulChars++;
        }
        return meaningfulChars < 2;
    }

    /// <summary>
    /// 将本地图片安全压缩为轻量 Data URL（长边不超过 768px 的 JPEG，默认 ≤ 256KB），
    /// 使用共享只读方式打开不锁文件，并通过 Windows 原生 GDI+（AOT 零反射）完成缩放。
    /// </summary>
    public static string? TryReadImageDataUrl(string filePath, int maxSide = 768) =>
        ImageVisionEncoder.TryEncodeDataUrl(filePath, maxSide);
}

internal static unsafe partial class ImageVisionEncoder
{
    private const long MaxSourceBytes = 20L * 1024 * 1024;
    private const int DirectSendLimitBytes = 180 * 1024;
    private const int MaxEncodedBytes = 512 * 1024;
    private const uint GmemMoveable = 0x0002;
    private const int PixelFormat32bppArgb = 0x0026200A;
    private const int InterpolationHighQualityBicubic = 7;

    private static Guid JpegEncoderClsid = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    private static readonly Guid EncoderQualityGuid = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");

    private static readonly Lazy<bool> GdiplusReady = new(() =>
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        return GdiplusStartup(out _, ref input, 0) == 0;
    });

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameter
    {
        public Guid Guid;
        public uint NumberOfValues;
        public uint Type;
        public nint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameters
    {
        public uint Count;
        public EncoderParameter Parameter;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalFree(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nuint GlobalSize(nint hMem);

    [LibraryImport("ole32.dll")]
    private static partial int CreateStreamOnHGlobal(nint hGlobal, int fDeleteOnRelease, out nint ppstm);

    [LibraryImport("ole32.dll")]
    private static partial int GetHGlobalFromStream(nint pstm, out nint phglobal);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromStream(nint stream, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGetImageWidth(nint image, out uint width);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGetImageHeight(nint image, out uint height);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGetImageGraphicsContext(nint image, out nint graphics);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipSetInterpolationMode(nint graphics, int interpolationMode);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGraphicsClear(nint graphics, uint color);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int width, int height);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipSaveImageToStream(nint image, nint stream, ref Guid clsidEncoder, ref EncoderParameters encoderParams);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDeleteGraphics(nint graphics);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDisposeImage(nint image);

    private static string? DetectImageMime(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return "image/png";
        if (bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
            return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";
        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return "image/bmp";
        if (bytes.Length >= 4 && ((bytes[0] == (byte)'I' && bytes[1] == (byte)'I' && bytes[2] == 42 && bytes[3] == 0)
            || (bytes[0] == (byte)'M' && bytes[1] == (byte)'M' && bytes[2] == 0 && bytes[3] == 42)))
            return "image/tiff";
        return null;
    }

    public static string? TryEncodeDataUrl(string filePath, int maxSide = 768)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxSourceBytes)
                return null;

            byte[] rawBytes;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var len = (int)Math.Min(fs.Length, MaxSourceBytes);
                rawBytes = new byte[len];
                var read = 0;
                while (read < len)
                {
                    var n = fs.Read(rawBytes, read, len - read);
                    if (n <= 0)
                        break;
                    read += n;
                }
                if (read == 0)
                    return null;
                if (read < len)
                    Array.Resize(ref rawBytes, read);
            }

            // 严格按文件头魔数校验真实图片格式，杜绝伪造/损坏文件直接发送给上游视觉接口
            var detectedMime = DetectImageMime(rawBytes);
            if (detectedMime is null)
                return null;

            if (detectedMime is "image/jpeg" or "image/png" or "image/webp" or "image/gif"
                && rawBytes.Length <= DirectSendLimitBytes)
                return $"data:{detectedMime};base64,{Convert.ToBase64String(rawBytes)}";

            if (GdiplusReady.Value)
            {
                var resized = TryResizeToJpeg(rawBytes, maxSide, quality: 78);
                if (resized is { Length: > 0 and <= MaxEncodedBytes })
                    return $"data:image/jpeg;base64,{Convert.ToBase64String(resized)}";
            }

            // 仅对 GDI+ 原生无解码器但已通过魔数校验的 WebP 允许放行直发；损坏的 jpg/png/gif 不再回退直发
            if (detectedMime == "image/webp" && rawBytes.Length <= MaxEncodedBytes)
                return $"data:image/webp;base64,{Convert.ToBase64String(rawBytes)}";
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[]? TryResizeToJpeg(byte[] sourceBytes, int maxSide, uint quality)
    {
        nint inStream = 0, outStream = 0, srcBitmap = 0, dstBitmap = 0, graphics = 0;
        try
        {
            var hIn = GlobalAlloc(GmemMoveable, (nuint)sourceBytes.Length);
            if (hIn == 0)
                return null;
            var ptrIn = GlobalLock(hIn);
            if (ptrIn == 0)
            {
                GlobalFree(hIn);
                return null;
            }
            try
            {
                Marshal.Copy(sourceBytes, 0, ptrIn, sourceBytes.Length);
            }
            finally
            {
                GlobalUnlock(hIn);
            }
            if (CreateStreamOnHGlobal(hIn, 1, out inStream) != 0)
            {
                GlobalFree(hIn);
                return null;
            }

            if (GdipCreateBitmapFromStream(inStream, out srcBitmap) != 0 || srcBitmap == 0)
                return null;
            if (GdipGetImageWidth(srcBitmap, out var w) != 0 || GdipGetImageHeight(srcBitmap, out var h) != 0 || w == 0 || h == 0)
                return null;

            var scale = Math.Min(1.0, (double)maxSide / Math.Max(w, h));
            var dstW = Math.Max(1, (int)Math.Round(w * scale));
            var dstH = Math.Max(1, (int)Math.Round(h * scale));

            if (GdipCreateBitmapFromScan0(dstW, dstH, 0, PixelFormat32bppArgb, 0, out dstBitmap) != 0 || dstBitmap == 0)
                return null;
            if (GdipGetImageGraphicsContext(dstBitmap, out graphics) != 0 || graphics == 0)
                return null;

            GdipSetInterpolationMode(graphics, InterpolationHighQualityBicubic);
            GdipGraphicsClear(graphics, 0xFFFFFFFF);
            if (GdipDrawImageRectI(graphics, srcBitmap, 0, 0, dstW, dstH) != 0)
                return null;

            if (CreateStreamOnHGlobal(0, 1, out outStream) != 0 || outStream == 0)
                return null;

            var q = quality;
            var encParams = new EncoderParameters
            {
                Count = 1,
                Parameter = new EncoderParameter
                {
                    Guid = EncoderQualityGuid,
                    NumberOfValues = 1,
                    Type = 4,
                    Value = (nint)(&q),
                },
            };
            var clsid = JpegEncoderClsid;
            if (GdipSaveImageToStream(dstBitmap, outStream, ref clsid, ref encParams) != 0)
                return null;

            // 通过 COM IStream::Seek(0, STREAM_SEEK_END)（vtable slot 5）获取精确写入字节数，绝不拷贝 HGLOBAL 块分配尾部脏字节
            const uint streamSeekEnd = 2;
            var vtable = *(nint**)outStream;
            var seekFn = (delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)vtable[5];
            ulong exactLen = 0;
            if (seekFn(outStream, 0, streamSeekEnd, &exactLen) != 0)
                return null;

            if (GetHGlobalFromStream(outStream, out var hOut) != 0 || hOut == 0)
                return null;
            var allocSize = (ulong)GlobalSize(hOut);
            if (exactLen == 0 || exactLen > allocSize || exactLen > (ulong)MaxEncodedBytes)
                return null;
            var ptrOut = GlobalLock(hOut);
            if (ptrOut == 0)
                return null;
            try
            {
                var result = new byte[(int)exactLen];
                Marshal.Copy(ptrOut, result, 0, result.Length);
                return result;
            }
            finally
            {
                GlobalUnlock(hOut);
            }
        }
        finally
        {
            if (graphics != 0) GdipDeleteGraphics(graphics);
            if (dstBitmap != 0) GdipDisposeImage(dstBitmap);
            if (srcBitmap != 0) GdipDisposeImage(srcBitmap);
            if (outStream != 0) Marshal.Release(outStream);
            if (inStream != 0) Marshal.Release(inStream);
        }
    }
}

/// <summary>
/// 本地结构与自然语言优先匹配器：在 AI 未开启或离线时，也优先读取文件夹的自然语言描述、
/// 已有子文件夹结构和文件预读内容来决定去向，避免盲目落入“文档/图片/其他”。
/// </summary>
public static partial class LocalSmartClassifier
{
    public sealed record SubfolderMatch(string Subfolder, double Confidence, string Reason);
    public sealed record ProfileMatch(Profile Profile, string? Subfolder, double Confidence, string Reason);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "存放", "放置", "放到", "放入", "归入", "归类", "分类", "整理", "目录", "文件夹", "子目录", "子文件夹",
        "文件", "资料", "内容", "相关", "以及", "或者", "包括", "主要", "用于", "用来", "优先", "默认", "所有",
        "其他", "各种", "各类", "这里", "这个", "这些", "一些", "需要", "应该", "自动", "对应", "按照", "比如",
        "例如", "the", "and", "for", "with", "from", "this", "that", "files", "folder", "docs",
    };

    [GeneratedRegex(@"[\s,，。；;、/\\|：:（）()\[\]【】《》""'!?！？\-_+]+|(?:放到|放进|放入|归入|归类到|存入|以及|或者|和|与|及|的)")]
    private static partial Regex TokenSplit();

    [GeneratedRegex(@"[，。；;\n]+")]
    private static partial Regex ClauseSplit();

    [GeneratedRegex(@"[\u4e00-\u9fff]{2,}|[a-zA-Z0-9]{2,}")]
    private static partial Regex WordChunk();

    /// <summary>排除仅含固定尺寸模板文本（“图片尺寸 ...（宽屏/桌面截图比例）”）的非语义预读，防止本地匹配误计分。</summary>
    private static string SemanticSnippetLower(string? preReadSnippet)
    {
        if (string.IsNullOrWhiteSpace(preReadSnippet))
            return "";
        var trimmed = preReadSnippet.TrimStart();
        if (trimmed.StartsWith("图片尺寸 ", StringComparison.Ordinal))
            return "";
        return trimmed.ToLowerInvariant();
    }

    /// <summary>在单个托管文件夹的已有子目录中，结合自然语言描述、已有子目录结构与文件预读内容寻找最佳匹配。</summary>
    public static SubfolderMatch? ClassifyIntoExistingFolders(
        string filePath,
        Profile profile,
        FolderStructureSnapshot snapshot,
        string? preReadSnippet)
    {
        if (profile.Flat || snapshot.Subfolders.Count == 0)
            return null;

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        var fileLower = fileName.ToLowerInvariant();
        var snippetLower = SemanticSnippetLower(preReadSnippet);
        var clauseHints = ExtractDescriptionClauseHints(profile.AiDescription, snapshot.Subfolders);

        string? bestFolder = null;
        string bestReason = "";
        int bestScore = 0;
        int secondScore = 0;

        foreach (var sub in snapshot.Subfolders)
        {
            var score = 0;
            var hitDetail = "";
            var subLower = sub.Name.ToLowerInvariant();

            if (subLower.Length >= 2)
            {
                if (fileLower.Contains(subLower, StringComparison.Ordinal))
                {
                    score += 12;
                    hitDetail = $"文件名匹配已有目录「{sub.Name}」";
                }
                else if (snippetLower.Length > 0 && snippetLower.Contains(subLower, StringComparison.Ordinal))
                {
                    score += 9;
                    hitDetail = $"预读内容匹配已有目录「{sub.Name}」";
                }
            }

            if (clauseHints.TryGetValue(sub.Name, out var descTerms))
            {
                foreach (var term in descTerms)
                {
                    if (fileLower.Contains(term, StringComparison.Ordinal))
                    {
                        score += 9;
                        if (hitDetail.Length == 0)
                            hitDetail = $"自然语言描述关键词「{term}」→ 已有目录「{sub.Name}」";
                        break;
                    }
                    if (snippetLower.Length > 0 && snippetLower.Contains(term, StringComparison.Ordinal))
                    {
                        score += 7;
                        if (hitDetail.Length == 0)
                            hitDetail = $"自然语言描述与预读内容「{term}」→ 已有目录「{sub.Name}」";
                        break;
                    }
                }
            }

            foreach (var term in ExtractTerms(sub.Name + " " + (sub.Summary ?? "")))
            {
                if (term == subLower)
                    continue;
                if (fileLower.Contains(term, StringComparison.Ordinal))
                {
                    score += 6;
                    if (hitDetail.Length == 0)
                        hitDetail = $"文件名关键词「{term}」匹配已有目录「{sub.Name}」";
                    break;
                }
                if (snippetLower.Length > 0 && snippetLower.Contains(term, StringComparison.Ordinal))
                {
                    score += 5;
                    if (hitDetail.Length == 0)
                        hitDetail = $"预读内容「{term}」匹配已有目录「{sub.Name}」";
                    break;
                }
            }

            if (sub.SampleFiles.Count > 0)
            {
                var sampleTerms = sub.SampleFiles.SelectMany(f => ExtractTerms(Path.GetFileNameWithoutExtension(f))).Distinct(StringComparer.Ordinal).Take(12);
                foreach (var term in sampleTerms)
                {
                    if (fileLower.Contains(term, StringComparison.Ordinal))
                    {
                        score += 4;
                        if (hitDetail.Length == 0)
                            hitDetail = $"与「{sub.Name}」已有样本相似（{term}）";
                        break;
                    }
                    if (snippetLower.Length > 0 && snippetLower.Contains(term, StringComparison.Ordinal))
                    {
                        score += 3;
                        if (hitDetail.Length == 0)
                            hitDetail = $"预读内容与「{sub.Name}」样本相似（{term}）";
                        break;
                    }
                }
            }

            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestFolder = sub.Name;
                bestReason = hitDetail;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (bestFolder is null || bestScore < 6 || (secondScore > 0 && bestScore < secondScore + 3))
            return null;

        var conf = Math.Clamp(0.55 + bestScore * 0.025, 0.65, 0.92);
        return new SubfolderMatch(bestFolder, conf, bestReason);
    }

    /// <summary>在多个托管文件夹之间，结合各文件夹的自然语言描述、名称、结构摘要和文件预读内容进行本地语义匹配。</summary>
    public static ProfileMatch? ClassifyTargetLibrary(
        string filePath,
        IReadOnlyList<Profile> profiles,
        string? preReadSnippet,
        Func<Profile, FolderStructureSnapshot>? getSnapshot = null)
    {
        var fileLower = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
        var snippetLower = SemanticSnippetLower(preReadSnippet);

        Profile? bestProfile = null;
        string? bestSubfolder = null;
        string bestReason = "";
        int bestScore = 0;
        int secondScore = 0;

        foreach (var profile in profiles.Where(p => Directory.Exists(p.Path)))
        {
            var hasIntent = !string.IsNullOrWhiteSpace(profile.AiDescription) || (!profile.Flat && profile.EffectivePreferExistingFolders);
            if (!hasIntent)
                continue;

            var score = 0;
            var reason = "";
            string? matchedSub = null;

            foreach (var term in ExtractTerms(profile.AiDescription ?? ""))
            {
                if (fileLower.Contains(term, StringComparison.Ordinal))
                {
                    score += 8;
                    if (reason.Length == 0)
                        reason = $"符合「{profile.Name}」自然语言描述（{term}）";
                }
                else if (snippetLower.Length > 0 && snippetLower.Contains(term, StringComparison.Ordinal))
                {
                    score += 6;
                    if (reason.Length == 0)
                        reason = $"预读内容符合「{profile.Name}」描述（{term}）";
                }
            }

            foreach (var term in ExtractTerms(profile.Name))
            {
                if (fileLower.Contains(term, StringComparison.Ordinal))
                {
                    score += 5;
                    if (reason.Length == 0)
                        reason = $"文件名匹配目标文件夹「{profile.Name}」";
                }
            }

            if (!profile.Flat)
            {
                var snap = getSnapshot is not null
                    ? getSnapshot(profile)
                    : FolderStructureScanner.Scan(profile.Path, existingSummaries: profile.KnownSubfolders);
                var subMatch = ClassifyIntoExistingFolders(filePath, profile, snap, preReadSnippet);
                if (subMatch is not null)
                {
                    score += 8;
                    matchedSub = subMatch.Subfolder;
                    reason = $"{profile.Name} › {subMatch.Subfolder}（{subMatch.Reason}）";
                }
            }

            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestProfile = profile;
                bestSubfolder = matchedSub;
                bestReason = reason;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (bestProfile is null || bestScore < 6 || (secondScore > 0 && bestScore < secondScore + 3))
            return null;

        var conf = Math.Clamp(0.55 + bestScore * 0.025, 0.65, 0.90);
        return new ProfileMatch(bestProfile, bestSubfolder, conf, bestReason);
    }

    private static Dictionary<string, List<string>> ExtractDescriptionClauseHints(string? description, IReadOnlyList<FolderCategoryInfo> subfolders)
    {
        var hints = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(description) || subfolders.Count == 0)
            return hints;

        foreach (var clause in ClauseSplit().Split(description))
        {
            var trimmed = clause.Trim();
            if (trimmed.Length < 2)
                continue;
            var clauseLower = trimmed.ToLowerInvariant();
            var matchedFolders = subfolders.Where(s => s.Name.Length >= 2 && clauseLower.Contains(s.Name.ToLowerInvariant(), StringComparison.Ordinal)).ToList();
            if (matchedFolders.Count != 1)
                continue;
            var folder = matchedFolders[0];
            var remainder = clauseLower.Replace(folder.Name.ToLowerInvariant(), " ", StringComparison.Ordinal);
            var terms = ExtractTerms(remainder).ToList();
            if (terms.Count == 0)
                continue;
            if (!hints.TryGetValue(folder.Name, out var list))
            {
                list = [];
                hints[folder.Name] = list;
            }
            foreach (var t in terms)
            {
                if (!list.Contains(t))
                    list.Add(t);
            }
        }
        return hints;
    }

    internal static IEnumerable<string> ExtractTerms(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in TokenSplit().Split(text.ToLowerInvariant()))
        {
            if (raw.Length < 2)
                continue;
            foreach (Match m in WordChunk().Matches(raw))
            {
                var w = m.Value;
                if (w.Length < 2 || StopWords.Contains(w))
                    continue;
                if (seen.Add(w))
                    yield return w;
                // 对较长中文词组提取 2 字核心片段（含超过 8 字的无标点连续中文短语），提升中文自然语言召回率
                if (w.Length >= 4 && IsAllCjk(w))
                {
                    if (w.Length <= 8)
                    {
                        var head = w[..2];
                        var tail = w[^2..];
                        if (!StopWords.Contains(head) && seen.Add(head))
                            yield return head;
                        if (!StopWords.Contains(tail) && seen.Add(tail))
                            yield return tail;
                    }
                    else
                    {
                        for (var idx = 0; idx + 2 <= Math.Min(w.Length, 24); idx += 2)
                        {
                            var gram = w.Substring(idx, 2);
                            if (!StopWords.Contains(gram) && seen.Add(gram))
                                yield return gram;
                        }
                    }
                }
            }
        }
    }

    private static bool IsAllCjk(string s)
    {
        foreach (var ch in s)
        {
            if (ch < '\u4e00' || ch > '\u9fff')
                return false;
        }
        return true;
    }
}
