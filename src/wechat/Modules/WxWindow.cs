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
static class Wx
{
    public static readonly string[] ExeNames = { "Weixin", "WeChat" };

    /// <summary>
    /// 找微信主进程。必须排除自身：本脚本编译产物也叫 wechat.exe，
    /// 不排除的话 GetProcessesByName("WeChat") 会把自己当成微信。
    /// </summary>
    public static Process FindProcess()
    {
        int self = Environment.ProcessId;
        var found = new List<Process>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self) continue;
                if (!ExeNames.Any(n => string.Equals(n, p.ProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    p.Dispose();
                    continue;
                }
                // 不能要求 MainWindowHandle != 0：微信收进托盘时它是 0，但窗口仍然存在
                found.Add(p);
            }
            catch { p.Dispose(); }
        }

        // 同一进程可能有多个宿主窗口，取主窗口面积最大的
        return found.OrderByDescending(MainWindowArea).FirstOrDefault();
    }

    static long MainWindowArea(Process p)
    {
        try
        {
            var h = p.MainWindowHandle;
            if (h == IntPtr.Zero) return 0;
            var s = NativeFix.WindowSize(h);
            return (long)s.Width * s.Height;
        }
        catch { return 0; }
    }

    public static List<WinInfo> ListWindows()
    {
        var list = new List<WinInfo>();
        int self = Environment.ProcessId;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self) continue;
                if (!ExeNames.Any(n => string.Equals(n, p.ProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    p.Dispose();
                    continue;
                }
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero) { p.Dispose(); continue; }

                string cls = NativeFix.ClassOf(h);
                list.Add(new WinInfo(p, h, cls, p.MainWindowTitle));
            }
            catch { p.Dispose(); }
        }
        return list;
    }

    // ---- 小工具（FlaUI 的便捷属性在元素失效时会抛，统一包一层）----

    public static T Safe<T>(Func<T> f, T fallback)
    {
        try { return f(); } catch { return fallback; }
    }

    public static string Cls(AutomationElement el) => Safe(() => el.ClassName, "");
    public static string Name(AutomationElement el) => Safe(() => el.Name, "");
    public static string Aid(AutomationElement el) => Safe(() => el.AutomationId, "");
    public static System.Drawing.Rectangle Rect(AutomationElement el) => Safe(() => el.BoundingRectangle, System.Drawing.Rectangle.Empty);
    public static ControlType Ctype(AutomationElement el) => Safe(() => el.ControlType, ControlType.Unknown);
    public static bool Enabled(AutomationElement el) => Safe(() => el.IsEnabled, true);

    public static AutomationElement[] Children(AutomationElement el)
        => Safe(() => el.FindAllChildren(), Array.Empty<AutomationElement>());

    /// <summary>
    /// 定位微信主窗口 HWND。微信 4.x 是多进程 + 多顶层窗口（主窗/托盘消息窗/IME/隐藏 Pane），
    /// 而且收进托盘时 Process.MainWindowHandle 直接是 0，FlaUI 的 GetMainWindow 也会失败。
    /// 所以这里用 EnumWindows 枚举所有 Weixin 进程的顶层窗口，按类名 + 面积挑，并自动还原。
    /// </summary>
    public static IntPtr FindMainHandle(bool restore = true)
    {
        int self = Environment.ProcessId;
        var cands = new List<(IntPtr Handle, long Area)>();

        foreach (var p in Process.GetProcesses())
        {
            string pname;
            try { pname = p.ProcessName; } catch { continue; }
            if (p.Id == self) continue;
            if (!ExeNames.Any(n => string.Equals(n, pname, StringComparison.OrdinalIgnoreCase))) continue;

            foreach (var h in NativeFix.TopLevelWindows(p.Id))
            {
                string cls = NativeFix.ClassOf(h);
                if (cls.IndexOf("TrayIcon", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (cls.IndexOf("SystemMessage", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (cls.IndexOf("IME", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (!(cls.StartsWith("Qt", StringComparison.OrdinalIgnoreCase)
                      || cls.IndexOf("mmui", StringComparison.OrdinalIgnoreCase) >= 0
                      || cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase))) continue;

                var s = NativeFix.WindowSize(h);
                if (s.Width < 400 || s.Height < 400) continue;   // 排除小弹窗（如 262x296 那个）
                cands.Add((h, (long)s.Width * s.Height));
            }
        }

        if (cands.Count == 0) return IntPtr.Zero;
        var best = cands.OrderByDescending(c => c.Area).First().Handle;
        if (restore) NativeFix.Restore(best);
        return best;
    }

    /// <summary>按 HWND 取 FlaUI 窗口根元素（替代不可靠的 app.GetMainWindow）。</summary>
    public static Window WindowOf(UIA3Automation automation, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            var el = automation.FromHandle(hwnd);
            return el?.AsWindow();
        }
        catch { return null; }
    }

    /// <summary>4.x 物化后类名/名字含 mmui；3.x 主窗口类名 WeChatMainWndForPC。</summary>
    public static bool TreeReady(Window win, ConditionFactory cf)
    {
        var cls = Cls(win);
        var name = Name(win);
        if (cls.Contains("mmui", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("mmui", StringComparison.OrdinalIgnoreCase)) return true;
        if (cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase)) return true;

        // 兜底：真的能枚举到 Edit 控件，说明树是活的
        try
        {
            var edits = win.FindAllDescendants(cf.ByControlType(ControlType.Edit));
            return edits != null && edits.Length > 0;
        }
        catch { return false; }
    }

    /// <summary>停在登录页（mmui::LoginWindow）：树是活的，但发消息会点到登录界面。</summary>
    public static bool IsLoginWindow(Window win)
        => Cls(win).Contains("LoginWindow", StringComparison.OrdinalIgnoreCase);

    /// <summary>真·聊天主窗口：4.x 是 mmui::MainWindow，3.x 是 WeChatMainWndForPC。</summary>
    public static bool IsChatWindow(Window win)
    {
        var cls = Cls(win);
        return cls.Contains("mmui::MainWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase);
    }

    public static void ClickCenter(AutomationElement el)
    {
        var b = Rect(el);
        if (!b.IsEmpty) Mouse.Click(new System.Drawing.Point(b.Left + b.Width / 2, b.Top + b.Height / 2));
        else Safe(() => { el.Click(); return true; }, false);
    }

    /// <summary>窗口内相对坐标（物理像素；进程已声明 DPI 感知）。px &gt; 0 时按像素，否则按比例。</summary>
    public static System.Drawing.Point At(Window win, int px, int py, double fx, double fy)
    {
        var r = Rect(win);
        double x = px > 0 ? r.Left + px : r.Left + r.Width * fx;
        double y = py > 0 ? r.Top + py : r.Top + r.Height * fy;
        return new System.Drawing.Point((int)x, (int)y);
    }
}

sealed class WinInfo
{
    public Process Proc { get; }
    public IntPtr Handle { get; }
    public string Class { get; }
    public string Title { get; }

    public WinInfo(Process proc, IntPtr handle, string cls, string title)
    {
        Proc = proc; Handle = handle; Class = cls; Title = title;
    }
}

// ============================================================================
// 2.5 视觉层：窗口截图 + Windows 内置 OCR
//   控件树没物化时（4.x 常见），这是唯一能「看懂界面」的办法：
//   靠 OCR 认会话名 / 搜索结果 / 聊天标题，从而点到正确的人，而不是盲回车。
//   零外部依赖，用的是系统自带的 Windows.Media.Ocr（需 TFM >= 10.0.19041）。
