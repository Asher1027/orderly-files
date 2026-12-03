using Microsoft.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 当前用户的开机自启项（HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Guixu2）。
/// 只以后台托盘模式启动 Guixu.Agent.exe，不弹出主窗口，也不需要管理员权限。
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Guixu2";

    public static void Apply(bool enabled, string? agentExePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null)
                return;
            if (enabled)
            {
                var exe = agentExePath ?? Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    key.SetValue(ValueName, $"\"{exe}\" --tray", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception)
        {
        }
    }
}
