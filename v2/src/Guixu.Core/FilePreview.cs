using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace Guixu.Core;

public sealed record ArchiveEntryInfo(string Path, long Size, long CompressedSize, bool IsDirectory);

/// <summary>
/// 快速预览要显示什么。Kind：text、image、pdf、audio、video、archive、office、folder、properties（只显示属性）。
/// 图片只读出尺寸，解码交给界面；PDF、音视频交给界面内嵌渲染；Office 交由独立进程 Guixu.PreviewHost 隔离预览。
/// </summary>
public sealed record PreviewResult(
    string Kind,
    string? Text,
    string Note,
    int Width = 0,
    int Height = 0,
    bool Truncated = false,
    List<ArchiveEntryInfo>? ArchiveEntries = null,
    int ArchiveTotalCount = 0);

/// <summary>
/// 快速预览的读取部分，只读、有上限，可以在后台线程上调用。移植自 1.4.0 的 file_preview.py：
/// 文本只读前 128 KB，自动识别 UTF-8、UTF-16 和 GB18030，含二进制内容时不显示；读之前和读之后核对文件没有变化。
/// </summary>
public static class FilePreview
{
    public const int TextLimit = 128 * 1024;
    public const long ImageByteLimit = 128L * 1024 * 1024;
    public const long ImagePixelLimit = 32_000_000;

    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "csv", "tsv", "json", "jsonl", "yaml", "yml", "toml", "ini", "cfg", "conf", "log",
        "py", "js", "ts", "tsx", "jsx", "css", "scss", "html", "htm", "xml", "xaml", "svg", "tex", "typ", "bib",
        "c", "cpp", "h", "hpp", "cs", "java", "kt", "rs", "go", "rb", "php", "lua", "sql", "sh", "ps1", "bat", "cmd",
        "gitignore", "editorconfig", "props", "csproj", "sln", "srt", "vtt",
    };

    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "webp", "gif", "bmp", "tif", "tiff", "ico",
    };

    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "wav", "flac", "m4a", "aac", "ogg", "wma", "opus",
    };

    private static readonly HashSet<string> VideoTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "avi", "mov", "wmv", "webm", "m4v",
    };

    private static readonly HashSet<string> OfficeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "docx", "doc", "xlsx", "xls", "pptx", "ppt", "rtf", "odt", "ods", "odp",
    };

    private static readonly HashSet<string> ZipArchiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "jar", "nupkg", "apk", "epub", "cbz",
    };

    private static readonly HashSet<string> OtherArchiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "rar", "7z", "bz2", "xz", "iso", "cab",
    };

    public static PreviewResult Read(string path)
    {
        if (Directory.Exists(path))
            return new PreviewResult("folder", null, "");
        if (!Files.IsRegular(path))
            throw new GuixuException("文件是链接或已经不可用，请刷新后重试。");
        var before = Files.Signature(path);
        var name = Path.GetFileName(path);
        var extension = Files.Extension(name);
        if (extension.Length == 0 && name.StartsWith('.'))
            extension = name[1..];
        var lowerName = name.ToLowerInvariant();
        var result = TextTypes.Contains(extension) ? ReadText(path)
            : ImageTypes.Contains(extension) ? ReadImage(path, before[0])
            : extension == "pdf" ? new PreviewResult("pdf", null, "")
            : AudioTypes.Contains(extension) ? new PreviewResult("audio", null, "音频文件，支持内嵌播放。")
            : VideoTypes.Contains(extension) ? new PreviewResult("video", null, "视频文件，支持内嵌播放。")
            : OfficeTypes.Contains(extension) ? new PreviewResult("office", null, "Office 文档，经独立预览宿主只读渲染。")
            : ZipArchiveTypes.Contains(extension) ? ReadZipArchive(path)
            : extension is "tar" or "tgz" || lowerName.EndsWith(".tar.gz", StringComparison.Ordinal) ? ReadTarArchive(path, extension == "tgz" || lowerName.EndsWith(".tar.gz", StringComparison.Ordinal))
            : OtherArchiveTypes.Contains(extension) ? new PreviewResult("archive", null, $"压缩包格式 .{extension} 暂不支持直接展开列表，请用默认程序打开。", ArchiveEntries: [])
            : new PreviewResult("properties", null, "这种格式请用默认程序打开。");
        if (!Files.SameSignature(before, Files.Signature(path)))
            throw new GuixuException("读取过程中文件发生了变化，请重新选择。");
        return result;
    }

    private const int ArchiveEntryLimit = 500;

    private static PreviewResult ReadZipArchive(string path)
    {
        try
        {
            using var stream = Open(path);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            var total = archive.Entries.Count;
            var entries = new List<ArchiveEntryInfo>(Math.Min(total, ArchiveEntryLimit));
            foreach (var entry in archive.Entries.Take(ArchiveEntryLimit))
            {
                var isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
                entries.Add(new ArchiveEntryInfo(entry.FullName, entry.Length, entry.CompressedLength, isDir));
            }
            var note = total > ArchiveEntryLimit
                ? $"共 {total:N0} 项（仅列出前 {ArchiveEntryLimit} 项，只读不解压）。"
                : $"共 {total:N0} 项（只读查看目录结构，不解压）。";
            return new PreviewResult("archive", null, note, Truncated: total > ArchiveEntryLimit, ArchiveEntries: entries, ArchiveTotalCount: total);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new PreviewResult("properties", null, "无法读取该压缩包目录结构（可能已加密或损坏），请用默认程序打开。");
        }
    }

    private static PreviewResult ReadTarArchive(string path, bool gzipped)
    {
        try
        {
            using var file = Open(path);
            using Stream input = gzipped ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: false) : file;
            using var reader = new TarReader(input, leaveOpen: false);
            var entries = new List<ArchiveEntryInfo>();
            var total = 0;
            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                total++;
                if (entries.Count < ArchiveEntryLimit)
                    entries.Add(new ArchiveEntryInfo(entry.Name, entry.Length, entry.Length, entry.EntryType == TarEntryType.Directory));
            }
            var note = total > ArchiveEntryLimit
                ? $"共 {total:N0} 项（仅列出前 {ArchiveEntryLimit} 项，只读不解压）。"
                : $"共 {total:N0} 项（只读查看目录结构，不解压）。";
            return new PreviewResult("archive", null, note, Truncated: total > ArchiveEntryLimit, ArchiveEntries: entries, ArchiveTotalCount: total);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new PreviewResult("properties", null, "无法读取该压缩包目录结构，请用默认程序打开。");
        }
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static PreviewResult ReadText(string path)
    {
        var buffer = new byte[TextLimit + 1];
        int read;
        using (var stream = Open(path))
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var truncated = read > TextLimit;
        var data = buffer.AsSpan(0, Math.Min(read, TextLimit));
        string text;
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            text = Encoding.Unicode.GetString(data[2..]);
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            text = Encoding.BigEndianUnicode.GetString(data[2..]);
        else if (data.Contains((byte)0))
            return new PreviewResult("properties", null, "文件包含二进制内容，请用默认程序打开。");
        else
            text = Utf8(data, truncated) ?? Gb18030.GetString(data);
        return new PreviewResult("text", text, truncated ? "只显示前 128 KB。" : "文本预览，原文件没有改动。", Truncated: truncated);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static Encoding Gb18030
    {
        get
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936);
        }
    }

    /// <summary>按 UTF-8 严格解码；截断处可能切在一个汉字中间，最多去掉末尾 3 个字节再试。不是 UTF-8 时返回 null。</summary>
    private static string? Utf8(ReadOnlySpan<byte> data, bool truncated)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            data = data[3..];
        for (var trim = 0; trim <= (truncated ? 3 : 0) && trim <= data.Length; trim++)
        {
            try
            {
                return StrictUtf8.GetString(data[..^trim]);
            }
            catch (DecoderFallbackException)
            {
            }
        }
        return null;
    }

    private static PreviewResult ReadImage(string path, long size)
    {
        if (size > ImageByteLimit)
            return new PreviewResult("properties", null, "图片文件太大，请用默认程序查看。");
        var header = new byte[256 * 1024];
        int read;
        using (var stream = Open(path))
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        var (width, height) = ImageSize(header.AsSpan(0, read));
        if ((long)width * height > ImagePixelLimit)
            return new PreviewResult("properties", null, "图片像素太多，请用默认程序查看。", width, height);
        return new PreviewResult("image", null, width > 0 ? $"{width} × {height} 像素" : "", width, height);
    }

    /// <summary>从文件头读出图片尺寸：PNG、JPEG、GIF、BMP、WebP。认不出时返回 (0, 0)。</summary>
    public static (int Width, int Height) ImageSize(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']))
            return (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        if (data.Length >= 10 && data.StartsWith("GIF8"u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
        if (data.Length >= 26 && data.StartsWith("BM"u8))
        {
            var headerSize = BinaryPrimitives.ReadInt32LittleEndian(data[14..]);
            return headerSize == 12
                ? (BinaryPrimitives.ReadUInt16LittleEndian(data[18..]), BinaryPrimitives.ReadUInt16LittleEndian(data[20..]))
                : (BinaryPrimitives.ReadInt32LittleEndian(data[18..]), Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data[22..])));
        }
        if (data.Length >= 30 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = data[12..16];
            if (chunk.SequenceEqual("VP8 "u8))
                return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF);
            if (chunk.SequenceEqual("VP8L"u8))
                return (1 + (((data[22] & 0x3F) << 8) | data[21]), 1 + (((data[24] & 0x0F) << 10) | (data[23] << 2) | ((data[22] & 0xC0) >> 6)));
            if (chunk.SequenceEqual("VP8X"u8))
                return (1 + (data[24] | (data[25] << 8) | (data[26] << 16)), 1 + (data[27] | (data[28] << 8) | (data[29] << 16)));
        }
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            // JPEG：逐段跳过，直到帧头（SOF0–SOF15，不含 DHT、JPG、DAC）。
            var at = 2;
            while (at + 9 < data.Length)
            {
                if (data[at] != 0xFF)
                    return (0, 0);
                var marker = data[at + 1];
                if (marker == 0xFF)
                {
                    at++;
                    continue;
                }
                var length = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                    return (BinaryPrimitives.ReadUInt16BigEndian(data[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(at + 5)..]));
                at += 2 + length;
            }
        }
        return (0, 0);
    }
}
