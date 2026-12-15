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
    Description = "视频文件或目录路径（目录时只处理高分辨率视频）",
    DefaultValueFactory = (res) => "."
};

var suffixOption = new Option<string>("--suffix")
{
    Description = "输出文件名后缀",
    DefaultValueFactory = (res) => "-1080p"
};

var encoderOption = new Option<string>("--encoder")
{
    Description = "视频编码器（h264_nvenc / hevc_nvenc / libx264）",
    DefaultValueFactory = (res) => "h264_nvenc"
};

var cqOption = new Option<int>("--cq")
{
    Description = "恒定质量参数，越小质量越高（NVENC CQ / x264 CRF）",
    DefaultValueFactory = (res) => 21
};

var maxrateOption = new Option<string>("--maxrate")
{
    Description = "视频最大码率",
    DefaultValueFactory = (res) => "8M"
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

var overwriteOption = new Option<bool>("--overwrite")
{
    Description = "已存在的输出文件重新编码"
};

var rootCommand = new RootCommand("将 4K（或更高）视频转码为 1080p H.264")
{
    pathOption, suffixOption, encoderOption, cqOption, maxrateOption,
    ffmpegOption, ffprobeOption, overwriteOption
};

rootCommand.SetAction(async (ParseResult parseResult) =>
{
    var path = parseResult.GetValue(pathOption)!;
    var suffix = parseResult.GetValue(suffixOption)!;
    var encoder = parseResult.GetValue(encoderOption)!;
    var cq = parseResult.GetValue(cqOption);
    var maxrate = parseResult.GetValue(maxrateOption)!;
    var ffmpeg = parseResult.GetValue(ffmpegOption)!;
    var ffprobe = parseResult.GetValue(ffprobeOption)!;
    var overwrite = parseResult.GetValue(overwriteOption);

    var files = VideoToolkit.CollectFiles(path);
    if (files.Count == 0)
    {
        AnsiConsole.MarkupLine($"[bold red]未找到视频文件：{Markup.Escape(path)}[/]");
        return;
    }

    var results = new List<ConvertResult>();
    foreach (var file in files)
    {
        var probe = await VideoToolkit.ProbeAsync(ffprobe, file);
        if (probe.Height <= 1080 || probe.Duration <= 0)
        {
            AnsiConsole.MarkupLine($"[grey]跳过（已是 1080p 或无法解析）：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        var output = Path.Combine(
            Path.GetDirectoryName(file)!,
            $"{Path.GetFileNameWithoutExtension(file)}{suffix}.mp4");

        if (File.Exists(output) && !overwrite)
        {
            AnsiConsole.MarkupLine($"[grey]跳过（输出已存在）：{Markup.Escape(Path.GetFileName(output))}[/]");
            continue;
        }

        AnsiConsole.MarkupLine($"[cyan]{Markup.Escape(Path.GetFileName(file))}[/] [grey]{probe.Width}x{probe.Height} → 1920x1080[/]");

        var stopwatch = Stopwatch.StartNew();
        var ok = await ConvertAsync(ffmpeg, file, output, encoder, cq, maxrate, probe.Duration);
        stopwatch.Stop();

        if (!ok)
        {
            AnsiConsole.MarkupLine($"[bold red]转码失败：{Markup.Escape(Path.GetFileName(file))}[/]");
            continue;
        }

        var sizeBefore = new FileInfo(file).Length;
        var sizeAfter = new FileInfo(output).Length;
        results.Add(new ConvertResult(Path.GetFileName(output), sizeBefore, sizeAfter, stopwatch.Elapsed));
        AnsiConsole.MarkupLine($"[green]完成[/] {Markup.Escape(Path.GetFileName(output))} [grey]{VideoToolkit.FormatSize(sizeBefore)} → {VideoToolkit.FormatSize(sizeAfter)}，耗时 {stopwatch.Elapsed:hh\\:mm\\:ss}[/]");
    }

    if (results.Count > 0)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]转码结果[/]")
            .AddColumn("输出文件")
            .AddColumn(new TableColumn("原始大小").RightAligned())
            .AddColumn(new TableColumn("新大小").RightAligned())
            .AddColumn(new TableColumn("耗时").RightAligned());

        foreach (var r in results)
            table.AddRow(Markup.Escape(r.FileName), VideoToolkit.FormatSize(r.SizeBefore), VideoToolkit.FormatSize(r.SizeAfter), r.Elapsed.ToString("hh\\:mm\\:ss"));

        AnsiConsole.Write(table);
    }
});

await rootCommand.Parse(args).InvokeAsync();

static async Task<bool> ConvertAsync(string ffmpeg, string input, string output, string encoder, int cq, string maxrate, double duration)
{
    var ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, cq, maxrate, duration, useHwAccel: true);
    if (!ok)
    {
        AnsiConsole.MarkupLine("[yellow]硬件解码失败，回退到 CPU 解码重试[/]");
        ok = await RunFfmpegAsync(ffmpeg, input, output, encoder, cq, maxrate, duration, useHwAccel: false);
    }
    return ok;
}

static async Task<bool> RunFfmpegAsync(string ffmpeg, string input, string output, string encoder, int cq, string maxrate, double duration, bool useHwAccel)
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
    Add("-vf"); Add("scale=1920:1080:flags=lanczos");
    Add("-c:v"); Add(encoder);

    if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
    {
        Add("-preset"); Add("p6");
        Add("-tune"); Add("hq");
        Add("-rc"); Add("vbr");
        Add("-cq"); Add(cq.ToString(CultureInfo.InvariantCulture));
        Add("-b:v"); Add("0");
    }
    else
    {
        Add("-preset"); Add("slow");
        Add("-crf"); Add(cq.ToString(CultureInfo.InvariantCulture));
    }

    Add("-maxrate"); Add(maxrate);
    Add("-bufsize"); Add("16M");
    Add("-pix_fmt"); Add("yuv420p");
    Add("-c:a"); Add("copy");
    Add("-movflags"); Add("+faststart");
    Add(output);

    return await VideoToolkit.RunFfmpegWithProgressAsync(
        psi,
        $"[green]{Markup.Escape(Path.GetFileName(output))}[/]",
        duration);
}

sealed record ConvertResult(string FileName, long SizeBefore, long SizeAfter, TimeSpan Elapsed);
