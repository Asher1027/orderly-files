namespace Guixu.Core;

/// <summary>新建和重命名时的名称检查，规则与资源管理器一致。</summary>
public static class Names
{
    private static readonly HashSet<string> Reserved = new(
        new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(0, 10).Select(n => $"COM{n}"))
            .Concat(Enumerable.Range(0, 10).Select(n => $"LPT{n}")),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>名称合法时原样返回，否则抛出可以直接展示给用户的错误。</summary>
    public static string Check(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GuixuException("名称不能为空。");
        if (name.Length > 255)
            throw new GuixuException("名称太长，最多 255 个字符。");
        if (name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || name.Any(c => c < 32))
            throw new GuixuException("名称不能包含下列字符：\\ / : * ? \" < > |");
        if (name.EndsWith('.') || name.EndsWith(' ') || name.StartsWith(' '))
            throw new GuixuException("名称不能以空格开头，也不能以空格或句点结尾。");
        if (name is "." or "..")
            throw new GuixuException("名称不能只是句点。");
        if (Reserved.Contains(name.Split('.')[0].TrimEnd()))
            throw new GuixuException($"“{name}”是 Windows 的保留名称，换一个名称。");
        return name;
    }
}
