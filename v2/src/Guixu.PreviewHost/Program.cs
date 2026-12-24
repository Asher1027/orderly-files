using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Microsoft.Win32;

namespace Guixu.PreviewHost;

internal sealed class PreviewHostMeta
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("hasImage")] public bool HasImage { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("handlerName")] public string? HandlerName { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

[JsonSerializable(typeof(PreviewHostMeta))]
internal sealed partial class PreviewHostJson : JsonSerializerContext;

/// <summary>
/// 独立预览宿主进程：在隔离进程中运行 Windows 外壳缩略图/预览提供程序和 OpenXML 内容抽取，
/// 崩溃或超时时由主程序直接结束进程并退回属性视图，绝不影响归序主程序稳定性。
/// 用法：Guixu.PreviewHost --file <源文件路径> --meta <输出JSON> [--image <输出BMP>]
/// </summary>
internal static unsafe partial class Program
{
    private const int MaxTextChars = 14000;
    private static readonly Guid IidShellItem2 = new("7e9fb0d3-919f-4307-ab2e-9b1860310c93");
    private static readonly Guid IidShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = PreviewHostJson.Default,
    };

    private static int Main(string[] args)
    {
        if (args.Contains("--simulate-crash"))
            Environment.FailFast("simulated preview host crash");
        if (args.Contains("--simulate-hang"))
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            return 0;
        }

        string? Option(string name)
        {
            var idx = Array.IndexOf(args, name);
            return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
        }

        var file = Option("--file");
        var metaPath = Option("--meta");
        var imagePath = Option("--image");
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(metaPath))
            return 2;

        var meta = new PreviewHostMeta();
        try
        {
            if (!File.Exists(file))
            {
                meta.Error = "文件不存在或已移走。";
                WriteMeta(metaPath, meta);
                return 1;
            }

            var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
            meta.HandlerName = DetectRegisteredPreviewHandler(ext);

            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                if (TryExtractShellThumbnail(file, 720, imagePath, out var w, out var h))
                {
                    meta.HasImage = true;
                    meta.Width = w;
                    meta.Height = h;
                }
            }

            var (summary, text) = ExtractOfficeContent(file, ext);
            meta.Summary = summary;
            meta.Text = text;
            meta.Ok = meta.HasImage || !string.IsNullOrWhiteSpace(meta.Text);
            if (!meta.Ok)
                meta.Error = "系统未安装此格式的预览组件，且无法提取纯文本内容。";
            WriteMeta(metaPath, meta);
            return 0;
        }
        catch (Exception ex)
        {
            meta.Ok = false;
            meta.Error = ex.Message;
            try { WriteMeta(metaPath, meta); } catch { }
            return 1;
        }
    }

    private static void WriteMeta(string metaPath, PreviewHostMeta meta)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(metaPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, PreviewHostJson.Default.PreviewHostMeta), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string? DetectRegisteredPreviewHandler(string ext)
    {
        if (string.IsNullOrEmpty(ext))
            return null;
        const string PreviewGuid = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
        try
        {
            string? clsid = null;
            using (var direct = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($".{ext}\\ShellEx\\{PreviewGuid}"))
                clsid = direct?.GetValue("") as string;
            if (string.IsNullOrWhiteSpace(clsid))
            {
                using var extKey = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($".{ext}");
                if (extKey?.GetValue("") is string progId && !string.IsNullOrWhiteSpace(progId))
                {
                    using var progKey = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($"{progId}\\ShellEx\\{PreviewGuid}");
                    clsid = progKey?.GetValue("") as string;
                }
            }
            if (string.IsNullOrWhiteSpace(clsid))
                return null;
            using var clsidKey = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($"CLSID\\{clsid}");
            return clsidKey?.GetValue("") as string ?? clsid;
        }
        catch
        {
            return null;
        }
    }

    private static (string Summary, string? Text) ExtractOfficeContent(string path, string ext)
    {
        try
        {
            return ext switch
            {
                "docx" => ExtractDocx(path),
                "xlsx" => ExtractXlsx(path),
                "pptx" => ExtractPptx(path),
                "odt" or "ods" or "odp" => ExtractOpenDocument(path, ext),
                "rtf" => ExtractRtf(path),
                _ => ($"Office 文档（.{ext}）", null),
            };
        }
        catch
        {
            return ($"Office 文档（.{ext}）", null);
        }
    }

    private static (string, string?) ExtractDocx(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var doc = zip.GetEntry("word/document.xml");
        if (doc is null)
            return ("Word 文档", null);

        var sb = new StringBuilder();
        var paragraphs = 0;
        using var stream = doc.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
        var curPara = new StringBuilder();
        while (reader.Read() && sb.Length < MaxTextChars)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t")
            {
                curPara.Append(reader.ReadElementContentAsString());
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "tab")
            {
                curPara.Append('\t');
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p")
            {
                var line = curPara.ToString().Trim();
                if (line.Length > 0)
                {
                    sb.AppendLine(line);
                    paragraphs++;
                }
                curPara.Clear();
            }
        }
        if (curPara.Length > 0 && sb.Length < MaxTextChars)
        {
            sb.AppendLine(curPara.ToString().Trim());
            paragraphs++;
        }
        var text = sb.ToString().Trim();
        return ($"Word 文档 · 已提取 {paragraphs} 段内容", text.Length > 0 ? text : null);
    }

    private static (string, string?) ExtractXlsx(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is { } sharedEntry)
        {
            using var s = sharedEntry.Open();
            using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            var cellBuf = new StringBuilder();
            var inSi = false;
            while (r.Read() && shared.Count < 10000)
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "si") { inSi = true; cellBuf.Clear(); }
                else if (inSi && r.NodeType == XmlNodeType.Element && r.LocalName == "t") cellBuf.Append(r.ReadElementContentAsString());
                else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "si") { shared.Add(cellBuf.ToString()); inSi = false; }
            }
        }

        var sheets = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sheets.Count == 0)
            return ("Excel 工作簿", null);

        var sb = new StringBuilder();
        var rowCount = 0;
        using var ws = sheets[0].Open();
        using var reader = XmlReader.Create(ws, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var curRow = new List<string>();
        string? cellType = null;
        while (reader.Read() && sb.Length < MaxTextChars && rowCount < 120)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "row")
            {
                curRow.Clear();
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "c")
            {
                cellType = reader.GetAttribute("t");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "v")
            {
                var raw = reader.ReadElementContentAsString();
                if (cellType == "s" && int.TryParse(raw, out var idx) && idx >= 0 && idx < shared.Count)
                    curRow.Add(shared[idx]);
                else
                    curRow.Add(raw);
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t" && cellType == "inlineStr")
            {
                curRow.Add(reader.ReadElementContentAsString());
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "row")
            {
                if (curRow.Count > 0)
                {
                    sb.AppendLine(string.Join("  |  ", curRow.Take(16)));
                    rowCount++;
                }
            }
        }
        var text = sb.ToString().Trim();
        return ($"Excel 工作簿 · {sheets.Count} 个工作表（展示前 {rowCount} 行）", text.Length > 0 ? text : null);
    }

    private static (string, string?) ExtractPptx(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var slides = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractSlideNumber(e.Name))
            .ToList();
        if (slides.Count == 0)
            return ("PowerPoint 演示文稿", null);

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var slide in slides.Take(30))
        {
            if (sb.Length >= MaxTextChars)
                break;
            shown++;
            var lines = new List<string>();
            using var s = slide.Open();
            using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            var para = new StringBuilder();
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "t")
                    para.Append(r.ReadElementContentAsString());
                else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "p")
                {
                    var line = para.ToString().Trim();
                    if (line.Length > 0)
                        lines.Add(line);
                    para.Clear();
                }
            }
            if (lines.Count > 0)
            {
                sb.AppendLine($"── 第 {shown} 页 ──");
                foreach (var l in lines)
                    sb.AppendLine(l);
                sb.AppendLine();
            }
        }
        var text = sb.ToString().Trim();
        return ($"PowerPoint 演示文稿 · 共 {slides.Count} 页", text.Length > 0 ? text : null);
    }

    private static int ExtractSlideNumber(string name)
    {
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : 9999;
    }

    private static (string, string?) ExtractOpenDocument(string path, string ext)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var content = zip.GetEntry("content.xml");
        if (content is null)
            return ($"OpenDocument（.{ext}）", null);
        var sb = new StringBuilder();
        using var s = content.Open();
        using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        while (r.Read() && sb.Length < MaxTextChars)
        {
            if (r.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(r.Value))
                sb.AppendLine(r.Value.Trim());
        }
        var text = sb.ToString().Trim();
        return ($"OpenDocument（.{ext}）", text.Length > 0 ? text : null);
    }

    private static (string, string?) ExtractRtf(string path)
    {
        var raw = File.ReadAllText(path, Encoding.Latin1);
        var sb = new StringBuilder();
        var skipControl = false;
        for (var i = 0; i < raw.Length && sb.Length < MaxTextChars; i++)
        {
            var ch = raw[i];
            if (ch == '\\') { skipControl = true; continue; }
            if (skipControl)
            {
                if (ch is ' ' or '\r' or '\n') skipControl = false;
                else if (ch is '{' or '}') { skipControl = false; }
                continue;
            }
            if (ch is '{' or '}') continue;
            if (!char.IsControl(ch) || ch is '\n' or '\t')
                sb.Append(ch);
        }
        var text = sb.ToString().Trim();
        return ("RTF 文档", text.Length > 0 ? text : null);
    }

    // ── Windows Shell IShellItemImageFactory 缩略图抽取（纯原生 COM，AOT 安全） ──

    private static bool TryExtractShellThumbnail(string filePath, int maxSize, string outBmpPath, out int width, out int height)
    {
        width = height = 0;
        var hrInit = CoInitializeEx(0, 2 /* COINIT_APARTMENTTHREADED */);
        nint shellItem = 0;
        nint factory = 0;
        nint hBitmap = 0;
        try
        {
            if (SHCreateItemFromParsingName(filePath, 0, IidShellItem2, out shellItem) != 0 || shellItem == 0)
                return false;
            var vtbl = *(nint**)shellItem;
            var iidFactory = IidShellItemImageFactory;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0])(shellItem, &iidFactory, &factory) != 0 || factory == 0)
                return false;

            // IShellItemImageFactory::GetImage is vtbl slot 3; SIIGBF_THUMBNAILONLY (0x08) | SIIGBF_BIGGERSIZEOK (0x01)
            var size = new NativeSize { Cx = maxSize, Cy = maxSize };
            var fVtbl = *(nint**)factory;
            if (((delegate* unmanaged[Stdcall]<nint, NativeSize, int, nint*, int>)fVtbl[3])(factory, size, 0x08 | 0x01, &hBitmap) != 0 || hBitmap == 0)
                return false;

            return SaveHBitmapAsBmp(hBitmap, outBmpPath, out width, out height);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hBitmap != 0) DeleteObject(hBitmap);
            if (factory != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)factory)[2])(factory);
            if (shellItem != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)shellItem)[2])(shellItem);
            if (hrInit >= 0) CoUninitialize();
        }
    }

    private static bool SaveHBitmapAsBmp(nint hBitmap, string outBmpPath, out int width, out int height)
    {
        width = height = 0;
        var bmp = new GdiBitmap();
        if (GetObjectW(hBitmap, sizeof(GdiBitmap), &bmp) == 0 || bmp.Width <= 0 || bmp.Height <= 0)
            return false;
        width = bmp.Width;
        height = Math.Abs(bmp.Height);

        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader),
            Width = width,
            Height = height,
            Planes = 1,
            BitCount = 32,
            Compression = 0,
        };
        var pixelBytes = width * height * 4;
        var pixels = new byte[pixelBytes];
        var dc = GetDC(0);
        try
        {
            fixed (byte* pBits = pixels)
            {
                if (GetDIBits(dc, hBitmap, 0, (uint)height, pBits, ref header, 0) == 0)
                    return false;
            }
        }
        finally
        {
            _ = ReleaseDC(0, dc);
        }

        // 写标准 32-bit Windows BMP 文件（54 字节头 + BGRA 像素）
        var dir = Path.GetDirectoryName(Path.GetFullPath(outBmpPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var fileHeader = new byte[54];
        fileHeader[0] = (byte)'B';
        fileHeader[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(2), 54 + pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(fileHeader.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(fileHeader.AsSpan(28), 32);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(34), pixelBytes);

        using var outStream = File.Create(outBmpPath);
        outStream.Write(fileHeader);
        outStream.Write(pixels);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Cx, Cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint coInit);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid riid, out nint ppv);
    [LibraryImport("user32.dll")] private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint hwnd, nint dc);
    [LibraryImport("gdi32.dll")] private static partial int GetObjectW(nint handle, int cb, void* lpv);
    [LibraryImport("gdi32.dll")] private static partial int GetDIBits(nint hdc, nint hbm, uint start, uint lines, byte* bits, ref BitmapInfoHeader bmi, uint usage);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint handle);
}
