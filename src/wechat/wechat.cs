#!/usr/bin/env dotnet run
#:package FlaUI.UIA3@5.0.0
#:property TargetFramework=net10.0-windows10.0.19041.0
#:property UseWindowsForms=true
#:property PublishAot=false
#:property PlatformTarget=x64
#:property Nullable=disable
#:property PackAsTool=false
#:include Modules/NativeFix.cs
#:include Modules/WxArgs.cs
#:include Modules/WxWindow.cs
#:include Modules/WxVisual.cs
#:include Modules/WxBot.cs
#:include Modules/WxCli.cs

// ============================================================================
// wechat.cs — 用 FlaUI(UIA3) 操作「已登录」的微信桌面版发送消息
//
// 不注入 DLL、不碰协议、不读数据库：只做「人用鼠标键盘会做的事」。
//   激活窗口 -> 搜索联系人 -> 打开会话 -> 聚焦输入框 -> 粘贴 -> 发送
//
// 为什么是「UIA 优先 + 坐标兜底」两条路：
//   * 微信 4.x（Weixin.exe）界面是 Qt + MMUI 自绘。QAccessible 响应 UIA 查询前
//     会检查「读屏器是否接入」的门控字节，冷启动没开读屏时整棵控件树不物化，
//     从 UIA 只能看到一个空壳（类名 Qt51514QWindowIcon，1~2 个空 Pane），
//     此时 AutomationId / Name 定位全部失效。
//   * 树物化后主窗口类名会变成 mmui::MainWindow，搜索框、会话项、输入框、
//     发送按钮才都能按控件找到（AutomationId 形如 search_input /
//     session_item_<联系人> / chat_input_field / sendBtn）。
//   * 3.x（WeChat.exe，Duilib）一直是全自绘，基本只能靠坐标。
//   => send 先试 UIA 精确定位，拿不到就自动降级到窗口相对坐标；
//      坐标模式下一定补一次「点输入框」，否则 Ctrl+V 会粘到搜索框/标题上。
//
// 用法:
//   dotnet run src/wechat/wechat.cs -- <子命令> [选项]
//   run wechat <子命令> [选项]
//
//   status                        诊断：进程 / 主窗口 / 控件树是否物化
//   tree   [--depth 4] [--filter 搜索] [--handle 0x...]
//                                 打印主窗口控件树（含 AutomationId，定位用）
//   wake   [--wait 3] [--registry] 打开系统读屏标志（可写讲述人标记），让树物化
//   send   --to <联系人> --text <正文> [选项]
//                                 发送消息；--to 省略则发给当前会话
//
// 示例:
//   dotnet run src/wechat/wechat.cs -- status
//   dotnet run src/wechat/wechat.cs -- tree --depth 5 --filter 搜索
//   dotnet run src/wechat/wechat.cs -- send --to "文件传输助手" --text "构建完成 ✅"
//   dotnet run src/wechat/wechat.cs -- send --text "只发当前会话" --send-key ctrl-enter
//   dotnet run src/wechat/wechat.cs -- send --to "张三" --text "测试" --dry-run
//   dotnet run src/wechat/wechat.cs -- "文件传输助手" "位置参数写法"    # 兼容旧用法
//
// send 选项:
//   --to <名称>        目标联系人/群名（搜索结果第一条）
//   --text <内容>      消息正文
//   --send-key <k>     enter（默认）| ctrl-enter，取决于微信设置的发送快捷键
//   --wait <ms>        搜索后等待（默认 1200）
//   --force-coords     跳过 UIA，强制坐标模式
//   --no-verify        发送前不校验输入框内容
//   --dry-run          只打印计划
//   --search-x/y <px>  搜索框点击点（相对窗口像素，默认 0.12W / 0.07H）
//   --input-x/y <px>   输入框点击点（相对窗口像素，默认 0.55W / 0.88H）
//   --handle <hwnd>    指定窗口（多开/调试）
//
// 退出码: 0 成功 / 1 一般错误 / 2 参数错误 / 3 没有微信窗口
//         4 找不到搜索框 / 5 校验失败 / 6 没聚焦到输入框
//
// 注意:
//   * 仅 Windows；运行期间不要抢鼠标键盘（UI 自动化是前台操作）。
//   * 微信必须已登录并保持运行，脚本不处理登录（扫码）。
//   * 微信 4.x 想走 UIA：先 `wake`，再**完全退出微信**（托盘右键退出，不是关窗口）
//     重新启动登录。树建起来后可以关掉读屏标志，树会保持到下次重启。
//   * 剪贴板会被临时占用，结束后自动还原原内容。
// ============================================================================

// file-based app 的顶层语句跑在 MTA 线程上，而 Clipboard / WinForms 需要 STA，
// 且已启动的线程不能改 ApartmentState（会抛 InvalidOperationException）。
// 所以新开一个 STA 线程承载整个流程。
int exitCode = 1;
var worker = new Thread(() => exitCode = WxCli.Run(args));
worker.SetApartmentState(ApartmentState.STA);
worker.Start();
worker.Join();
return exitCode;
