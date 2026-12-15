// ============================================================================
// InterconnectPipe.cs — miclaw-interconnect 命名管道客户端（JSON-RPC 1.0.0 over framed JSON）
//
// 依据（见 ARCHITECTURE.md §4.3 / §14）：
//   * Electron 主进程在 \\.\pipe\miclaw-interconnect-<md5(用户名)> 上跑 JSON-RPC 服务
//     （serverName=miclaw-desktop，protocolVersion=1.0.0）；
//   * 原生宿主 MiPcContinuity.exe 以 clientName=continuity-runtime 连上来；
//   * 每帧 = 4 字节大端长度 + UTF-8 JSON；
//   * 事件用 JSON-RPC 通知广播给**所有**已握手会话，因此第三方客户端也能实时收到
//     interconnect.transferArrived / transferProgress 等事件（只读，不干扰原生链路）。
//
// 本类只做「连接 + 握手 + 收事件」，不劫持 continuity-runtime 身份（会被服务端拒绝）。
// ============================================================================

using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class HcPipeEndpoint
{
    /// <summary>复刻 endpoint.ts：win32 下为 \\.\pipe\miclaw-interconnect-&lt;md5(user[:instance])&gt;</summary>
    public static string For(string? instance = null)
    {
        var user = Environment.UserName;
        var key = string.IsNullOrEmpty(instance) ? user : $"{user}:{instance}";
        var md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return $@"\\.\pipe\miclaw-interconnect-{md5}";
    }

    public static string PipeNameOnly(string endpoint)
        => endpoint.StartsWith(@"\\.\pipe\", StringComparison.Ordinal) ? endpoint[9..] : endpoint;
}

sealed class InterconnectClient : IAsyncDisposable
{
    public const string ProtocolVersion = "1.0.0";

    readonly NamedPipeClientStream _pipe;
    readonly CancellationTokenSource _cts = new();
    readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _sendLock = new(1, 1);
    Task? _reader;

    public string Endpoint { get; }
    public JsonElement HandshakeResult { get; private set; }
    public bool IsClosed { get; private set; }

    /// <summary>收到 JSON-RPC 通知（method + params）。</summary>
    public event Action<string, JsonElement>? Notification;
    /// <summary>连接断开（参数为异常，正常关闭时为 null）。</summary>
    public event Action<Exception?>? Closed;

    InterconnectClient(NamedPipeClientStream pipe, string endpoint)
    {
        _pipe = pipe;
        Endpoint = endpoint;
    }

    public static async Task<InterconnectClient> ConnectAsync(string endpoint, TimeSpan timeout, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", HcPipeEndpoint.PipeNameOnly(endpoint),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await pipe.ConnectAsync(cts.Token);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        var client = new InterconnectClient(pipe, endpoint);
        client._reader = Task.Run(client.ReadLoopAsync);
        return client;
    }

    public async Task<JsonElement> HandshakeAsync(string clientName, TimeSpan timeout)
    {
        var result = await CallAsync("system.handshake", new
        {
            protocolVersion = ProtocolVersion,
            clientName,
            clientVersion = "0.1.0",
            capabilities = new[] { "binary-channel" },
        }, timeout);
        HandshakeResult = result;
        return result;
    }

    public async Task<JsonElement> CallAsync(string method, object? args, TimeSpan timeout)
    {
        if (IsClosed) throw new InvalidOperationException("管道已关闭");
        var id = Guid.NewGuid().ToString("n");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;

        try
        {
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = args ?? new { } });
            using var timeoutCts = new CancellationTokenSource(timeout);
            await using var reg = timeoutCts.Token.Register(() =>
                tcs.TrySetException(new TimeoutException($"RPC {method} 超过 {timeout.TotalSeconds:0.#}s 未响应")));
            return await tcs.Task;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    async Task SendAsync(object payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)json.Length);
        json.CopyTo(frame.AsSpan(4));

        await _sendLock.WaitAsync(_cts.Token);
        try
        {
            await _pipe.WriteAsync(frame, _cts.Token);
            await _pipe.FlushAsync(_cts.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    async Task ReadLoopAsync()
    {
        Exception? error = null;
        var header = new byte[4];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _pipe.ReadExactlyAsync(header, _cts.Token);
                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length > 16 * 1024 * 1024) throw new InvalidDataException($"帧长异常：{length}");

                var body = new byte[length];
                await _pipe.ReadExactlyAsync(body, _cts.Token);

                JsonElement root;
                using (var doc = JsonDocument.Parse(body))
                    root = doc.RootElement.Clone();

                Dispatch(root);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { error = e; }
        finally
        {
            IsClosed = true;
            Exception? closedError = error ?? new IOException("服务端关闭了管道");
            List<TaskCompletionSource<JsonElement>> pendings;
            lock (_pending)
            {
                pendings = _pending.Values.ToList();
                _pending.Clear();
            }
            foreach (var p in pendings) p.TrySetException(closedError);
            Closed?.Invoke(error);
        }
    }

    void Dispatch(JsonElement root)
    {
        var hasMethod = root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String;
        var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String;

        if (hasMethod && hasId)
        {
            // 服务端反向请求（正常只有 continuity-runtime 才会收到），回 -32601
            _ = SendAsync(new
            {
                jsonrpc = "2.0",
                id = idEl.GetString(),
                error = new { code = -32601, message = "Method not found" },
            });
            return;
        }

        if (hasMethod)
        {
            var args = root.TryGetProperty("params", out var p) ? p : default;
            try { Notification?.Invoke(method.GetString()!, args); } catch { /* 事件处理不应打断读取 */ }
            return;
        }

        if (hasId && root.TryGetProperty("id", out var idProp))
        {
            var key = idProp.GetString();
            if (key is null) return;
            TaskCompletionSource<JsonElement>? pending;
            lock (_pending)
            {
                if (!_pending.TryGetValue(key, out pending)) return;
                _pending.Remove(key);
            }

            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("code", out var c) ? c.ToString() : "?";
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                pending.TrySetException(new InvalidOperationException($"RPC 错误 {code}: {msg}"));
                return;
            }

            if (root.TryGetProperty("result", out var result)) pending.TrySetResult(result);
            else pending.TrySetResult(default);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _pipe.DisposeAsync(); } catch { }
        if (_reader is not null)
        {
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        _sendLock.Dispose();
        _cts.Dispose();
    }
}
