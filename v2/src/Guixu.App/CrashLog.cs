namespace Guixu.App;

/// <summary>界面进程的异常日志：%LOCALAPPDATA%\Guixu2\logs\ui-errors.log，超过 1 MB 时从头写。</summary>
public static class CrashLog
{
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guixu2", "logs", "ui-errors.log");

    public static void Write(string where, Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1024 * 1024)
                File.Delete(FilePath);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 记日志失败不能再引出新的异常。
        }
    }
}
