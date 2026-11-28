#!/usr/bin/env dotnet

#:include ../../env.cs
#:include TdlUpdateHandler.cs
#:include TdlEnv.cs
#:include Modules/TdlDeleteCommands.cs

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*
#:package Microsoft.Extensions.Logging@*
#:package ZLogger@*
#:package YLFramework.ZLogging@2.0.0-alpha.1

// ============================================================================
// TdlDelete.cs — Telegram 消息删除工具（多子命令）
//
//   用法:
//     dotnet run src/tdl/TdlDelete.cs -- clear [--channel <链接>] [--contains <文本>] [--silent] [--limit N]
//     dotnet run src/tdl/TdlDelete.cs -- range --from <URL> --to <URL> [--silent] [--batch N] [--dry-run]
//
//   示例:
//     run tdldelete clear --channel @somechannel --contains "广告" --silent
//     run tdldelete range --from https://t.me/c/123/100 --to https://t.me/c/123/200 --dry-run
//
//   说明: 由原 TdlClearmMessage.cs / TdlDeleteByMessageIdRange.cs 合并而来。
//
//   Tab 补全选项清单（与 Modules/TdlDeleteCommands.cs 保持一致）:
//   "--channel" "--contains" "--silent" "--limit" "--from" "--to" "--batch" "--dry-run"
// ============================================================================

using Spectre.Console;
using TdLib;
using TdLib.Bindings;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    AnsiConsole.WriteLine("TdlDelete — Telegram 消息删除工具");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlDelete.cs -- <子命令> [选项]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("子命令:");
    AnsiConsole.MarkupLine("  [cyan]clear[/]   按内容匹配清理消息 (--channel, --contains, --silent, --limit)");
    AnsiConsole.MarkupLine("  [cyan]range[/]   按消息 ID 区间删除 (--from, --to, --silent, --batch, --dry-run)");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[grey]查看子命令选项: TdlDelete.cs range --help[/]");
    return 0;
}

using (var client = new TdClient())
{
    client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);
    return args[0] switch
    {
        "clear" => await TdlDeleteCommands.ClearAsync(client, args[1..]),
        "range" => await TdlDeleteCommands.RangeAsync(client, args[1..]),
        _ => UnknownCommand(args[0])
    };
}

static int UnknownCommand(string name)
{
    AnsiConsole.MarkupLine($"[red]未知子命令: {name}[/]");
    AnsiConsole.MarkupLine("可用子命令: [cyan]clear[/], [cyan]range[/]");
    return 2;
}
