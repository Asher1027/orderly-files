using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Guixu.Agent.Shell;

// 悬浮球用到的窗口、绘制和拖放接口。小样阶段手写声明；阶段 1 外壳接口变多后按规划改用 CsWin32 生成。

[StructLayout(LayoutKind.Sequential)]
internal struct WindowClass
{
    public uint Size, Style;
    public nint WindowProc;
    public int ClassExtra, WindowExtra;
    public nint Instance, Icon, Cursor, Background, MenuName, ClassName, SmallIcon;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Point
{
    public int X, Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rect
{
    public int Left, Top, Right, Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Message
{
    public nint Window;
    public uint Id;
    public nuint WParam;
    public nint LParam;
    public uint Time;
    public Point Cursor;
    public uint Private;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BitmapHeader
{
    public uint Size;
    public int Width, Height;
    public ushort Planes, BitCount;
    public uint Compression, SizeImage;
    public int XPelsPerMeter, YPelsPerMeter;
    public uint ClrUsed, ClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BlendFunction
{
    public byte Op, Flags, SourceAlpha, Format;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TrackMouseEventOptions
{
    public uint Size, Flags;
    public nint Window;
    public uint HoverTime;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MonitorInfoEx
{
    public uint Size;
    public Rect Monitor;
    public Rect Work;
    public uint Flags;
    public fixed char DeviceName[32];
}

[StructLayout(LayoutKind.Sequential)]
internal struct FormatEtc
{
    public ushort Format;
    public nint TargetDevice;
    public uint Aspect;
    public int Index;
    public uint Medium;

    /// <summary>资源管理器拖放文件时使用的格式：一组文件路径。</summary>
    public static FormatEtc FileDrop => new() { Format = 15, Aspect = 1, Index = -1, Medium = 1 };
}

[StructLayout(LayoutKind.Sequential)]
internal struct StorageMedium
{
    public uint Medium;
    public nint Handle;
    public nint Release;
}

[GeneratedComInterface, Guid("0000010e-0000-0000-C000-000000000046")]
internal partial interface IDataObject
{
    [PreserveSig] int GetData(in FormatEtc format, out StorageMedium medium);
    [PreserveSig] int GetDataHere(in FormatEtc format, ref StorageMedium medium);
    [PreserveSig] int QueryGetData(in FormatEtc format);
}

[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal partial interface IDropTarget
{
    [PreserveSig] int DragEnter(IDataObject data, uint keys, Point point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, Point point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(IDataObject data, uint keys, Point point, ref uint effect);
}

[GeneratedComInterface, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
internal partial interface IShellItem
{
    [PreserveSig] int BindToHandler(nint bindContext, in Guid handler, in Guid interfaceId, out nint result);
}

internal static class Iids
{
    public static readonly Guid DataObject = new("0000010e-0000-0000-C000-000000000046");
    public static readonly Guid DropTarget = new("00000122-0000-0000-C000-000000000046");
    public static readonly Guid ShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
}

internal static unsafe partial class Win32
{
    public const uint WsPopup = 0x80000000;
    public const uint CsDblClks = 0x0008;
    public const uint ExLayered = 0x80000, ExTopmost = 0x8, ExToolWindow = 0x80, ExNoActivate = 0x08000000;
    public const uint WmDestroy = 0x2, WmActivate = 0x6, WmClose = 0x10, WmDisplayChange = 0x7E, WmNcHitTest = 0x84, WmKeyDown = 0x100, WmChar = 0x102, WmTimer = 0x113;
    public const uint WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202, WmLButtonDblClk = 0x203, WmRButtonUp = 0x205, WmExitSizeMove = 0x232, WmMouseLeave = 0x2A3, WmDpiChanged = 0x2E0, WmHotkey = 0x312;
    public const int HitClient = 1, HitCaption = 2, ShowHide = 0, ShowNormal = 1, ShowNoActivate = 4;
    public const uint DropEffectNone = 0, DropEffectCopy = 1;
    public const uint MonitorDefaultToNearest = 2;
    public const uint TmeLeave = 2;
    public const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    [LibraryImport("user32.dll", SetLastError = true)] public static partial ushort RegisterClassExW(in WindowClass windowClass);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial nint CreateWindowExW(uint exStyle, char* className, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll")] public static partial nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] public static partial int GetMessageW(out Message message, nint window, uint min, uint max);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool TranslateMessage(in Message message);
    [LibraryImport("user32.dll")] public static partial nint DispatchMessageW(in Message message);
    [LibraryImport("user32.dll")] public static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ShowWindow(nint window, int command);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32.dll")] public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll")] public static partial int GetClassNameW(nint window, char* buffer, int maxCount);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetWindowRect(nint window, out Rect rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] public static partial nint SetCapture(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ReleaseCapture();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool TrackMouseEvent(ref TrackMouseEventOptions options);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromPoint(Point point, uint flags);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfoEx info);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UpdateLayeredWindow(nint window, nint screen, Point* position, Point* size, nint source, Point* sourcePoint, uint colorKey, in BlendFunction blend, uint flags);
    [LibraryImport("user32.dll")] public static partial nint GetDC(nint window);
    [LibraryImport("user32.dll")] public static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("user32.dll")] public static partial nint LoadCursorW(nint instance, nint name);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SystemParametersInfoW(uint action, uint parameter, out Rect rect, uint flags);
    [LibraryImport("user32.dll")] public static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll")] public static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetProcessDpiAwarenessContext(nint context);
    [LibraryImport("user32.dll")] public static partial nuint SetTimer(nint window, nuint id, uint milliseconds, nint callback);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool KillTimer(nint window, nuint id);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("kernel32.dll")] public static partial nint GetModuleHandleW(nint name);
    [LibraryImport("gdi32.dll")] public static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] public static partial nint CreateDIBSection(nint dc, in BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] public static partial nint SelectObject(nint dc, nint handle);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteObject(nint handle);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteDC(nint dc);
    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string faceName);
    [LibraryImport("gdi32.dll")] public static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32.dll")] public static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("user32.dll")] public static partial int DrawTextW(nint dc, char* text, int count, ref Rect rect, uint format);
    [LibraryImport("ole32.dll")] public static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32.dll")] public static partial int RegisterDragDrop(nint window, nint dropTarget);
    [LibraryImport("ole32.dll")] public static partial int RevokeDragDrop(nint window);
    [LibraryImport("ole32.dll")] public static partial void ReleaseStgMedium(ref StorageMedium medium);
    [LibraryImport("shell32.dll")] public static partial uint DragQueryFileW(nint drop, uint index, char* buffer, uint length);
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId, out nint item);
}
