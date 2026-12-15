#!/usr/bin/env dotnet run
#:package System.CommandLine@*
#:package Spectre.Console@*
#:include ./Modules/CdpSession.cs
#:include ./Modules/InterconnectPipe.cs
#:include ./Modules/AcceptPrompt.cs
#:include ./Modules/HcCommands.cs
#:include ./Modules/HcPaths.cs
#:include ./Modules/HcApp.cs
#:include ./Modules/HcApp.InfoDoctor.cs
#:include ./Modules/HcApp.SendPush.cs
#:include ./Modules/HcApp.Recv.cs
#:property TargetFramework=net10.0-windows
#:property UseWPF=true

// ============================================================================
// hyperconnect.cs — 小米互联（HyperConnect）原生能力探针 + 文件传输调用器
//
// 背景：HyperConnect 是 Electron 外壳 + 原生互联宿主（MiPcContinuity.exe）。
//       本脚本不实现任何传输协议，只走官方已经装好的原生入口：
//         1) 命令行：hyperConnect.exe --miclaw-file-transfer=<绝对路径>（可重复）
//         2) URL 协议：hyperconnect://transfer?filePaths=<URL 编码的 JSON 数组>
//       两条入口最终都由原生宿主/主进程把文件塞进"原生发送窗口"（设备选择），
//       再交给 fileTransferService 走 MiDrop 通道发送。
//       接收侧没有外部入口（由手机发起），脚本改为订阅主进程的命名管道事件：
//         3) \\.\pipe\miclaw-interconnect-<hash>：JSON-RPC 通知流，实时看到
//            transferArrived / transferProgress，落盘后打印路径。
//
// 用法（.NET 10 file-based app，直接跑 .cs，不经过任何 shell / 包装脚本）:
//   dotnet src/hyperconnect/hyperconnect.cs -- info
//   dotnet src/hyperconnect/hyperconnect.cs -- doctor
//   dotnet src/hyperconnect/hyperconnect.cs -- devices
//   dotnet src/hyperconnect/hyperconnect.cs -- send <文件或目录...> [--method auto|cli|url]
//   dotnet src/hyperconnect/hyperconnect.cs -- push <文件或目录...> [--device <id|名称>]
//   dotnet src/hyperconnect/hyperconnect.cs -- recv [--auto-accept] [--once] [--move-to <目录>]
//
// 示例:
//   dotnet src/hyperconnect/hyperconnect.cs -- send "D:\photo\1.jpg" "D:\doc\报告.pdf"
//   dotnet src/hyperconnect/hyperconnect.cs -- push .\qbank.apk --device Pad
//   dotnet src/hyperconnect/hyperconnect.cs -- recv --auto-accept --once --move-to D:\inbox
//   dotnet src/hyperconnect/hyperconnect.cs -- recv --json --once --idle 600
//
// 说明:
//   * 原生入口最多接受 200 个路径（app 内部 slice(0,200)），超出会被静默截断，脚本提前告警。
//   * send 走 argv/URL，最后一步必须在原生窗口里点设备。
//   * push 不走窗口：它用 CDP 在渲染进程里直接调 sendFileTransfer(deviceId, paths)，
//     因此可以指定设备；代价是仍需启动 hyperConnect.exe（API 由 preload 注入）。
//   * recv 需要应用处于运行状态（它不常驻，窗口最小化可以，关掉就收不到）；
//     手机发起后必须在确认卡片上点「接收」，--auto-accept 用 UI Automation 代点。
//   * 指定 --exe 可覆盖安装目录探测（便携版/自定义安装路径）。
// ============================================================================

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

try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 部分终端不支持 */ }

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("本工具依赖 Windows 上的 小米互联（HyperConnect）安装，仅支持 win32。");
    return 1;
}

return await CmdDefs.InvokeAsync(args);
