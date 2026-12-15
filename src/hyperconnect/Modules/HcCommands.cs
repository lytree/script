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

    // ---- recv（接收）----
    static readonly Option<bool> OptAutoAccept = new("--auto-accept", "-a") { Description = "自动点掉确认卡片上的「接收」（UI Automation；失败则提示手点）" };
    static readonly Option<bool> OptOnce = new("--once") { Description = "收到并完成一个传输后退出（适合脚本串联）" };
    static readonly Option<bool> OptOpen = new("--open") { Description = "完成后在资源管理器里定位/打开收到的文件" };
    static readonly Option<string> OptMoveTo = new("--move-to") { Description = "完成后把收到的文件/目录移动到指定目录（重名自动加序号，不覆盖）" };
    static readonly Option<bool> OptJson = new("--json") { Description = "以 NDJSON 输出事件（适合程序消费），不打印表格" };
    static readonly Option<bool> OptNoStart = new("--no-start") { Description = "应用没运行时不自动启动（默认会自动启动，否则收不到）" };
    static readonly Option<bool> OptCloseApp = new("--close-app") { Description = "退出时关闭本次由脚本启动的应用实例" };
    static readonly Option<int> OptAcceptWait = new("--accept-wait") { Description = "自动接收时等待确认卡片出现的秒数（默认 8）" };
    static readonly Option<int> OptIdle = new("--idle") { Description = "空闲多少秒后退出（默认 0=一直等）" };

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
        var recvCmd = new Command("recv", "接收手机发来的文件：订阅原生事件流，可选自动点「接收」")
            { OptExe, OptAutoAccept, OptOnce, OptOpen, OptMoveTo, OptJson, OptNoStart, OptCloseApp, OptAcceptWait, OptIdle };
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

        recvCmd.SetAction(pr => HcApp.RunRecv(
            pr.GetValue(OptExe),
            pr.GetValue(OptAutoAccept),
            pr.GetValue(OptOnce),
            pr.GetValue(OptOpen),
            pr.GetValue(OptMoveTo),
            pr.GetValue(OptJson),
            pr.GetValue(OptNoStart),
            pr.GetValue(OptCloseApp),
            pr.GetValue(OptAcceptWait) <= 0 ? 8 : pr.GetValue(OptAcceptWait),
            Math.Max(0, pr.GetValue(OptIdle))));

        var root = new RootCommand("小米互联（HyperConnect）原生文件传输调用器")
        {
            infoCmd, doctorCmd, sendCmd, pushCmd, recvCmd, devicesCmd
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
        AnsiConsole.MarkupLine("  [green]recv[/]                     接收手机发来的文件（订阅原生事件流，可自动点「接收」）");
        AnsiConsole.MarkupLine("  [green]devices[/]                  列出可 push 的设备");
        AnsiConsole.MarkupLine("");
        AnsiConsole.MarkupLine("[grey]send 选项：--method auto|cli|url   --dry-run   --wait 3   --no-verify   --exe <path>[/]");
        AnsiConsole.MarkupLine("[grey]push 选项：--device <id|名称>   --port 9333   --timeout 30   --dry-run   --quit   --restart   --exe <path>[/]");
        AnsiConsole.MarkupLine("[grey]recv 选项：--auto-accept   --once   --move-to <目录>   --open   --json   --idle <秒>   --no-start   --close-app   --accept-wait 8   --exe <path>[/]");
        AnsiConsole.MarkupLine("[grey]例：dotnet src/hyperconnect/hyperconnect.cs -- push .\\a.pdf --device D367017C[/]");
        AnsiConsole.MarkupLine("[grey]例：dotnet src/hyperconnect/hyperconnect.cs -- recv --auto-accept --once --move-to D:\\inbox[/]");
    }
}

