#!/usr/bin/env dotnet
#:package System.CommandLine@2.*
#:package Spectre.Console@*
#:include Modules/VideoToolkit.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.CommandLine;
using Spectre.Console;

var pathOption = new Option<string>("--path")
{
    Description = "源视频（h264）路径",
    DefaultValueFactory = (res) => "."
};

var startOption = new Option<double>("--start")
{
    Description = "测试片段起始时间（秒）",
    DefaultValueFactory = (res) => 300
};

var durationOption = new Option<double>("--duration")
{
    Description = "测试片段时长（秒）",
    DefaultValueFactory = (res) => 120
};

var percentagesOption = new Option<string>("--percentages")
{
    Description = "按原片码率百分比测试，逗号分隔",
    DefaultValueFactory = (res) => "100,90,80,70,60,50"
};

var encoderOption = new Option<string>("--encoder")
{
    Description = "视频编码器（hevc_nvenc / libx265）",
    DefaultValueFactory = (res) => "hevc_nvenc"
};

var presetOption = new Option<string>("--preset")
{
    Description = "编码预设（NVENC: p1-p7；libx265: ultrafast..placebo）",
    DefaultValueFactory = (res) => "p6"
};

var ffmpegOption = new Option<string>("--ffmpeg")
{
    Description = "ffmpeg 可执行文件路径",
    DefaultValueFactory = (res) => "ffmpeg"
};

var ffprobeOption = new Option<string>("--ffprobe")
{
    Description = "ffprobe 可执行文件路径",
    DefaultValueFactory = (res) => "ffprobe"
};

var keepOption = new Option<bool>("--keep-clips")
{
    Description = "保留测试片段与 VMAF 日志"
};

var rootCommand = new RootCommand("测试 h264→h265 不同码率百分比的 VMAF 画质")
{
    pathOption, startOption, durationOption, percentagesOption,
    encoderOption, presetOption, ffmpegOption, ffprobeOption, keepOption
};

rootCommand.SetAction(async (ParseResult parseResult) =>
{
    var path = parseResult.GetValue(pathOption)!;
    var start = parseResult.GetValue(startOption);
    var duration = parseResult.GetValue(durationOption);
    var percentages = parseResult.GetValue(percentagesOption)!
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => double.Parse(p, CultureInfo.InvariantCulture))
        .ToList();
    var encoder = parseResult.GetValue(encoderOption)!;
    var preset = parseResult.GetValue(presetOption)!;
    var ffmpeg = parseResult.GetValue(ffmpegOption)!;
    var ffprobe = parseResult.GetValue(ffprobeOption)!;
    var keepClips = parseResult.GetValue(keepOption);

    if (!File.Exists(path))
    {
        AnsiConsole.MarkupLine($"[bold red]文件不存在：{Markup.Escape(path)}[/]");
        return;
    }

    var source = await VideoToolkit.ProbeAsync(ffprobe, path);
    if (source.Bitrate <= 0)
    {
        AnsiConsole.MarkupLine("[bold red]无法读取源视频码率[/]");
        return;
    }

    var maxDuration = Math.Max(1, source.Duration - start);
    duration = Math.Min(duration, maxDuration);

    AnsiConsole.MarkupLine($"[cyan]源文件[/] {Markup.Escape(Path.GetFileName(path))}  [grey]{source.Width}x{source.Height} {source.Bitrate / 1_000_000.0:F2} Mbps[/]");
    AnsiConsole.MarkupLine($"[grey]片段 {start:F0}s 起，共 {duration:F0}s；编码器 {encoder} / {preset}，VMAF 对照原片[/]");

    var workDir = Path.Combine(Path.GetTempPath(), "hevc-bench");
    Directory.CreateDirectory(workDir);
    var rows = new List<BenchRow>();

    foreach (var percent in percentages)
    {
        var targetBitrate = (long)(source.Bitrate * percent / 100.0);
        var clip = Path.Combine(workDir, $"p{percent:0}.mp4");
        var log = Path.Combine(workDir, $"p{percent:0}.json");
        if (File.Exists(clip)) File.Delete(clip);
        if (File.Exists(log)) File.Delete(log);

        AnsiConsole.MarkupLine($"[cyan]{percent:0}%[/] 目标 {VideoToolkit.FormatBitrate(targetBitrate)}");

        var encoded = await EncodeAsync(ffmpeg, path, clip, encoder, preset, targetBitrate, start, duration);
        if (!encoded)
        {
            rows.Add(new BenchRow(percent, targetBitrate, 0, 0, 0, "编码失败"));
            continue;
        }

        var actual = await VideoToolkit.ProbeAsync(ffprobe, clip);
        var (vmafMean, vmafMin) = await RunVmafAsync(ffmpeg, path, clip, start, duration, log);
        rows.Add(new BenchRow(percent, targetBitrate, actual.Bitrate, vmafMean, vmafMin, "完成"));
    }

    PrintTable(rows, source.Bitrate);

    if (!keepClips)
    {
        foreach (var file in Directory.GetFiles(workDir))
            File.Delete(file);
    }
    else
    {
        AnsiConsole.MarkupLine($"[grey]片段与日志保留在：{Markup.Escape(workDir)}[/]");
    }
});

await rootCommand.Parse(args).InvokeAsync();

static async Task<bool> EncodeAsync(string ffmpeg, string input, string output, string encoder, string preset, long targetBitrate, double start, double duration)
{
    var ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, preset, targetBitrate, start, duration, useHwAccel: true);
    if (!ok)
    {
        if (File.Exists(output)) File.Delete(output);
        ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, preset, targetBitrate, start, duration, useHwAccel: false);
    }
    return ok;
}

static async Task<bool> RunFfmpegAsync(string ffmpeg, string input, string output, string encoder, string preset, long targetBitrate, double start, double duration, bool useHwAccel)
{
    var psi = VideoToolkit.CreateStartInfo(ffmpeg);

    void Add(string arg) => psi.ArgumentList.Add(arg);

    Add("-hide_banner");
    Add("-loglevel"); Add("error");
    Add("-nostats");
    Add("-progress"); Add("pipe:1");
    Add("-y");
    if (useHwAccel)
    {
        Add("-hwaccel"); Add("cuda");
    }
    Add("-ss"); Add(start.ToString(CultureInfo.InvariantCulture));
    Add("-t"); Add(duration.ToString(CultureInfo.InvariantCulture));
    Add("-i"); Add(input);
    Add("-map"); Add("0:v:0");
    Add("-an");
    Add("-c:v"); Add(encoder);

    if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
    {
        Add("-preset"); Add(preset);
        Add("-tune"); Add("hq");
        Add("-rc"); Add("vbr");
    }
    else
    {
        Add("-preset"); Add(preset);
    }

    Add("-b:v"); Add(targetBitrate.ToString(CultureInfo.InvariantCulture));
    Add("-maxrate"); Add(((long)(targetBitrate * 1.5)).ToString(CultureInfo.InvariantCulture));
    Add("-bufsize"); Add(((long)(targetBitrate * 2)).ToString(CultureInfo.InvariantCulture));
    Add("-pix_fmt"); Add("yuv420p");
    Add("-tag:v"); Add("hvc1");
    Add(output);

    return await VideoToolkit.RunFfmpegWithProgressAsync(
        psi,
        "[grey]编码[/]",
        duration,
        benchmarkStyle: true);
}

static async Task<(double Mean, double Min)> RunVmafAsync(string ffmpeg, string reference, string distorted, double start, double duration, string logPath)
{
    var mean = await RunVmafCoreAsync(ffmpeg, reference, distorted, start, duration, logPath, useModel: false);
    if (mean < 0)
        mean = await RunVmafCoreAsync(ffmpeg, reference, distorted, start, duration, logPath, useModel: true);

    if (mean < 0) return (-1, -1);

    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(logPath));
        if (doc.RootElement.TryGetProperty("pooled_metrics", out var pooled) &&
            pooled.TryGetProperty("vmaf", out var vmaf))
        {
            var min = vmaf.TryGetProperty("min", out var minValue) ? minValue.GetDouble() : 0;
            return (mean, min);
        }
    }
    catch
    {
        // 忽略解析失败
    }

    return (mean, 0);
}

static async Task<double> RunVmafCoreAsync(string ffmpeg, string reference, string distorted, double start, double duration, string logPath, bool useModel)
{
    var psi = VideoToolkit.CreateStartInfo(ffmpeg);
    // lavfi 参数里的 ':' 需要转义，改用相对文件名 + 工作目录规避
    psi.WorkingDirectory = Path.GetDirectoryName(logPath)!;

    var model = useModel ? ":model=version=vmaf_v0.6.1" : "";
    var logFileName = Path.GetFileName(logPath);
    // 统一时基并按帧序号重建时间戳，避免源片时间戳不齐导致 framesync 错帧配对
    var filter =
        "[0:v]settb=1/90000,setpts=N/FRAME_RATE/TB,format=yuv420p[ref];" +
        "[1:v]settb=1/90000,setpts=N/FRAME_RATE/TB,format=yuv420p[dist];" +
        $"[dist][ref]libvmaf=log_fmt=json:log_path={logFileName}:n_threads=8{model}";

    foreach (var arg in new[]
    {
        "-hide_banner", "-loglevel", "error", "-nostats",
        "-ss", start.ToString(CultureInfo.InvariantCulture),
        "-t", duration.ToString(CultureInfo.InvariantCulture),
        "-i", reference,
        "-t", duration.ToString(CultureInfo.InvariantCulture),
        "-i", distorted,
        "-lavfi", filter, "-f", "null", "-"
    })
        psi.ArgumentList.Add(arg);

    using var process = Process.Start(psi);
    if (process is null) return -1;

    await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0 || !File.Exists(logPath)) return -1;

    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(logPath));
        if (doc.RootElement.TryGetProperty("pooled_metrics", out var pooled) &&
            pooled.TryGetProperty("vmaf", out var vmaf) &&
            vmaf.TryGetProperty("mean", out var mean))
            return mean.GetDouble();
    }
    catch
    {
        // 忽略解析失败
    }

    return -1;
}

static void PrintTable(List<BenchRow> rows, long sourceBitrate)
{
    var table = new Table()
        .Border(TableBorder.Rounded)
        .Title($"[bold]HEVC 码率百分比画质测试[/] [grey]（原片 {VideoToolkit.FormatBitrate(sourceBitrate)}）[/]")
        .AddColumn(new TableColumn("百分比").RightAligned())
        .AddColumn(new TableColumn("目标码率").RightAligned())
        .AddColumn(new TableColumn("实际码率").RightAligned())
        .AddColumn(new TableColumn("VMAF 均值").RightAligned())
        .AddColumn(new TableColumn("VMAF 最低").RightAligned())
        .AddColumn("评价");

    foreach (var r in rows.OrderByDescending(r => r.Percent))
    {
        if (r.Status != "完成")
        {
            table.AddRow($"{r.Percent:0}%", VideoToolkit.FormatBitrate(r.TargetBitrate), "-", "-", "-", $"[red]{Markup.Escape(r.Status)}[/]");
            continue;
        }

        var grade = r.VmafMean >= 96 ? "[green]视觉无差异[/]"
            : r.VmafMean >= 93 ? "[green]基本无差异[/]"
            : r.VmafMean >= 90 ? "[yellow]轻微差异[/]"
            : "[red]可察觉差异[/]";

        table.AddRow(
            $"{r.Percent:0}%",
            VideoToolkit.FormatBitrate(r.TargetBitrate),
            VideoToolkit.FormatBitrate(r.ActualBitrate),
            $"{r.VmafMean:F2}",
            $"{r.VmafMin:F2}",
            grade);
    }

    AnsiConsole.Write(table);
}

sealed record BenchRow(double Percent, long TargetBitrate, long ActualBitrate, double VmafMean, double VmafMin, string Status);
