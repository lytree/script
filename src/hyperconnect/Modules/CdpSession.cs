using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

// ============================ CDP 客户端 ===================================
// 只做两件事：找到页面 target、在页面里执行一段 JS 并取回结果。

sealed class CdpSession : IAsyncDisposable
{
    readonly ClientWebSocket _ws = new();
    int _seq;

    public static async Task<CdpSession> ConnectAsync(int port, TimeSpan timeout)
    {
        var wsUrl = await ResolvePageAsync(port, timeout);
        var s = new CdpSession();
        using var cts = new CancellationTokenSource(timeout);
        await s._ws.ConnectAsync(new Uri(wsUrl), cts.Token);
        return s;
    }

    public static bool IsPortOpen(int port, int timeoutMs = 800)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            var task = c.ConnectAsync("127.0.0.1", port);
            return task.Wait(timeoutMs) && c.Connected;
        }
        catch { return false; }
    }

    static async Task<string> ResolvePageAsync(int port, TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow + timeout;
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                using var doc = JsonDocument.Parse(json);
                string? fallback = null;
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    if (!t.TryGetProperty("type", out var ty) || ty.GetString() != "page") continue;
                    if (!t.TryGetProperty("webSocketDebuggerUrl", out var w) || w.GetString() is not { Length: > 0 } url) continue;
                    var u = Str(t, "url");
                    if (u.StartsWith("devtools://")) continue;
                    if (u.Contains("index.html") || u.StartsWith("file://")) return url;
                    fallback ??= url;
                }
                if (fallback is not null) return fallback;
            }
            catch (Exception e) { last = e; }
            await Task.Delay(400);
        }
        throw new TimeoutException($"调试端口 {port} 在 {timeout.TotalSeconds:0}s 内未就绪" + (last is null ? "" : $"：{last.Message}"));
    }

    public async Task WaitForAsync(string expression, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var v = await EvaluateAsync(expression, TimeSpan.FromSeconds(5));
                if (v.ValueKind == JsonValueKind.True) return;
            }
            catch { }
            await Task.Delay(300);
        }
        throw new TimeoutException("等待渲染进程暴露 electron.interconnect 超时");
    }

    public async Task<JsonElement> EvaluateAsync(string expression, TimeSpan timeout)
    {
        var id = Interlocked.Increment(ref _seq);
        var payload = JsonSerializer.Serialize(new
        {
            id,
            method = "Runtime.evaluate",
            @params = new { expression, awaitPromise = true, returnByValue = true }
        });
        await SendAsync(payload, timeout);

        var buf = new byte[16 * 1024];
        var sb = new StringBuilder();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            sb.Clear();
            WebSocketReceiveResult r;
            do
            {
                var left = Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(left));
                r = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("调试连接被关闭");
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
            } while (!r.EndOfMessage);

            using var doc = JsonDocument.Parse(sb.ToString());
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var idEl) || idEl.GetInt32() != id) continue;

            if (root.TryGetProperty("error", out var err))
                throw new InvalidOperationException("CDP 错误：" + Trim(err.GetRawText(), 300));

            var result = root.GetProperty("result");
            if (result.TryGetProperty("exceptionDetails", out var ex))
                throw new InvalidOperationException("页面脚本异常：" + Trim(ex.GetRawText(), 400));

            if (!result.TryGetProperty("result", out var inner)) return default;
            if (inner.TryGetProperty("value", out var val)) return val.Clone();
            if (inner.TryGetProperty("description", out var desc))
                throw new InvalidOperationException("脚本返回非值：" + desc.GetString());
            return default;
        }
        throw new TimeoutException("Runtime.evaluate 无响应");
    }

    async Task SendAsync(string json, TimeSpan timeout)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        using var cts = new CancellationTokenSource(timeout);
        await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
            }
        }
        catch { }
        _ws.Dispose();
    }

    static string Str(JsonElement e, string n)
        => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
