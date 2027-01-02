using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Guixu.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Guixu.App.Explorer;

/// <summary>系统“打开方式”子菜单中的推荐应用条目。</summary>
internal sealed record OpenWithApp(string DisplayName, string HandlerKey, bool Recommended);

/// <summary>
/// Windows Shell / COM 互操作层：
/// 1) 打开方式（SHAssocEnumHandlers + IAssocHandler.Invoke + SHOpenWithDialog）
/// 2) 原生属性页（单选/目录/驱动器 ShellExecuteEx + 多选 SHMultiFileProperties）
/// 3) 以管理员身份运行、快捷方式 (.lnk) 创建与解析、设为桌面背景、系统共享面板
/// 4) Windows 原生完整右键菜单（IContextMenu / IContextMenu2 / IContextMenu3，支持单选/多选/跨目录/空白处）
/// </summary>
internal static class ShellInterop
{
    private const int ErrorCancelled = 1223;
    private const int HResultCancelled = unchecked((int)0x800704C7);
    private const uint AssocFilterRecommended = 1;
    private const uint OaifAllowRegistration = 0x0001;
    private const uint OaifRegisterExt = 0x0002;
    private const uint OaifExec = 0x0004;
    private const uint SeeMaskInvokeIdList = 0x0000000C;
    private const int SwShowNormal = 1;
    private const int SwShow = 5;
    private const uint SpiSetDeskWallpaper = 0x0014;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    private const uint CmfNormal = 0x00000000;
    private const uint CmfExplore = 0x00000004;
    private const uint CmfExtendedVerbs = 0x00000100;
    private const uint CmicMaskUnicode = 0x00004000;
    private const uint CmicMaskPtInvoke = 0x20000000;
    private const uint TpmLeftButton = 0x0000;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint WmNull = 0x0000;
    private const uint WmMeasureItem = 0x002C;
    private const uint WmDrawItem = 0x002B;
    private const uint WmInitMenuPopup = 0x0117;
    private const uint WmMenuChar = 0x0120;
    private const uint WsPopup = 0x80000000;

    private static readonly Guid BhidDataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid BhidSfUiObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5");
    private static readonly Guid IidIDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid IidIShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IidIContextMenu = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid IidIContextMenu2 = new("000214F4-0000-0000-C000-000000000046");
    private static readonly Guid IidIContextMenu3 = new("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719");
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidDataTransferManager = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".com", ".msc", ".ps1", ".vbs", ".wsf",
    };

    private static readonly HashSet<string> WallpaperExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".dib", ".jfif", ".jpe", ".tif", ".tiff", ".webp",
    };

    private static readonly Lock ShareLock = new();
    private static DataTransferManager? _shareManager;
    private static Windows.Foundation.TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? _shareHandler;

    private static readonly WndProcDelegate HostWndProcDelegate = HostWndProc;
    private static bool _hostClassRegistered;
    private const string HostClassName = "GuixuShellContextMenuHost";

    [ThreadStatic] private static IContextMenu2? _activeCm2;
    [ThreadStatic] private static IContextMenu3? _activeCm3;

    public static bool CanRunAsAdmin(string path) =>
        ExecutableExtensions.Contains(Path.GetExtension(path));

    public static bool IsPowerShellScript(string path) =>
        path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

    public static bool IsZipArchive(string path) =>
        path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public static bool IsShortcut(string path) =>
        path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    public static bool IsWallpaperImage(string path) =>
        WallpaperExtensions.Contains(Path.GetExtension(path));

    // ── 终端与 PowerShell 启动 ────────────────────────────────

    public static string? LaunchTerminal(TerminalLaunchSpec spec)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = spec.FileName,
                Arguments = spec.Arguments,
                WorkingDirectory = Directory.Exists(spec.WorkingDirectory) ? spec.WorkingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = spec.UseShellExecute,
            };
            if (!string.IsNullOrEmpty(spec.Verb))
                psi.Verb = spec.Verb;
            Process.Start(psi)?.Dispose();
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return $"无法启动终端：{ex.Message}";
        }
    }

    // ── 打开方式（推荐应用枚举 + 调用 + 选择其他应用对话框） ───

    public static List<OpenWithApp> EnumerateOpenWithHandlers(string filePath, int maxCount = 12)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return [];

        var result = new List<OpenWithApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumAssocHandlers? enumerator = null;
        try
        {
            var hr = SHAssocEnumHandlers(ext, AssocFilterRecommended, out enumerator);
            if (hr < 0 || enumerator is null)
                return result;

            while (result.Count < maxCount)
            {
                var nextHr = enumerator.Next(1, out var handler, out var fetched);
                if (nextHr != 0 || fetched == 0 || handler is null)
                    break;
                try
                {
                    if (handler.GetName(out var key) >= 0 && handler.GetUIName(out var uiName) >= 0
                        && !string.IsNullOrWhiteSpace(uiName) && !string.IsNullOrWhiteSpace(key))
                    {
                        var dedupKey = uiName.Trim() + "|" + Path.GetFileName(key.Trim());
                        if (seen.Add(dedupKey))
                            result.Add(new OpenWithApp(uiName.Trim(), key.Trim(), handler.IsRecommended() == 0));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(handler);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (enumerator is not null)
                Marshal.ReleaseComObject(enumerator);
        }
        return result;
    }

    public static string? InvokeOpenWithHandler(string filePath, string handlerKey)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return "该文件没有扩展名，请使用“选择其他应用…”。";

        IEnumAssocHandlers? enumerator = null;
        IShellItem? shellItem = null;
        nint dataObjectPtr = 0;
        try
        {
            if (SHAssocEnumHandlers(ext, AssocFilterRecommended, out enumerator) < 0 || enumerator is null)
                return "未能读取系统关联应用列表。";

            while (true)
            {
                var nextHr = enumerator.Next(1, out var handler, out var fetched);
                if (nextHr != 0 || fetched == 0 || handler is null)
                    break;
                try
                {
                    if (handler.GetName(out var key) < 0
                        || !string.Equals(key?.Trim(), handlerKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var itemHr = SHCreateItemFromParsingName(filePath, 0, IidIShellItem, out shellItem);
                    if (itemHr < 0 || shellItem is null)
                        return "无法访问该文件。";
                    var bindHr = shellItem.BindToHandler(0, BhidDataObject, IidIDataObject, out dataObjectPtr);
                    if (bindHr < 0 || dataObjectPtr == 0)
                        return "无法构造文件打开上下文。";

                    var invokeHr = handler.Invoke(dataObjectPtr);
                    if (invokeHr < 0 && invokeHr != HResultCancelled)
                        return $"打开失败（0x{invokeHr:X8}）。";
                    return null;
                }
                finally
                {
                    Marshal.ReleaseComObject(handler);
                }
            }
            return "未找到对应的打开方式，请尝试“选择其他应用…”。";
        }
        catch (Exception ex)
        {
            return $"无法使用所选应用打开：{ex.Message}";
        }
        finally
        {
            if (dataObjectPtr != 0)
                Marshal.Release(dataObjectPtr);
            if (shellItem is not null)
                Marshal.ReleaseComObject(shellItem);
            if (enumerator is not null)
                Marshal.ReleaseComObject(enumerator);
        }
    }

    public static void ShowOpenWithDialog(nint ownerHwnd, string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var thread = new Thread(() =>
        {
            try
            {
                var info = new OpenAsInfo
                {
                    pcszFile = full,
                    pcszClass = null,
                    oaifInFlags = OaifAllowRegistration | OaifRegisterExt | OaifExec,
                };
                var hr = SHOpenWithDialog(0, in info);
                if (hr < 0 && hr != HResultCancelled)
                    ShellExecuteVerb(ownerHwnd, full, "openas");
            }
            catch (Exception)
            {
                try { ShellExecuteVerb(ownerHwnd, full, "openas"); }
                catch (Exception) { }
            }
        })
        {
            IsBackground = true,
            Name = "Guixu.OpenWithDialog",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    // ── 以管理员身份运行 ──────────────────────────────────────

    public static string? RunAsAdmin(string filePath)
    {
        try
        {
            var full = Path.GetFullPath(filePath);
            Process.Start(new ProcessStartInfo(full)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(full) ?? "",
            })?.Dispose();
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return $"无法以管理员身份运行：{ex.Message}";
        }
    }

    // ── 原生属性对话框（单选/多选/目录/驱动器） ───────────────

    public static string? ShowProperties(nint ownerHwnd, IReadOnlyList<string> paths)
    {
        var existing = paths.Where(Files.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.Count == 0)
            return "选中的项目已不存在。";

        if (existing.Count == 1)
            return ShellExecuteVerb(ownerHwnd, existing[0], "properties") ? null : "无法打开系统属性对话框。";

        var pidls = new List<nint>(existing.Count);
        IShellItemArray? array = null;
        nint dataObjPtr = 0;
        try
        {
            foreach (var path in existing)
            {
                if (SHParseDisplayName(path, 0, out var pidl, 0, out _) == 0 && pidl != 0)
                    pidls.Add(pidl);
            }
            if (pidls.Count == 0)
                return "无法读取选中项目的属性。";
            var arrHr = SHCreateShellItemArrayFromIDLists((uint)pidls.Count, [.. pidls], out array);
            if (arrHr < 0 || array is null)
                return ShellExecuteVerb(ownerHwnd, existing[0], "properties") ? null : "无法打开多选属性对话框。";
            var bindHr = array.BindToHandler(0, BhidDataObject, IidIDataObject, out dataObjPtr);
            if (bindHr < 0 || dataObjPtr == 0)
                return ShellExecuteVerb(ownerHwnd, existing[0], "properties") ? null : "无法打开多选属性对话框。";
            var propHr = SHMultiFileProperties(dataObjPtr, 0);
            return propHr >= 0 ? null : $"无法打开属性对话框（0x{propHr:X8}）。";
        }
        catch (Exception ex)
        {
            return $"打开属性失败：{ex.Message}";
        }
        finally
        {
            if (dataObjPtr != 0)
                Marshal.Release(dataObjPtr);
            if (array is not null)
                Marshal.ReleaseComObject(array);
            foreach (var pidl in pidls)
                Marshal.FreeCoTaskMem(pidl);
        }
    }

    // ── 快捷方式 (.lnk) 创建与解析 ────────────────────────────

    public static string CreateShortcut(string targetPath, string destinationFolder)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var destDir = Path.GetFullPath(destinationFolder);
        Directory.CreateDirectory(destDir);
        var baseName = Path.GetFileName(fullTarget.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(baseName))
            baseName = fullTarget.TrimEnd('\\', ':');
        if (!Directory.Exists(fullTarget))
        {
            var stem = Files.Stem(baseName);
            if (stem.Length > 0)
                baseName = stem;
        }
        var shortcutPath = Files.FreeTarget(destDir, Names.Check($"{baseName} - 快捷方式.lnk"), new HashSet<string>(), out _);

        nint linkPtr = 0;
        IShellLinkW? link = null;
        try
        {
            var hr = CoCreateInstance(ClsidShellLink, 0, 1 /* CLSCTX_INPROC_SERVER */, IidIShellLinkW, out linkPtr);
            if (hr < 0 || linkPtr == 0)
                throw new GuixuException($"无法创建快捷方式组件（0x{hr:X8}）。");
            link = (IShellLinkW)Marshal.GetObjectForIUnknown(linkPtr);
            var setPathHr = link.SetPath(fullTarget);
            if (setPathHr < 0)
                throw new GuixuException($"设置快捷方式目标失败（0x{setPathHr:X8}）。");
            var workDir = Directory.Exists(fullTarget) ? fullTarget : (Path.GetDirectoryName(fullTarget) ?? destDir);
            var setDirHr = link.SetWorkingDirectory(workDir);
            if (setDirHr < 0)
                throw new GuixuException($"设置快捷方式工作目录失败（0x{setDirHr:X8}）。");
            var saveHr = ((IPersistFile)link).Save(shortcutPath, true);
            if (saveHr < 0 || !File.Exists(shortcutPath))
                throw new GuixuException($"保存快捷方式失败（0x{saveHr:X8}）。");
            return shortcutPath;
        }
        finally
        {
            if (link is not null)
                Marshal.ReleaseComObject(link);
            if (linkPtr != 0)
                Marshal.Release(linkPtr);
        }
    }

    public static string? ResolveShortcutTarget(string lnkPath)
    {
        if (!File.Exists(lnkPath))
            return null;
        nint linkPtr = 0;
        IShellLinkW? link = null;
        try
        {
            var hr = CoCreateInstance(ClsidShellLink, 0, 1, IidIShellLinkW, out linkPtr);
            if (hr < 0 || linkPtr == 0)
                return null;
            link = (IShellLinkW)Marshal.GetObjectForIUnknown(linkPtr);
            if (((IPersistFile)link).Load(Path.GetFullPath(lnkPath), 0 /* STGM_READ */) < 0)
                return null;
            var sb = new StringBuilder(1024);
            var getHr = link.GetPath(sb, sb.Capacity, 0, 4 /* SLGP_RAWPATH */);
            if (getHr < 0 || sb.Length == 0)
                getHr = link.GetPath(sb, sb.Capacity, 0, 0);
            var target = Environment.ExpandEnvironmentVariables(sb.ToString().Trim());
            return target.Length > 0 ? target : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (link is not null)
                Marshal.ReleaseComObject(link);
            if (linkPtr != 0)
                Marshal.Release(linkPtr);
        }
    }

    // ── 设为桌面背景 & 系统共享 ───────────────────────────────

    public static string? SetDesktopWallpaper(string imagePath)
    {
        var full = Path.GetFullPath(imagePath);
        if (!File.Exists(full))
            return "图片文件不存在。";
        return SystemParametersInfoW(SpiSetDeskWallpaper, 0, full, SpifUpdateIniFile | SpifSendChange)
            ? null
            : "无法设为桌面背景。";
    }

    public static async Task<string?> ShowShareUiAsync(nint ownerHwnd, IReadOnlyList<string> paths)
    {
        var items = new List<IStorageItem>();
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                    items.Add(await StorageFolder.GetFolderFromPathAsync(path));
                else if (File.Exists(path))
                    items.Add(await StorageFile.GetFileFromPathAsync(path));
            }
            catch (Exception)
            {
            }
        }
        if (items.Count == 0)
            return "没有可供共享的有效文件。";

        try
        {
            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            var iid = IidDataTransferManager;
            var dtmPtr = interop.GetForWindow(ownerHwnd, ref iid);
            if (dtmPtr == 0)
                return "当前窗口不支持系统共享面板。";
            var dtm = WinRT.MarshalInterface<DataTransferManager>.FromAbi(dtmPtr);
            Marshal.Release(dtmPtr);

            lock (ShareLock)
            {
                if (_shareManager is not null && _shareHandler is not null)
                    _shareManager.DataRequested -= _shareHandler;
                _shareManager = dtm;
                _shareHandler = (_, args) =>
                {
                    args.Request.Data.Properties.Title = items.Count == 1 ? items[0].Name : $"{items.Count} 个项目";
                    args.Request.Data.SetStorageItems(items, readOnly: true);
                };
                dtm.DataRequested += _shareHandler;
            }
            interop.ShowShareUIForWindow(ownerHwnd);
            return null;
        }
        catch (Exception ex)
        {
            return $"无法打开系统共享：{ex.Message}";
        }
    }

    // ── Windows 原生右键菜单宿主（IContextMenu / 2 / 3） ───────

    public static bool ShowNativeContextMenu(nint ownerHwnd, IReadOnlyList<string>? itemPaths, string? backgroundFolder, NativePoint? screenPoint = null)
    {
        if (!GetCursorPos(out var cursor))
            cursor = new NativePoint();
        var pt = screenPoint ?? cursor;

        var helperHwnd = CreateMenuHostWindow(ownerHwnd);
        if (helperHwnd == 0)
            return false;

        nint hMenu = 0;
        nint cmPtr = 0;
        IContextMenu? cm = null;
        IContextMenu2? cm2 = null;
        IContextMenu3? cm3 = null;
        nint dirPtr = 0;
        var workingDir = backgroundFolder ?? "";

        try
        {
            if (itemPaths is { Count: > 0 })
            {
                cmPtr = QueryItemsContextMenu(helperHwnd, itemPaths, out var detectedDir);
                if (string.IsNullOrEmpty(workingDir))
                    workingDir = detectedDir;
            }
            else if (!string.IsNullOrWhiteSpace(backgroundFolder) && Directory.Exists(backgroundFolder))
            {
                cmPtr = QueryBackgroundContextMenu(helperHwnd, backgroundFolder);
            }

            if (cmPtr == 0)
                return false;

            cm = (IContextMenu)Marshal.GetObjectForIUnknown(cmPtr);
            cm3 = cm as IContextMenu3;
            cm2 = cm as IContextMenu2;

            hMenu = CreatePopupMenu();
            if (hMenu == 0)
                return false;

            const uint idCmdFirst = 1;
            const uint idCmdLast = 0x7FFF;
            var queryHr = cm.QueryContextMenu(hMenu, 0, idCmdFirst, idCmdLast, CmfNormal | CmfExplore | CmfExtendedVerbs);
            if (queryHr < 0)
                return false;

            _activeCm2 = cm2;
            _activeCm3 = cm3;
            SetForegroundWindow(helperHwnd);
            var selected = TrackPopupMenuEx(hMenu, TpmReturnCmd | TpmLeftButton | TpmRightButton, pt.X, pt.Y, helperHwnd, 0);
            PostMessageW(helperHwnd, WmNull, 0, 0);
            _activeCm2 = null;
            _activeCm3 = null;

            if (selected < idCmdFirst)
                return false;

            var cmdOffset = (nint)(selected - idCmdFirst);
            if (!string.IsNullOrEmpty(workingDir) && Directory.Exists(workingDir))
                dirPtr = Marshal.StringToHGlobalUni(workingDir);

            var invoke = new CmInvokeCommandInfoEx
            {
                cbSize = Marshal.SizeOf<CmInvokeCommandInfoEx>(),
                fMask = CmicMaskUnicode | CmicMaskPtInvoke,
                hwnd = ownerHwnd,
                lpVerb = cmdOffset,
                lpVerbW = cmdOffset,
                lpDirectoryW = dirPtr,
                nShow = SwShowNormal,
                ptInvoke = pt,
            };
            cm.InvokeCommand(in invoke);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _activeCm2 = null;
            _activeCm3 = null;
            if (dirPtr != 0)
                Marshal.FreeHGlobal(dirPtr);
            if (hMenu != 0)
                DestroyMenu(hMenu);
            if (cm is not null)
                Marshal.FinalReleaseComObject(cm);
            if (cmPtr != 0)
                Marshal.Release(cmPtr);
            DestroyWindow(helperHwnd);
        }
    }

    private static nint QueryItemsContextMenu(nint hwnd, IReadOnlyList<string> paths, out string workingDir)
    {
        workingDir = "";
        var existing = paths.Where(Files.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.Count == 0)
            return 0;
        workingDir = Path.GetDirectoryName(existing[0]) ?? existing[0];

        var pidls = new List<nint>(existing.Count);
        IShellItemArray? array = null;
        try
        {
            foreach (var path in existing)
            {
                if (SHParseDisplayName(path, 0, out var pidl, 0, out _) == 0 && pidl != 0)
                    pidls.Add(pidl);
            }
            if (pidls.Count == 0)
                return 0;

            // 同目录单选或多选优先走 IShellFolder.GetUIObjectOf，确保传统与现代第三方外壳扩展（7-Zip/Git/VS Code 等）全部呈现。
            var firstParent = Path.GetDirectoryName(existing[0]);
            var sameParent = !string.IsNullOrEmpty(firstParent)
                && existing.All(p => string.Equals(Path.GetDirectoryName(p), firstParent, StringComparison.OrdinalIgnoreCase));
            if (sameParent && SHBindToParent(pidls[0], IidIShellFolder, out var parentFolder, out _) == 0 && parentFolder is not null)
            {
                try
                {
                    var childPidls = new nint[pidls.Count];
                    for (var i = 0; i < pidls.Count; i++)
                        childPidls[i] = ILFindLastID(pidls[i]);
                    uint reserved = 0;
                    if (parentFolder.GetUIObjectOf(hwnd, (uint)childPidls.Length, childPidls, IidIContextMenu, ref reserved, out var cmPtr) == 0 && cmPtr != 0)
                        return cmPtr;
                }
                finally
                {
                    Marshal.ReleaseComObject(parentFolder);
                }
            }

            // 跨目录多选（搜索/标签视图）或驱动器根目录走 IShellItemArray.BindToHandler(BHID_SFUIObject)。
            if (SHCreateShellItemArrayFromIDLists((uint)pidls.Count, [.. pidls], out array) == 0 && array is not null)
            {
                if (array.BindToHandler(0, BhidSfUiObject, IidIContextMenu, out var cmPtr) == 0 && cmPtr != 0)
                    return cmPtr;
            }
            return 0;
        }
        finally
        {
            if (array is not null)
                Marshal.ReleaseComObject(array);
            foreach (var pidl in pidls)
                Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static nint QueryBackgroundContextMenu(nint hwnd, string folder)
    {
        nint pidl = 0;
        nint folderPtr = 0;
        IShellFolder? shellFolder = null;
        try
        {
            if (SHParseDisplayName(Path.GetFullPath(folder), 0, out pidl, 0, out _) != 0 || pidl == 0)
                return 0;
            if (SHBindToObject(0, pidl, 0, IidIShellFolder, out folderPtr) != 0 || folderPtr == 0)
                return 0;
            shellFolder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
            return shellFolder.CreateViewObject(hwnd, IidIContextMenu, out var cmPtr) == 0 ? cmPtr : 0;
        }
        finally
        {
            if (shellFolder is not null)
                Marshal.ReleaseComObject(shellFolder);
            if (folderPtr != 0)
                Marshal.Release(folderPtr);
            if (pidl != 0)
                Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static nint CreateMenuHostWindow(nint ownerHwnd)
    {
        var hInstance = GetModuleHandleW(null);
        if (!_hostClassRegistered)
        {
            var wc = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                lpfnWndProc = HostWndProcDelegate,
                hInstance = hInstance,
                lpszClassName = HostClassName,
            };
            RegisterClassExW(in wc);
            _hostClassRegistered = true;
        }
        return CreateWindowExW(0, HostClassName, "", WsPopup, 0, 0, 0, 0, ownerHwnd, 0, hInstance, 0);
    }

    private static nint HostWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg is WmInitMenuPopup or WmDrawItem or WmMeasureItem or WmMenuChar)
        {
            try
            {
                if (_activeCm3 is not null && _activeCm3.HandleMenuMsg2(msg, wParam, lParam, out var result) >= 0)
                    return msg == WmMenuChar ? result : 0;
                if (_activeCm2 is not null && _activeCm2.HandleMenuMsg(msg, wParam, lParam) >= 0)
                    return 0;
            }
            catch (Exception)
            {
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static bool ShellExecuteVerb(nint ownerHwnd, string path, string verb)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = SeeMaskInvokeIdList,
            hwnd = ownerHwnd,
            lpVerb = verb,
            lpFile = path,
            nShow = SwShow,
        };
        return ShellExecuteExW(ref info);
    }

    // ── Win32 / COM 声明 ──────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string pcszFile;
        public string? pcszClass;
        public uint oaifInFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIcon;
        public nint hProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CmInvokeCommandInfoEx
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public nint lpVerb;
        public nint lpParameters;
        public nint lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public nint hIcon;
        public nint lpTitle;
        public nint lpVerbW;
        public nint lpParametersW;
        public nint lpDirectoryW;
        public nint lpTitleW;
        public NativePoint ptInvoke;
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumAssocHandlers
    {
        [PreserveSig] int Next(uint celt, out IAssocHandler rgelt, out uint pceltFetched);
    }

    [ComImport, Guid("F04061AC-1659-4a3f-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssocHandler
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string ppsz);
        [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string ppsz);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string ppszPath, out int pIndex);
        [PreserveSig] int IsRecommended();
        [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string pszDescription);
        [PreserveSig] int Invoke(nint pdo);
        [PreserveSig] int CreateInvoker(nint pdo, out nint ppInvoker);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(nint hwnd, nint pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, ref uint pchEaten, out nint ppidl, ref uint pdwAttributes);
        [PreserveSig] int EnumObjects(nint hwnd, uint grfFlags, out nint ppenumIDList);
        [PreserveSig] int BindToObject(nint pidl, nint pbc, in Guid riid, out nint ppv);
        [PreserveSig] int BindToStorage(nint pidl, nint pbc, in Guid riid, out nint ppv);
        [PreserveSig] int CompareIDs(nint lParam, nint pidl1, nint pidl2);
        [PreserveSig] int CreateViewObject(nint hwndOwner, in Guid riid, out nint ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [In, MarshalAs(UnmanagedType.LPArray)] nint[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(nint hwndOwner, uint cidl, [In, MarshalAs(UnmanagedType.LPArray)] nint[] apidl, in Guid riid, ref uint rgfReserved, out nint ppv);
        [PreserveSig] int GetDisplayNameOf(nint pidl, uint uFlags, out nint pName);
        [PreserveSig] int SetNameOf(nint hwnd, nint pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out nint ppidlOut);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(in CmInvokeCommandInfoEx pici);
        [PreserveSig] int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(in CmInvokeCommandInfoEx pici);
        [PreserveSig] int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, nuint wParam, nint lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(in CmInvokeCommandInfoEx pici);
        [PreserveSig] int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, nuint wParam, nint lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, nuint wParam, nint lParam, out nint plResult);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, nint pfd, uint fFlags);
        [PreserveSig] int GetIDList(out nint ppidl);
        [PreserveSig] int SetIDList(nint pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out short pwHotkey);
        [PreserveSig] int SetHotkey(short wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(nint hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        [PreserveSig] int Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig] int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig] int GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        nint GetForWindow([In] nint appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(nint appWindow);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHAssocEnumHandlers(string pszExtra, uint afFilter, out IEnumAssocHandlers ppEnumHandler);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out IShellItem ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(nint hwndParent, in OpenAsInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, nint pbc, out nint ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(uint cidl, [In, MarshalAs(UnmanagedType.LPArray)] nint[] rgpidl, out IShellItemArray ppsiItemArray);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(nint pidl, in Guid riid, out IShellFolder ppv, out nint ppidlLast);

    [DllImport("shell32.dll")]
    private static extern int SHBindToObject(nint psf, nint pidl, nint pbc, in Guid riid, out nint ppv);

    [DllImport("shell32.dll")]
    private static extern nint ILFindLastID(nint pidl);

    [DllImport("shell32.dll")]
    private static extern int SHMultiFileProperties(nint pdtobj, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(in WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
