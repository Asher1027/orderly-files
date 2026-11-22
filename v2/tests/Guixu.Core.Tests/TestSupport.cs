using System.Text;

namespace Guixu.Core.Tests;

/// <summary>每个测试独占的临时目录。测试只读写这里的文件。</summary>
public sealed class TempDir : IDisposable
{
    public string Root { get; }

    public TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "guixu-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        Root = Paths.Resolve(path);
    }

    public string At(params string[] parts) => Path.Combine([Root, .. parts]);

    public string Dir(params string[] parts)
    {
        var path = At(parts);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>模拟进程被终止：引擎不捕获它，也不做任何清理。</summary>
public sealed class SimulatedTermination() : Exception("simulated termination");

/// <summary>可注入故障的文件操作，对应 1.4.0 测试里的 patch。</summary>
public sealed class HookOps : FileOps
{
    /// <summary>强制走跨卷的复制加校验路径。</summary>
    public bool ForceCopy;
    public Action<string, string>? AfterMove;
    public Action<string, string>? AfterRename;
    /// <summary>替换复制过程；最后一个参数是真实的复制。</summary>
    public Action<Stream, Stream, Action>? Copy;
    public Action<string>? BeforeDelete;
    public Action<string>? AfterDelete;
    public Action<string>? BeforeDigest;
    /// <summary>让改名对文件和文件夹都报“不在同一个盘”，走跨盘流程；自己的临时文件发布时照常改名。</summary>
    public bool ForceCrossVolume;
    public Action<string>? BeforeDeleteTree;

    public void Reset()
    {
        ForceCopy = ForceCrossVolume = false;
        AfterMove = AfterRename = null;
        Copy = null;
        BeforeDelete = AfterDelete = BeforeDigest = BeforeDeleteTree = null;
    }

    public override void DeleteTree(string path)
    {
        BeforeDeleteTree?.Invoke(path);
        base.DeleteTree(path);
    }

    public override string Digest(string path, TransferContext? context)
    {
        BeforeDigest?.Invoke(path);
        return base.Digest(path, context);
    }

    public override void MoveExclusive(string source, string target, TransferContext? context)
    {
        if (ForceCopy)
            CopyMove(source, target, context);
        else
            base.MoveExclusive(source, target, context);
        AfterMove?.Invoke(source, target);
    }

    public override void RenameExclusive(string source, string target)
    {
        if (ForceCrossVolume && !Path.GetFileName(source).StartsWith(".guixu-", StringComparison.Ordinal))
            throw new CrossVolumeException("simulated: not the same device");
        base.RenameExclusive(source, target);
        AfterRename?.Invoke(source, target);
    }

    public override void CopyBlocks(Stream source, Stream target, BlockSink sink)
    {
        if (Copy is null)
            base.CopyBlocks(source, target, sink);
        else
            Copy(source, target, () => base.CopyBlocks(source, target, sink));
    }

    public override void Delete(string path)
    {
        BeforeDelete?.Invoke(path);
        base.Delete(path);
        AfterDelete?.Invoke(path);
    }
}

public static class TestFiles
{
    public static string Put(string folder, string name, string content = "sample")
    {
        var path = Path.Combine(folder, name.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    public static string Read(string path) => File.ReadAllText(path);

    public static string ParentName(string path) => Path.GetFileName(Path.GetDirectoryName(path)!);

    public static List<string> Statuses(TaskRecord record) => [.. record.Items.Select(item => item.Status)];

    public static string[] Partials(string folder) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, ".guixu-*.part", SearchOption.AllDirectories) : [];
}
