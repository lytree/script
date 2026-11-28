// ============================================================================
// TdlJsonEventLoop.cs — TdJsonClient (JSON 接口) 的会话循环与初始化
//
// 依赖 TDLib 包；使用前先 include Modules/TdlJsonRuntime.cs（日志/JSON 辅助），
// 再 include 本文件。引用方 using 区追加 `using static TdlJsonRuntime;`。
//
// 注意：本文件只放类与静态方法，不能有 top-level 语句。
// ============================================================================

using System.Text.Json;
using System.Text.RegularExpressions;
using TdLib;

public static partial class TdlJsonRuntime
{
    /// <summary>是否启用本地消息库 (env tdl_use_message_db=1/true, 默认关闭)。</summary>
    public static bool UseMessageDb() =>
        Environment.GetEnvironmentVariable("tdl_use_message_db", EnvironmentVariableTarget.User) is "1" or "true";

    /// <summary>TDLib 数据根目录 (~/.tdl)。</summary>
    public static string TdlRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tdl");

    /// <summary>解析代理 host:port，优先使用显式参数，其次 env tdl_proxy，默认 127.0.0.1:7897。</summary>
    public static (string Host, int Port) GetProxy(string? explicitProxy)
    {
        var raw = explicitProxy;
        if (string.IsNullOrWhiteSpace(raw))
            raw = Environment.GetEnvironmentVariable("tdl_proxy", EnvironmentVariableTarget.User);
        if (string.IsNullOrWhiteSpace(raw))
            return ("127.0.0.1", 7897);

        var idx = raw.LastIndexOf(':');
        if (idx < 0 || !int.TryParse(raw[(idx + 1)..], out var port))
            return ("127.0.0.1", 7897);
        return (raw[..idx], port);
    }

    /// <summary>
    /// 下发 setTdlibParameters（可选 addProxy）。
    /// 缺少 api_id/api_hash 时直接 Environment.Exit(2) 并返回 false。
    /// </summary>
    public static bool InitTdlib(
        EventLoop loop,
        bool noProxy = true,
        string? proxyArg = null,
        bool warnWhenMessageDbOff = false)
    {
        var apiId = Environment.GetEnvironmentVariable("tdl_api_id", EnvironmentVariableTarget.User);
        var apiHash = Environment.GetEnvironmentVariable("tdl_api_hash", EnvironmentVariableTarget.User);
        if (string.IsNullOrWhiteSpace(apiId) || string.IsNullOrWhiteSpace(apiHash))
        {
            LogErr("缺少 tdl_api_id 或 tdl_api_hash 环境变量 (User 级别)");
            Environment.Exit(2);
            return false;
        }

        var root = TdlRoot;
        Directory.CreateDirectory(Path.Combine(root, "db"));
        Directory.CreateDirectory(Path.Combine(root, "files"));
        var tdlPath = root.Replace("\\", "/");

        loop.Send("{\"@type\":\"setTdlibParameters\",\"api_id\":\"" + apiId + "\",\"api_hash\":\"" + apiHash +
                  "\",\"device_model\":\"PC\",\"system_version\":\"Windows\",\"system_language_code\":\"en\",\"application_version\":\"1.0.0\"" +
                  ",\"database_directory\":\"" + tdlPath + "/db\",\"files_directory\":\"" + tdlPath + "/files\"" +
                  ",\"use_file_database\":true,\"use_chat_info_database\":true,\"use_message_database\":" +
                  (UseMessageDb() ? "true" : "false") + "}");

        if (!noProxy)
        {
            var (host, port) = GetProxy(proxyArg);
            // 代理类型: env tdl_proxy_type = socks5 (默认) / http / mtproto
            var proxyType = (Environment.GetEnvironmentVariable("tdl_proxy_type") ?? "socks5").Trim().ToLowerInvariant();
            var typeJson = proxyType switch
            {
                "http" => "{\"@type\":\"proxyTypeHttp\",\"username\":\"\",\"password\":\"\",\"http_only\":false}",
                "mtproto" => "{\"@type\":\"proxyTypeMtproto\",\"secret\":\"\"}",
                _ => "{\"@type\":\"proxyTypeSocks5\",\"username\":\"\",\"password\":\"\"}",
            };
            LogInfo($"启用代理 {host}:{port} ({proxyType})");
            loop.Send("{\"@type\":\"addProxy\",\"server\":\"" + host + "\",\"port\":" + port +
                      ",\"type\":" + typeJson + ",\"enable\":true}");
        }
        else
        {
            LogInfo("直连模式 (未使用代理)");
        }

        if (warnWhenMessageDbOff && !UseMessageDb())
        {
            LogWarn("本地消息库已关闭 (tdl_use_message_db 未设置), searchChatMessages 将检索不到历史消息; 如需使用请设置 tdl_use_message_db=1");
        }

        LogInfo("TDLib 参数已下发, 数据库目录: " + root);
        return true;
    }

    /// <summary>等待授权状态进入终态，返回 "Ready"/"Phone"/"QR"/... 或 "Timeout"。</summary>
    public static async Task<string> WaitForReadyAsync(EventLoop loop, int timeoutSec = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            var s = loop.GetAuthState();
            if (s == "Ready") return "Ready";
            if (s is "Phone" or "QR" or "Code" or "Password" or "Closed" or "Key") return s;
            await Task.Delay(200);
        }
        return "Timeout";
    }

    /// <summary>等待指定授权状态，超时返回 false。</summary>
    public static async Task<bool> WaitForStateAsync(EventLoop loop, string target, int timeoutSec = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            if (loop.GetAuthState() == target) return true;
            await Task.Delay(200);
        }
        return false;
    }
}

// ============================================================================
// 单线程事件循环：TdJsonClient 只能从同一线程 Receive。
// 负责 (1) Receive 循环 (2) @extra 关联 RPC (3) 跟踪授权状态 / QR 链接。
// ============================================================================

public class EventLoop
{
    private readonly TdJsonClient _client;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new();
    private string _authState = "Init";
    private string? _qrLink;
    private int _counter;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    public EventLoop(TdJsonClient client) { _client = client; }

    public void Start() { _loopTask = Task.Run(Loop); }

    public void Stop()
    {
        _cts.Cancel();
        try { _loopTask?.Wait(2000); } catch { }
    }

    public string GetAuthState() => _authState == "Init" && !string.IsNullOrEmpty(_qrLink) ? "QR" : _authState;

    /// <summary>QR 登录链接 (tg://login?token=xxx)，仅在 QR 状态下有值。</summary>
    public string? QrLink => _qrLink;

    public void Send(string jsonWithoutExtra) { _client.Send(jsonWithoutExtra); }

    public Task<string> RpcAsync(string jsonWithoutExtra, double timeoutSec)
    {
        var key = "r-" + Interlocked.Increment(ref _counter);
        var injected = jsonWithoutExtra.Insert(jsonWithoutExtra.Length - 1, ",\"@extra\":\"" + key + "\"");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        _client.Send(injected);

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(timeoutSec));
            if (_pending.TryRemove(key, out var pending))
                pending.TrySetResult("{\"@type\":\"error\",\"code\":408,\"message\":\"timeout\"}");
        });

        return tcs.Task;
    }

    private void Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var u = _client.Receive(1.0);
                if (string.IsNullOrEmpty(u)) continue;
                ProcessUpdate(u);
            }
            catch
            {
                if (_cts.IsCancellationRequested) break;
                Thread.Sleep(50);
            }
        }
    }

    private void ProcessUpdate(string u)
    {
        try
        {
            using var doc = JsonDocument.Parse(u);
            var root = doc.RootElement;

            // 1. RPC 响应（有 @extra）
            if (root.TryGetProperty("@extra", out var extra))
            {
                var key = extra.GetString();
                if (key != null && _pending.TryRemove(key, out var tcs))
                    tcs.TrySetResult(u);
                return;
            }

            // 2. 授权状态
            if (root.TryGetProperty("@type", out var typeEl) &&
                typeEl.GetString() == "updateAuthorizationState" &&
                root.TryGetProperty("authorization_state", out var authStateEl))
            {
                var authType = authStateEl.GetProperty("@type").GetString() ?? "";
                _authState = authType switch
                {
                    "authorizationStateReady" => "Ready",
                    "authorizationStateWaitPhoneNumber" => "Phone",
                    "authorizationStateWaitCode" => "Code",
                    "authorizationStateWaitPassword" => "Password",
                    "authorizationStateWaitRegistration" => "Registration",
                    "authorizationStateWaitEncryptionKey" => "Key",
                    "authorizationStateWaitOtherDeviceConfirmation" => "QR",
                    "authorizationStateWaitEmailAddress" => "Email",
                    "authorizationStateWaitEmailCode" => "EmailCode",
                    "authorizationStateClosed" => "Closed",
                    "authorizationStateLoggingOut" => _authState,
                    "authorizationStateClosing" => _authState,
                    _ => authType
                };

                if (authType == "authorizationStateWaitOtherDeviceConfirmation")
                {
                    var linkMatch = Regex.Match(u, "tg://login\\?token=[A-Za-z0-9_\\-]+");
                    if (linkMatch.Success) _qrLink = linkMatch.Value;
                }
                else if (authType == "authorizationStateReady")
                {
                    _qrLink = null;
                }
            }
        }
        catch
        {
            // 忽略不关心的 update
        }
    }
}

