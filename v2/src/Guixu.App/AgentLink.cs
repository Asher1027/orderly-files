using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Guixu.Ipc;

namespace Guixu.App;

/// <summary>
/// 界面到后台服务的长连接。管道上是一问一答，所以请求一个接一个发；
/// 连接断了下一次请求自动重连，后台服务没在运行时按需启动它。
/// 界面进程自己不改动磁盘，所有改动都经这里交给后台服务。
/// </summary>
public sealed class AgentLink(string pipeName, string? agentPath, string startArguments) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentClient? _client;
    private volatile bool _disposed;

    /// <summary>发一个请求。连不上后台服务时返回带说明的失败响应，不抛异常。</summary>
    public async Task<IpcMessage> SendAsync(string method, JsonElement? payload = null)
    {
        if (_disposed)
            return Failure(method, "窗口已关闭。");
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return Failure(method, "窗口已关闭。");
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (_disposed)
                        return Failure(method, "窗口已关闭。");
                    _client ??= await ConnectOrStartAsync();
                    return await _client.SendAsync(method, payload);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    await DropAsync();
                    // 后台服务重启过，旧连接失效：只读请求换个连接再试一次。
                    // 改动类请求不重发：它可能已经执行了，只是回复没送到。
                    if (_disposed || attempt > 0 || OpMethods.IsMutation(method))
                        return Failure(method, OpMethods.IsMutation(method)
                            ? "与后台服务的连接断开了，这次操作的结果请在时间线里查看。"
                            : "与后台服务的连接断开了。");
                }
                catch (TimeoutException)
                {
                    return Failure(method, "后台服务没有运行，也没能自动启动它。");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>发请求并把响应解析成 T；失败时 Error 是给用户看的说明。</summary>
    public async Task<(T? Value, string? Error)> CallAsync<T>(string method, JsonElement? payload, JsonTypeInfo<T> info)
    {
        var reply = await SendAsync(method, payload);
        if (reply.Error is not null)
            return (default, reply.Error);
        return reply.Payload is { } body ? (body.Deserialize(info), null) : (default, null);
    }

    public Task<(OpReply? Value, string? Error)> OperateAsync(string method, OpRequest args) =>
        CallAsync(method, IpcJson.Element(args, IpcJson.Default.OpRequest), IpcJson.Default.OpReply);

    private async Task<AgentClient> ConnectOrStartAsync()
    {
        try
        {
            return await AgentClient.ConnectAsync(pipeName, 300);
        }
        catch (TimeoutException) when (agentPath is not null && File.Exists(agentPath))
        {
        }
        using (Process.Start(new ProcessStartInfo(agentPath!, startArguments) { UseShellExecute = false, CreateNoWindow = true }))
        {
        }
        return await AgentClient.ConnectAsync(pipeName, 5000);
    }

    private async Task DropAsync()
    {
        if (_client is not null)
            await _client.DisposeAsync();
        _client = null;
    }

    private static IpcMessage Failure(string method, string error) => new() { Kind = "response", Method = method, Error = error };

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _gate.WaitAsync();
        try
        {
            await DropAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 找后台服务的程序：命令行指定的、和界面放在一起的，或开发时 v2\artifacts\agent 里原生编译出来的。
    /// </summary>
    public static string? FindAgent(string? given)
    {
        if (given is not null)
            return given;
        var beside = Path.Combine(AppContext.BaseDirectory, "Guixu.Agent.exe");
        if (File.Exists(beside))
            return beside;
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var built = Path.Combine(folder.FullName, "artifacts", "agent", "Guixu.Agent.exe");
            if (File.Exists(built))
                return built;
        }
        return null;
    }
}
