using System.Buffers.Binary;
using System.Text;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>快速预览的读取：移植 1.4.0 的 4 项预览测试，另加截断处的 UTF-8 和几种图片的尺寸。</summary>
public sealed class FilePreviewTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Bytes(string name, byte[] content)
    {
        var path = _temp.At(name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Text_preview_is_bounded_and_read_only()
    {
        var path = Bytes("large.txt", Encoding.ASCII.GetBytes(new string('x', FilePreview.TextLimit + 4096)));
        var before = Files.Signature(path);
        var result = FilePreview.Read(path);
        Assert.Equal("text", result.Kind);
        Assert.Equal(FilePreview.TextLimit, result.Text!.Length);
        Assert.Contains("128 KB", result.Note);
        Assert.True(result.Truncated);
        Assert.Equal(before, Files.Signature(path));
    }

    [Fact]
    public void Utf16_gb18030_and_binary_text()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = _temp.At("text.txt");
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.GetEncoding(54936), Encoding.UTF8 })
        {
            File.WriteAllBytes(path, [.. encoding.GetPreamble(), .. encoding.GetBytes("中文内容")]);
            Assert.Contains("中文内容", FilePreview.Read(path).Text);
        }
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("binary\0data"));
        Assert.Equal("properties", FilePreview.Read(path).Kind);
    }

    [Fact]
    public void Utf8_cut_in_the_middle_of_a_character_stays_utf8()
    {
        // 128 KB 的边界正好切在一个三字节汉字中间：不能因此被当成 GB18030 读出乱码。
        var text = "a" + new string('中', FilePreview.TextLimit / 3 + 10);
        var path = Bytes("cut.md", Encoding.UTF8.GetBytes(text));
        var result = FilePreview.Read(path);
        Assert.True(result.Truncated);
        Assert.StartsWith("a中中中", result.Text);
        Assert.DoesNotContain('�', result.Text!);
    }

    [Fact]
    public void Image_preview_reports_dimensions_and_leaves_the_source_unchanged()
    {
        var png = new byte[64];
        // 签名要逐字节写：字符串里的 \x89 会按 UTF-8 编成两个字节。
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        "IHDR"u8.ToArray().CopyTo(png, 12);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 1600);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 1000);
        var path = Bytes("image.png", png);
        var before = Files.Signature(path);
        var result = FilePreview.Read(path);
        Assert.Equal("image", result.Kind);
        Assert.Equal((1600, 1000), (result.Width, result.Height));
        Assert.Equal("1600 × 1000 像素", result.Note);
        Assert.Equal(before, Files.Signature(path));

        // JPEG：先是一段 APP0，再是帧头。
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0x58, 0x03, 0x20, 0, 0, 0, 0];
        Assert.Equal((800, 600), FilePreview.ImageSize(jpeg));
        byte[] gif = [.. "GIF89a"u8, 0x40, 0x01, 0xF0, 0x00];
        Assert.Equal((320, 240), FilePreview.ImageSize(gif));

        // 像素过多：只显示属性。
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 10000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 5000);
        File.WriteAllBytes(path, png);
        Assert.Equal("properties", FilePreview.Read(path).Kind);
    }

    [Fact]
    public void Unsupported_format_uses_properties_and_pdf_and_folders_are_recognized()
    {
        Assert.Equal("properties", FilePreview.Read(Bytes("archive.xyz", [1, 2, 3])).Kind);
        Assert.Equal("pdf", FilePreview.Read(Bytes("document.pdf", Encoding.ASCII.GetBytes("%PDF test"))).Kind);
        Assert.Equal("folder", FilePreview.Read(_temp.Dir("子文件夹")).Kind);
        Assert.Equal("text", FilePreview.Read(Put(_temp.Root, ".gitignore", "bin/")).Kind);
    }
}
