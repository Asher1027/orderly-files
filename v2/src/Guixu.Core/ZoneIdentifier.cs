namespace Guixu.Core;

/// <summary>
/// 读取浏览器或下载器写入文件的 Zone.Identifier 备用数据流（ADS），提取下载来源网址或域名。
/// 只读、有长度上限；没有这个数据流或读取被拒时返回 null，不改动原文件。
/// </summary>
public static class ZoneIdentifier
{
    public sealed record OriginInfo(string? HostUrl, string? ReferrerUrl, string Domain)
    {
        public string Raw => $"{HostUrl} {ReferrerUrl}".Trim();
    }

    public static OriginInfo? Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        string content;
        try
        {
            using var stream = new FileStream(path + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[4096];
            var length = reader.ReadBlock(buffer, 0, buffer.Length);
            content = new string(buffer, 0, length);
        }
        catch (Exception)
        {
            return null;
        }
        string? hostUrl = null, referrerUrl = null;
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("HostUrl=", StringComparison.OrdinalIgnoreCase))
                hostUrl = line["HostUrl=".Length..].Trim();
            else if (line.StartsWith("ReferrerUrl=", StringComparison.OrdinalIgnoreCase))
                referrerUrl = line["ReferrerUrl=".Length..].Trim();
        }
        var domain = ExtractDomain(hostUrl) ?? ExtractDomain(referrerUrl) ?? "";
        return hostUrl is null && referrerUrl is null ? null : new OriginInfo(hostUrl, referrerUrl, domain);
    }

    /// <summary>用于写入测试样例或保持跨盘元数据测试。</summary>
    public static void Write(string path, string hostUrl, string? referrerUrl = null)
    {
        var lines = new List<string> { "[ZoneTransfer]", "ZoneId=3", $"HostUrl={hostUrl}" };
        if (!string.IsNullOrWhiteSpace(referrerUrl))
            lines.Add($"ReferrerUrl={referrerUrl}");
        File.WriteAllText(path + ":Zone.Identifier", string.Join("\r\n", lines) + "\r\n");
    }

    private static string? ExtractDomain(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) && uri.Scheme is "http" or "https" or "ftp")
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return null;
    }
}
