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
    // ------------------------------ send -----------------------------------
    public static int RunSend(string[] rawPaths, string? exe, string method, bool dryRun, int waitSeconds, bool verify)
    {
        var inst = HcPaths.Resolve(exe);
        if (inst is null) return FailInstall();

        // 1) 归一化 + 校验
        var skipped = new List<(string Path, string Reason)>();
        var paths = NormalizePaths(rawPaths, skipped);

        if (paths.Count == 0)
        {
            Console.Error.WriteLine("没有可发送的有效路径。");
            foreach (var s in skipped) Console.Error.WriteLine($"  跳过 {s.Path}：{s.Reason}");
            return 2;
        }
        if (paths.Count > MaxPaths)
        {
            AnsiConsole.MarkupLine($"[yellow]! 原生入口上限 {MaxPaths} 个路径，多余 {paths.Count - MaxPaths} 个会被截断[/]");
            paths = paths.Take(MaxPaths).ToList();
        }

        var t = new Table().Border(TableBorder.Rounded).Expand();
        t.AddColumn("校验结果"); t.AddColumn("数量 / 明细");
        t.AddRow("待发送", paths.Count.ToString());
        t.AddRow("跳过", skipped.Count == 0 ? "—" : string.Join("\n", skipped.Select(s => $"{s.Path}（{s.Reason}）")));
        t.AddRow("调用通道", method);
        AnsiConsole.Write(t);
        foreach (var p in paths) AnsiConsole.MarkupLine($"[grey]  → {Esc(p)}[/]");

        var m = method.ToLowerInvariant();
        if (m != "auto" && m != "cli" && m != "url")
        {
            Console.Error.WriteLine("--method 只支持 auto / cli / url");
            return 2;
        }

        // 2) 组装原生调用
        var ad = HcPaths.ResolveAppData();
        long offset = 0;
        if (verify && ad is not null && File.Exists(ad.MainLog))
        {
            try { offset = new FileInfo(ad.MainLog).Length; } catch { offset = 0; }
        }

        if (dryRun)
        {
            AnsiConsole.MarkupLine("\n[bold]DryRun — 不会真的启动[/]");
            if (m == "url") AnsiConsole.MarkupLine($"  [grey]start[/] {Esc(BuildUrl(paths))}");
            else AnsiConsole.MarkupLine($"  [grey]start[/] \"{Esc(inst.Exe)}\" {Esc(string.Join(" ", paths.Select(p => $"{Flag}=\"{p}\"")))}");
            return 0;
        }

        // CLI 通道失败（极少数被策略拦截）时回退 URL 通道
        if (m == "auto" || m == "cli")
        {
            try
            {
                LaunchCli(inst.Exe, paths, waitSeconds);
                AnsiConsole.MarkupLine("\n[green]✓ 已通过命令行通道唤起原生发送窗口[/]");
            }
            catch (Exception e) when (m == "auto")
            {
                AnsiConsole.MarkupLine($"[yellow]! 命令行通道失败（{Esc(e.Message)}），回退 URL 通道[/]");
                LaunchUrl(paths);
            }
        }
        else
        {
            LaunchUrl(paths);
            AnsiConsole.MarkupLine("\n[green]✓ 已通过 hyperconnect:// 协议唤起原生发送窗口[/]");
        }

        AnsiConsole.MarkupLine("[grey]  在原生窗口里选择设备即可开始传输（脚本无法代替这一步）。[/]");

        // 3) 日志校验
        if (verify && ad is not null && File.Exists(ad.MainLog))
        {
            var lines = WaitLog(ad.MainLog, offset, TimeSpan.FromSeconds(15),
                "parsed paths", "paths enqueued", "received argv", "window: open called", "openFileTransfer");
            if (lines.Count > 0)
            {
                AnsiConsole.MarkupLine("\n[bold]原生侧回执（main.log）[/]");
                foreach (var l in lines) AnsiConsole.MarkupLine($"[grey]  {Esc(Trim(l, 220))}[/]");
                if (lines.Any(l => l.Contains("suppressed", StringComparison.OrdinalIgnoreCase)))
                    AnsiConsole.MarkupLine("[yellow]! 日志显示发送窗口被抑制：通常是装了「小米电脑管家」（或冲突标记 HKLM\\SOFTWARE\\MI\\HyperConnect\\InterconnectConflict）。用 doctor 复核。[/]");
            }
            else
            {
                AnsiConsole.MarkupLine("\n[yellow]! 15 秒内未在 main.log 看到回执；可用 doctor 复核，或看 logs\\main.log 尾部。[/]");
            }
        }

        return 0;
    }

    // ------------------------------ push -----------------------------------
    // 原理（来自 app.asar 反编译）：
    //   preload 把 window.electron.interconnect 暴露给渲染进程，其中
    //     listFileTransferDevices()            -> 可传文件的设备数组
    //     sendFileTransfer(deviceId, paths[])  -> { accepted, operationId }
    //   主进程 handler "interconnect:sendFileTransfer" 直接调 fileTransferService，
    //   不经过发送窗口。因此只要能在渲染进程里执行这段 JS，就能免点选发送。
    //   执行手段：启动时带 --remote-debugging-port，用 CDP 的 Runtime.evaluate。
    public static async Task<int> RunPush(string[] rawPaths, string? exe, string? device,
        int port, int timeoutSec, bool dryRun, bool quit, bool restart = false)
    {
        var inst = HcPaths.Resolve(exe);
        if (inst is null) return FailInstall();

        var skipped = new List<(string Path, string Reason)>();
        var paths = NormalizePaths(rawPaths, skipped);
        if (paths.Count == 0)
        {
            Console.Error.WriteLine("没有可发送的有效路径。");
            foreach (var s in skipped) Console.Error.WriteLine($"  跳过 {s.Path}：{s.Reason}");
            return 2;
        }
        if (paths.Count > MaxPaths)
        {
            AnsiConsole.MarkupLine($"[yellow]! 上限 {MaxPaths} 个路径，多余 {paths.Count - MaxPaths} 个会被截断[/]");
            paths = paths.Take(MaxPaths).ToList();
        }

        var ad = HcPaths.ResolveAppData();
        var target = device;
        if (string.IsNullOrWhiteSpace(target))
        {
            var ft = FileTransferDevices(ad);
            if (ft.Count == 1) target = ft[0].Id;
            else if (ft.Count == 0)
            {
                Console.Error.WriteLine("device-history 里没有「可传文件」的设备，请先在该应用里配对一个 Pad/手机。");
                return 1;
            }
            else
            {
                Console.Error.WriteLine("存在多个可传文件的设备，请用 --device 指定：");
                foreach (var d in ft) Console.Error.WriteLine($"  {d.Id}  {d.Name}  {d.Market}");
                return 2;
            }
        }

        var t = new Table().Border(TableBorder.Rounded).Expand();
        t.AddColumn("项"); t.AddColumn("值");
        t.AddRow("目标设备", Esc(target!));
        t.AddRow("文件", string.Join("\n", paths.Select(p => Esc(p))));
        t.AddRow("调试端口", port.ToString());
        AnsiConsole.Write(t);

        if (dryRun)
        {
            AnsiConsole.MarkupLine("\n[bold]DryRun — 不会启动应用[/]");
            AnsiConsole.MarkupLine($"  [grey]POST[/] [grey]http://127.0.0.1:{port}/json/list  →  Runtime.evaluate[/]");
            AnsiConsole.MarkupLine("  [grey]JS[/] window.electron.interconnect.sendFileTransfer(deviceId, paths)");
            return 0;
        }

        var proc = FindRunningInstance(inst.Exe);
        var stderrBuf = new StringBuilder();

        // 已在跑的实例不会补开调试端口；--restart 时先让它退出，再带端口冷启动
        if (proc is not null && !CdpSession.IsPortOpen(port) && restart)
        {
            AnsiConsole.MarkupLine($"[yellow] 已有实例（PID {proc.Id}）未开调试端口，按 --restart 退出它[/]");
            try
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(8000);
            }
            catch (Exception e) { AnsiConsole.MarkupLine($"[yellow] 结束旧实例失败：{Esc(e.Message)}[/]"); }
            proc = null;
        }

        bool startedHere = false;

        if (proc is null)
        {
            AnsiConsole.MarkupLine("[grey] 启动 hyperConnect.exe（带调试端口，只为了让脚本能调用，不需要手动操作）…[/]");
            var psi = new ProcessStartInfo(inst.Exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(inst.Exe)!,
                RedirectStandardError = true,
            };
            SanitizeElectronEnv(psi);
            psi.ArgumentList.Add($"--remote-debugging-port={port}");
            psi.ArgumentList.Add($"--remote-allow-origins=http://127.0.0.1:{port}");
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderrBuf) stderrBuf.AppendLine(e.Data); };
            proc.BeginErrorReadLine();
            startedHere = true;
        }
        else
        {
            AnsiConsole.MarkupLine($"[grey] 复用已在运行的实例（PID {proc.Id}）[/]");
        }

        try
        {
            var session = await CdpSession.ConnectAsync(port, TimeSpan.FromSeconds(timeoutSec));
            await using (session)
            {
                // 页面可能还没挂载 preload，先等 window.electron 出现
                await session.WaitForAsync(
                    "!!(window.electron && window.electron.interconnect && typeof window.electron.interconnect.sendFileTransfer === 'function')",
                    TimeSpan.FromSeconds(20));

                var script = $$"""
                (async () => {
                  try {
                    const api = window.electron.interconnect;
                    const want = {{JsonSerializer.Serialize(target)}};
                    const norm = (d) => String(d.id ?? d.deviceId ?? "");
                    const devs = await api.listFileTransferDevices();
                    const dev = devs.find((d) => norm(d) === want || d.name === want || d.marketName === want);
                    if (!dev) return { ok: false, error: "未找到目标设备", devices: devs.map((d) => ({ id: norm(d), name: d.name })) };
                    const res = await api.sendFileTransfer(norm(dev), {{JsonSerializer.Serialize(paths)}});
                    return { ok: true, device: { id: norm(dev), name: dev.name }, result: res };
                  } catch (e) {
                    return { ok: false, error: String((e && e.message) || e) };
                  }
                })()
                """;

                var value = await session.EvaluateAsync(script, TimeSpan.FromSeconds(60));
                var ok = value.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;

                if (!ok)
                {
                    var err = value.TryGetProperty("error", out var e2) ? e2.GetString() : "未知错误";
                    AnsiConsole.MarkupLine($"\n[red]✗ 调用失败：{Esc(err ?? "")}[/]");
                    if (value.TryGetProperty("devices", out var ds) && ds.ValueKind == JsonValueKind.Array)
                    {
                        AnsiConsole.MarkupLine("[grey] 当前可见设备：[/]");
                        foreach (var d in ds.EnumerateArray())
                            AnsiConsole.MarkupLine($"[grey]   {Esc(Str(d, "id"))}  {Esc(Str(d, "name"))}[/]");
                    }
                    return 1;
                }

                var devName = value.TryGetProperty("device", out var dv) ? Str(dv, "name") : target!;
                var devId = value.TryGetProperty("device", out var dv2) ? Str(dv2, "id") : target!;
                var res = value.GetProperty("result");
                var accepted = res.TryGetProperty("accepted", out var a) && a.ValueKind == JsonValueKind.True;
                var opId = Str(res, "operationId");

                AnsiConsole.MarkupLine($"\n[bold]目标[/] {Esc(devName)} [grey]({devId})[/]");
                if (accepted)
                    AnsiConsole.MarkupLine($"[green]✓ 已受理[/] [grey]operationId={opId}[/]");
                else
                    AnsiConsole.MarkupLine($"[red]✗ 未受理[/] [grey]{Esc(Trim(res.GetRawText(), 300))}[/]");

                return accepted ? 0 : 1;
            }
        }
        catch (Exception e)
        {
            AnsiConsole.MarkupLine($"\n[red]✗ {Esc(e.Message)}[/]");
            string stderr;
            lock (stderrBuf) stderr = stderrBuf.ToString();

            if (stderr.Contains("Debugging switches are unavailable", StringComparison.OrdinalIgnoreCase))
            {
                AnsiConsole.MarkupLine($"[yellow] 应用拒绝了调试开关：main.js 里 "
                                     + Esc("Pe=[remote-debugging-port, remote-debugging-pipe, inspect, inspect-brk, inspect-wait]")
                                     + "，打包状态下命中即 `app.exit(1)`。[/]");
                AnsiConsole.MarkupLine("[grey] 所以这个版本无法用 CDP 驱动渲染进程 → 改用 send（弹原生发送窗口，点一下设备即可）。[/]");
            }
            else
            {
                var reason = startedHere && proc is not null && proc.HasExited ? LaunchFailureReason(ad) : null;
                if (reason is not null)
                    AnsiConsole.MarkupLine($"[yellow] 应用启动后立即退出：{Esc(reason)}[/]");
                else if (!startedHere)
                    AnsiConsole.MarkupLine("[grey] 已运行的实例没有开调试端口：加 --restart 自动重启，或先从托盘退出应用再重试。[/]");
            }
            return 1;
        }
        finally
        {
            if (quit && startedHere && proc is not null && !proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); AnsiConsole.MarkupLine("[grey] 已关闭本次启动的应用[/]"); } catch { }
            }
        }
    }
}
