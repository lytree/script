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
}
