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
// 0. 少量 Win32（DPI / 窗口矩形 / 前台激活 / 读屏标志），其余全部交给 FlaUI
// ============================================================================
static class NativeFix
{
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const byte VK_MENU = 0x12;
    public const uint SPI_SETSCREENREADER = 0x0043;
    public const uint SPIF_UPDATEINIFILE = 0x01;
    public const uint SPIF_SENDCHANGE = 0x02;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);

    public const uint SPI_GETSCREENREADER = 0x0042;
    public const uint WM_SETTINGCHANGE = 0x001A;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint action, uint param, IntPtr pv, uint winIni);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    public static extern bool SystemParametersInfoGet(uint action, uint param, out IntPtr pv, uint winIni);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);

    /// <summary>读系统「屏幕阅读器」标志（0x0043 是写，0x0042 是读）。</summary>
    public static bool IsScreenReaderOn()
        => SystemParametersInfoGet(SPI_GETSCREENREADER, 0, out var v, 0) && v != IntPtr.Zero;

    /// <summary>
    /// 设置屏幕阅读器标志。SystemParametersInfo 在非提权/被安全软件拦截时会失败，
    /// 此时直接写它背后的注册表位置（HKCU\Control Panel\Accessibility\Blind Access），
    /// 再广播 WM_SETTINGCHANGE 让正在运行的程序感知。两条路任一成功即算成功。
    /// </summary>
    public static bool SetScreenReader(bool on)
    {
        bool ok = false;
        int err = 0;
        try
        {
            ok = SystemParametersInfo(SPI_SETSCREENREADER, on ? 1u : 0u, IntPtr.Zero,
                SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            Console.WriteLine($"  SystemParametersInfo(SPI_SETSCREENREADER, {(on ? 1 : 0)}) => {ok}" +
                              (err != 0 ? $" err={err}（{new System.ComponentModel.Win32Exception(err).Message}）" : " err=0"));
        }
        catch (Exception ex) { Console.WriteLine("  SystemParametersInfo 抛异常：" + ex.Message); }

        // 注册表补刀：这个标志的持久化位置
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Control Panel\Accessibility\Blind Access");
            if (key != null)
            {
                key.SetValue("On", on ? "1" : "0", Microsoft.Win32.RegistryValueKind.String);
                Console.WriteLine(@"  已写 HKCU\Control Panel\Accessibility\Blind Access\On = " + (on ? "1" : "0"));
                ok = true;
            }
        }
        catch (Exception ex) { Console.WriteLine("  写注册表失败：" + ex.Message); }

        // 广播设置变更（HWND_BROADCAST = 0xFFFF）
        try
        {
            SendMessageTimeout(new IntPtr(0xFFFF), WM_SETTINGCHANGE, IntPtr.Zero, "Accessibility",
                0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);
        }
        catch { }

        return ok;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    /// <summary>枚举某个进程的全部顶层窗口（含不可见），比 Process.MainWindowHandle 可靠。</summary>
    public static List<IntPtr> TopLevelWindows(int pid)
    {
        var res = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint p);
            if (p == (uint)pid) res.Add(h);
            return true;
        }, IntPtr.Zero);
        return res;
    }

    public static bool Visible(IntPtr hwnd) => IsWindowVisible(hwnd);

    public const int SW_RESTORE = 9;
    public const int SW_SHOW = 5;

    /// <summary>
    /// 把窗口弄到前台。微信最小化/收进托盘时窗口没有 WS_VISIBLE，
    /// 只调 SetForegroundWindow 是无效的，必须先 SW_SHOW / SW_RESTORE。
    /// </summary>
    public static void Restore(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (!Visible(hwnd)) ShowWindow(hwnd, SW_SHOW);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);

    public static string WindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        int n = GetWindowText(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    public static System.Drawing.Size WindowSize(IntPtr hwnd)
    {
        return GetWindowRect(hwnd, out var r)
            ? new System.Drawing.Size(Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top))
            : System.Drawing.Size.Empty;
    }

    public static string ClassOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool GetCursorPos(out System.Drawing.Point p);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    /// <summary>
    /// 先发「绝对移动」再按下抬起。SetCursorPos 只挪光标、不给窗口发 WM_MOUSEMOVE，
    /// 某些 UI 框架（Qt 自绘）在没收到 move 的情况下会丢弃 press，所以必须用 mouse_event(MOVE)。
    /// </summary>
    public static void ClickLegacy(int x, int y)
    {
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        int nx = sw > 1 ? (int)((long)x * 65535 / (sw - 1)) : 0;
        int ny = sh > 1 ? (int)((long)y * 65535 / (sh - 1)) : 0;

        SetCursorPos(x, y);
        mouse_event(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, nx, ny, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(80);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(System.Drawing.Point p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    public const uint GA_ROOT = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;

    /// <summary>
    /// 抢前台。后台进程直接 SetForegroundWindow 会被前台锁挡住。
    /// 依次尝试：Alt 注入 -> BringWindowToTop -> 置顶再取消置顶。
    /// 返回是否真的成了前台窗口——调用方必须据此决定要不要继续（否则截图/点击会落到别的窗口上）。
    /// </summary>
    public static bool Activate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetForegroundWindow() == hwnd) return true;

            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            if (!Visible(hwnd)) ShowWindow(hwnd, SW_SHOW);

            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(180);
            if (GetForegroundWindow() == hwnd) return true;

            // 置顶再取消置顶：绕前台锁最有效的一招
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            SetForegroundWindow(hwnd);
            Thread.Sleep(180);
        }

        return GetForegroundWindow() == hwnd;
    }
}

// ============================================================================
// 1. 参数解析（子命令 + --k v / 位置参数）
