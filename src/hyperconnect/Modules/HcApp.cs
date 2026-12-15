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
static partial class HcApp
{
    const int MaxPaths = 200;                 // app 侧 windowsFileTransferPayload.ts 的硬上限
    static readonly JsonSerializerOptions JsonOut = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    const string Flag = "--miclaw-file-transfer";
    static List<FtDevice> FileTransferDevices(AppData? ad)
    {
        var list = new List<FtDevice>();
        if (ad is null || !File.Exists(ad.DeviceHistory)) return list;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ad.DeviceHistory));
            if (!doc.RootElement.TryGetProperty("accounts", out var accounts)) return list;
            foreach (var acc in accounts.EnumerateObject())
                foreach (var d in acc.Value.EnumerateArray())
                {
                    var ft = d.TryGetProperty("capabilities", out var caps)
                             && caps.TryGetProperty("fileTransfer", out var f)
                             && f.ValueKind == JsonValueKind.True;
                    if (!ft) continue;
                    var id = Str(d, "id");
                    if (id.Length == 0) continue;
                    list.Add(new FtDevice(id, Str(d, "name"), Str(d, "marketName")));
                }
        }
        catch { }
        return list;
    }

    static List<string> NormalizePaths(string[] rawPaths, List<(string Path, string Reason)> skipped)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw.Trim().Trim('"')); }
            catch (Exception e) { skipped.Add((raw, "路径非法: " + e.Message)); continue; }

            if (!File.Exists(full) && !Directory.Exists(full)) { skipped.Add((raw, "不存在")); continue; }
            if (!seen.Add(full)) continue;
            paths.Add(full);
        }
        return paths;
    }

    // ------------------------------ 启动实现 -------------------------------
    // 关键：如果当前 shell 来自 Electron 应用（如各类 AI 终端），环境里可能带着
    // ELECTRON_RUN_AS_NODE=1，会让 hyperConnect.exe 以 Node 模式解析参数并报
    // "bad option: --miclaw-file-transfer"。启动前必须摘掉。
    static void SanitizeElectronEnv(ProcessStartInfo psi)
    {
        psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
        psi.Environment.Remove("ELECTRON_NO_ATTACH_CONSOLE");
        psi.Environment.Remove("ELECTRON_ENABLE_LOGGING");
    }

    static void LaunchCli(string exe, List<string> paths, int waitSeconds)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        SanitizeElectronEnv(psi);
        foreach (var p in paths) psi.ArgumentList.Add($"{Flag}={p}");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
        if (!proc.WaitForExit(TimeSpan.FromSeconds(waitSeconds)))
        {
            // 冷启动时该进程就是主程序本体，会长期驻留；第二实例则几秒内自退
            AnsiConsole.MarkupLine($"[grey]  PID {proc.Id} 仍在运行（冷启动属正常，第二实例会自行退出）[/]");
        }
        else if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"hyperConnect.exe 退出码 {proc.ExitCode}");
        }
    }

    static void LaunchUrl(List<string> paths)
    {
        var psi = new ProcessStartInfo(BuildUrl(paths)) { UseShellExecute = true };
        // UseShellExecute 会继承当前进程环境，只能临时清掉再还原
        var old = Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE");
        try
        {
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null);
            Process.Start(psi)?.Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", old);
        }
    }

    static string BuildUrl(List<string> paths)
    {
        var json = JsonSerializer.Serialize(paths);
        return "hyperconnect://transfer?filePaths=" + Uri.EscapeDataString(json);
    }

    // ------------------------------ 小工具 ---------------------------------
    static List<string> WaitLog(string logPath, long offset, TimeSpan timeout, params string[] needles)
    {
        var found = new List<string>();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            found = ReadSince(logPath, offset, needles);
            if (found.Count > 0) break;
            Thread.Sleep(400);
        }
        return found;
    }

    static List<string> ReadSince(string logPath, long offset, params string[] needles)
    {
        var hits = new List<string>();
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > fs.Length) offset = 0;
            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
                if (needles.Any(n => line.Contains(n, StringComparison.OrdinalIgnoreCase)))
                    hits.Add(line);
        }
        catch { /* 日志可能被轮转 */ }
        return hits;
    }

    // 只认安装目录里的 hyperConnect.exe：file-based app 的宿主进程本身也叫 hyperconnect.exe，
    // 按进程名匹配会把自己当成"已在运行的实例"（进而误判 / 误杀）。
    static Process? FindRunningInstance(string exePath)
    {
        foreach (var p in Process.GetProcessesByName("hyperConnect"))
        {
            if (p.Id == Environment.ProcessId) { p.Dispose(); continue; }
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path is not null && string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase)) return p;
            p.Dispose();
        }
        return null;
    }

    // 启动即退时，从 main.log 给出可执行的解释（最常见是电脑管家冲突 / 未同意隐私）
    static string? LaunchFailureReason(AppData? ad)
    {
        var log = ad?.MainLog;
        if (log is null || !File.Exists(log)) return null;
        if (TailContains(log, "Xiaomi PC Manager conflict", 60))
            return "应用判定「小米电脑管家冲突」后自行退出。它用 reg.exe 读 "
                 + @"HKLM\SOFTWARE\MI\HyperConnect\InterconnectConflict /v XiaomiPCManager，"
                 + "读失败（非退出码 1）一律按冲突处理；把 reg.exe 从安全策略黑名单移除即可。";
        if (TailContains(log, "privacy is not agreed", 60))
            return "互联隐私尚未同意，先在应用里完成授权。";
        return null;
    }

    static bool TailContains(string logPath, string needle, int maxLines)
    {
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var all = new Queue<string>();
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                all.Enqueue(line);
                if (all.Count > maxLines) all.Dequeue();
            }
            return all.Any(l => l.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    static List<string> LastLines(string logPath, string needle, int take)
    {
        var hits = new List<string>();
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
                if (line.Contains(needle, StringComparison.OrdinalIgnoreCase)) hits.Add(line);
        }
        catch { }
        return hits.TakeLast(take).ToList();
    }

    public static void PrintDevices(AppData? ad)
    {
        if (ad is null || !File.Exists(ad.DeviceHistory))
        {
            AnsiConsole.MarkupLine("[yellow]! 未找到 device-history.json（应用还没配过设备）[/]");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ad.DeviceHistory));
            if (!doc.RootElement.TryGetProperty("accounts", out var accounts)) return;
            var rows = new List<(string Acc, string Name, string Id, string Type, bool Ft, string Seen)>();
            foreach (var acc in accounts.EnumerateObject())
                foreach (var d in acc.Value.EnumerateArray())
                {
                    var ft = d.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("fileTransfer", out var f) && f.ValueKind == JsonValueKind.True;
                    long seen = d.TryGetProperty("lastSeenAt", out var s) && s.TryGetInt64(out var v) ? v : 0;
                    var when = seen > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(seen).ToLocalTime().ToString("MM-dd HH:mm") : "—";
                    rows.Add((acc.Name, Str(d, "name"), Str(d, "id"), Str(d, "type"), ft, when));
                }
            if (rows.Count == 0) return;

            AnsiConsole.MarkupLine("\n[bold]历史配对设备[/] [grey]（push 用 --device 指定 id 或名称）[/]");
            var t = new Table().Border(TableBorder.Simple).Expand();
            t.AddColumn("账号"); t.AddColumn("名称"); t.AddColumn("ID"); t.AddColumn("类型"); t.AddColumn("可传文件"); t.AddColumn("最近出现");
            foreach (var r in rows)
                t.AddRow(r.Acc, Esc(r.Name), r.Id, r.Type, r.Ft ? "[green]是[/]" : "[grey]否[/]", r.Seen);
            AnsiConsole.Write(t);
        }
        catch { /* 结构变化时静默 */ }
    }

    static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static Process[] RealProcesses(string name)
    {
        var ps = Process.GetProcessesByName(name);
        // file-based app 的宿主进程也叫 hyperconnect.exe，别把自己算成"应用在运行"
        return name.Equals("hyperConnect", StringComparison.OrdinalIgnoreCase)
            ? ps.Where(p => p.Id != Environment.ProcessId).ToArray()
            : ps;
    }

    static string ProcState(string name)
    {
        var ps = RealProcesses(name);
        if (ps.Length == 0) return "[grey]未运行[/]";
        var pids = string.Join(", ", ps.Select(p => p.Id));
        return $"[green]运行中[/] [grey](PID {pids})[/]";
    }

    static void Check(string label, bool ok, string detail, ref int bad, bool fatal = true)
    {
        if (ok) AnsiConsole.MarkupLine($"  [green]✓[/] {label} [grey]{Esc(Trim(detail, 120))}[/]");
        else
        {
            AnsiConsole.MarkupLine($"  [red]✗[/] {label} [grey]{Esc(Trim(detail, 160))}[/]");
            if (fatal) bad++;
        }
    }

    static string Mark(string path, bool isDirectory = false)
    {
        var exists = isDirectory ? Directory.Exists(path) : File.Exists(path);
        return exists ? Esc(path) : $"[red]缺失[/] {Esc(path)}";
    }

    static string Esc(string s) => s.Replace("[", "[[").Replace("]", "]]");

    static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    static string TailLines(string text, int take)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\n", lines.TakeLast(take).Select(l => "    " + l.TrimEnd()));
    }

    static int FailInstall()
    {
        Console.Error.WriteLine("未找到 小米互联（HyperConnect）安装目录。");
        Console.Error.WriteLine("  已探测：%ProgramFiles%\\MI\\HyperConnect、%ProgramFiles(x86)%\\MI\\HyperConnect、%LOCALAPPDATA%\\Programs\\MI\\HyperConnect");
        Console.Error.WriteLine("  可用 --exe \"<hyperConnect.exe 完整路径>\" 或环境变量 HYPERCONNECT_HOME 指定。");
        return 1;
    }
}
