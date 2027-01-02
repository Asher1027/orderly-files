using System.Text;

namespace Guixu.Core;

/// <summary>终端与 PowerShell 启动偏好。</summary>
public enum TerminalKind
{
    Auto,
    WindowsTerminal,
    PowerShell7,
    WindowsPowerShell,
    Cmd,
}

/// <summary>本机探测到的终端与 Shell 可执行文件路径。</summary>
public sealed record TerminalAvailability(
    string? WindowsTerminalPath,
    string? PowerShell7Path,
    string? WindowsPowerShellPath,
    string? CmdPath)
{
    public bool HasWindowsTerminal => !string.IsNullOrEmpty(WindowsTerminalPath);
    public bool HasPowerShell7 => !string.IsNullOrEmpty(PowerShell7Path);
    public bool HasWindowsPowerShell => !string.IsNullOrEmpty(WindowsPowerShellPath);
    public bool HasCmd => !string.IsNullOrEmpty(CmdPath);

    /// <summary>首选 PowerShell 可执行文件（优先 pwsh 7，其次 Windows PowerShell 5.1）。</summary>
    public string? BestPowerShellPath => PowerShell7Path ?? WindowsPowerShellPath;
}

/// <summary>可直接交给 ProcessStartInfo 的终端启动描述。</summary>
public sealed record TerminalLaunchSpec(
    string FileName,
    string Arguments,
    string WorkingDirectory,
    bool UseShellExecute,
    string? Verb = null);

/// <summary>
/// PowerShell 与 Windows 终端适配规则：本机环境探测、路径安全转义、目录启动、提权启动、.ps1 脚本运行与地址栏快捷命令识别。
/// </summary>
public static class TerminalSpecs
{
    public static TerminalKind ParseKind(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "wt" or "terminal" or "windowsterminal" => TerminalKind.WindowsTerminal,
        "pwsh" or "powershell7" or "ps7" => TerminalKind.PowerShell7,
        "powershell" or "ps" or "windowspowershell" => TerminalKind.WindowsPowerShell,
        "cmd" => TerminalKind.Cmd,
        _ => TerminalKind.Auto,
    };

    public static string ToKey(TerminalKind kind) => kind switch
    {
        TerminalKind.WindowsTerminal => "wt",
        TerminalKind.PowerShell7 => "pwsh",
        TerminalKind.WindowsPowerShell => "powershell",
        TerminalKind.Cmd => "cmd",
        _ => "auto",
    };

    public static string DisplayLabel(TerminalKind kind) => kind switch
    {
        TerminalKind.WindowsTerminal => "Windows Terminal",
        TerminalKind.PowerShell7 => "PowerShell 7 (pwsh)",
        TerminalKind.WindowsPowerShell => "Windows PowerShell 5.1",
        TerminalKind.Cmd => "命令提示符 (CMD)",
        _ => "自动（优先 Windows Terminal + PowerShell 7）",
    };

    /// <summary>地址栏直接输入 pwsh / powershell / wt / cmd 时识别为在当前目录打开对应终端。</summary>
    public static bool TryParseAddressCommand(string? input, out TerminalKind kind)
    {
        var token = (input ?? "").Trim().ToLowerInvariant();
        switch (token)
        {
            case "pwsh" or "pwsh.exe":
                kind = TerminalKind.PowerShell7;
                return true;
            case "powershell" or "powershell.exe" or "ps":
                kind = TerminalKind.WindowsPowerShell;
                return true;
            case "wt" or "wt.exe":
                kind = TerminalKind.WindowsTerminal;
                return true;
            case "cmd" or "cmd.exe":
                kind = TerminalKind.Cmd;
                return true;
            default:
                kind = TerminalKind.Auto;
                return false;
        }
    }

    public static TerminalAvailability Detect(Func<string, bool>? fileExists = null, Func<string, string?>? getEnv = null)
    {
        var exists = fileExists ?? File.Exists;
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var localApp = env("LOCALAPPDATA") ?? "";
        var programFiles = env("ProgramFiles") ?? "";
        var systemRoot = env("SystemRoot") ?? @"C:\Windows";
        var pathVar = env("PATH") ?? "";

        string? FindInPath(string exe)
        {
            foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), exe);
                    if (exists(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                }
            }
            return null;
        }

        string? FirstExisting(params string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrEmpty(candidate) && exists(candidate))
                    return candidate;
            }
            return null;
        }

        var wt = FirstExisting(
            localApp.Length > 0 ? Path.Combine(localApp, "Microsoft", "WindowsApps", "wt.exe") : "",
            FindInPath("wt.exe") ?? "");

        var pwsh = FirstExisting(
            FindInPath("pwsh.exe") ?? "",
            programFiles.Length > 0 ? Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe") : "",
            programFiles.Length > 0 ? Path.Combine(programFiles, "PowerShell", "7-preview", "pwsh.exe") : "",
            localApp.Length > 0 ? Path.Combine(localApp, "Microsoft", "WindowsApps", "pwsh.exe") : "");

        var powershell = FirstExisting(
            Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
            FindInPath("powershell.exe") ?? "");

        var cmd = FirstExisting(
            Path.Combine(systemRoot, "System32", "cmd.exe"),
            FindInPath("cmd.exe") ?? "");

        return new TerminalAvailability(wt, pwsh, powershell, cmd);
    }

    /// <summary>PowerShell 单引号字面量转义：将 PowerShell 词法器识别的 5 种单引号分隔符全部双写转义。</summary>
    public static string EscapePowerShellSingleQuoted(string value) => value
        .Replace("'", "''", StringComparison.Ordinal)
        .Replace("\u2018", "\u2018\u2018", StringComparison.Ordinal)
        .Replace("\u2019", "\u2019\u2019", StringComparison.Ordinal)
        .Replace("\u201A", "\u201A\u201A", StringComparison.Ordinal)
        .Replace("\u201B", "\u201B\u201B", StringComparison.Ordinal);

    /// <summary>将任意路径编码为 PowerShell 纯 Base64 解码表达式，彻底隔离单引号/Unicode 弯引号与元字符词法解析。</summary>
    public static string BuildPowerShellUtf8LiteralExpression(string value) =>
        $"([System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}')))";

    /// <summary>CMD /V:OFF /K cd /d 双引号参数转义：用 "^%" 阻断 %VAR% 环境变量展开。</summary>
    public static string EscapeCmdQuotedArg(string value) =>
        value.Replace("%", "\"^%\"", StringComparison.Ordinal);

    /// <summary>Windows 命令行双引号内参数转义，确保根目录 C:\ 等尾部反斜杠不会转义闭合引号。</summary>
    public static string EscapeWindowsQuotedArg(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        return sb.ToString();
    }

    /// <summary>PowerShell -EncodedCommand 所需的 UTF-16LE Base64 编码，彻底规避引号、分号与特殊符号解析风险。</summary>
    public static string EncodePowerShellCommand(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    internal static string DecodePowerShellCommand(string encoded) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(encoded));

    /// <summary>构造在指定文件夹启动终端的进程参数。提权模式下显式通过 Set-Location -LiteralPath 定位，避免 UAC 退回 System32。</summary>
    public static TerminalLaunchSpec BuildOpenFolder(
        TerminalKind requested,
        string folder,
        bool elevated = false,
        TerminalAvailability? availability = null)
    {
        var avail = availability ?? Detect();
        var dir = NormalizeDirectory(folder);
        var verb = elevated ? "runas" : null;

        if (requested == TerminalKind.Cmd)
        {
            var cmdExe = avail.CmdPath ?? "cmd.exe";
            var cmdArgs = elevated ? $"/V:OFF /K cd /d \"{EscapeCmdQuotedArg(dir)}\"" : "";
            return new TerminalLaunchSpec(cmdExe, cmdArgs, dir, UseShellExecute: true, Verb: verb);
        }

        var useWt = requested == TerminalKind.WindowsTerminal
            || (requested == TerminalKind.Auto && avail.HasWindowsTerminal);

        var psExe = requested switch
        {
            TerminalKind.PowerShell7 => avail.PowerShell7Path ?? avail.WindowsPowerShellPath ?? "powershell.exe",
            TerminalKind.WindowsPowerShell => avail.WindowsPowerShellPath ?? avail.PowerShell7Path ?? "powershell.exe",
            _ => avail.BestPowerShellPath ?? "powershell.exe",
        };

        var cdCommand = $"Set-Location -LiteralPath {BuildPowerShellUtf8LiteralExpression(dir)}";
        var encodedCd = EncodePowerShellCommand(cdCommand);

        if (useWt && avail.HasWindowsTerminal)
        {
            var wtExe = avail.WindowsTerminalPath!;
            // wt.exe 将分号视为多命令分隔符；路径含分号时省略 -d，交由 PowerShell Set-Location 精确定位。
            var wtDirPart = dir.Contains(';') ? "" : $"-d \"{EscapeWindowsQuotedArg(dir)}\" ";
            if (requested == TerminalKind.WindowsTerminal && !elevated && !dir.Contains(';'))
                return new TerminalLaunchSpec(wtExe, $"-d \"{EscapeWindowsQuotedArg(dir)}\"", dir, UseShellExecute: true, Verb: null);
            return new TerminalLaunchSpec(
                wtExe,
                $"{wtDirPart}-- \"{EscapeWindowsQuotedArg(psExe)}\" -NoExit -EncodedCommand {encodedCd}",
                dir,
                UseShellExecute: true,
                Verb: verb);
        }

        return new TerminalLaunchSpec(
            psExe,
            $"-NoExit -EncodedCommand {encodedCd}",
            dir,
            UseShellExecute: true,
            Verb: verb);
    }

    /// <summary>构造在脚本所在目录运行 .ps1 的 PowerShell 命令（-NoExit 保留输出窗口，-ExecutionPolicy Bypass 仅作用于本次进程）。</summary>
    public static TerminalLaunchSpec BuildRunPowerShellScript(
        string scriptPath,
        TerminalKind preferred = TerminalKind.Auto,
        bool elevated = false,
        TerminalAvailability? availability = null)
    {
        var avail = availability ?? Detect();
        var fullScript = Path.GetFullPath(scriptPath);
        var dir = NormalizeDirectory(Path.GetDirectoryName(fullScript) ?? Environment.CurrentDirectory);
        var psExe = preferred switch
        {
            TerminalKind.WindowsPowerShell => avail.WindowsPowerShellPath ?? avail.PowerShell7Path ?? "powershell.exe",
            TerminalKind.PowerShell7 => avail.PowerShell7Path ?? avail.WindowsPowerShellPath ?? "powershell.exe",
            _ => avail.BestPowerShellPath ?? "powershell.exe",
        };
        var script = $"$__d={BuildPowerShellUtf8LiteralExpression(dir)};$__s={BuildPowerShellUtf8LiteralExpression(fullScript)};Set-Location -LiteralPath $__d;& $__s";
        var encoded = EncodePowerShellCommand(script);
        var verb = elevated ? "runas" : null;

        if ((preferred is TerminalKind.Auto or TerminalKind.WindowsTerminal) && avail.HasWindowsTerminal)
        {
            var wtDirPart = dir.Contains(';') ? "" : $"-d \"{EscapeWindowsQuotedArg(dir)}\" ";
            return new TerminalLaunchSpec(
                avail.WindowsTerminalPath!,
                $"{wtDirPart}-- \"{EscapeWindowsQuotedArg(psExe)}\" -NoExit -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                dir,
                UseShellExecute: true,
                Verb: verb);
        }

        return new TerminalLaunchSpec(
            psExe,
            $"-NoExit -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            dir,
            UseShellExecute: true,
            Verb: verb);
    }

    private static string NormalizeDirectory(string folder)
    {
        var full = Path.GetFullPath(folder);
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }
}
