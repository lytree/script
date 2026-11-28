#!/usr/bin/env dotnet

#:include ../../env.cs
#:include TdlUpdateHandler.cs
#:include TdlEnv.cs
#:include Modules/TdlChatCommands.cs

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

// ============================================================================
// TdlChat.cs — Telegram 聊天工具（多子命令）
//
//   用法:
//     dotnet run src/tdl/TdlChat.cs -- list  [--output table|json] [--filter ...] [--limit N]
//     dotnet run src/tdl/TdlChat.cs -- users [--chat <链接/用户名>] [--output <文件>] [--raw] [--limit N]
//
//   示例:
//     run tdlchat list --limit 50
//     run tdlchat users --chat @somechannel --output users.json
//
//   说明: 由原 TdlChatList.cs / TdlChatUsers.cs 合并而来，共享同一套登录与启动逻辑。
//
//   Tab 补全选项清单（与 Modules/TdlChatCommands.cs 保持一致）:
//   "--output" "--filter" "--limit" "--chat" "--raw"
// ============================================================================

using Spectre.Console;
using TdLib;
using TdLib.Bindings;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    AnsiConsole.WriteLine("TdlChat — Telegram 聊天工具");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlChat.cs -- <子命令> [选项]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("子命令:");
    AnsiConsole.MarkupLine("  [cyan]list[/]    列出最近的聊天 (--output table|json, --filter, --limit)");
    AnsiConsole.MarkupLine("  [cyan]users[/]   导出聊天成员/订阅者 (--chat, --output, --raw, --limit)");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[grey]查看子命令选项: TdlChat.cs list --help[/]");
    return 0;
}

using (var client = new TdClient())
{
    client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);
    return args[0] switch
    {
        "list" => await TdlChatCommands.ListAsync(client, args[1..]),
        "users" => await TdlChatCommands.UsersAsync(client, args[1..]),
        _ => UnknownCommand(args[0])
    };
}

static int UnknownCommand(string name)
{
    AnsiConsole.MarkupLine($"[red]未知子命令: {name}[/]");
    AnsiConsole.MarkupLine("可用子命令: [cyan]list[/], [cyan]users[/]");
    return 2;
}
