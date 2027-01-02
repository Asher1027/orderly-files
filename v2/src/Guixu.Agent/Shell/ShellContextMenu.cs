using Microsoft.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 文件夹右键菜单集成（HKCU 用户级注册表，无需管理员权限，随时可干净移除）：
/// 在资源管理器文件夹与目录空白处右键菜单中提供“用归序打开”。
/// </summary>
internal static class ShellContextMenu
{
    private const string DirKey = @"Software\Classes\Directory\shell\GuixuOpen";
    private const string BgKey = @"Software\Classes\Directory\Background\shell\GuixuOpen";
    private const string DriveKey = @"Software\Classes\Drive\shell\GuixuOpen";

    public static void Apply(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(DirKey, throwOnMissingSubKey: false);
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(BgKey, throwOnMissingSubKey: false);
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(DriveKey, throwOnMissingSubKey: false);
                return;
            }
            var appExe = NotificationSender.FindUiExecutable();
            if (string.IsNullOrEmpty(appExe))
                return;
            WriteEntry(DirKey, appExe, "\"%1\\.\"");
            WriteEntry(BgKey, appExe, "\"%V\\.\"");
            WriteEntry(DriveKey, appExe, "\"%1\\.\"");
        }
        catch (Exception)
        {
        }
    }

    private static void WriteEntry(string subKey, string exePath, string pathPlaceholder)
    {
        using var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey);
        root.SetValue("", "用归序打开");
        root.SetValue("Icon", exePath);
        using var cmd = root.CreateSubKey("command");
        cmd.SetValue("", $"\"{exePath}\" --open {pathPlaceholder}");
    }
}
