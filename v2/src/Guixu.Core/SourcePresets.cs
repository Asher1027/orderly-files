using Microsoft.Win32;

namespace Guixu.Core;

public sealed record SourcePreset(string Id, string Name, string Description, string? DetectedPath);

/// <summary>
/// 常见来源预设探测：桌面、下载、系统截图、微信与 QQ 接收目录。
/// 自动探测常见路径；探测不到时返回 null，由界面让用户手动指定文件夹。
/// </summary>
public static class SourcePresets
{
    public static List<SourcePreset> Detect(AutomationSettings? settings = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var desktop = Existing(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var downloads = Existing(settings?.ResolvedDownloadFolder() ?? AutomationSettings.KnownDownloadsFolder());
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        var screenshots = FirstExisting(
            Path.Combine(pictures, "Screenshots"),
            Path.Combine(userProfile, "OneDrive", "Pictures", "Screenshots"),
            Path.Combine(userProfile, "OneDrive", "图片", "屏幕截图"));

        var wechat = DetectWeChat(documents, userProfile);
        var qq = DetectQq(documents);

        return
        [
            new("desktop", "桌面", "一键整理桌面上堆积的临时文件与文档", desktop),
            new("downloads", "下载文件夹", "自动归类浏览器下载的文档、图片与安装包", downloads),
            new("screenshots", "系统截图", "归档 Win+Shift+S / PrintScreen 截图", screenshots),
            new("wechat", "微信接收文件", "整理微信聊天中保存的文档与图片", wechat),
            new("qq", "QQ 接收文件", "整理 QQ 聊天接收的文件与资料", qq),
        ];
    }

    private static string? DetectWeChat(string documents, string userProfile)
    {
        var roots = new List<string>();
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Tencent\WeChat");
            if (key?.GetValue("FileSavePath") is string custom && !string.IsNullOrWhiteSpace(custom) && !custom.Equals("MyDocument:", StringComparison.OrdinalIgnoreCase))
                roots.Add(Path.Combine(custom, "WeChat Files"));
        }
        catch { }

        roots.Add(Path.Combine(documents, "WeChat Files"));
        roots.Add(Path.Combine(documents, "xwechat_files"));
        roots.Add(Path.Combine(userProfile, "Documents", "WeChat Files"));

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
                continue;
            try
            {
                foreach (var account in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(account);
                    if (name.Equals("All Users", StringComparison.OrdinalIgnoreCase) || name.Equals("Applet", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var recv = FirstExisting(
                        Path.Combine(account, "FileStorage", "File"),
                        Path.Combine(account, "msg", "file"));
                    if (recv is not null)
                        return recv;
                }
            }
            catch { }
        }
        return null;
    }

    private static string? DetectQq(string documents)
    {
        var root = Path.Combine(documents, "Tencent Files");
        if (!Directory.Exists(root))
            return null;
        try
        {
            foreach (var account in Directory.EnumerateDirectories(root))
            {
                var recv = Path.Combine(account, "FileRecv");
                if (Directory.Exists(recv))
                    return recv;
            }
        }
        catch { }
        return null;
    }

    private static string? Existing(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? Paths.Resolve(path) : null;

    private static string? FirstExisting(params string?[] candidates) =>
        candidates.Select(Existing).FirstOrDefault(p => p is not null);
}
