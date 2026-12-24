namespace Guixu.Core;

public readonly record struct ParsedHotkey(uint Modifiers, uint VirtualKey, string Canonical, string Display);

/// <summary>
/// 全局快速搜索热键解析与校验。
/// 默认 Alt+S；显式禁止 Ctrl+Space（中文输入法切换键）。
/// </summary>
public static class HotkeyParser
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const string DefaultHotkey = "Alt+S";

    public static readonly string[] Presets = ["Alt+S", "Alt+Space", "Ctrl+Alt+Space", "Alt+Q", "Ctrl+Shift+Space"];

    public static bool TryParse(string? raw, out ParsedHotkey result, out string? error)
    {
        result = default;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "请填写搜索热键，例如 Alt+Space 或 Alt+S。";
            return false;
        }

        uint mods = 0;
        uint vk = 0;
        var keyCanonical = "";
        var keyDisplay = "";

        foreach (var part in raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var lower = part.ToLowerInvariant();
            switch (lower)
            {
                case "alt":
                    mods |= ModAlt;
                    break;
                case "ctrl" or "control":
                    mods |= ModControl;
                    break;
                case "shift":
                    mods |= ModShift;
                    break;
                case "win" or "windows":
                    mods |= ModWin;
                    break;
                default:
                    if (vk != 0)
                    {
                        error = $"热键只能包含一个主键：“{raw}”。";
                        return false;
                    }
                    if (!TryParseMainKey(part, out vk, out keyCanonical, out keyDisplay))
                    {
                        error = $"不支持的按键：“{part}”。可用 Space（空格）、A–Z、0–9 或 F1–F12。";
                        return false;
                    }
                    break;
            }
        }

        if (mods == 0)
        {
            error = "全局热键至少需要包含 Alt、Ctrl 或 Win 等修饰键。";
            return false;
        }
        if (vk == 0)
        {
            error = "热键缺少主键，例如 Alt+Space 或 Alt+S。";
            return false;
        }
        if (mods == ModControl && vk == 0x20)
        {
            error = "Ctrl+空格是中文输入法的切换键，请改用 Alt+空格、Alt+S 或 Ctrl+Alt+空格。";
            return false;
        }

        var canonicalParts = new List<string>(5);
        var displayParts = new List<string>(5);
        if ((mods & ModControl) != 0) { canonicalParts.Add("Ctrl"); displayParts.Add("Ctrl"); }
        if ((mods & ModAlt) != 0) { canonicalParts.Add("Alt"); displayParts.Add("Alt"); }
        if ((mods & ModShift) != 0) { canonicalParts.Add("Shift"); displayParts.Add("Shift"); }
        if ((mods & ModWin) != 0) { canonicalParts.Add("Win"); displayParts.Add("Win"); }
        canonicalParts.Add(keyCanonical);
        displayParts.Add(keyDisplay);

        result = new ParsedHotkey(mods, vk, string.Join('+', canonicalParts), string.Join('+', displayParts));
        return true;
    }

    public static string DisplayText(string? raw) =>
        TryParse(raw, out var parsed, out _) ? parsed.Display : (string.IsNullOrWhiteSpace(raw) ? "Alt+S" : raw);

    private static bool TryParseMainKey(string token, out uint vk, out string canonical, out string display)
    {
        vk = 0;
        canonical = "";
        display = "";
        var lower = token.Trim().ToLowerInvariant();
        if (lower is "space" or "空格")
        {
            vk = 0x20;
            canonical = "Space";
            display = "空格";
            return true;
        }
        if (lower is "`" or "~" or "oem3")
        {
            vk = 0xC0;
            canonical = "`";
            display = "`";
            return true;
        }
        if (token.Length == 1)
        {
            var ch = char.ToUpperInvariant(token[0]);
            if (ch is >= 'A' and <= 'Z')
            {
                vk = ch;
                canonical = display = ch.ToString();
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                vk = ch;
                canonical = display = ch.ToString();
                return true;
            }
        }
        if (lower.StartsWith('f') && int.TryParse(lower[1..], out var fn) && fn is >= 1 and <= 12)
        {
            vk = (uint)(0x6F + fn);
            canonical = display = $"F{fn}";
            return true;
        }
        return false;
    }
}
