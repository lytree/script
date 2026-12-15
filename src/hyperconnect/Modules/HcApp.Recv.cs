using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32;
using Spectre.Console;
static partial class HcApp
{
    // ------------------------------ recv -----------------------------------
    // 接收侧没有任何外部入口（传输由手机发起），所以这里换一条链路：
    // 主进程在 \\.\pipe\miclaw-interconnect-<hash> 上广播 JSON-RPC 通知，
    // 第三方客户端连上去即可实时收到 transferArrived / transferProgress（只读，不干扰原生链路）。
    // 「接收」按钮在确认卡片上，打包版禁用了 CDP，因此用 UI Automation 代点（--auto-accept，
    // 失败就提示用户手点一下，行为与 send 需要点设备一致）。
    public static async Task<int> RunRecv(string? exe, bool autoAccept, bool once, bool open,
        string? moveTo, bool json, bool noStart, bool closeApp, int acceptWaitSec, int idleSec)
    {
        var inst = HcPaths.Resolve(exe);
        if (inst is null) return FailInstall();

        var ad = HcPaths.ResolveAppData();
        // HYPERCONNECT_PIPE 可指向自定义/模拟管道（自测、回放事件用）
        var overridePipe = Environment.GetEnvironmentVariable("HYPERCONNECT_PIPE");
        var externalPipe = !string.IsNullOrWhiteSpace(overridePipe);
        var endpoint = externalPipe ? overridePipe! : HcPipeEndpoint.For(Environment.GetEnvironmentVariable("MICLAW_INSTANCE"));
        var targetDir = string.IsNullOrWhiteSpace(moveTo) ? null : Path.GetFullPath(moveTo!);

        void Say(string markup) { if (!json) AnsiConsole.MarkupLine(markup); }
        void Emit(object record)
        {
            if (json) Console.WriteLine(JsonSerializer.Serialize(record, JsonOut));
        }

        // 1) 应用必须在运行：接收编排在 Electron 侧，它不常驻
        var appLog = new StringBuilder();
        var appProc = externalPipe ? null : FindRunningInstance(inst.Exe);
        bool startedHere = false;
        if (appProc is null && !externalPipe)
        {
            if (noStart)
            {
                Console.Error.WriteLine("应用未运行。接收端必须由 hyperConnect.exe 完成（argv / hyperconnect:// 都没有「接收」入口）。");
                Console.Error.WriteLine("  去掉 --no-start 让脚本启动它，或先手动打开小米互联并保持运行。");
                return 1;
            }

            Say("[grey] 应用未运行，先启动它（接收依赖它的原生宿主）…[/]");
            var psi = new ProcessStartInfo(inst.Exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(inst.Exe)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            SanitizeElectronEnv(psi);
            try
            {
                appProc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
                startedHere = true;
                // 收下应用的控制台输出，启动失败时能给出真实原因（安全门 / 崩溃 / 冲突）
                appProc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (appLog) appLog.AppendLine(e.Data); };
                appProc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (appLog) appLog.AppendLine(e.Data); };
                appProc.BeginOutputReadLine();
                appProc.BeginErrorReadLine();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"启动 hyperConnect.exe 失败：{e.Message}");
                return 1;
            }
        }

        // 2) 等原生宿主与管道就绪（冷启动 ~5-15s）
        var readyDeadline = DateTime.UtcNow.AddSeconds(45);
        InterconnectClient? client = null;
        string? lastConnectError = null;
        while (DateTime.UtcNow < readyDeadline)
        {
            if (appProc is not null && appProc.HasExited)
            {
                var reason = LaunchFailureReason(ad);
                var code = appProc.ExitCode;
                var hex = code < 0 ? $" / 0x{unchecked((uint)code):X8}" : "";
                Console.Error.WriteLine($"应用启动后立即退出（退出码 {code}{hex}）。"
                    + (reason is null ? "" : "\n  " + reason));
                string tail;
                lock (appLog) tail = TailLines(appLog.ToString(), 6);
                if (tail.Length > 0) Console.Error.WriteLine("  应用输出：\n" + tail);
                return 1;
            }

            try
            {
                client = await InterconnectClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(2));
                break;
            }
            catch (Exception e)
            {
                lastConnectError = e.Message;
                await Task.Delay(600);
            }
        }

        if (client is null)
        {
            Console.Error.WriteLine($"连不上主进程管道：{endpoint}");
            Console.Error.WriteLine($"  最后一次错误：{lastConnectError}");
            Console.Error.WriteLine("  可能原因：应用还在冷启动 / 互联服务未就绪 / 隐私未同意（doctor 可复核）。");
            // 没能用上的实例就收掉，别留一个空壳在后台
            if (startedHere && appProc is not null && !appProc.HasExited)
            {
                try { appProc.Kill(entireProcessTree: true); Console.Error.WriteLine("  （已关闭本次启动的应用实例）"); } catch { }
            }
            return 1;
        }

        bool idleExpired = false;
        bool pipeClosed = false;
        await using (client)
        {
            var channel = Channel.CreateUnbounded<(string Method, JsonElement Payload)>(new UnboundedChannelOptions
            {
                SingleReader = true,
                AllowSynchronousContinuations = false,
            });

            using var runCts = new CancellationTokenSource();
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
            void ResetIdle()
            {
                if (idleSec <= 0) return;
                try { idleCts.CancelAfter(TimeSpan.FromSeconds(idleSec)); } catch { }
            }

            client.Notification += (method, payload) => channel.Writer.TryWrite((method, payload));
            client.Closed += _ => { pipeClosed = true; channel.Writer.TryComplete(); };
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; runCts.Cancel(); };

            try
            {
                var hs = await client.HandshakeAsync("hyperconnect-cli", TimeSpan.FromSeconds(6));
                var serverName = Str(hs, "serverName");
                var protocol = Str(hs, "protocolVersion");
                var hello = await client.CallAsync("interconnect.hello", new { }, TimeSpan.FromSeconds(5));
                var platform = Str(hello, "platform");
                var hostVersion = Str(hello, "hostVersion");

                Say($"\n[bold]接收端已就绪[/] [grey]endpoint={Esc(endpoint)}{(externalPipe ? "（外部管道，跳过应用检查）" : "")}[/]");
                Say($"[grey]  server={Esc(serverName)} protocol={Esc(protocol)} platform={Esc(platform)} nativeHost={Esc(hostVersion)}[/]");
                Say(autoAccept
                    ? "[green]  模式：自动接收[/] [grey]（确认卡片出现后自动点「接收」；UI Automation 失败会提示手点）[/]"
                    : "[yellow]  模式：手动确认[/] [grey]（手机发起后在确认卡片上点「接收」，脚本只负责报进度与落盘路径）[/]");
                if (targetDir is not null) Say($"[grey]  收完移动到：{Esc(targetDir)}[/]");
                Say(idleSec > 0
                    ? $"[grey]  空闲 {idleSec}s 无事件则退出；Ctrl+C 结束[/]\n"
                    : "[grey]  等待手机发送…（Ctrl+C 结束）[/]\n");

                Emit(new { type = "ready", endpoint, serverName, protocol, platform, nativeHost = hostVersion, autoAccept });

                ResetIdle();

                double lastPercent = -1;
                string? lastStatus = null;
                int completed = 0;
                var opStart = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                var opFileCount = new Dictionary<string, int>(StringComparer.Ordinal);
                void NoteCount(string op, int count)
                {
                    if (op.Length == 0 || count <= 0) return;
                    opFileCount[op] = count;
                }
                int CountOf(string op, int fallback)
                    => op.Length > 0 && opFileCount.TryGetValue(op, out var c) && c > 0 ? c : fallback;
                DateTime OpStart(string op)
                {
                    if (op.Length == 0) return DateTime.UtcNow;
                    if (!opStart.TryGetValue(op, out var t)) { t = DateTime.UtcNow; opStart[op] = t; }
                    return t;
                }

                while (!runCts.IsCancellationRequested)
                {
                    bool got;
                    try { got = await channel.Reader.WaitToReadAsync(idleCts.Token); }
                    catch (OperationCanceledException) { idleExpired = !runCts.IsCancellationRequested; break; }
                    if (!got) break;

                    while (channel.Reader.TryRead(out var ev))
                    {
                        ResetIdle();
                        var (method, payload) = ev;

                        if (method == "interconnect.transferArrived")
                        {
                            var op = Str(payload, "operationId");
                            var device = Str(payload, "deviceName");
                            if (device.Length == 0) device = Str(payload, "deviceId");
                            var count = NumInt(payload, "fileCount", 1);
                            NoteCount(op, count);
                            var name = Str(payload, "fileName");
                            var kind = Str(payload, "fileType");
                            lastPercent = -1;
                            lastStatus = "confirm";

                            Say($"[bold]← 手机发起接收请求[/] [grey]operation={Esc(op)}[/]");
                            Say($"  设备：[bold]{Esc(device.Length == 0 ? "未知设备" : device)}[/]  文件数：{count}"
                                + (name.Length == 0 ? "" : $"  名称：{Esc(name)}")
                                + (kind.Length > 0 ? $"  类型：{Esc(kind)}" : ""));
                            Emit(new { type = "incoming", operationId = op, deviceId = Str(payload, "deviceId"), deviceName = device, fileCount = count, fileName = name, fileType = kind });

                            if (!autoAccept)
                            {
                                Say("[yellow]  请在确认卡片上点「接收」（脚本无法代替这一步，除加 --auto-accept）[/]");
                            }
                            else
                            {
                                var pid = appProc?.Id ?? 0;
                                var (ok, detail) = await AcceptPrompt.ClickAsync(pid, AcceptPrompt.AcceptLabels, TimeSpan.FromSeconds(acceptWaitSec));
                                Say(ok
                                    ? $"[green]  ✓ 已代点「接收」[/] [grey]({Esc(detail)})[/]"
                                    : $"[yellow]  自动点击未成功：{Esc(detail)} → 请手点「接收」[/]");
                                Emit(new { type = "auto-accept", operationId = op, ok, detail });
                            }
                        }
                        else if (method == "interconnect.transferHotspotConfirmRequired")
                        {
                            var op = Str(payload, "operationId");
                            var role = Str(payload, "role");
                            if (role != "receive") continue;
                            Say($"[bold]← 热点连接确认[/] [grey]operation={Esc(op)}[/]");
                            Emit(new { type = "hotspot-confirm", operationId = op, role, deviceId = Str(payload, "deviceId") });
                            if (autoAccept)
                            {
                                var (ok, detail) = await AcceptPrompt.ClickAsync(appProc?.Id ?? 0, AcceptPrompt.JoinLabels, TimeSpan.FromSeconds(acceptWaitSec));
                                Say(ok ? $"[green]  ✓ 已代点「加入」[/] [grey]({Esc(detail)})[/]" : $"[yellow]  自动加入未成功：{Esc(detail)}[/]");
                            }
                        }
                        else if (method == "interconnect.transferProgress")
                        {
                            var dir = Str(payload, "direction");
                            if (dir.Length > 0 && dir != "receive") continue;

                            var op = Str(payload, "operationId");
                            var status = Str(payload, "status");
                            var percent = NumDouble(payload, "progress", -1);
                            if (percent < 0)
                            {
                                var cur = NumDouble(payload, "currentSize", 0);
                                var total = NumDouble(payload, "totalSize", 0);
                                if (total > 0) percent = cur * 100.0 / total;
                            }
                            var err = Str(payload, "error");
                            var fileName = Str(payload, "fileName");

                            if (status is "completed")
                            {
                                var paths = ReceivedPaths(payload, OpStart(op));
                                completed++;

                                var fileCount = NumInt(payload, "fileCount", CountOf(op, paths.Count));

                                Say($"\n[green]✓ 接收完成[/] [grey]operation={Esc(op)}[/]  文件数：{fileCount}");
                                foreach (var p in paths) Say($"  → [bold]{Esc(p)}[/]");
                                if (paths.Count == 0)
                                    Say("[grey]  （事件里没有路径字段；到应用的存储位置里查看）[/]");

                                Emit(new { type = "completed", operationId = op, status, fileCount, paths, receiveDirectory = Str(payload, "receiveDirectory"), savePath = Str(payload, "savePath"), fileName });

                                if (targetDir is not null && paths.Count > 0)
                                {
                                    var moved = MoveReceived(paths, targetDir);
                                    foreach (var m in moved) Say($"  → 已移动：[bold]{Esc(m)}[/]");
                                    Emit(new { type = "moved", operationId = op, paths = moved, target = targetDir });
                                }

                                if (open)
                                {
                                    var focus = targetDir is not null && Directory.Exists(targetDir) ? targetDir : paths.FirstOrDefault();
                                    if (focus is not null) RevealInExplorer(focus);
                                }

                                if (once) return completed > 0 ? 0 : 1;
                                continue;
                            }

                            if (status is "failed" or "cancelled" or "rejected")
                            {
                                Say($"\n[red]✗ 接收{status switch { "failed" => "失败", "cancelled" => "已取消", _ => "被拒绝" }}[/]"
                                    + (err.Length > 0 ? $" [grey]{Esc(err)}[/]" : ""));
                                Emit(new { type = "terminal", operationId = op, status, error = err });
                                if (once)
                                    return status == "failed" ? 1 : 2;
                                continue;
                            }

                            // 进度行：同一状态 + 百分比变化 >=5% 才打印，避免刷屏
                            if (status != lastStatus || Math.Abs(percent - lastPercent) >= 5)
                            {
                                lastStatus = status;
                                lastPercent = percent;
                                var label = status switch
                                {
                                    "transferring" or "running" => "接收中",
                                    "waiting" or "pending" => "等待中",
                                    "waitingPeerConfirm" => "等待对端确认",
                                    _ => status,
                                };
                                Say($"[grey]  {label} {percent:0}%[/]");
                                Emit(new { type = "progress", operationId = op, status, percent, currentSize = NumDouble(payload, "currentSize", 0), totalSize = NumDouble(payload, "totalSize", 0), fileName });
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { /* Ctrl+C */ }
            catch (Exception e)
            {
                if (!json) AnsiConsole.MarkupLine($"\n[red]✗ {Esc(e.Message)}[/]");
                else Emit(new { type = "error", error = e.Message });
                if (startedHere && closeApp && appProc is not null && !appProc.HasExited)
                {
                    try { appProc.Kill(entireProcessTree: true); } catch { }
                }
                return 1;
            }
        }

        if (pipeClosed)
        {
            Say("[yellow]! 与应用的事件管道已断开（应用被关闭或互联服务重启），接收中断[/]");
            Emit(new { type = "exit", reason = "pipe-closed" });
            return 1;
        }

        // 空闲超时 vs Ctrl+C
        if (idleSec > 0)
        {
            if (!json && idleExpired)
                AnsiConsole.MarkupLine($"[grey]空闲 {idleSec}s 无事件，退出[/]");
            Emit(new { type = "exit", reason = idleExpired ? "idle" : "cancelled", idleSeconds = idleSec });
        }
        else
        {
            Emit(new { type = "exit", reason = "cancelled" });
        }

        if (closeApp && startedHere && appProc is not null && !appProc.HasExited)
        {
            try
            {
                appProc.Kill(entireProcessTree: true);
                Say("[grey] 已关闭本次启动的应用[/]");
            }
            catch { }
        }

        return 0;
    }

    /// <summary>
    /// 从 completed 事件里还原落盘路径。native 只在「单文件」时给 receiveFilePath，
    /// 多文件只给 receiveDirectory + fileName；此时按「传输时间段内被改动的条目」推断，
    /// 绝不对整个目录下手（否则可能把 下载 文件夹搬走）。
    /// </summary>
    static List<string> ReceivedPaths(JsonElement payload, DateTime sinceUtc)
    {
        var list = new List<string>();
        var single = Str(payload, "receiveFilePath");
        var dir = Str(payload, "receiveDirectory");
        var name = Str(payload, "fileName");
        var savePath = Str(payload, "savePath");

        void Add(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            if (!list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p);
        }

        if (single.Length > 0) Add(single);

        if (dir.Length > 0)
        {
            if (name.Length > 0)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate) || Directory.Exists(candidate)) Add(candidate);
            }

            // 多文件：按传输窗口内的修改时间推断（只取顶层条目，最多 50 个）
            if (list.Count == 0 && Directory.Exists(dir))
            {
                try
                {
                    var floor = sinceUtc.AddMinutes(-2);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(dir)
                                 .OrderByDescending(File.GetLastWriteTimeUtc)
                                 .Take(50))
                    {
                        DateTime stamp;
                        try { stamp = File.GetLastWriteTimeUtc(entry); } catch { continue; }
                        if (stamp < floor) continue;
                        Add(entry);
                    }
                }
                catch { /* 目录不可读就算了，下面会提示 */ }
            }
        }

        if (list.Count == 0 && savePath.Length > 0)
        {
            if (File.Exists(savePath) || Directory.Exists(savePath)) Add(savePath);
        }

        return list;
    }

    /// <summary>移动到目标目录；重名自动加 (n)，不覆盖任何已有文件。</summary>
    static List<string> MoveReceived(IEnumerable<string> sources, string targetDir)
    {
        var moved = new List<string>();
        Directory.CreateDirectory(targetDir);
        foreach (var src in sources)
        {
            var isDir = Directory.Exists(src);
            if (!isDir && !File.Exists(src)) continue;

            var name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (name.Length == 0) name = "received";
            var dest = Path.Combine(targetDir, name);
            var ext = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            for (var i = 1; File.Exists(dest) || Directory.Exists(dest); i++)
                dest = Path.Combine(targetDir, $"{stem}({i}){ext}");

            try
            {
                if (isDir) Directory.Move(src, dest);
                else File.Move(src, dest);
                moved.Add(dest);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"  移动失败 {src} → {dest}：{e.Message}");
            }
        }
        return moved;
    }

    static void RevealInExplorer(string path)
    {
        try
        {
            var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
            var psi = new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true };
            Process.Start(psi)?.Dispose();
        }
        catch { /* 打不开就算了 */ }
    }

    static int NumInt(JsonElement e, string name, int fallback)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : fallback;

    static double NumDouble(JsonElement e, string name, double fallback)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : fallback;

    sealed record FtDevice(string Id, string Name, string Market);
}
