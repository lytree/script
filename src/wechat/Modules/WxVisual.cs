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
sealed class VisLine
{
    public string Text = "";
    public System.Drawing.Rectangle Box;      // 屏幕绝对像素
    public System.Drawing.Point Center { get { return new System.Drawing.Point(Box.Left + Box.Width / 2, Box.Top + Box.Height / 2); } }
    public override string ToString() { return $"{Text} @({Box.Left},{Box.Top} {Box.Width}x{Box.Height})"; }
}

static class Vis
{
    static readonly Windows.Media.Ocr.OcrEngine Engine =
        Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("zh-Hans-CN"));

    public static bool Ready { get { return Engine != null; } }

    public static System.Drawing.Bitmap Capture(IntPtr hwnd, out System.Drawing.Rectangle rect)
    {
        NativeFix.GetWindowRect(hwnd, out var r);
        rect = new System.Drawing.Rectangle(r.Left, r.Top,
            Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top));
        var bmp = new System.Drawing.Bitmap(rect.Width, rect.Height);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new System.Drawing.Size(rect.Width, rect.Height));
        return bmp;
    }

    /// <summary>截图 + OCR，返回按行聚合的文字块（坐标已换算为屏幕绝对像素）。</summary>
    public static List<VisLine> Read(IntPtr hwnd, out System.Drawing.Rectangle rect, out System.Drawing.Bitmap shot)
    {
        // 截图取的是屏幕像素：窗口若被别的窗口压住，截到的就是别人的界面
        if (NativeFix.GetForegroundWindow() != hwnd)
            Console.Error.WriteLine("[wechat] 警告：微信不是前台窗口，截图内容可能不是微信界面");

        shot = Capture(hwnd, out rect);
        if (Engine == null) return new List<VisLine>();
        var r = rect;
        var s = shot;
        try { return Task.Run(() => OcrCore(s, r)).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine("[wechat] OCR 失败：" + ex.Message); return new List<VisLine>(); }
    }

    static async Task<List<VisLine>> OcrCore(System.Drawing.Bitmap shot, System.Drawing.Rectangle rect)
    {
        var list = new List<VisLine>();
        byte[] bytes;
        using (var ms = new System.IO.MemoryStream())
        {
            shot.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            bytes = ms.ToArray();
        }

        var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var writer = new Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0));
        writer.WriteBytes(bytes);
        await writer.StoreAsync().AsTask().ConfigureAwait(false);
        await writer.FlushAsync().AsTask().ConfigureAwait(false);

        ras.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
        using var sb = await decoder.GetSoftwareBitmapAsync().AsTask().ConfigureAwait(false);
        var res = await Engine.RecognizeAsync(sb).AsTask().ConfigureAwait(false);

        foreach (var line in res.Lines)
        {
            double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
            foreach (var w in line.Words)
            {
                var br = w.BoundingRect;
                if (br.Width <= 0) continue;
                l = Math.Min(l, br.X); t = Math.Min(t, br.Y);
                r = Math.Max(r, br.X + br.Width); b = Math.Max(b, br.Y + br.Height);
            }
            if (l == double.MaxValue) continue;
            list.Add(new VisLine
            {
                Text = line.Text,
                Box = new System.Drawing.Rectangle(rect.Left + (int)l, rect.Top + (int)t,
                                                   (int)(r - l), (int)(b - t))
            });
        }
        return list;
    }

    public static string Norm(string s) { return (s ?? "").Replace(" ", "").Replace("\u3000", "").Trim(); }
}

// ============================================================================
// 3. 发送流程
