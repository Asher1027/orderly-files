namespace Guixu.Core;

/// <summary>可以直接展示给用户的错误，对应 1.4.0 中的 ValueError。</summary>
public class GuixuException(string message) : Exception(message);

/// <summary>源和目标不在同一个卷上，需要改用复制加校验。</summary>
public sealed class CrossVolumeException(string message) : IOException(message, unchecked((int)0x80070011));

public sealed class TaskCancelledException() : Exception("任务已取消。");

public static class Errors
{
    /// <summary>
    /// 引擎只处理这三类错误，并把它们记入逐文件日志。
    /// 其他异常视同进程中断：不做清理，留给下次启动时的中断恢复。
    /// </summary>
    public static bool IsExpected(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or GuixuException;

    public static IOException Exists(string path) =>
        new($"目标已存在 ({path})", unchecked((int)0x80070050));

    public static bool IsExists(Exception exception) => Win32Code(exception) is 80 or 183;

    public static int Win32Code(Exception exception) =>
        (exception.HResult & 0xFFFF0000) == 0x80070000 ? exception.HResult & 0xFFFF : -1;

    public static string Text(Exception exception)
    {
        var code = Win32Code(exception);
        if (code is 32 or 33)
            return "文件正被其他程序使用，关闭后重试。";
        if (code == 5 || exception is UnauthorizedAccessException)
            return "没有访问权限，或文件正被占用，请检查后重试。";
        if (code is 80 or 183)
            return "目标位置已有同名文件，未覆盖。请重新预览或处理同名文件。";
        if (code is 2 or 3 || exception is FileNotFoundException or DirectoryNotFoundException)
            return "文件或文件夹已不存在，请检查路径或磁盘连接。";
        if (code is 112 or 39)
            return "目标磁盘空间不足，清理空间后重试。";
        return exception.Message;
    }
}
