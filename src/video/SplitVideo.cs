#!/usr/bin/env dotnet
#:package System.CommandLine@2.*
#:package Spectre.Console@*

// ============================================================================
// SplitVideo.cs — 把大视频按体积上限无损切割为多个片段
//
// 原理: ffprobe 读时长与文件大小 → 按 目标体积/总大小 换算单段时长
//       → ffmpeg -c copy -f segment 切分（不重新编码，画质零损失）
//       → 逐段复核，超限片段用更短段长重切；关键帧粒度不够时重编码兜底
//       源文件全程只读，不会被修改或删除
//
// 用法:
//   dotnet run src/video/SplitVideo.cs -- -i <源目录> [-s 1.5] [-o <输出目录>]
//
// 示例:
//   dotnet run src/video/SplitVideo.cs -- -i "D:\videos"              # 切到 1.5GB 以下
//   dotnet run src/video/SplitVideo.cs -- -i "D:\videos" --dry-run    # 只看切割计划
//   dotnet run src/video/SplitVideo.cs -- -i "D:\videos" -s 0.7 --workers 2
//   dotnet run src/video/SplitVideo.cs -- -i "D:\videos" --only IPX   # 只处理名字含 IPX 的
//
// 输出结构: <输出目录>/<文件名>/<文件名>_part001.mp4
// ============================================================================

using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Spectre.Console;

const double Gib = 1024d * 1024 * 1024;
var consoleLock = new object();

HashSet<string> VideoExts =
[
    ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".flv", ".ts",
    ".m4v", ".mpg", ".mpeg", ".webm", ".mts", ".m2ts",
];

var inputOption = new Option<string>("--input", "-i")
{
    Description = "源目录（默认取环境变量 SPLIT_INPUT，否则当前目录）",
    DefaultValueFactory = _ => Environment.GetEnvironmentVariable("SPLIT_INPUT") ?? "."
};
var outOption = new Option<string?>("--out", "-o")
{
    Description = "输出根目录（默认 <源目录>/split）"
};
var sizeOption = new Option<double>("--size", "-s")
{
    Description = "单个视频文件体积上限，单位 GB",
    DefaultValueFactory = _ => 1.5
};
var safetyOption = new Option<double>("--safety")
{
    Description = "体积安全系数 0~1，越小越保守（抵消关键帧对齐造成的偏差）",
    DefaultValueFactory = _ => 0.93
};
var workersOption = new Option<int>("--workers")
{
    Description = "并行处理的文件数",
    DefaultValueFactory = _ => 1
};
var onlyOption = new Option<string?>("--only")
{
    Description = "只处理文件名包含该关键词的文件"
};
var dryRunOption = new Option<bool>("--dry-run")
{
    Description = "只打印切割计划，不动文件"
};
var forceOption = new Option<bool>("--force")
{
    Description = "已有输出也强制重切（默认跳过已切好的）"
};
var noReencodeOption = new Option<bool>("--no-reencode")
{
    Description = "关键帧间隔过大导致无法再切时，只报警不做重编码兜底"
};
var ffmpegOption = new Option<string?>("--ffmpeg")
{
    Description = "ffmpeg 可执行文件路径（默认从 PATH 查找）"
};

var root = new RootCommand("把大视频按体积上限无损切割为多个片段（ffmpeg 流复制，不重新编码）")
{
    inputOption, outOption, sizeOption, safetyOption, workersOption,
    onlyOption, dryRunOption, forceOption, noReencodeOption, ffmpegOption,
};

root.SetAction(async (ParseResult pr, CancellationToken ct) =>
{
    string input = pr.GetValue(inputOption)!;
    string? outDir = pr.GetValue(outOption);
    double sizeGb = pr.GetValue(sizeOption);
    double safety = pr.GetValue(safetyOption);
    int workers = pr.GetValue(workersOption);
    string? only = pr.GetValue(onlyOption);
    bool dryRun = pr.GetValue(dryRunOption);
    bool force = pr.GetValue(forceOption);
    bool reencode = !pr.GetValue(noReencodeOption);
    string? ffmpegArg = pr.GetValue(ffmpegOption);

    if (sizeGb <= 0) return Fail("--size 必须大于 0");
    if (safety <= 0 || safety > 1) return Fail("--safety 应在 (0,1] 之间");
    if (workers < 1) return Fail("--workers 至少为 1");

    var srcDir = Path.GetFullPath(input);
    if (!Directory.Exists(srcDir)) return Fail($"源目录不存在: {srcDir}");

    string ffmpeg, ffprobe;
    try
    {
        ffmpeg = string.IsNullOrWhiteSpace(ffmpegArg) ? FindTool("ffmpeg") : ffmpegArg;
        ffprobe = string.IsNullOrWhiteSpace(ffmpegArg)
            ? FindTool("ffprobe")
            : Path.Combine(Path.GetDirectoryName(ffmpegArg) ?? ".", ExeName("ffprobe"));
    }
    catch (FileNotFoundException ex)
    {
        return Fail(ex.Message);
    }

    var outRoot = Path.GetFullPath(outDir ?? Path.Combine(srcDir, "split"));
    long targetBytes = (long)(sizeGb * Gib);

    var files = Directory.EnumerateFiles(srcDir)
        .Where(f => VideoExts.Contains(Path.GetExtension(f)))
        .Where(f => string.IsNullOrEmpty(only)
                    || Path.GetFileName(f).Contains(only, StringComparison.OrdinalIgnoreCase))
        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (files.Count == 0)
    {
        AnsiConsole.MarkupLine($"[yellow]目录内没有视频文件:[/] {Markup.Escape(srcDir)}");
        return 0;
    }

    AnsiConsole.MarkupLine($"[grey]源目录[/] {Markup.Escape(srcDir)}");
    AnsiConsole.MarkupLine($"[grey]输出  [/] {Markup.Escape(outRoot)}");
    AnsiConsole.MarkupLine($"[grey]上限  [/] {sizeGb} GB ({targetBytes:N0} 字节)，安全系数 {safety}");
    AnsiConsole.WriteLine();

    // ---------------- 规划 ----------------
    var plan = new List<PlanItem>();
    long totalOut = 0;

    foreach (var f in files)
    {
        VideoInfo info;
        try
        {
            info = Probe(ffprobe, f);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[yellow]跳过[/] {Markup.Escape(Path.GetFileName(f))}: {Markup.Escape(ex.Message)}");
            continue;
        }

        if (info.Size <= targetBytes)
        {
            AnsiConsole.MarkupLine($"[grey]无需切割[/] {Markup.Escape(Path.GetFileName(f))}  ({Human(info.Size)})");
            continue;
        }

        double segTime = info.Duration > 0
            ? Math.Max(1, info.Duration * (targetBytes * safety) / info.Size)
            : 0;
        int segments = segTime > 0 ? (int)Math.Ceiling(info.Duration / segTime) : 0;
        plan.Add(new PlanItem(f, info, segTime, segments));
        totalOut += info.Size;
    }

    if (plan.Count == 0)
    {
        AnsiConsole.MarkupLine("[green]没有需要切割的文件。[/]");
        return 0;
    }

    var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey)
        .AddColumn("文件").AddColumn(new TableColumn("大小").RightAligned())
        .AddColumn(new TableColumn("时长").RightAligned())
        .AddColumn(new TableColumn("段数").RightAligned())
        .AddColumn(new TableColumn("每段约").RightAligned());

    foreach (var p in plan)
    {
        table.AddRow(
            Markup.Escape(Path.GetFileName(p.Src)),
            Human(p.Info.Size),
            FmtTime(p.Info.Duration),
            p.Segments.ToString(),
            FmtTime(p.SegTime));
    }
    AnsiConsole.Write(table);

    long free = new DriveInfo(Path.GetPathRoot(outRoot) is { Length: > 0 } r ? r : srcDir).AvailableFreeSpace;
    AnsiConsole.MarkupLine($"\n预计输出约 [cyan]{Human(totalOut)}[/]，目标盘可用 [cyan]{Human(free)}[/]");
    if (totalOut > free * 0.95)
    {
        return Fail("目标盘空间不足，请用 -o 指定其它磁盘");
    }

    if (dryRun)
    {
        AnsiConsole.MarkupLine("[grey](dry-run) 未做任何修改。[/]");
        return 0;
    }

    // ---------------- 执行 ----------------
    Directory.CreateDirectory(outRoot);
    var logPath = Path.Combine(outRoot, "split_log.csv");
    bool newLog = !File.Exists(logPath);
    var sw = Stopwatch.StartNew();
    var results = new List<Result>();
    using var gate = new SemaphoreSlim(workers);

    var tasks = plan.Select(async item =>
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () => ProcessOne(item, outRoot, targetBytes, safety, force, reencode, ffmpeg, ffprobe),
                ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    });

    results.AddRange(await Task.WhenAll(tasks).ConfigureAwait(false));
    WriteLog(logPath, newLog, results, targetBytes);

    // ---------------- 汇总 ----------------
    var allParts = results.SelectMany(x => x.Parts).ToList();
    var oversized = allParts.Where(p => new FileInfo(p).Length > targetBytes).ToList();

    AnsiConsole.WriteLine();
    AnsiConsole.Write(new Rule("[grey]汇总[/]").RuleStyle("grey"));
    AnsiConsole.MarkupLine($"处理 [cyan]{results.Count}[/] 个文件，生成 [cyan]{allParts.Count}[/] 个片段，" +
                           $"总耗时 {FmtTime(sw.Elapsed.TotalSeconds)}");
    AnsiConsole.MarkupLine($"[grey]输出[/] {Markup.Escape(outRoot)}");
    AnsiConsole.MarkupLine($"[grey]日志[/] {Markup.Escape(logPath)}");

    if (oversized.Count > 0)
    {
        AnsiConsole.MarkupLine($"[yellow]注意: 仍有 {oversized.Count} 个片段超过上限[/]");
        foreach (var p in oversized.Take(10))
        {
            AnsiConsole.MarkupLine($"  {Markup.Escape(Path.GetFileName(p))}  {Human(new FileInfo(p).Length)}");
        }
        return 1;
    }

    AnsiConsole.MarkupLine("[green]全部片段均小于上限 √[/]");
    return 0;

    // ---------------- 参数错误 ----------------
    static int Fail(string message)
    {
        Console.Error.WriteLine($"[错误] {message}");
        return 2;
    }
});

var parseResult = root.Parse(args);
if (parseResult.Errors.Count > 0)
{
    foreach (var err in parseResult.Errors)
    {
        Console.Error.WriteLine(err.Message);
    }
    root.Parse("--help").Invoke();
    return 2;
}

var exitCode = await parseResult.InvokeAsync();

// ============================================================================
//  单个文件处理
// ============================================================================

Result ProcessOne(PlanItem item, string outRoot, long targetBytes,
                  double safety, bool force, bool reencode, string ffmpeg, string ffprobe)
{
    var name = Path.GetFileName(item.Src);
    var stem = Path.GetFileNameWithoutExtension(item.Src);
    var ext = OutExtFor(item.Src);
    var dir = Path.Combine(outRoot, stem);
    Directory.CreateDirectory(dir);

    var existing = Directory.GetFiles(dir, stem + "_part*");
    if (existing.Length > 0 && !force)
    {
        lock (consoleLock)
        {
            AnsiConsole.MarkupLine($"[grey]已存在[/] {Markup.Escape(name)} → 跳过（{existing.Length} 段，加 --force 重切）");
        }
        return new Result(item.Src, "skip", existing.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
    }

    lock (consoleLock)
    {
        AnsiConsole.MarkupLine($"[cyan]>>>[/] {Markup.Escape(name)}");
    }

    var sw = Stopwatch.StartNew();
    int count = RunSegment(ffmpeg, item.Src, dir, stem, item.SegTime, ext);
    lock (consoleLock)
    {
        AnsiConsole.MarkupLine($"    [grey]首轮: {count} 段, 段长 {item.SegTime:F0}s, 耗时 {sw.Elapsed.TotalSeconds:F0}s[/]");
    }

    // 超限片段修正: 缩短段长重切；关键帧粒度不够时重编码兜底
    for (int round = 1; round <= 3; round++)
    {
        var overs = Directory.GetFiles(dir, stem + "_part*")
            .Select(p => new FileInfo(p))
            .Where(fi => fi.Length > targetBytes)
            .ToList();
        if (overs.Count == 0) break;

        lock (consoleLock)
        {
            AnsiConsole.MarkupLine($"    [yellow]第{round}轮修正: {overs.Count} 段超限，重切中...[/]");
        }

        bool changed = false;
        foreach (var fi in overs)
        {
            VideoInfo info;
            try
            {
                info = Probe(ffprobe, fi.FullName);
            }
            catch
            {
                continue;
            }
            if (info.Duration <= 0 || info.Size <= 0) continue;

            var subStem = Path.GetFileNameWithoutExtension(fi.Name) + "_r";
            double newTime = Math.Max(1, info.Duration * (targetBytes * safety) / info.Size);
            var tmpDir = Path.Combine(dir, "_tmp_" + subStem);
            Directory.CreateDirectory(tmpDir);

            RunSegment(ffmpeg, fi.FullName, tmpDir, subStem, newTime, ext);

            var produced = Directory.GetFiles(tmpDir);
            // 只有每段都达标才算切分成功: -c copy 无法在非关键帧下刀
            if (produced.Length > 0 && produced.All(p => new FileInfo(p).Length <= targetBytes))
            {
                foreach (var p in produced)
                {
                    File.Move(p, Path.Combine(dir, Path.GetFileName(p)), true);
                }
                File.Delete(fi.FullName);
                changed = true;
            }
            else if (reencode)
            {
                lock (consoleLock)
                {
                    AnsiConsole.MarkupLine($"    [yellow]关键帧间隔过大无法再切，改为重编码压缩:[/] {Markup.Escape(fi.Name)}");
                }
                changed |= ReencodeToFit(ffmpeg, ffprobe, fi.FullName, targetBytes, safety);
            }
            else if (produced.Length > 0)
            {
                // --no-reencode: 保留切分结果但绝不产生嵌套命名
                // 若首段仍超限说明关键帧粒度不够，直接放弃，交给末尾报警
                if (produced.Length > 1)
                {
                    foreach (var p in produced)
                    {
                        File.Move(p, Path.Combine(dir, Path.GetFileName(p)), true);
                    }
                    File.Delete(fi.FullName);
                    changed = true;
                }
                else
                {
                    lock (consoleLock)
                    {
                        AnsiConsole.MarkupLine($"    [yellow]关键帧间隔过大无法再切（已跳过，可去掉 --no-reencode 用重编码兜底）:[/] {Markup.Escape(fi.Name)}");
                    }
                }
            }

            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
        if (!changed) break;
    }

    var parts = Directory.GetFiles(dir, stem + "_part*")
        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToList();
    long max = parts.Count > 0 ? parts.Max(p => new FileInfo(p).Length) : 0;
    string status = parts.Any(p => new FileInfo(p).Length > targetBytes) ? "warn" : "ok";

    lock (consoleLock)
    {
        var color = status == "ok" ? "green" : "yellow";
        AnsiConsole.MarkupLine($"[{color}]<<<[/] {Markup.Escape(name)} → {parts.Count} 段（最大 {Human(max)}）" +
                               (status == "ok" ? "" : " [yellow]有超限段[/]"));
    }
    return new Result(item.Src, status, parts);
}

int RunSegment(string ffmpeg, string src, string dir, string stem, double segTime, string ext)
{
    var pattern = Path.Combine(dir, stem + "_part%03d" + ext);
    string segFormat = ext == ".mp4" ? "mp4" : "matroska";

    var psi = NewStartInfo(ffmpeg);
    foreach (var a in new[]
             {
                 "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
                 "-i", src,
                 "-map", "0:v?", "-map", "0:a?",
                 "-c", "copy",
                 "-f", "segment",
                 "-segment_time", segTime.ToString("F3", CultureInfo.InvariantCulture),
                 "-segment_format", segFormat,
                 "-reset_timestamps", "1",
                 "-avoid_negative_ts", "make_zero",
                 pattern,
             })
    {
        psi.ArgumentList.Add(a);
    }

    using var p = Process.Start(psi)!;
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0)
    {
        throw new InvalidOperationException($"ffmpeg 切割失败: {Truncate(err, 400)}");
    }
    return Directory.GetFiles(dir, stem + "_part*").Length;
}

// 兜底: 把单个片段重编码压缩到上限内（仅在 -c copy 切不动时触发，会丢一点画质）
bool ReencodeToFit(string ffmpeg, string ffprobe, string path, long targetBytes, double safety)
{
    VideoInfo info;
    try
    {
        info = Probe(ffprobe, path);
    }
    catch
    {
        return false;
    }
    if (info.Duration <= 0) return false;

    double audioKbps = HasAudio(ffprobe, path) ? 128 : 0;
    double budgetKbps = targetBytes * safety * 8 / 1000.0 / info.Duration;
    double vKbps = Math.Max(120, budgetKbps - audioKbps);
    var tmp = path + ".enc.mp4";

    for (int attempt = 1; attempt <= 3; attempt++)
    {
        var psi = NewStartInfo(ffmpeg);
        foreach (var a in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
                     "-i", path,
                     "-map", "0:v:0", "-map", "0:a?",
                     "-c:v", "libx264", "-preset", "veryfast",
                     "-b:v", $"{vKbps:F0}k",
                     "-maxrate", $"{vKbps * 1.15:F0}k",
                     "-bufsize", $"{vKbps * 2:F0}k",
                     "-c:a", "aac", "-b:a", "128k",
                     "-movflags", "+faststart",
                     tmp,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        using (var p = Process.Start(psi)!)
        {
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) return false;
        }

        long size = new FileInfo(tmp).Length;
        if (size <= targetBytes)
        {
            File.Move(tmp, path, true);
            return true;
        }
        vKbps *= (double)targetBytes / size * 0.95;
        File.Delete(tmp);
    }
    return false;
}

// ============================================================================
//  ffprobe / 进程 / 工具查找
// ============================================================================

VideoInfo Probe(string ffprobe, string path)
{
    var psi = NewStartInfo(ffprobe);
    foreach (var a in new[]
             {
                 "-v", "error",
                 "-show_entries", "format=duration,bit_rate,size",
                 "-of", "json",
                 path,
             })
    {
        psi.ArgumentList.Add(a);
    }

    using var p = Process.Start(psi)!;
    string json = p.StandardOutput.ReadToEnd();
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0)
    {
        throw new InvalidOperationException($"ffprobe 失败: {Truncate(err, 200)}");
    }

    double duration = 0;
    long size = new FileInfo(path).Length;
    long bitRate = 0;
    try
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (doc.RootElement.TryGetProperty("format", out var fmt))
        {
            duration = Num(fmt, "duration");
            double s = Num(fmt, "size");
            if (s > 0) size = (long)s;
            bitRate = (long)Num(fmt, "bit_rate");
        }
    }
    catch (JsonException)
    {
        // 解析失败时退回文件系统大小
    }
    return new VideoInfo(duration, size, bitRate);

    static double Num(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var v)) return 0;
        var raw = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
        return double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}

bool HasAudio(string ffprobe, string path)
{
    var psi = NewStartInfo(ffprobe);
    foreach (var a in new[]
             {
                 "-v", "error", "-select_streams", "a",
                 "-show_entries", "stream=index", "-of", "csv=p=0", path,
             })
    {
        psi.ArgumentList.Add(a);
    }
    using var p = Process.Start(psi)!;
    string o = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return !string.IsNullOrWhiteSpace(o);
}

ProcessStartInfo NewStartInfo(string exe) => new(exe)
{
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    UseShellExecute = false,
    CreateNoWindow = true,
    StandardOutputEncoding = Encoding.UTF8,
    StandardErrorEncoding = Encoding.UTF8,
};

// 从 PATH 查找 ffmpeg/ffprobe；Windows 额外兜底 WinGet / 常见安装目录
string FindTool(string name)
{
    var exe = ExeName(name);
    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
             .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        try
        {
            var p = Path.Combine(dir.Trim('"'), exe);
            if (File.Exists(p)) return p;
        }
        catch (ArgumentException)
        {
            // 非法 PATH 项，跳过
        }
    }

    if (OperatingSystem.IsWindows())
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(local, "Microsoft", "WinGet", "Packages"),
            @"C:\ffmpeg\bin",
            @"C:\Program Files\ffmpeg\bin",
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var hit = Directory.EnumerateFiles(root, exe, SearchOption.AllDirectories).FirstOrDefault();
                if (hit != null) return hit;
            }
            catch (UnauthorizedAccessException)
            {
                // 无权限的目录直接跳过
            }
        }
    }

    throw new FileNotFoundException($"找不到 {name}，请安装 ffmpeg 并加入 PATH，或用 --ffmpeg 指定路径");
}

string ExeName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

// ============================================================================
//  杂项
// ============================================================================

void WriteLog(string path, bool newFile, IEnumerable<Result> results, long targetBytes)
{
    var sb = new StringBuilder();
    if (newFile) sb.AppendLine("源文件,片段,大小(字节),大小,状态");
    foreach (var r in results)
    {
        foreach (var p in r.Parts)
        {
            long sz = new FileInfo(p).Length;
            sb.AppendLine(string.Join(',',
                Csv(Path.GetFileName(r.Src)), Csv(Path.GetFileName(p)),
                sz, Human(sz), sz > targetBytes ? "OVER" : "OK"));
        }
    }
    File.AppendAllText(path, sb.ToString(), new UTF8Encoding(true));

    static string Csv(string s) =>
        s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}

string OutExtFor(string src) =>
    Path.GetExtension(src).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" ? ".mp4" : ".mkv";

string Human(double n)
{
    string[] units = ["B", "KB", "MB", "GB", "TB"];
    int i = 0;
    while (Math.Abs(n) >= 1024 && i < units.Length - 1)
    {
        n /= 1024;
        i++;
    }
    return i == 0 ? $"{(long)n}B" : $"{n:0.00}{units[i]}";
}

string FmtTime(double sec)
{
    var t = TimeSpan.FromSeconds(Math.Max(0, sec));
    return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
}

string Truncate(string s, int len) =>
    string.IsNullOrEmpty(s) ? "" : (s.Length <= len ? s.Trim() : s[..len].Trim() + "...");

return exitCode;

// ============================================================================
//  类型
// ============================================================================

internal sealed record VideoInfo(double Duration, long Size, long BitRate);

internal sealed record PlanItem(string Src, VideoInfo Info, double SegTime, int Segments);

internal sealed record Result(string Src, string Status, List<string> Parts);
