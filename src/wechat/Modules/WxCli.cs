using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using FlApp = FlaUI.Core.Application;
// ============================================================================
static class WxCli
{
    public static int Run(string[] argv)
    {
        try { NativeFix.SetProcessDPIAware(); } catch { }

        if (argv.Length == 0) { Help(); return 2; }
        if (argv[0] is "-h" or "--help" or "help") { Help(); return 0; }

        var cmd = argv[0];
        var rest = argv.Skip(1).ToArray();

        switch (cmd.ToLowerInvariant())
        {
            case "status": return Status();
            case "windows": return Windows();
            case "flag": return Flag();
            case "shot": return Shot(Args.Parse(rest));
            case "key": return Key(Args.Parse(rest));
            case "click": return Click(Args.Parse(rest));
            case "paste": return PasteCmd(Args.Parse(rest));
            case "ocr": return OcrCmd(Args.Parse(rest));
            case "probe": return Probe(Args.Parse(rest));
            case "login": return Login();
            case "tree": return Tree(Args.Parse(rest));
            case "wake": return Wake(Args.Parse(rest));
            case "send": return Send(Args.Parse(rest));
            default:
                // 兼容 `run wechat "联系人" "消息"`
                var legacy = new List<string> { "--to", cmd };
                if (rest.Length > 0 && !rest[0].StartsWith("--", StringComparison.Ordinal))
                {
                    legacy.Add("--text");
                    legacy.Add(rest[0]);
                    legacy.AddRange(rest.Skip(1));
                }
                else legacy.AddRange(rest);
                return Send(Args.Parse(legacy));
        }
    }

    static int Send(Args a)
    {
        var o = new SendOptions
        {
            To = a.Str("to", a.Positional.Count > 0 ? a.Positional[0] : ""),
            Text = a.Str("text", a.Positional.Count > 1 ? a.Positional[1] : ""),
            SendKey = a.Str("send-key", "enter").ToLowerInvariant(),
            ForceCoords = a.Flag("force-coords"),
            Verify = !a.Flag("no-verify"),
            WaitMs = a.Int("wait", 1200),
            DryRun = a.Flag("dry-run"),
            SearchX = a.Int("search-x", 0),
            SearchY = a.Int("search-y", 0),
            InputX = a.Int("input-x", 0),
            InputY = a.Int("input-y", 0),
            Handle = a.Handle(),
        };
        return WxBot.Send(o);
    }

    /// <summary>点登录页的「进入微信」（已登录则直接返回）。</summary>
    static int Login()
    {
        var proc = Wx.FindProcess();
        if (proc == null) { Console.Error.WriteLine("没找到微信进程。"); return 3; }

        using var automation = new UIA3Automation();
        FlApp app;
        try { app = FlApp.Attach(proc); }
        catch (Exception ex) { Console.Error.WriteLine("附加进程失败：" + ex.Message); return 3; }

        using (app)
        {
            var win = app.GetMainWindow(automation, TimeSpan.FromSeconds(8));
            if (win == null) { Console.Error.WriteLine("获取主窗口超时。"); return 3; }

            string cls = Wx.Cls(win);
            Console.WriteLine($"当前窗口 cls=\"{cls}\"");

            if (Wx.IsChatWindow(win))
            {
                Console.WriteLine("已经登录（主窗口就绪），无需操作。");
                return 0;
            }
            if (!Wx.IsLoginWindow(win))
            {
                Console.Error.WriteLine("当前窗口既不是登录页也不是聊天主窗口，请手动看一眼微信界面。");
                return 1;
            }

            var hwnd = Wx.Safe(() => new IntPtr(win.Properties.NativeWindowHandle.Value), IntPtr.Zero);
            NativeFix.Activate(hwnd);
            Thread.Sleep(300);

            var cf = automation.ConditionFactory;
            var btn = Retry.WhileNull(() =>
                    win.FindFirstDescendant(cf.ByName("进入微信"))
                    ?? win.FindFirstDescendant(cf.ByControlType(ControlType.Button).And(cf.ByName("进入")))
                    ?? win.FindFirstDescendant(cf.ByName("登录")),
                TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(200)).Result;

            if (btn == null)
            {
                Console.Error.WriteLine("没找到「进入微信」按钮（可能需要先在手机端确认登录）");
                return 1;
            }

            Console.WriteLine($"点「{Wx.Name(btn)}」…");
            Wx.ClickCenter(btn);

            // 等界面切换成主窗口（同一 hwnd 内容切换，或新窗口出现）
            var deadline = DateTime.UtcNow.AddSeconds(20);
            string after = cls;
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(600);
                var again = app.GetMainWindow(automation, TimeSpan.FromSeconds(3));
                if (again != null) after = Wx.Cls(again);
                if (after.Contains("mmui::MainWindow", StringComparison.OrdinalIgnoreCase)
                    || after.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase)) break;
            }

            Console.WriteLine($"登录后 cls=\"{after}\"");
            if (after.Contains("MainWindow", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("OK 已进入微信主界面，可以 send 了。");
                return 0;
            }

            Console.Error.WriteLine("界面没切到主窗口：可能需要在手机上点「登录」，或微信还在加载。");
            return 1;
        }
    }

    /// <summary>一次性探针：激活 -> 点搜索框 -> 粘贴 -> OCR，用来判断鼠标/键盘注入是否真的进了微信。</summary>
    static int Probe(Args a)
    {
        var hwnd = Wx.FindMainHandle();
        if (hwnd == IntPtr.Zero) { Console.Error.WriteLine("没找到微信窗口。"); return 3; }
        NativeFix.GetWindowRect(hwnd, out var r);

        bool act = NativeFix.Activate(hwnd);
        Console.WriteLine($"激活: {act}；前台hwnd=0x{NativeFix.GetForegroundWindow():X} 微信hwnd=0x{hwnd:X}");

        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var spt = new System.Drawing.Point(r.Left + (int)(w * 0.19), r.Top + (int)(h * 0.087));
        var under = NativeFix.GetAncestor(NativeFix.WindowFromPoint(spt), NativeFix.GA_ROOT);
        Console.WriteLine($"搜索框点 ({spt.X},{spt.Y}) 下窗口=0x{under:X} cls=\"{NativeFix.ClassOf(under)}\"");

        NativeFix.ClickLegacy(spt.X, spt.Y);
        Thread.Sleep(600);
        var l1 = Vis.Read(hwnd, out _, out var s1); s1?.Dispose();
        Console.WriteLine($"点击后 OCR {l1.Count} 行，前 3 行：" + string.Join(" | ", l1.Take(3).Select(x => x.Text)));

        try { Clipboard.SetText("文件传输助手"); } catch (Exception ex) { Console.Error.WriteLine("剪贴板失败: " + ex.Message); }
        Thread.Sleep(120);
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
        Thread.Sleep(1200);
        var l2 = Vis.Read(hwnd, out _, out var s2); s2?.Dispose();
        Console.WriteLine($"粘贴后 OCR {l2.Count} 行：");
        foreach (var l in l2.Take(10)) Console.WriteLine("  " + l);
        return 0;
    }

    /// <summary>OCR 当前窗口并打印识别到的文字块（调试视觉定位用）。</summary>
    static int OcrCmd(Args a)
    {
        var hwnd = a.Handle();
        if (hwnd == IntPtr.Zero) hwnd = Wx.FindMainHandle();
        if (hwnd == IntPtr.Zero) { Console.Error.WriteLine("没找到微信窗口。"); return 3; }

        var lines = Vis.Read(hwnd, out var rect, out var shot);
        shot?.Dispose();
        Console.WriteLine($"窗口 {rect.Left},{rect.Top} {rect.Width}x{rect.Height}；识别 {lines.Count} 行");
        string filter = a.Str("filter", "");
        foreach (var l in lines)
        {
            if (filter.Length > 0 && !Vis.Norm(l.Text).Contains(Vis.Norm(filter))) continue;
            Console.WriteLine("  " + l);
        }
        return 0;
    }

    /// <summary>按窗口内相对像素点击（校准用）。</summary>
    static int Click(Args a)
    {
        var hwnd = a.Handle();
        if (hwnd == IntPtr.Zero) hwnd = Wx.FindMainHandle();
        if (hwnd == IntPtr.Zero) { Console.Error.WriteLine("[wechat] 没找到微信窗口"); return 3; }

        int x = a.Int("x", -1), y = a.Int("y", -1);
        if (x < 0 || y < 0) { Console.Error.WriteLine("[wechat] 用法: click --x 255 --y 84（窗口内相对像素）"); return 2; }

        NativeFix.Restore(hwnd);
        NativeFix.Activate(hwnd);
        Thread.Sleep(200);

        NativeFix.GetWindowRect(hwnd, out var r);
        var pt = new System.Drawing.Point(r.Left + x, r.Top + y);
        var under = NativeFix.WindowFromPoint(pt);
        var root = NativeFix.GetAncestor(under, NativeFix.GA_ROOT);
        NativeFix.GetWindowThreadProcessId(root, out uint hitPid);
        Console.WriteLine($"坐标 ({pt.X},{pt.Y}) 上实际是 hwnd=0x{root:X} pid={hitPid} cls=\"{NativeFix.ClassOf(root)}\""
                          + (root == hwnd ? "（就是微信）" : "  <- 不是微信！窗口被别的窗口挡住了"));

        NativeFix.ClickLegacy(pt.X, pt.Y);
        NativeFix.GetCursorPos(out var now);
        Console.WriteLine($"已点击(mouse_event) 相对({x},{y}) 屏幕({pt.X},{pt.Y})；实际光标=({now.X},{now.Y})");
        return 0;
    }

    /// <summary>把文本粘贴到当前焦点（校准/调试用）。</summary>
    static int PasteCmd(Args a)
    {
        string text = a.Str("text", "");
        if (text.Length == 0) { Console.Error.WriteLine("[wechat] 用法: paste --text \"内容\""); return 2; }

        try { Clipboard.SetText(text); }
        catch (Exception ex) { Console.Error.WriteLine("[wechat] 写剪贴板失败: " + ex.Message); return 4; }
        Thread.Sleep(120);
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
        Console.WriteLine("已粘贴: " + text);
        return 0;
    }

    /// <summary>发送单个按键（调试/收掉搜索面板用）。</summary>
    static int Key(Args a)
    {
        var hwnd = a.Handle();
        if (hwnd == IntPtr.Zero) hwnd = Wx.FindMainHandle();
        if (hwnd != IntPtr.Zero) { NativeFix.Restore(hwnd); NativeFix.Activate(hwnd); Thread.Sleep(200); }

        switch (a.Str("press", "esc").ToLowerInvariant())
        {
            case "esc": Keyboard.Press(VirtualKeyShort.ESCAPE); break;
            case "enter": Keyboard.Press(VirtualKeyShort.RETURN); break;
            case "tab": Keyboard.Press(VirtualKeyShort.TAB); break;
            case "down": Keyboard.Press(VirtualKeyShort.DOWN); break;
            case "up": Keyboard.Press(VirtualKeyShort.UP); break;
            case "space": Keyboard.Press(VirtualKeyShort.SPACE); break;
            case "ctrl-f": Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F); break;
            default: Console.Error.WriteLine("支持: esc | enter | tab | down | up | space | ctrl-f"); return 2;
        }
        Console.WriteLine("已按键: " + a.Str("press", "esc"));
        return 0;
    }

    /// <summary>截取微信窗口，用来校准坐标模式的比例点。</summary>
    static int Shot(Args a)
    {
        var hwnd = a.Handle();
        if (hwnd == IntPtr.Zero) hwnd = Wx.FindMainHandle();
        if (hwnd == IntPtr.Zero) { Console.Error.WriteLine("没找到微信窗口。"); return 3; }

        NativeFix.GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) { Console.Error.WriteLine("窗口矩形无效。"); return 3; }

        string path = a.Str("out", Path.Combine(Path.GetTempPath(), "wechat-shot.png"));
        using (var bmp = new System.Drawing.Bitmap(w, h))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(w, h));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        Console.WriteLine($"hwnd=0x{hwnd:X} rect={r.Left},{r.Top} {w}x{h}");
        Console.WriteLine(path);
        return 0;
    }

    /// <summary>枚举每个微信进程的全部顶层窗口（不过滤可见性），用来找藏在多进程里的真界面。</summary>
    static int Flag()
    {
        Console.WriteLine("SPI_SETSCREENREADER (0x0043) 各写法测试：");
        foreach (uint ini in new uint[] { 0, 1, 2, 3 })
        {
            bool ok = NativeFix.SystemParametersInfo(NativeFix.SPI_SETSCREENREADER, 1, IntPtr.Zero, ini);
            Console.WriteLine($"  fWinIni={ini} => {ok} err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }
        Console.WriteLine($"读回 SPI_GETSCREENREADER => {NativeFix.IsScreenReaderOn()}");
        Console.WriteLine($"注册表 Blind Access\\On = " +
            Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Accessibility\Blind Access", "On", "?"));
        var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(id);
        bool admin = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        Console.WriteLine("是否管理员: " + admin);
        return 0;
    }

    /// <summary>枚举每个微信进程的全部顶层窗口（不过滤可见性），用来找藏在多进程里的真界面。</summary>
    static int Windows()
    {
        int self = Environment.ProcessId;
        var procs = Process.GetProcesses()
            .Where(p =>
            {
                try { return p.Id != self && Wx.ExeNames.Any(n => string.Equals(n, p.ProcessName, StringComparison.OrdinalIgnoreCase)); }
                catch { return false; }
            })
            .ToList();

        if (procs.Count == 0)
        {
            Console.Error.WriteLine("未发现微信进程。");
            return 3;
        }

        using var automation = new UIA3Automation();
        var cf = automation.ConditionFactory;

        foreach (var p in procs)
        {
            Console.WriteLine($"pid={p.Id} {p.ProcessName}");
            foreach (var h in NativeFix.TopLevelWindows(p.Id))
            {
                var size = NativeFix.WindowSize(h);
                string cls = NativeFix.ClassOf(h);
                string title = NativeFix.WindowText(h);
                bool vis = NativeFix.Visible(h);
                string probe = "";
                try
                {
                    var el = automation.FromHandle(h);
                    if (el != null)
                    {
                        int kids = Wx.Children(el).Length;
                        int edits = Wx.Safe(() => el.FindAllDescendants(cf.ByControlType(ControlType.Edit)).Length, -1);
                        probe = $"uia[kids={kids},edit={edits}]";
                    }
                }
                catch (Exception ex) { probe = "uia(失败:" + ex.GetType().Name + ")"; }

                Console.WriteLine($"  hwnd=0x{h:X} {(vis ? "vis" : "hid")} {size.Width}x{size.Height} " +
                                  $"cls=\"{cls}\" title=\"{title}\" {probe}");
            }
        }
        return 0;
    }

    static int Status()
    {
        int self = Environment.ProcessId;
        var procs = Process.GetProcesses()
            .Where(p =>
            {
                try { return p.Id != self && Wx.ExeNames.Any(n => string.Equals(n, p.ProcessName, StringComparison.OrdinalIgnoreCase)); }
                catch { return false; }
            })
            .ToList();

        if (procs.Count == 0)
        {
            Console.Error.WriteLine("未发现微信进程（Weixin.exe / WeChat.exe）。请先启动并登录微信。");
            return 3;
        }

        using var automation = new UIA3Automation();
        var cf = automation.ConditionFactory;
        int chatWindows = 0;

        foreach (var p in procs)
        {
            Console.WriteLine($"pid={p.Id} {p.ProcessName}");
            try
            {
                // 不能只看 Process.MainWindowHandle：微信有登录窗口 / 主窗口 / 托盘消息窗多个顶层窗口，
                // MainWindowHandle 拿到的可能是空壳。用 FlaUI 的 GetMainWindow 才能拿到真正的界面根。
                using var app = FlApp.Attach(p);
                var win = app.GetMainWindow(automation, TimeSpan.FromSeconds(3));
                if (win == null) { Console.WriteLine("  取不到主窗口（可能最小化到托盘）"); continue; }

                var hwnd = Wx.Safe(() => new IntPtr(win.Properties.NativeWindowHandle.Value), IntPtr.Zero);
                bool ready = Wx.TreeReady(win, cf);
                int edits = Wx.Safe(() => win.FindAllDescendants(cf.ByControlType(ControlType.Edit)).Length, 0);
                string kind = Wx.IsChatWindow(win) ? "聊天主窗口"
                    : Wx.IsLoginWindow(win) ? "登录页（先 run wechat login）"
                    : "其他界面";

                Console.WriteLine($"  hwnd=0x{hwnd:X} cls=\"{Wx.Cls(win)}\" title=\"{Wx.Name(win)}\" rect={Wx.Rect(win)}");
                Console.WriteLine($"  窗口类型: {kind}");
                Console.WriteLine($"  UIA: {(ready ? "控件树可用（可用 AutomationId 定位）" : "控件树未物化（空壳，只能坐标）")}");
                Console.WriteLine($"  子节点 {Wx.Children(win).Length} 个，Edit 控件 {edits} 个");

                if (Wx.IsChatWindow(win)) chatWindows++;
                if (Wx.IsLoginWindow(win))
                    Console.WriteLine("  => 先 `run wechat login` 进入主界面，再 send。");
                else if (!ready)
                    Console.WriteLine("  => 先 `run wechat wake`，再完全退出并重启微信；或直接 send 走坐标兜底。");
            }
            catch (Exception ex) { Console.WriteLine("  UIA 探测失败：" + ex.Message); }
        }
        return chatWindows > 0 ? 0 : 3;
    }

    static int Tree(Args a)
    {
        int depth = a.Int("depth", 4);
        string filter = a.Str("filter", "");
        var hwnd = a.Handle();

        Process proc = hwnd != IntPtr.Zero
            ? Wx.ListWindows().FirstOrDefault(w => w.Handle == hwnd)?.Proc
            : Wx.FindProcess();
        if (proc == null) { Console.Error.WriteLine("没找到微信主窗口。"); return 3; }

        using var automation = new UIA3Automation();
        FlApp app;
        try { app = FlApp.Attach(proc); }
        catch (Exception ex) { Console.Error.WriteLine("附加进程失败：" + ex.Message); return 3; }

        using (app)
        {
            var win = app.GetMainWindow(automation, TimeSpan.FromSeconds(10));
            if (win == null) { Console.Error.WriteLine("获取主窗口超时。"); return 3; }

            bool ready = Wx.TreeReady(win, automation.ConditionFactory);
            var h = Wx.Safe(() => new IntPtr(win.Properties.NativeWindowHandle.Value), IntPtr.Zero);
            Console.WriteLine($"# hwnd=0x{h:X} cls=\"{Wx.Cls(win)}\" title=\"{Wx.Name(win)}\" rect={Wx.Rect(win)}");
            Console.WriteLine($"# 控件树{(ready ? "可用" : "未物化（只有空壳，dump 出来没几个节点）")}");
            Console.WriteLine();

            int printed = 0;
            const int cap = 4000;
            var sb = new StringBuilder();
            Dump(win, 0, depth, filter, sb, ref printed, cap);
            if (printed >= cap) sb.AppendLine($"... （已截断，超过 {cap} 个节点）");
            Console.Write(sb.ToString());
            return 0;
        }
    }

    static bool Dump(AutomationElement el, int depth, int maxDepth, string filter,
        StringBuilder sb, ref int printed, int cap)
    {
        string name = Wx.Name(el), cls = Wx.Cls(el), aid = Wx.Aid(el);
        var type = Wx.Ctype(el);
        var rect = Wx.Rect(el);
        bool enabled = Wx.Enabled(el);

        bool selfHit = filter.Length == 0
            || name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || cls.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || aid.Contains(filter, StringComparison.OrdinalIgnoreCase);

        var childSb = new StringBuilder();
        bool childHit = false;
        if (depth < maxDepth && printed < cap)
        {
            foreach (var child in Wx.Children(el))
            {
                if (printed >= cap) break;
                childHit |= Dump(child, depth + 1, maxDepth, filter, childSb, ref printed, cap);
            }
        }

        if (!(selfHit || childHit)) return false;

        if (printed < cap)
        {
            string r = rect.IsEmpty ? "(空)" : $"({rect.Left},{rect.Top} {rect.Width}x{rect.Height})";
            sb.AppendLine($"{new string(' ', depth * 2)}[{depth}] {type,-10} name=\"{name}\" cls=\"{cls}\"" +
                          (aid.Length > 0 ? $" aid=\"{aid}\"" : "") + $" rect={r}" +
                          (enabled ? "" : " [disabled]"));
            printed++;
        }
        sb.Append(childSb);
        return true;
    }

    static int Wake(Args a)
    {
        int waitSeconds = a.Int("wait", 3);
        bool useRegistry = a.Flag("registry");

        var proc = Wx.FindProcess();
        if (proc == null) { Console.Error.WriteLine("没找到微信进程。"); return 3; }

        using var automation = new UIA3Automation();
        FlApp app;
        try { app = FlApp.Attach(proc); }
        catch (Exception ex) { Console.Error.WriteLine("附加进程失败：" + ex.Message); return 3; }

        using (app)
        {
            var win = app.GetMainWindow(automation, TimeSpan.FromSeconds(5));
            if (win == null) { Console.Error.WriteLine("获取主窗口超时。"); return 3; }

            bool before = Wx.TreeReady(win, automation.ConditionFactory);
            Console.WriteLine($"before: 控件树{(before ? "已可用" : "未物化")}");
            if (before) { Console.WriteLine("无需唤醒，直接 `run wechat tree` 看结构即可。"); return 0; }

            // 1) 系统「屏幕阅读器」标志：Qt 检测到无障碍客户端接入会物化控件树
            Console.WriteLine($"读屏标志（写入前）: {(NativeFix.IsScreenReaderOn() ? "开" : "关")}");
            bool ok = NativeFix.SetScreenReader(true);
            Console.WriteLine($"读屏标志（写入后）: {(NativeFix.IsScreenReaderOn() ? "开" : "关")}"
                              + (ok ? "" : "  <- 两条路都失败，需手动设置或提权运行"));

            // 2) 讲述人注册表标记（可选）：等价于「讲述人正在运行」
            if (useRegistry)
            {
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"SOFTWARE\Microsoft\Narrator\NoRoam");
                    key?.SetValue("RunningState", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Console.WriteLine(@"已写 HKCU\SOFTWARE\Microsoft\Narrator\NoRoam\RunningState=1");
                }
                catch (Exception ex) { Console.Error.WriteLine("写注册表失败：" + ex.Message); }
            }

            // 3) 观察窗口：多数情况不会立刻生效（Qt 只在启动/登录时建树）
            var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
            bool after = false;
            while (DateTime.UtcNow < deadline)
            {
                after = Wx.TreeReady(win, automation.ConditionFactory);
                if (after) break;
                Thread.Sleep(400);
            }
            Console.WriteLine($"after : 控件树{(after ? "已可用" : "仍未物化")}");

            if (after) { Console.WriteLine("OK 现在可以 `run wechat tree` 或直接 send。"); return 0; }

            Console.Error.WriteLine("""
                控件树没在运行中物化 —— 这是正常的：Qt 只在微信启动/登录时检查这个门控。
                接下来按顺序做：
                  1) 完全退出微信：托盘图标右键 -> 退出（关窗口只是最小化，不算退出）。
                  2) 重新启动并登录微信。
                  3) 跑 `run wechat status` 确认类名变成 mmui::MainWindow。
                  4) 之后可以关掉读屏标志，树会保持到下次重启。
                不想折腾就直接 send：脚本会自动降级到坐标 + 剪贴板模式，照样能发。
                """);
            return 1;
        }
    }

    static void Help()
    {
        Console.Error.WriteLine("""
            微信桌面版 FlaUI 自动化发消息（UIA 优先 + 坐标兜底）

            用法:
              dotnet run src/wechat/wechat.cs -- <子命令> [选项]
              run wechat <子命令> [选项]
              run wechat "联系人" "消息"            # 位置参数写法

            子命令:
              status                    诊断：进程 / 主窗口 / 控件树是否物化
              login                     点登录页的「进入微信」（已登录则直接返回）
              tree   [--depth 5] [--filter 搜索] [--handle 0x...]
                                        打印控件树（含 AutomationId，定位控件用）
              wake   [--wait 3] [--registry]
                                        打开读屏标志让控件树物化（需重启微信）
              send   必填 --text，可选 --to / --send-key / --dry-run ...

            send 选项:
              --to <名称>     目标联系人/群名；省略则发当前会话
              --text <内容>   正文
              --send-key      enter（默认）| ctrl-enter
              --wait <ms>     搜索后等待，默认 1200
              --force-coords  强制坐标模式
              --no-verify     不校验输入框
              --dry-run       只打印计划
              --search-x/y、--input-x/y  覆盖点击点（相对窗口像素）
              --handle <hwnd>            指定窗口

            示例:
              run wechat status
              run wechat tree --depth 5 --filter 搜索
              run wechat send --to "文件传输助手" --text "构建完成"
              run wechat send --text "只发当前会话" --send-key ctrl-enter

            退出码: 0 成功 / 1 一般错误 / 2 参数错误 / 3 无窗口 / 4 无搜索框 / 5 校验失败 / 6 未聚焦输入框
            """);
    }
}
