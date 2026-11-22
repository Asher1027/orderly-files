using System.Security.Cryptography;

namespace Guixu.Core;

public delegate void PhaseCallback(string label, long completed, long total, string name);

public delegate void BlockSink(ReadOnlySpan<byte> block);

/// <summary>一次跨盘传输的上下文：把阶段写入日志，并上报字节进度。</summary>
public sealed class TransferContext(string token, Action<string, string> journal, PhaseCallback? phase, Action<string> setDigest)
{
    public string Token { get; } = token;
    public Action<string, string> Journal { get; } = journal;
    public PhaseCallback? Phase { get; } = phase;
    public Action<string> SetDigest { get; } = setDigest;
}

/// <summary>
/// 所有改动磁盘的底层动作。方法是虚的，测试用它们模拟断电、占用和并发写入。
/// </summary>
public class FileOps
{
    private const int BlockSize = 1024 * 1024;

    public static FileOps Default { get; } = new();

    /// <summary>同卷改名。目标已存在时失败，跨卷时抛出 <see cref="CrossVolumeException"/>。</summary>
    public virtual void RenameExclusive(string source, string target)
    {
        if (!Native.MoveFileEx(Native.LongPath(source), Native.LongPath(target), 0))
            throw Native.Error(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), target);
    }

    /// <summary>不覆盖的移动：同卷直接改名，跨卷改用复制加校验。</summary>
    public virtual void MoveExclusive(string source, string target, TransferContext? context)
    {
        try
        {
            RenameExclusive(source, target);
        }
        catch (CrossVolumeException)
        {
            CopyMove(source, target, context);
        }
    }

    public virtual void CopyBlocks(Stream source, Stream target, BlockSink sink)
    {
        var buffer = new byte[BlockSize];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            target.Write(buffer, 0, read);
            sink(buffer.AsSpan(0, read));
        }
    }

    public virtual void Delete(string path)
    {
        // 只读文件也要能删（彻底删除、清理自己的临时文件）。
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    /// <summary>删除整个文件夹，包括只读文件。目录链接只删链接本身，不进入链接指向的地方。</summary>
    public virtual void DeleteTree(string path)
    {
        var folder = new DirectoryInfo(path);
        if (folder.LinkTarget is null)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                    entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        if ((folder.Attributes & FileAttributes.ReadOnly) != 0)
            folder.Attributes &= ~FileAttributes.ReadOnly;
        folder.Delete(recursive: true);
    }

    /// <summary>
    /// 复制一个文件到一个尚不存在的位置：复制时计算摘要，落盘后读回副本核对，再确认源文件在复制期间没有变。
    /// 不删除源文件。失败时删掉写了一半的副本。返回内容摘要。
    /// </summary>
    public string CopyFileVerified(string source, string target, TransferContext? context)
    {
        var before = Files.Signature(source);
        var name = Path.GetFileName(source);
        var created = false;
        try
        {
            string copied;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BlockSize, FileOptions.SequentialScan))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, BlockSize))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                created = true;
                long completed = 0;
                CopyBlocks(input, output, block =>
                {
                    hasher.AppendData(block);
                    completed += block.Length;
                    context?.Phase?.Invoke("复制", completed, before[0], name);
                });
                output.Flush(flushToDisk: true);
                copied = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            var verified = Digest(target, context);
            if (copied != verified || !Files.SameSignature(Files.Signature(source), before))
                throw new GuixuException("复制期间源文件发生变化，已放弃这份副本。");
            File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(source));
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
            return copied;
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (created)
            {
                try
                {
                    if (File.Exists(target))
                        Delete(target);
                }
                catch (Exception cleanup) when (Errors.IsExpected(cleanup))
                {
                }
            }
            throw;
        }
    }

    public virtual string Digest(string path, TransferContext? context)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BlockSize, FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BlockSize];
        long total = stream.Length, completed = 0;
        var name = Path.GetFileName(path);
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            completed += read;
            context?.Phase?.Invoke("校验", completed, total, name);
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    /// <summary>
    /// 跨卷移动：复制到目标目录下的临时文件并同时计算摘要，落盘后读回临时文件核对，
    /// 再以不覆盖的方式改名发布，最后删除源文件。任何一步失败都不丢数据。
    /// </summary>
    public void CopyMove(string source, string target, TransferContext? context)
    {
        var before = Files.Signature(source);
        var token = context?.Token ?? Guid.NewGuid().ToString("N");
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".guixu-{token}.part");
        var name = Path.GetFileName(source);
        bool created = false, published = false;
        try
        {
            if (Files.Exists(target))
                throw Errors.Exists(target);
            context?.Journal("copying", temporary);
            string copied;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BlockSize, FileOptions.SequentialScan))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BlockSize))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                created = true;
                long completed = 0;
                CopyBlocks(input, output, block =>
                {
                    hasher.AppendData(block);
                    completed += block.Length;
                    context?.Phase?.Invoke("复制", completed, before[0], name);
                });
                output.Flush(flushToDisk: true);
                copied = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            // 复制时源文件以禁止写入的方式打开；关闭之后到删除之前仍可能被改动，所以读回副本后再核对一次源文件。
            var verified = Digest(temporary, context);
            if (copied != verified || !Files.SameSignature(Files.Signature(source), before))
                throw new GuixuException("复制期间源文件发生变化，已保留源文件。");
            File.SetCreationTimeUtc(temporary, File.GetCreationTimeUtc(source));
            File.SetLastAccessTimeUtc(temporary, File.GetLastAccessTimeUtc(source));
            File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(source));
            if (context is not null)
            {
                // 摘要先于发布写入日志：发布后中断时，恢复流程靠它确认目标文件完整。
                context.SetDigest(copied);
                context.Journal("verified", temporary);
            }
            RenameExclusive(temporary, target);
            published = true;
            context?.Journal("published", temporary);
            if (!Files.SameSignature(Files.Signature(source), before))
                throw new GuixuException("复制期间源文件发生变化，两处文件均保留，请核对。");
            Delete(source);
            context?.Journal("source_removed", temporary);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            // 已发布的副本在删源或写日志失败时保留，由恢复流程核对两处文件。
            if (created && !published)
            {
                try
                {
                    if (File.Exists(temporary))
                        Delete(temporary);
                }
                catch (Exception cleanup) when (Errors.IsExpected(cleanup))
                {
                }
            }
            throw;
        }
    }
}
