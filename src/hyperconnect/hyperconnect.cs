#!/usr/bin/env dotnet run
#:package System.CommandLine@*
#:package Spectre.Console@*
#:include ./Modules/CdpSession.cs

// ============================================================================
// hyperconnect.cs — 小米互联（HyperConnect）原生能力探针 + 文件传输调用器
//
// 背景：HyperConnect 是 Electron 外壳 + 原生互联宿主（MiPcContinuity.exe）。
//       本脚本不实现任何传输协议，只走官方已经装好的原生入口：
//         1) 命令行：hyperConnect.exe --miclaw-file-transfer=<绝对路径>（可重复）
//         2) URL 协议：hyperconnect://transfer?filePaths=<URL 编码的 JSON 数组>
//       两条入口最终都由原生宿主/主进程把文件塞进"原生发送窗口"（设备选择），
//       再交给 fileTransferService 走 MiDrop 通道发送。
//
// 用法（.NET 10 file-based app，直接跑 .cs，不经过任何 shell / 包装脚本）:
//   dotnet src/hyperconnect/hyperconnect.cs -- info
//   dotnet src/hyperconnect/hyperconnect.cs -- doctor
//   dotnet src/hyperconnect/hyperconnect.cs -- devices
//   dotnet src/hyperconnect/hyperconnect.cs -- send <文件或目录...> [--method auto|cli|url]
//   dotnet src/hyperconnect/hyperconnect.cs -- push <文件或目录...> [--device <id|名称>]
//
// 示例:
//   dotnet src/hyperconnect/hyperconnect.cs -- send "D:\photo\1.jpg" "D:\doc\报告.pdf"
//   dotnet src/hyperconnect/hyperconnect.cs -- push .\qbank.apk --device Pad
//   dotnet src/hyperconnect/hyperconnect.cs -- devices
//
// 说明:
//   * 原生入口最多接受 200 个路径（app 内部 slice(0,200)），超出会被静默截断，脚本提前告警。
//   * send 走 argv/URL，最后一步必须在原生窗口里点设备。
//   * push 不走窗口：它用 CDP 在渲染进程里直接调 sendFileTransfer(deviceId, paths)，
//     因此可以指定设备；代价是仍需启动 hyperConnect.exe（API 由 preload 注入）。
//   * 指定 --exe 可覆盖安装目录探测（便携版/自定义安装路径）。
// ============================================================================

using System.CommandLine;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Spectre.Console;

try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 部分终端不支持 */ }

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("本工具依赖 Windows 上的 小米互联（HyperConnect）安装，仅支持 win32。");
    return 1;
}

return await CmdDefs.InvokeAsync(args);

// ============================ 命令定义 =====================================

static class CmdDefs
{
    static readonly Option<string> OptExe = new("--exe") { Description = "指定 hyperConnect.exe 完整路径（跳过安装目录探测）" };
    static readonly Option<string> OptMethod = new("--method") { Description = "调用通道：auto=cli|url 自动降级（默认）、cli、url" };
    static readonly Option<bool> OptDryRun = new("--dry-run") { Description = "只做校验并打印将要执行的原生调用，不真正启动" };
    static readonly Option<int> OptWait = new("--wait") { Description = "等待子进程退出的秒数（冷启动时会一直运行，默认 3 秒）" };
    static readonly Option<bool> OptVerify = new("--verify") { Description = "触发后读取 main.log 确认原生侧收到路径（默认开启，--no-verify 关闭）" };
    static readonly Option<bool> OptNoVerify = new("--no-verify") { Description = "跳过日志校验" };
    static readonly Option<string> OptDevice = new("--device") { Description = "push 的目标设备 id 或名称；省略时取 device-history 里唯一可传文件的设备" };
    static readonly Option<int> OptPort = new("--port") { Description = "push 使用的 Chromium 调试端口（默认 9333）" };
    static readonly Option<int> OptTimeout = new("--timeout") { Description = "push 等待应用与调试端口就绪的秒数（默认 12）" };
    static readonly Option<bool> OptQuit = new("--quit") { Description = "push 发送后关闭本次启动的应用实例" };
    static readonly Option<bool> OptRestart = new("--restart") { Description = "push 遇到没开调试端口的旧实例时，先退出它再带端口重启（会中断它正在做的传输）" };

    static readonly Argument<string[]> ArgPaths = new("paths") { Description = "要发送的文件或目录（可多个）" };

    public static async Task<int> InvokeAsync(string[] args)
    {
        var pr = BuildRootCommand().Parse(args);
        if (pr.Errors.Count > 0)
        {
            foreach (var e in pr.Errors) Console.Error.WriteLine(e.Message);
            return 2;
        }
        return await pr.InvokeAsync(new InvocationConfiguration(), CancellationToken.None);
    }

    static RootCommand BuildRootCommand()
    {
        var infoCmd = new Command("info", "整理安装信息：组件路径、进程状态、配对设备、日志位置、通讯链路") { OptExe };
        var doctorCmd = new Command("doctor", "运行时就绪检查：原生宿主/服务/隐私同意/历史传输记录") { OptExe };
        var sendCmd = new Command("send", "调用原生文件传输（命令行或 hyperconnect:// 协议）") { ArgPaths, OptExe, OptMethod, OptDryRun, OptWait, OptVerify, OptNoVerify };
        var pushCmd = new Command("push", "经 Chromium 调试协议直接调用 sendFileTransfer（打包版会被应用安全门拒绝，见 README）")
            { ArgPaths, OptExe, OptDevice, OptPort, OptTimeout, OptDryRun, OptQuit, OptRestart };
        var devicesCmd = new Command("devices", "列出可用于 push 的设备（device-history）") { OptExe };

        infoCmd.SetAction(pr => HcApp.RunInfo(pr.GetValue(OptExe)));
        doctorCmd.SetAction(pr => HcApp.RunDoctor(pr.GetValue(OptExe)));
        sendCmd.SetAction(pr => HcApp.RunSend(
            pr.GetValue(ArgPaths) ?? Array.Empty<string>(),
            pr.GetValue(OptExe),
            pr.GetValue(OptMethod) ?? "auto",
            pr.GetValue(OptDryRun),
            pr.GetValue(OptWait) <= 0 ? 3 : pr.GetValue(OptWait),
            !pr.GetValue(OptNoVerify)));
        pushCmd.SetAction(pr => HcApp.RunPush(
            pr.GetValue(ArgPaths) ?? Array.Empty<string>(),
            pr.GetValue(OptExe),
            pr.GetValue(OptDevice),
            pr.GetValue(OptPort) <= 0 ? 9333 : pr.GetValue(OptPort),
            pr.GetValue(OptTimeout) <= 0 ? 12 : pr.GetValue(OptTimeout),
            pr.GetValue(OptDryRun),
            pr.GetValue(OptQuit),
            pr.GetValue(OptRestart)));
        devicesCmd.SetAction(pr => { HcApp.PrintDevices(HcPaths.ResolveAppData()); return 0; });

        var root = new RootCommand("小米互联（HyperConnect）原生文件传输调用器")
        {
            infoCmd, doctorCmd, sendCmd, pushCmd, devicesCmd
        };
        root.SetAction(pr => { CliHelp.Print(); return 0; });
        return root;
    }
}

static class CliHelp
{
    public static void Print()
    {
        AnsiConsole.MarkupLine("[bold]HyperConnect 原生文件传输调用器[/]");
        AnsiConsole.MarkupLine("");
        AnsiConsole.MarkupLine("  [green]info[/]                     查看安装/进程/配对设备/通讯链路");
        AnsiConsole.MarkupLine("  [green]doctor[/]                   就绪检查（宿主、服务、隐私、日志）");
        AnsiConsole.MarkupLine("  [green]send <路径...>[/]            唤起原生发送窗口（需手动点设备）");
        AnsiConsole.MarkupLine("  [green]push <路径...>[/]            调 sendFileTransfer 指定设备（打包版被安全门拒绝，仅开发版可用）");
        AnsiConsole.MarkupLine("  [green]devices[/]                  列出可 push 的设备");
        AnsiConsole.MarkupLine("");
        AnsiConsole.MarkupLine("[grey]send 选项：--method auto|cli|url   --dry-run   --wait 3   --no-verify   --exe <path>[/]");
        AnsiConsole.MarkupLine("[grey]push 选项：--device <id|名称>   --port 9333   --timeout 30   --dry-run   --quit   --restart   --exe <path>[/]");
        AnsiConsole.MarkupLine("[grey]例：dotnet src/hyperconnect/hyperconnect.cs -- push .\\a.pdf --device D367017C[/]");
    }
}

// ============================ 安装/数据目录探测 ============================

sealed record Install(string Version, string Root, string Exe)
{
    public string NativeHost => Path.Combine(Root, "resources", "native-interconnect", "win32", "MiPcContinuity.exe");
    public string ShellExt => Path.Combine(Root, "resources", "native-interconnect", "win32", "MiDropShellExt.dll");
    public string AsarUnpacked => Path.Combine(Root, "resources", "app.asar.unpacked");
}

sealed record AppData(string Root)
{
    public string Logs => Path.Combine(Root, "logs");
    public string MainLog => Path.Combine(Logs, "main.log");
    public string TransferLog => Path.Combine(Logs, "interconnect-transfer.log");
    public string PortFile => Path.Combine(Root, "windows-file-transfer-port.json");
    public string DeviceHistory => Path.Combine(Root, "interconnect", "device-history.json");
}

static class HcPaths
{
    static readonly string[] Roots =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MI", "HyperConnect"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MI", "HyperConnect"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MI", "HyperConnect"),
    };

    public static Install? Resolve(string? explicitExe)
    {
        if (!string.IsNullOrWhiteSpace(explicitExe))
        {
            var full = Path.GetFullPath(explicitExe!);
            if (!File.Exists(full)) return null;
            var root = Path.GetDirectoryName(full)!;
            return new Install(Path.GetFileName(root), root, full);
        }

        var env = Environment.GetEnvironmentVariable("HYPERCONNECT_HOME");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env!);
        candidates.AddRange(UninstallLocations());
        foreach (var r in Roots)
        {
            if (string.IsNullOrWhiteSpace(r) || !Directory.Exists(r)) continue;
            candidates.AddRange(Directory.GetDirectories(r).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase));
            if (File.Exists(Path.Combine(r, "hyperConnect.exe"))) candidates.Add(r); // 无版本子目录的扁平安装
        }

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var exe = Path.Combine(dir!, "hyperConnect.exe");
            if (File.Exists(exe)) return new Install(Path.GetFileName(dir!.TrimEnd('\\')), dir!, exe);
        }
        return null;
    }

    // 卸载项里拿 InstallLocation（覆盖自定义安装路径）
    static IEnumerable<string> UninstallLocations()
    {
        var found = new List<string>();
        if (!OperatingSystem.IsWindows()) return found;
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var un = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un is null) continue;
                foreach (var name in un.GetSubKeyNames())
                {
                    using var sub = un.OpenSubKey(name);
                    var dn = sub?.GetValue("DisplayName") as string;
                    if (dn is null) continue;
                    if (!dn.Contains("小米互联", StringComparison.Ordinal) && !dn.Contains("HyperConnect", StringComparison.OrdinalIgnoreCase)) continue;
                    if (sub?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                        found.Add(loc);
                }
            }
            catch { /* 权限/视图问题直接跳过 */ }
        }
        return found;
    }

    // 小米电脑管家接管标记：存在即代表 HyperConnect 会主动禁用互联 UI
    public static string? PcManagerConflict()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\MI\HyperConnect\InterconnectConflict");
            if (k is null) return null;
            var v = k.GetValue("XiaomiPCManager");
            return v is null ? null : $@"HKLM\SOFTWARE\MI\HyperConnect\InterconnectConflict\XiaomiPCManager = {v}";
        }
        catch { return null; }
    }

    public static AppData? ResolveAppData()
    {
        var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MI", "ContinuityApp");
        return Directory.Exists(p) ? new AppData(p) : null;
    }
}

// ============================ 主体实现 =====================================

static class HcApp
{
    const int MaxPaths = 200;                 // app 侧 windowsFileTransferPayload.ts 的硬上限
    const string Flag = "--miclaw-file-transfer";

    // ------------------------------ info -----------------------------------
    public static int RunInfo(string? exe)
    {
        var inst = HcPaths.Resolve(exe);
        if (inst is null) return FailInstall();

        AnsiConsole.MarkupLine("[bold]小米互联 · 安装整理[/]");
        var t = new Table().Border(TableBorder.Rounded);
        t.AddColumn("项"); t.AddColumn("值");
        t.AddRow("版本", inst.Version);
        t.AddRow("安装目录", Esc(inst.Root));
        t.AddRow("主程序", Esc(inst.Exe));
        t.AddRow("原生互联宿主", Mark(inst.NativeHost));
        t.AddRow("资源管理器扩展", Mark(inst.ShellExt));
        t.AddRow("解包资源", Mark(inst.AsarUnpacked, isDirectory: true));
        AnsiConsole.Write(t);

        var ad = HcPaths.ResolveAppData();
        AnsiConsole.MarkupLine("\n[bold]数据与日志[/]");
        var t2 = new Table().Border(TableBorder.Rounded).Expand();
        t2.AddColumn("项"); t2.AddColumn("值");
        if (ad is null)
        {
            t2.AddRow("用户数据", "[yellow]未找到（应用尚未启动过）[/]");
        }
        else
        {
            t2.AddRow("用户数据", Esc(ad.Root));
            t2.AddRow("主日志", Esc(ad.MainLog));
            t2.AddRow("传输日志", Esc(ad.TransferLog));
            t2.AddRow("第二实例端口文件", Mark(ad.PortFile));
        }
        AnsiConsole.Write(t2);

        AnsiConsole.MarkupLine("\n[bold]运行状态[/]");
        var t3 = new Table().Border(TableBorder.Rounded).Expand();
        t3.AddColumn("对象"); t3.AddColumn("状态");
        t3.AddRow("hyperConnect（主程序）", ProcState("hyperConnect"));
        t3.AddRow("MiPcContinuity（原生宿主）", ProcState("MiPcContinuity"));
        t3.AddRow("micont_service（后台服务）", ProcState("micont_service"));
        t3.AddRow("MiPcContinuityService", ProcState("MiPcContinuityService"));
        AnsiConsole.Write(t3);

        if (ad is not null && File.Exists(ad.PortFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ad.PortFile));
                AnsiConsole.MarkupLine($"[grey]第二实例 IPC 端口：{doc.RootElement.GetProperty("port")}（端口文件仅含本机 loopback 引用）[/]");
            }
            catch { /* 端口文件可能正在被替换 */ }
        }

        PrintDevices(ad);

        AnsiConsole.MarkupLine("\n[bold]通讯链路（静态）[/]");
        var t4 = new Table().Border(TableBorder.Simple).Expand();
        t4.AddColumn("链路"); t4.AddColumn("端点 / 载体"); t4.AddColumn("协议");
        t4.AddRow("Electron ↔ 原生宿主", @"\\.\pipe\miclaw-interconnect-<hash>", "JSON-RPC 1.0.0（serverName=miclaw-desktop）");
        t4.AddRow("原生宿主 ↔ 手机", "局域网 TCP/TLS（MiDropTransfer.dll，动态端口）", "MiDrop HTTP 传输 / mDNS 发现");
        t4.AddRow("第二实例 → 首实例", @"127.0.0.1:<随机端口>", "首行 token + 空格 + JSON argv");
        t4.AddRow("资源管理器 → 宿主", @"共享内存 Local\MiDropFileMappingObject", "MiPcContinuity.exe --contextmenu_dropfile=1");
        t4.AddRow("外部脚本 → 主程序", "argv / hyperconnect:// URL", Flag);
        AnsiConsole.Write(t4);
        AnsiConsole.MarkupLine("[grey]详细说明见 src/hyperconnect/README.md[/]");
        return 0;
    }

    // ----------------------------- doctor ----------------------------------
    public static int RunDoctor(string? exe)
    {
        var inst = HcPaths.Resolve(exe);
        if (inst is null) return FailInstall();
        var ad = HcPaths.ResolveAppData();
        int bad = 0;

        AnsiConsole.MarkupLine("[bold]就绪检查[/]");
        Check("主程序存在", File.Exists(inst.Exe), inst.Exe, ref bad);
        Check("原生宿主存在", File.Exists(inst.NativeHost), inst.NativeHost, ref bad);
        Check("发送窗口扩展已注册", File.Exists(inst.ShellExt), inst.ShellExt, ref bad);

        bool appRunning = RealProcesses("hyperConnect").Length > 0;
        bool hostRunning = RealProcesses("MiPcContinuity").Length > 0;
        Check("hyperConnect 正在运行", appRunning, appRunning ? "运行中" : "未运行（send 时会自动冷启动）", ref bad, fatal: false);
        Check("原生宿主已连接", hostRunning, hostRunning ? "运行中" : "未运行（冷启动后由主程序拉起）", ref bad, fatal: false);

        var conflict = HcPaths.PcManagerConflict();
        Check("未被小米电脑管家接管", conflict is null,
            conflict is null ? "无冲突标记（互联 UI 可用）" : $"{conflict} → 互联 UI 会被禁用", ref bad);

        if (ad is not null && File.Exists(ad.MainLog))
        {
            var agree = TailContains(ad.MainLog, "privacy consent", 4000);
            Check("互联隐私已同意", agree, agree ? "见 main.log" : "未发现 privacy consent 记录 → 首次发送会弹授权", ref bad, fatal: false);

            // 应用是拿 reg.exe 读同一个键，读失败就当冲突；本进程用 .NET 读得到、应用却报冲突，只能是 reg.exe 被拦
            if (conflict is null && TailContains(ad.MainLog, "flush suppressed by Xiaomi PC Manager conflict", 200))
                AnsiConsole.MarkupLine("[yellow]! 应用侧仍报冲突：它用 reg.exe 读同一个键，读失败即按冲突处理。"
                                     + "本进程能读到该键，说明 reg.exe 被安全策略拦了 —— 到 安全中心 → 命令安全 → 程序黑名单 移除 reg.exe 即可。[/]");

            var last = LastLines(ad.MainLog, "WinFileTransfer", 3);
            if (last.Count > 0)
            {
                AnsiConsole.MarkupLine("\n[grey]最近的文件传输相关日志：[/]");
                foreach (var l in last) AnsiConsole.MarkupLine($"[grey]  {Esc(Trim(l, 200))}[/]");
            }
        }
        else
        {
            AnsiConsole.MarkupLine("[yellow]! 未找到 main.log，应用可能从未启动[/]");
        }

        return bad == 0 ? 0 : 1;
    }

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

    sealed record FtDevice(string Id, string Name, string Market);

    static List<FtDevice> FileTransferDevices(AppData? ad)
    {
        var list = new List<FtDevice>();
        if (ad is null || !File.Exists(ad.DeviceHistory)) return list;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ad.DeviceHistory));
            if (!doc.RootElement.TryGetProperty("accounts", out var accounts)) return list;
            foreach (var acc in accounts.EnumerateObject())
                foreach (var d in acc.Value.EnumerateArray())
                {
                    var ft = d.TryGetProperty("capabilities", out var caps)
                             && caps.TryGetProperty("fileTransfer", out var f)
                             && f.ValueKind == JsonValueKind.True;
                    if (!ft) continue;
                    var id = Str(d, "id");
                    if (id.Length == 0) continue;
                    list.Add(new FtDevice(id, Str(d, "name"), Str(d, "marketName")));
                }
        }
        catch { }
        return list;
    }

    static List<string> NormalizePaths(string[] rawPaths, List<(string Path, string Reason)> skipped)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw.Trim().Trim('"')); }
            catch (Exception e) { skipped.Add((raw, "路径非法: " + e.Message)); continue; }

            if (!File.Exists(full) && !Directory.Exists(full)) { skipped.Add((raw, "不存在")); continue; }
            if (!seen.Add(full)) continue;
            paths.Add(full);
        }
        return paths;
    }

    // ------------------------------ 启动实现 -------------------------------
    // 关键：如果当前 shell 来自 Electron 应用（如各类 AI 终端），环境里可能带着
    // ELECTRON_RUN_AS_NODE=1，会让 hyperConnect.exe 以 Node 模式解析参数并报
    // "bad option: --miclaw-file-transfer"。启动前必须摘掉。
    static void SanitizeElectronEnv(ProcessStartInfo psi)
    {
        psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
        psi.Environment.Remove("ELECTRON_NO_ATTACH_CONSOLE");
        psi.Environment.Remove("ELECTRON_ENABLE_LOGGING");
    }

    static void LaunchCli(string exe, List<string> paths, int waitSeconds)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        SanitizeElectronEnv(psi);
        foreach (var p in paths) psi.ArgumentList.Add($"{Flag}={p}");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
        if (!proc.WaitForExit(TimeSpan.FromSeconds(waitSeconds)))
        {
            // 冷启动时该进程就是主程序本体，会长期驻留；第二实例则几秒内自退
            AnsiConsole.MarkupLine($"[grey]  PID {proc.Id} 仍在运行（冷启动属正常，第二实例会自行退出）[/]");
        }
        else if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"hyperConnect.exe 退出码 {proc.ExitCode}");
        }
    }

    static void LaunchUrl(List<string> paths)
    {
        var psi = new ProcessStartInfo(BuildUrl(paths)) { UseShellExecute = true };
        // UseShellExecute 会继承当前进程环境，只能临时清掉再还原
        var old = Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE");
        try
        {
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null);
            Process.Start(psi)?.Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", old);
        }
    }

    static string BuildUrl(List<string> paths)
    {
        var json = JsonSerializer.Serialize(paths);
        return "hyperconnect://transfer?filePaths=" + Uri.EscapeDataString(json);
    }

    // ------------------------------ 小工具 ---------------------------------
    static List<string> WaitLog(string logPath, long offset, TimeSpan timeout, params string[] needles)
    {
        var found = new List<string>();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            found = ReadSince(logPath, offset, needles);
            if (found.Count > 0) break;
            Thread.Sleep(400);
        }
        return found;
    }

    static List<string> ReadSince(string logPath, long offset, params string[] needles)
    {
        var hits = new List<string>();
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > fs.Length) offset = 0;
            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
                if (needles.Any(n => line.Contains(n, StringComparison.OrdinalIgnoreCase)))
                    hits.Add(line);
        }
        catch { /* 日志可能被轮转 */ }
        return hits;
    }

    // 只认安装目录里的 hyperConnect.exe：file-based app 的宿主进程本身也叫 hyperconnect.exe，
    // 按进程名匹配会把自己当成"已在运行的实例"（进而误判 / 误杀）。
    static Process? FindRunningInstance(string exePath)
    {
        foreach (var p in Process.GetProcessesByName("hyperConnect"))
        {
            if (p.Id == Environment.ProcessId) { p.Dispose(); continue; }
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path is not null && string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase)) return p;
            p.Dispose();
        }
        return null;
    }

    // 启动即退时，从 main.log 给出可执行的解释（最常见是电脑管家冲突 / 未同意隐私）
    static string? LaunchFailureReason(AppData? ad)
    {
        var log = ad?.MainLog;
        if (log is null || !File.Exists(log)) return null;
        if (TailContains(log, "Xiaomi PC Manager conflict", 60))
            return "应用判定「小米电脑管家冲突」后自行退出。它用 reg.exe 读 "
                 + @"HKLM\SOFTWARE\MI\HyperConnect\InterconnectConflict /v XiaomiPCManager，"
                 + "读失败（非退出码 1）一律按冲突处理；把 reg.exe 从安全策略黑名单移除即可。";
        if (TailContains(log, "privacy is not agreed", 60))
            return "互联隐私尚未同意，先在应用里完成授权。";
        return null;
    }

    static bool TailContains(string logPath, string needle, int maxLines)
    {
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var all = new Queue<string>();
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                all.Enqueue(line);
                if (all.Count > maxLines) all.Dequeue();
            }
            return all.Any(l => l.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    static List<string> LastLines(string logPath, string needle, int take)
    {
        var hits = new List<string>();
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
                if (line.Contains(needle, StringComparison.OrdinalIgnoreCase)) hits.Add(line);
        }
        catch { }
        return hits.TakeLast(take).ToList();
    }

    public static void PrintDevices(AppData? ad)
    {
        if (ad is null || !File.Exists(ad.DeviceHistory))
        {
            AnsiConsole.MarkupLine("[yellow]! 未找到 device-history.json（应用还没配过设备）[/]");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ad.DeviceHistory));
            if (!doc.RootElement.TryGetProperty("accounts", out var accounts)) return;
            var rows = new List<(string Acc, string Name, string Id, string Type, bool Ft, string Seen)>();
            foreach (var acc in accounts.EnumerateObject())
                foreach (var d in acc.Value.EnumerateArray())
                {
                    var ft = d.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("fileTransfer", out var f) && f.ValueKind == JsonValueKind.True;
                    long seen = d.TryGetProperty("lastSeenAt", out var s) && s.TryGetInt64(out var v) ? v : 0;
                    var when = seen > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(seen).ToLocalTime().ToString("MM-dd HH:mm") : "—";
                    rows.Add((acc.Name, Str(d, "name"), Str(d, "id"), Str(d, "type"), ft, when));
                }
            if (rows.Count == 0) return;

            AnsiConsole.MarkupLine("\n[bold]历史配对设备[/] [grey]（push 用 --device 指定 id 或名称）[/]");
            var t = new Table().Border(TableBorder.Simple).Expand();
            t.AddColumn("账号"); t.AddColumn("名称"); t.AddColumn("ID"); t.AddColumn("类型"); t.AddColumn("可传文件"); t.AddColumn("最近出现");
            foreach (var r in rows)
                t.AddRow(r.Acc, Esc(r.Name), r.Id, r.Type, r.Ft ? "[green]是[/]" : "[grey]否[/]", r.Seen);
            AnsiConsole.Write(t);
        }
        catch { /* 结构变化时静默 */ }
    }

    static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static Process[] RealProcesses(string name)
    {
        var ps = Process.GetProcessesByName(name);
        // file-based app 的宿主进程也叫 hyperconnect.exe，别把自己算成"应用在运行"
        return name.Equals("hyperConnect", StringComparison.OrdinalIgnoreCase)
            ? ps.Where(p => p.Id != Environment.ProcessId).ToArray()
            : ps;
    }

    static string ProcState(string name)
    {
        var ps = RealProcesses(name);
        if (ps.Length == 0) return "[grey]未运行[/]";
        var pids = string.Join(", ", ps.Select(p => p.Id));
        return $"[green]运行中[/] [grey](PID {pids})[/]";
    }

    static void Check(string label, bool ok, string detail, ref int bad, bool fatal = true)
    {
        if (ok) AnsiConsole.MarkupLine($"  [green]✓[/] {label} [grey]{Esc(Trim(detail, 120))}[/]");
        else
        {
            AnsiConsole.MarkupLine($"  [red]✗[/] {label} [grey]{Esc(Trim(detail, 160))}[/]");
            if (fatal) bad++;
        }
    }

    static string Mark(string path, bool isDirectory = false)
    {
        var exists = isDirectory ? Directory.Exists(path) : File.Exists(path);
        return exists ? Esc(path) : $"[red]缺失[/] {Esc(path)}";
    }

    static string Esc(string s) => s.Replace("[", "[[").Replace("]", "]]");

    static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    static int FailInstall()
    {
        Console.Error.WriteLine("未找到 小米互联（HyperConnect）安装目录。");
        Console.Error.WriteLine("  已探测：%ProgramFiles%\\MI\\HyperConnect、%ProgramFiles(x86)%\\MI\\HyperConnect、%LOCALAPPDATA%\\Programs\\MI\\HyperConnect");
        Console.Error.WriteLine("  可用 --exe \"<hyperConnect.exe 完整路径>\" 或环境变量 HYPERCONNECT_HOME 指定。");
        return 1;
    }
}
