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
sealed class Args
{
    readonly Dictionary<string, string> _opts = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Positional { get; } = new List<string>();

    public static Args Parse(IEnumerable<string> raw)
    {
        var a = new Args();
        var list = raw.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                var key = t.Substring(2);
                int eq = key.IndexOf('=');
                if (eq >= 0) { a._opts[key.Substring(0, eq)] = key.Substring(eq + 1); continue; }
                if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal))
                    a._opts[key] = list[++i];
                else
                    a._opts[key] = "true";
            }
            else a.Positional.Add(t);
        }
        return a;
    }

    public bool Has(string key) => _opts.ContainsKey(key);

    public string Str(string key, string fallback = "")
        => _opts.TryGetValue(key, out var v) ? v : fallback;

    public bool Flag(string key) => Has(key) && Str(key) != "false";

    public int Int(string key, int fallback)
        => _opts.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;

    public IntPtr Handle()
    {
        var raw = Str("handle").Trim();
        if (raw.Length == 0) return IntPtr.Zero;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(raw.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out var hx)
                ? new IntPtr(hx) : IntPtr.Zero;
        return long.TryParse(raw, out var h) ? new IntPtr(h) : IntPtr.Zero;
    }
}

// ============================================================================
// 2. 微信定位
// ============================================================================
