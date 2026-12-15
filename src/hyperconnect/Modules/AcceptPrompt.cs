// ============================================================================
// AcceptPrompt.cs — 在「接收确认卡片」上代按「接收」（UI Automation，无注入）
//
// 依据（见 ARCHITECTURE.md §14）：
//   * TRANSFER_ARRIVED 到达后，主进程会弹一个 Electron 小窗
//     （BrowserWindow: 无边框 / 透明 / alwaysOnTop / skipTaskbar / focusable:false，
//      loadFile(dist/index.html?window=adaptiveNotification)），卡片上是「接收 / 拒绝」两个按钮；
//   * 点「接收」→ 渲染进程发 IPC(CLOSE, "action:accept") → MidropNotificationController.accept()
//     → interconnectService.respondToTransfer({ operationId, accept: true })；
//   * 打包版禁用了 CDP，所以没有进程外 JS 入口；这里退一步用 Windows UI Automation
//     找到那个按钮并 Invoke（等价于人用鼠标点一下）。
// ============================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

static class AcceptPrompt
{
    // 卡片按钮文案：zh 为「接收 / 拒绝」，en 为 Receive/Accept。热点确认卡片是「加入」。
    public static readonly string[] AcceptLabels = { "接收", "接受", "接收文件", "Receive", "Accept" };
    public static readonly string[] JoinLabels = { "加入", "Join", "Connect" };

    /// <summary>找 hyperConnect 主进程的确认卡片窗口，点掉指定文案的按钮。</summary>
    public static bool TryClick(int processId, string[] labels, TimeSpan timeout, out string detail)
    {
        var deadline = DateTime.UtcNow + timeout;
        var lastProblem = "未发现确认卡片窗口";

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var card = FindCard(processId);
                if (card is not null)
                {
                    var button = FindButton(card, labels);
                    if (button is not null && Activate(button, out var how))
                    {
                        detail = how;
                        return true;
                    }
                    lastProblem = button is null
                        ? "卡片已出现，但 UI Automation 还没枚举到按钮（Chromium 无障碍树激活慢）"
                        : "找到按钮但 Invoke 失败";
                }
            }
            catch (ElementNotAvailableException) { lastProblem = "卡片窗口在枚举过程中关闭"; }
            catch (Exception e) { lastProblem = e.Message; }

            Thread.Sleep(250);
        }

        detail = lastProblem;
        return false;
    }

    static AutomationElement? FindCard(int processId)
    {
        var byPid = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, byPid);
        AutomationElement? best = null;
        double bestArea = double.MaxValue;

        foreach (AutomationElement w in windows)
        {
            System.Windows.Rect r;
            try { r = w.Current.BoundingRectangle; } catch { continue; }
            if (r.IsEmpty || r.Width < 120 || r.Width > 700 || r.Height < 60 || r.Height > 460) continue;

            // 卡片是窄条；同等条件下优先 Chrome_WidgetWin_1
            var isChromium = string.Equals(w.Current.ClassName, "Chrome_WidgetWin_1", StringComparison.Ordinal);
            var area = r.Width * r.Height;
            if (isChromium) area /= 2;               // 加权优先
            if (area < bestArea) { bestArea = area; best = w; }
        }
        return best;
    }

    static AutomationElement? FindButton(AutomationElement root, string[] labels)
    {
        var wanted = new HashSet<string>(labels, StringComparer.OrdinalIgnoreCase);
        var buttons = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

        foreach (AutomationElement b in buttons)
        {
            string name;
            try { name = (b.Current.Name ?? "").Trim(); } catch { continue; }
            if (wanted.Contains(name)) return b;
        }
        return null;
    }

    static bool Activate(AutomationElement button, out string how)
    {
        // 1) InvokePattern：最干净
        if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var p1) && p1 is InvokePattern invoke)
        {
            try { invoke.Invoke(); how = "UI Automation Invoke"; return true; }
            catch { /* 继续尝试其它方式 */ }
        }

        // 3) 兜底：把鼠标移到按钮矩形中心点一下（机器人点击，等价人手）
        try
        {
            var r = button.Current.BoundingRectangle;
            if (!r.IsEmpty && ClickAt((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2)))
            {
                how = "模拟鼠标点击按钮中心";
                return true;
            }
        }
        catch { }

        how = "未能激活按钮";
        return false;
    }

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;

    static bool ClickAt(int x, int y)
    {
        if (!SetCursorPos(x, y)) return false;
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        return true;
    }

    /// <summary>在后台线程执行 UIA（避免阻塞事件循环）。</summary>
    public static Task<(bool Ok, string Detail)> ClickAsync(int processId, string[] labels, TimeSpan timeout)
        => Task.Run(() =>
        {
            var ok = TryClick(processId, labels, timeout, out var detail);
            return (ok, detail);
        });
}
