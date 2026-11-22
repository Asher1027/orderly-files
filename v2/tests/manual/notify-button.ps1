# 手测：系统通知上的“撤销”按钮能否把点击送回归序。
#
# 用法（在 v2 目录下，Windows PowerShell）：
#   powershell -ExecutionPolicy Bypass -File tests\manual\notify-button.ps1
#
# 它会：在开始菜单建一个临时快捷方式（带应用身份 Guixu.Spike）→ 启动小样并发一条带“撤销”“打开位置”按钮的通知。
# 你要做的：点通知横幅上的“撤销”（横幅消失了就到通知中心 Win+N 里点），看小样窗口底部是否显示
# “通知上的‘撤销’被点击”。然后关掉小样窗口，脚本会删除临时快捷方式和这条通知。
#
# 为什么要快捷方式：2026-11-22 在 Windows 11（26200）上实测，只在注册表里登记的应用身份（Windows App SDK
# 的通知接口在非商店安装时用的就是这种）发出的通知会被系统收下但不显示；带同一身份的开始菜单快捷方式才会显示。
# 正式版由安装程序建这个快捷方式。

param(
    [string]$App = (Join-Path $PSScriptRoot '..\..\src\Guixu.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\Guixu.App.exe'),
    [string]$Aumid = 'Guixu.Spike'
)
$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
$env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'

Add-Type @"
using System; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
public static class GuixuShortcut {
  [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class CShellLink {}
  [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
  interface IShellLinkW {
    void GetPath(IntPtr a, int b, IntPtr c, uint d); void GetIDList(out IntPtr p); void SetIDList(IntPtr p);
    void GetDescription(IntPtr a, int b); void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
    void GetWorkingDirectory(IntPtr a, int b); void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
    void GetArguments(IntPtr a, int b); void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
    void GetHotkey(out short h); void SetHotkey(short h); void GetShowCmd(out int c); void SetShowCmd(int c);
    void GetIconLocation(IntPtr a, int b, out int c); void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int i);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, uint r); void Resolve(IntPtr h, uint f);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
  }
  [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Fmtid; public uint Pid; }
  [StructLayout(LayoutKind.Sequential)] struct PropVariant { public ushort Vt; ushort r1, r2, r3; public IntPtr Value; IntPtr extra; }
  [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
  interface IPropertyStore {
    void GetCount(out uint c); void GetAt(uint i, out PropertyKey k); void GetValue(ref PropertyKey k, out PropVariant v);
    void SetValue(ref PropertyKey k, ref PropVariant v); void Commit();
  }
  public static void Create(string path, string target, string aumid) {
    var link = (IShellLinkW)new CShellLink();
    link.SetPath(target);
    var store = (IPropertyStore)link;
    var key = new PropertyKey { Fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Pid = 5 };   // System.AppUserModel.ID
    var value = new PropVariant { Vt = 31, Value = Marshal.StringToCoTaskMemUni(aumid) };
    store.SetValue(ref key, ref value);
    store.Commit();
    Marshal.FreeCoTaskMem(value.Value);
    ((IPersistFile)link).Save(path, true);
  }
}
"@
[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null

$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Guixu Spike (test).lnk'
$folder = Join-Path ([IO.Path]::GetTempPath()) ('guixu-notify-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
New-Item -ItemType Directory $folder | Out-Null
try {
    [GuixuShortcut]::Create($shortcut, $App, $Aumid)
    Start-Sleep -Seconds 3   # 让开始菜单认出新快捷方式
    Write-Host '已发送测试通知。请点横幅上的“撤销”，看小样窗口底部的状态；看完关掉小样窗口。'
    $process = Start-Process $App -ArgumentList '--open', "`"$folder`"", '--aumid', $Aumid, '--notify' -PassThru
    $process.WaitForExit()
}
finally {
    try { [Windows.UI.Notifications.ToastNotificationManager]::History.Remove('guixu-spike', 'guixu-spike', $Aumid) } catch { }
    if (Test-Path $shortcut) { Remove-Item $shortcut -Force }
    Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host '已删除临时快捷方式和测试通知。'
}
