#!/usr/bin/env dotnet

#:include ../../env.cs
#:include TdlUpdateHandler.cs
#:include TdlEnv.cs
#:include TdlForwardDbContext.cs
#:include TdlForwardService.cs
#:include Modules/Forward/TdlForwardDeepCommand.cs
#:include Modules/Forward/TdlForwardTopicsCommand.cs
#:include Modules/Forward/TdlForwardJsonCommand.cs

#:package TDLib@*
#:package tdlib.api@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*
#:package Microsoft.Extensions.Logging@*
#:package ZLogger@*
#:package YLFramework.ZLogging@2.0.0-alpha.1
#:package Microsoft.EntityFrameworkCore.Sqlite@10.*
#:package Microsoft.EntityFrameworkCore.Design@10.*

// ============================================================================
// TdlForward.cs — Telegram 消息转发工具（多子命令）
//
//   用法:
//     dotnet run src/tdl/TdlForward.cs -- deep   [--source <链接>] [--limit N] [--comments]
//     dotnet run src/tdl/TdlForward.cs -- topics [--source <链接>] [--target <链接>] [--topic 名称] [选项]
//     dotnet run src/tdl/TdlForward.cs -- json   (--json <文件> | --dir <目录> | --source <聊天> --search-tag <标签>) [选项]
//
//   示例:
//     run tdlforward deep --source @mychannel
//     run tdlforward topics --source https://t.me/xxx --target https://t.me/+yyy --dry-run
//     run tdlforward json --json output/telegram/xxx_by_tag/素人.json --topic 素人
//
//   说明: 由原 TdlForward.cs / TdlForwardForumTopics.cs / TdlForwardJson.cs 合并而来。
//
//   Tab 补全选项清单（与 Modules/Forward/*.cs 保持一致）:
//   "--source" "--limit" "--comments" "--target" "--topic" "--dry-run"
//   "--json" "--dir" "--search-tag" "--per-file-topic" "--delete-topic"
// ============================================================================

using Spectre.Console;
using TdLib;
using TdLib.Bindings;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    AnsiConsole.WriteLine("TdlForward — Telegram 消息转发工具");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlForward.cs -- <子命令> [选项]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("子命令:");
    AnsiConsole.MarkupLine("  [cyan]deep[/]     将浅转发消息转换为深度 Copy (--source, --limit, --comments)");
    AnsiConsole.MarkupLine("  [cyan]topics[/]   逐话题转发论坛群组, 缺失话题自动创建 (--source, --target, --topic, --limit, --comments, --dry-run)");
    AnsiConsole.MarkupLine("  [cyan]json[/]     按标签 JSON/目录/源聊天扫描结果转发 (--json, --dir, --source, --search-tag, --target, --topic, ...)");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[grey]查看子命令选项: TdlForward.cs json --help[/]");
    return 0;
}

using (var client = new TdClient())
{
    client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);
    return args[0] switch
    {
        "deep" => await TdlForwardCommands.DeepAsync(client, args[1..]),
        "topics" => await TdlForwardCommands.TopicsAsync(client, args[1..]),
        "json" => await TdlForwardCommands.JsonAsync(client, args[1..]),
        _ => UnknownCommand(args[0])
    };
}

static int UnknownCommand(string name)
{
    AnsiConsole.MarkupLine($"[red]未知子命令: {name}[/]");
    AnsiConsole.MarkupLine("可用子命令: [cyan]deep[/], [cyan]topics[/], [cyan]json[/]");
    return 2;
}
