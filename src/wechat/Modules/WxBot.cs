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
sealed class SendOptions
{
    public string To = "";
    public string Text = "";
    public string SendKey = "enter";
    public bool ForceCoords;
    public bool Verify = true;
    public int WaitMs = 1200;
    public bool DryRun;
    public int SearchX, SearchY, InputX, InputY;
    public IntPtr Handle;
}

static class WxBot
{
    static void Log(string msg) => Console.Error.WriteLine("[wechat] " + msg);

    public static int Send(SendOptions o)
    {
        if (string.IsNullOrEmpty(o.Text)) { Log("缺少 --text"); return 2; }

        var proc = o.Handle != IntPtr.Zero
            ? Wx.ListWindows().FirstOrDefault(w => w.Handle == o.Handle)?.Proc ?? Wx.FindProcess()
            : Wx.FindProcess();

        if (proc == null) { Log("没找到微信主窗口：请先启动并登录微信（Weixin.exe / WeChat.exe）"); return 3; }

        using var automation = new UIA3Automation();
        FlApp app;
        try { app = FlApp.Attach(proc); }
        catch (Exception ex) { Log("附加进程失败：" + ex.Message); return 3; }

        using (app)
        {
            // 用 EnumWindows 精确定位：收进托盘时 Process.MainWindowHandle 是 0，
            // FlaUI 的 GetMainWindow 也会失败，只有枚举 + 类名筛选才稳。
            var hwnd = o.Handle != IntPtr.Zero ? o.Handle : Wx.FindMainHandle();
            if (hwnd == IntPtr.Zero) { Log("没找到微信窗口：Weixin.exe 是否在运行？"); return 3; }

            var win = Wx.WindowOf(automation, hwnd);
            if (win == null) { Log($"按 hwnd=0x{hwnd:X} 取窗口根失败"); return 3; }
            var cf = automation.ConditionFactory;
            bool treeReady = Wx.TreeReady(win, cf);

            Log($"窗口 0x{hwnd:X} cls=\"{Wx.Cls(win)}\" title=\"{Wx.Name(win)}\" rect={Wx.Rect(win)}");

            // 登录页也有完整控件树，但它不是聊天界面：在这里点搜索框只会点到登录按钮
            if (Wx.IsLoginWindow(win))
            {
                Log("微信停在登录页（mmui::LoginWindow），不是聊天主窗口");
                Log("先跑 `run wechat login`（或手动点「进入微信」）再发消息");
                return 3;
            }
            if (!Wx.IsChatWindow(win))
                Log($"警告：窗口类名不是 mmui::MainWindow，可能在通讯录/设置页，结果未必可靠");
            Log(treeReady
                ? "控件树可用（UIA 模式）"
                : "控件树未物化（坐标兜底模式）—— 想走 UIA 先 `wake` 再完全重启微信");

            bool useUia = treeReady && !o.ForceCoords;
            var searchPt = Wx.At(win, o.SearchX, o.SearchY, 0.19, 0.087);
            var inputPt = Wx.At(win, o.InputX, o.InputY, 0.55, 0.88);

            if (o.DryRun)
            {
                Console.WriteLine($"[dry-run] 模式={(useUia ? "UIA" : "坐标")}");
                Console.WriteLine($"[dry-run] 搜索框点击点=({searchPt.X},{searchPt.Y}) 输入框点击点=({inputPt.X},{inputPt.Y})");
                Console.WriteLine($"[dry-run] 目标={(o.To.Length == 0 ? "<当前会话>" : o.To)}");
                Console.WriteLine($"[dry-run] 正文={o.Text.Replace("\r", "").Replace("\n", "\\n")}");
                Console.WriteLine($"[dry-run] 发送键={(o.SendKey == "ctrl-enter" ? "Ctrl+Enter" : "Enter")}");
                return 0;
            }

            if (!NativeFix.Activate(hwnd))
            {
                Log("无法把微信切到前台（被其他窗口遮挡 / 前台锁），已中止："
                    + "此时截图和坐标点击都会落到别的窗口上，宁可不发");
                return 8;
            }
            Thread.Sleep(250);

            // 剪贴板借用：先存原内容，成功发送后还原
            string savedClip = Wx.Safe<string>(() => Clipboard.GetText(), null);

            // ---- 1. 打开目标会话 ----
            if (o.To.Length > 0)
            {
                bool opened = false;

                if (useUia)
                {
                    var search = FindSearchBox(win, cf);
                    if (search != null)
                    {
                        ClickCenter(search);
                        Thread.Sleep(250);
                        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
                        Thread.Sleep(60);
                        Paste(o.To);
                        Thread.Sleep(o.WaitMs);

                        var item = FindSessionItem(win, cf, o.To);
                        if (item != null)
                        {
                            ClickCenter(item);
                            opened = true;
                            Log($"UIA：命中会话项 [{Wx.Name(item)} / {Wx.Aid(item)}]");
                            Thread.Sleep(700);
                        }
                        else Log("UIA：搜索结果没匹配到会话项，回车打开第一条");
                    }
                    else Log("UIA：没定位到搜索框，降级坐标");
                }

                if (!opened)
                {
                    // 视觉模式：OCR 认界面后点击，避免「回车跳搜一搜 / 点错人」
                    if (!Vis.Ready)
                    {
                        Log("OCR 不可用，退回纯坐标（无法校验会话）");
                        Mouse.Click(searchPt);
                        Thread.Sleep(400);
                        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
                        Thread.Sleep(60);
                        Paste(o.To);
                        Thread.Sleep(o.WaitMs);
                        Keyboard.Press(VirtualKeyShort.RETURN);
                        Thread.Sleep(900);
                    }
                    else
                    {
                        int rc = OpenChatVisual(hwnd, o);
                        if (rc != 0) return rc;
                    }
                }
            }

            // ---- 2. 聚焦输入框（坐标兜底时这一步必须有，否则正文会粘到搜索框）----
            AutomationElement inputBox = useUia ? FindInputBox(win, cf) : null;
            if (inputBox != null)
            {
                ClickCenter(inputBox);
                Log($"UIA：输入框 [{Wx.Name(inputBox)} / {Wx.Aid(inputBox)}] 已点击聚焦");
            }
            else
            {
                Mouse.Click(inputPt);
                Log("坐标模式：按窗口比例点击输入框");
            }
            Thread.Sleep(300);

            // ---- 3. 粘贴正文 ----
            Paste(o.Text);
            Thread.Sleep(400);

            // ---- 4. 发送前校验：优先 ValuePattern，读不到就用剪贴板回读（坐标模式也能验）----
            if (o.Verify)
            {
                string value = ReadValue(inputBox);
                string howRead = "UIA ValuePattern";
                if (value == null)
                {
                    value = ReadFocusTextViaClipboard();
                    howRead = "剪贴板回读";
                }

                if (value == null) Log("校验跳过：UIA 和剪贴板都读不到输入框内容");
                else if (!value.Contains(Head(o.Text)))
                {
                    Log($"校验失败：输入框开头不是 \"{Head(o.Text)}\"（{howRead} 读到 \"{Clip(value)}\"），已中止，未发送");
                    return 5;
                }
                else Log($"校验通过（{howRead}）：正文已在输入框");
            }

            // ---- 5. 发送：按钮优先，其次按键 ----
            var sendBtn = useUia ? FindSendButton(win, cf) : null;
            string how;
            if (sendBtn != null && TryInvoke(sendBtn)) how = "发送按钮";
            else if (o.SendKey == "ctrl-enter")
            {
                Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.RETURN);
                how = "Ctrl+Enter";
            }
            else
            {
                Keyboard.Press(VirtualKeyShort.RETURN);
                how = "Enter";
            }

            Thread.Sleep(300);

            // 发送后确认输入框已清空；还留着正文说明 Enter 没生效（焦点丢了或不在此会话）
            if (o.Verify)
            {
                var after = ReadValue(inputBox) ?? ReadFocusTextViaClipboard();
                if (after != null && after.Contains(Head(o.Text)))
                {
                    Log("发送失败：输入框里仍留着正文，按键没生效（焦点可能不在输入框）");
                    return 6;
                }
            }

            Console.WriteLine($"OK 已发送 → {(o.To.Length == 0 ? "当前会话" : o.To)}" +
                              $"（{(useUia ? "UIA" : "坐标")}，{o.Text.Length} 字，{how}）");

            // 视觉确认：聊天区里应该出现刚发的正文
            if (o.Verify && Vis.Ready)
            {
                var lines3 = Vis.Read(hwnd, out var rect3, out var shot3);
                shot3?.Dispose();
                string head = Vis.Norm(Head(o.Text));
                bool seen = lines3.Any(l => l.Box.Left > rect3.Left + rect3.Width * 0.36
                                            && Vis.Norm(l.Text).Contains(head));
                Log(seen ? "视觉：聊天区已出现刚发的正文" : "提示：OCR 没在聊天区看到正文（可能被图片/滚动挡住，或实际未发出）");
            }

            if (savedClip != null)
            {
                Thread.Sleep(150);
                if (Wx.Safe(() => { Clipboard.SetText(savedClip); return true; }, false))
                    Log("已还原剪贴板原内容");
            }
            return 0;
        }
    }

    // ---- 视觉模式：OCR 定位会话 ----

    /// <summary>
    /// 视觉模式打开会话：先看左侧会话列表，找不到再搜索，最后用「聊天标题」校验。
    /// 任何一步确认不了就中止（返回 7）——宁可失败，也不把消息发给错的人。
    /// </summary>
    static int OpenChatVisual(IntPtr hwnd, SendOptions o)
    {
        var lines = Vis.Read(hwnd, out var rect, out var shot);
        shot?.Dispose();
        int W = rect.Width, H = rect.Height;
        string target = Vis.Norm(o.To);

        // 1) 这个人就在左侧会话列表里（最近聊过）
        var hit = lines
            .Where(l => Vis.Norm(l.Text) == target
                        && l.Box.Left < rect.Left + W * 0.36
                        && l.Box.Top > rect.Top + H * 0.09)
            .OrderBy(l => l.Box.Top)
            .FirstOrDefault();

        if (hit != null)
        {
            Log($"视觉：会话列表命中「{hit.Text}」→ 点击");
            Mouse.Click(hit.Center);
            Thread.Sleep(800);
            return ConfirmChat(hwnd, target) ? 0 : 7;
        }

        // 2) 搜索：点搜索框 -> 粘名字 -> **点下拉结果行**（4.x 里回车会跳「搜一搜」）
        var searchLine = lines.Where(l => Vis.Norm(l.Text).Contains("搜索")
                                          && l.Box.Top < rect.Top + H * 0.16
                                          && l.Box.Left < rect.Left + W * 0.36)
                              .OrderBy(l => l.Box.Top)
                              .FirstOrDefault();
        var spt = searchLine != null
            ? searchLine.Center
            : new System.Drawing.Point(rect.Left + (int)(W * 0.19), rect.Top + (int)(H * 0.087));

        Log($"视觉：点击搜索框 ({spt.X},{spt.Y})");
        Mouse.Click(spt);
        Thread.Sleep(300);
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        Thread.Sleep(60);
        Paste(o.To);
        Thread.Sleep(o.WaitMs);

        var lines2 = Vis.Read(hwnd, out var rect2, out var shot2);
        shot2?.Dispose();

        // 同一名字在下拉里会出现多行（搜索建议 / 功能 / 聊天记录）。
        // 优先「完全等于」，其次「长度接近纯名字」（OCR 常在行首带一个图标噪声字符，
        // 如「0文件传输助手」），最后才退回最上面那行。
        var cands = lines2
            .Where(l => Vis.Norm(l.Text).Contains(target)
                        && l.Box.Left > rect2.Left + W * 0.04
                        && l.Box.Left < rect2.Left + W * 0.48
                        && l.Box.Top > spt.Y + 10)      // 排除搜索框自身
            .ToList();

        var pick = cands.FirstOrDefault(l => Vis.Norm(l.Text) == target)
                   ?? cands.Where(l => Vis.Norm(l.Text).Length <= target.Length + 2)
                           .OrderBy(l => l.Box.Top)
                           .FirstOrDefault()
                   ?? cands.OrderBy(l => l.Box.Top).FirstOrDefault();

        if (pick == null)
        {
            Log($"视觉：搜索结果里没有「{o.To}」，已中止，未发送");
            return 7;
        }

        Log($"视觉：命中搜索结果「{pick.Text}」→ 点击");
        Mouse.Click(pick.Center);
        Thread.Sleep(900);
        return ConfirmChat(hwnd, target) ? 0 : 7;
    }

    /// <summary>用聊天标题校验当前会话是不是目标（标题 OCR 不到时放行并警告）。</summary>
    static bool ConfirmChat(IntPtr hwnd, string target)
    {
        var lines = Vis.Read(hwnd, out var rect, out var shot);
        shot?.Dispose();
        var title = lines
            .Where(l => l.Box.Left > rect.Left + rect.Width * 0.36
                        && l.Box.Top < rect.Top + rect.Height * 0.10
                        && Vis.Norm(l.Text).Length > 0)
            .OrderBy(l => l.Box.Top)
            .FirstOrDefault();

        if (title == null)
        {
            Log("警告：OCR 读不到聊天标题，无法校验会话，继续发送");
            return true;
        }

        string t = Vis.Norm(title.Text);
        if (t.Contains(target) || target.Contains(t))
        {
            Log($"视觉：聊天标题校验通过「{title.Text}」");
            return true;
        }

        Log($"视觉：聊天标题是「{title.Text}」，不是「{target}」——已中止，未发送");
        return false;
    }

    // ---- 控件定位 ----

    static AutomationElement FindSearchBox(Window win, ConditionFactory cf)
    {
        // 4.x 常见 AutomationId / Name；再兜一个「窗口上半部的 Edit」
        var res = Retry.WhileNull(() =>
                win.FindFirstDescendant(cf.ByAutomationId("search_input"))
                ?? win.FindFirstDescendant(cf.ByAutomationId("search_box"))
                ?? win.FindFirstDescendant(cf.ByName("搜索"))
                ?? win.FindFirstDescendant(cf.ByName("Search")),
            TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200));
        if (res.Result != null) return res.Result;

        var r = Wx.Rect(win);
        return win.FindAllDescendants(cf.ByControlType(ControlType.Edit))
            .FirstOrDefault(e =>
            {
                var b = Wx.Rect(e);
                return !b.IsEmpty && b.Top < r.Top + r.Height * 0.18 && b.Width < r.Width * 0.75;
            });
    }

    static AutomationElement FindSessionItem(Window win, ConditionFactory cf, string contact)
    {
        return Retry.WhileNull(() =>
                    win.FindFirstDescendant(cf.ByAutomationId("session_item_" + contact))
                    ?? win.FindAllDescendants(cf.ByControlType(ControlType.ListItem))
                          .FirstOrDefault(e => Wx.Name(e).Trim() == contact.Trim())
                    ?? win.FindAllDescendants(cf.ByControlType(ControlType.ListItem))
                          .FirstOrDefault(e => Wx.Name(e).Contains(contact, StringComparison.OrdinalIgnoreCase)),
                TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(250)).Result;
    }

    static AutomationElement FindInputBox(Window win, ConditionFactory cf)
    {
        var direct = Retry.WhileNull(() =>
                win.FindFirstDescendant(cf.ByAutomationId("chat_input_field"))
                ?? win.FindFirstDescendant(cf.ByControlType(ControlType.Edit).And(cf.ByName("输入"))),
            TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200)).Result;
        if (direct != null) return direct;

        // 几何兜底：窗口下半部、面积最大的 Edit
        var r = Wx.Rect(win);
        AutomationElement best = null;
        long bestArea = 0;
        foreach (var e in win.FindAllDescendants(cf.ByControlType(ControlType.Edit)))
        {
            var b = Wx.Rect(e);
            if (b.IsEmpty || b.Top < r.Top + r.Height * 0.55) continue;
            long area = (long)b.Width * b.Height;
            if (area > bestArea) { bestArea = area; best = e; }
        }
        return best;
    }

    static AutomationElement FindSendButton(Window win, ConditionFactory cf)
    {
        return Retry.WhileNull(() =>
                win.FindFirstDescendant(cf.ByAutomationId("sendBtn"))
                ?? win.FindFirstDescendant(cf.ByControlType(ControlType.Button).And(cf.ByName("发送(S)")))
                ?? win.FindFirstDescendant(cf.ByControlType(ControlType.Button).And(cf.ByName("发送"))),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200)).Result;
    }

    static void ClickCenter(AutomationElement el) => Wx.ClickCenter(el);

    static bool TryInvoke(AutomationElement el)
    {
        try
        {
            var btn = el.AsButton();
            if (btn != null) { btn.Invoke(); return true; }
        }
        catch { }
        return Wx.Safe(() => { el.Click(); return true; }, false);
    }

    static void Paste(string text)
    {
        if (!Wx.Safe(() => { Clipboard.SetText(text); return true; }, false))
        {
            Log("写剪贴板失败，改用逐字符输入（中文不保证）");
            Keyboard.Type(text);
            return;
        }
        Thread.Sleep(100);
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
    }

    static string ReadValue(AutomationElement el)
    {
        if (el == null) return null;
        try { return el.Patterns.Value.PatternOrDefault?.Value; } catch { return null; }
    }

    const string Probe = "__wx_probe__";

    /// <summary>
    /// 用 Ctrl+A / Ctrl+C 回读当前焦点处的文本。控件树没物化（坐标模式）时这是唯一能
    /// 验证「正文确实进了输入框」的手段：焦点若还停在搜索框，读回的就是搜索词，必然对不上。
    /// </summary>
    static string ReadFocusTextViaClipboard()
    {
        try
        {
            if (!Wx.Safe(() => { Clipboard.SetText(Probe); return true; }, false)) return null;
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Thread.Sleep(80);
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(60);
                string t = Wx.Safe<string>(() => Clipboard.GetText(), null);
                if (t != null && t != Probe && t.Length > 0) return t;
            }
            return null;
        }
        catch { return null; }
    }

    static string Head(string s) => s.Length <= 6 ? s : s.Substring(0, 6);
    static string Clip(string s) => s.Length <= 30 ? s : s.Substring(0, 30) + "…";
}

// ============================================================================
// 4. 命令行
