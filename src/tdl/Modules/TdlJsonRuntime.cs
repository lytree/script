// ============================================================================
// TdlJsonRuntime.cs — TdJsonClient (JSON 接口) 系列脚本的纯辅助函数
//
// 不依赖 TDLib，可被只读 JSON 的脚本（如 TdlGroupMedia）单独 include。
// 需要 EventLoop / InitTdlib 的脚本请同时 include Modules/TdlJsonEventLoop.cs。
// 引用方在 using 区追加 `using static TdlJsonRuntime;` 即可直接调用。
//
// 注意：本文件只放类与静态方法，不能有 top-level 语句（那是入口文件的特权）。
// ============================================================================

using System.Text.Json;

public static partial class TdlJsonRuntime
{
    // ── 日志 ────────────────────────────────────────────────────────────────

    public static string LogInfo(string msg) { Console.WriteLine($"[INFO ] {msg}"); return msg; }
    public static string LogWarn(string msg) { Console.WriteLine($"[WARN ] {msg}"); return msg; }
    public static string LogErr(string msg) { Console.Error.WriteLine($"[ERROR] {msg}"); return msg; }

    // ── JSON 取值 (TDLib 的 int64 可能以字符串下发) ──────────────────────────

    public static long ReadLong(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number) return el.GetInt64();
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out var n)) return n;
        return 0;
    }

    public static long ReadLong(JsonElement parent, string prop) =>
        parent.TryGetProperty(prop, out var el) ? ReadLong(el) : 0;

    public static int ReadInt(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number) return el.GetInt32();
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var n)) return n;
        return 0;
    }

    public static int ReadInt(JsonElement parent, string prop) =>
        parent.TryGetProperty(prop, out var el) ? ReadInt(el) : 0;

    public static bool ReadBool(JsonElement el) => el.ValueKind == JsonValueKind.True;

    // ── 格式化 ──────────────────────────────────────────────────────────────

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("F1") + " MB";
        return (bytes / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
    }
}
