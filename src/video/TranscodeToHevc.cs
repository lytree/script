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
    Description = "视频目录或文件路径（目录时处理一级文件）",
    DefaultValueFactory = (res) => "."
};

var cqOption = new Option<int>("--cq")
{
    Description = "NVENC 恒定质量参数，越小质量越高（视觉无损建议 18-20）",
    DefaultValueFactory = (res) => 18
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

var deleteOption = new Option<bool>("--delete-source")
{
    Description = "校验通过后永久删除原文件（输出沿用原文件名）"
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

var rootCommand = new RootCommand("批量转码为 HEVC（视觉无损），可选转完一个删除一个")
{
    pathOption, cqOption, encoderOption, presetOption, deleteOption, ffmpegOption, ffprobeOption
};

rootCommand.SetAction(async (ParseResult parseResult) =>
{
    var path = parseResult.GetValue(pathOption)!;
    var cq = parseResult.GetValue(cqOption);
    var encoder = parseResult.GetValue(encoderOption)!;
    var preset = parseResult.GetValue(presetOption)!;
    var deleteSource = parseResult.GetValue(deleteOption);
    var ffmpeg = parseResult.GetValue(ffmpegOption)!;
    var ffprobe = parseResult.GetValue(ffprobeOption)!;

    var files = CollectVideoFiles(path);
    if (files.Count == 0)
    {
        AnsiConsole.MarkupLine($"[bold red]未找到视频文件：{Markup.Escape(path)}[/]");
        return;
    }

    // 大文件优先：每转完一个删除一个，尽早释放空间
    files = files.OrderByDescending(f => new FileInfo(f).Length).ToList();

    var results = new List<ConvertResult>();
    foreach (var file in files)
    {
        var source = await VideoToolkit.ProbeAsync(ffprobe, file);
        if (source.Height <= 0 || source.Duration <= 0)
        {
            AnsiConsole.MarkupLine($"[grey]跳过（无法解析）：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        if (string.Equals(source.Codec, "hevc", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"[grey]跳过（已是 HEVC）：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        var dir = Path.GetDirectoryName(file)!;
        var baseName = Path.GetFileNameWithoutExtension(file);
        var temp = Path.Combine(dir, $".tmp-{baseName}.mp4");
        var finalName = deleteSource ? file : Path.Combine(dir, $"{baseName}-hevc.mp4");

        if (File.Exists(temp))
            File.Delete(temp);

        AnsiConsole.MarkupLine($"[cyan]{Markup.Escape(Path.GetFileName(file))}[/] [grey]{source.Width}x{source.Height} {VideoToolkit.FormatSize(new FileInfo(file).Length)} → HEVC CQ{cq}[/]");

        var stopwatch = Stopwatch.StartNew();
        var ok = await EncodeAsync(ffmpeg, file, temp, encoder, preset, cq, source.Duration);
        stopwatch.Stop();

        if (!ok)
        {
            VideoToolkit.SafeDelete(temp);
            results.Add(new ConvertResult(Path.GetFileName(file), source.SizeBytes, 0, TimeSpan.Zero, "编码失败"));
            AnsiConsole.MarkupLine($"[bold red]编码失败，保留原文件：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        var output = await VideoToolkit.ProbeAsync(ffprobe, temp);
        var verified = Verify(source, output);
        if (!verified)
        {
            VideoToolkit.SafeDelete(temp);
            results.Add(new ConvertResult(Path.GetFileName(file), source.SizeBytes, 0, stopwatch.Elapsed, "校验失败"));
            AnsiConsole.MarkupLine($"[bold red]校验失败（时长/帧数/分辨率不一致），保留原文件：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        if (deleteSource)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex)
            {
                VideoToolkit.SafeDelete(temp);
                results.Add(new ConvertResult(Path.GetFileName(file), source.SizeBytes, 0, stopwatch.Elapsed, $"删除原文件失败：{ex.Message}"));
                AnsiConsole.MarkupLine($"[bold red]删除原文件失败，保留原文件：{Markup.Escape(ex.Message)}[/]");
                continue;
            }
        }

        File.Move(temp, finalName, overwrite: true);

        var sizeAfter = new FileInfo(finalName).Length;
        results.Add(new ConvertResult(Path.GetFileName(finalName), source.SizeBytes, sizeAfter, stopwatch.Elapsed, "完成"));
        AnsiConsole.MarkupLine($"[green]完成[/] {Markup.Escape(Path.GetFileName(finalName))} [grey]{VideoToolkit.FormatSize(source.SizeBytes)} → {VideoToolkit.FormatSize(sizeAfter)}，耗时 {stopwatch.Elapsed:hh\\:mm\\:ss}[/]");
    }

    PrintSummary(results);
});

await rootCommand.Parse(args).InvokeAsync();

static List<string> CollectVideoFiles(string path)
{
    // 清理上次中断留下的临时文件；单文件模式不扫描目录。
    if (Directory.Exists(path))
    {
        foreach (var stale in Directory.GetFiles(path, ".tmp-*.mp4", SearchOption.TopDirectoryOnly))
            VideoToolkit.SafeDelete(stale);
    }

    return VideoToolkit.CollectFiles(path);
}

static bool Verify(VideoProbeInfo source, VideoProbeInfo output)
{
    if (output.Width != source.Width || output.Height != source.Height) return false;
    if (Math.Abs(output.Duration - source.Duration) > 2) return false;
    if (source.Frames > 0 && output.Frames > 0 && Math.Abs(output.Frames - source.Frames) > 2) return false;
    return output.SizeBytes > 0;
}

static async Task<bool> EncodeAsync(string ffmpeg, string input, string output, string encoder, string preset, int cq, double duration)
{
    var ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, preset, cq, duration, useHwAccel: true);
    if (!ok)
    {
        AnsiConsole.MarkupLine("[yellow]硬件解码失败，回退到 CPU 解码重试[/]");
        VideoToolkit.SafeDelete(output);
        ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, preset, cq, duration, useHwAccel: false);
    }
    return ok;
}

static async Task<bool> RunFfmpegAsync(string ffmpeg, string input, string output, string encoder, string preset, int cq, double duration, bool useHwAccel)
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
    Add("-i"); Add(input);
    Add("-map"); Add("0:v:0");
    Add("-map"); Add("0:a?");
    Add("-c:v"); Add(encoder);

    if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
    {
        Add("-preset"); Add(preset);
        Add("-tune"); Add("hq");
        Add("-rc"); Add("vbr");
        Add("-cq"); Add(cq.ToString(CultureInfo.InvariantCulture));
        Add("-b:v"); Add("0");
    }
    else
    {
        Add("-preset"); Add(preset);
        Add("-crf"); Add(cq.ToString(CultureInfo.InvariantCulture));
    }

    Add("-pix_fmt"); Add("yuv420p");
    Add("-tag:v"); Add("hvc1");
    Add("-c:a"); Add("copy");
    Add("-movflags"); Add("+faststart");
    Add(output);

    return await VideoToolkit.RunFfmpegWithProgressAsync(
        psi,
        $"[green]{Markup.Escape(Path.GetFileName(output))}[/]",
        duration);
}

static void PrintSummary(List<ConvertResult> results)
{
    if (results.Count == 0) return;

    var table = new Table()
        .Border(TableBorder.Rounded)
        .Title("[bold]HEVC 转码结果[/]")
        .AddColumn("文件")
        .AddColumn(new TableColumn("原始大小").RightAligned())
        .AddColumn(new TableColumn("新大小").RightAligned())
        .AddColumn(new TableColumn("耗时").RightAligned())
        .AddColumn("状态");

    foreach (var r in results)
    {
        var sizeAfter = r.SizeAfter > 0 ? VideoToolkit.FormatSize(r.SizeAfter) : "-";
        var status = r.Status == "完成" ? "[green]完成[/]" : $"[red]{Markup.Escape(r.Status)}[/]";
        table.AddRow(Markup.Escape(r.FileName), VideoToolkit.FormatSize(r.SizeBefore), sizeAfter, r.Elapsed.ToString("hh\\:mm\\:ss"), status);
    }

    AnsiConsole.Write(table);
}

sealed record ConvertResult(string FileName, long SizeBefore, long SizeAfter, TimeSpan Elapsed, string Status);
