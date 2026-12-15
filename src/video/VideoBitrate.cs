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
    Description = "视频文件或目录路径（目录时扫描一级文件）",
    DefaultValueFactory = (res) => "."
};

var recursiveOption = new Option<bool>("--recursive")
{
    Description = "递归扫描子目录"
};

var ffprobeOption = new Option<string>("--ffprobe")
{
    Description = "ffprobe 可执行文件路径",
    DefaultValueFactory = (res) => "ffprobe"
};

var rootCommand = new RootCommand("查看视频码率（视频流码率 / 总码率 / 分辨率 / 帧率）")
{
    pathOption,
    recursiveOption,
    ffprobeOption
};

rootCommand.SetAction(async (ParseResult parseResult) =>
{
    var path = parseResult.GetValue(pathOption)!;
    var recursive = parseResult.GetValue(recursiveOption);
    var ffprobe = parseResult.GetValue(ffprobeOption)!;

    var files = VideoToolkit.CollectFiles(path, recursive);
    if (files.Count == 0)
    {
        AnsiConsole.MarkupLine($"[bold red]未找到视频文件：{Markup.Escape(path)}[/]");
        return;
    }

    AnsiConsole.MarkupLine($"[cyan]共 {files.Count} 个视频，正在分析...[/]");

    var rows = new List<VideoProbeInfo>();
    await AnsiConsole.Progress()
        .AutoClear(true)
        .StartAsync(async ctx =>
        {
            var task = ctx.AddTask("[green]分析中[/]", maxValue: files.Count);
            foreach (var file in files)
            {
                task.Description = $"[green]分析[/] {Markup.Escape(Path.GetFileName(file))}";
                var info = await VideoToolkit.ProbeAsync(ffprobe, file, failOnExitCode: true);
                if (info.Error is null)
                {
                    if (info.Bitrate <= 0 && info.Duration > 0)
                        info.Bitrate = (long)(info.FileSize * 8 / info.Duration);
                    if (info.OverallBitrate <= 0)
                        info.OverallBitrate = info.Bitrate;
                }
                rows.Add(info);
                task.Increment(1);
            }
        });

    PrintTable(rows);
});

await rootCommand.Parse(args).InvokeAsync();

static void PrintTable(List<VideoProbeInfo> rows)
{
    var table = new Table()
        .Border(TableBorder.Rounded)
        .Title("[bold]视频码率[/]")
        .AddColumn("文件")
        .AddColumn(new TableColumn("视频码率").RightAligned())
        .AddColumn(new TableColumn("总码率").RightAligned())
        .AddColumn(new TableColumn("大小").RightAligned())
        .AddColumn("分辨率")
        .AddColumn(new TableColumn("帧率").RightAligned())
        .AddColumn("编码");

    foreach (var row in rows.OrderByDescending(r => r.Bitrate))
    {
        var size = $"{row.FileSize / 1024.0 / 1024.0:F0} MB";
        var resolution = row.Width > 0 ? $"{row.Width}x{row.Height}" : "-";
        var fps = row.Fps > 0 ? $"{row.Fps:F0}" : "-";

        if (row.Error is not null)
        {
            table.AddRow(
                Markup.Escape(row.FileName),
                $"[red]{Markup.Escape(row.Error)}[/]",
                "-", "-", "-", "-", "-");
            continue;
        }

        table.AddRow(
            Markup.Escape(row.FileName),
            $"[bold]{VideoToolkit.FormatBitrate(row.Bitrate)}[/]",
            VideoToolkit.FormatBitrate(row.OverallBitrate),
            size,
            resolution,
            fps,
            row.Codec ?? "-");
    }

    AnsiConsole.Write(table);
}

