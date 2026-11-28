#!/usr/bin/env dotnet

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*

#:include Modules/TdlJsonRuntime.cs
#:include Modules/TdlJsonEventLoop.cs
#:include Modules/Media/TdlMediaIndexCommand.cs
#:include Modules/Media/TdlMediaDownloadCommand.cs
#:include Modules/Media/TdlMediaSplitCommand.cs
#:include Modules/Media/TdlMediaGroupFilesCommand.cs
#:include Modules/Media/TdlMediaFindStartCommand.cs

// ============================================================================
// TdlMedia.cs — Telegram 媒体工具（TDLib JSON 接口，多子命令）
//
//   用法:
//     dotnet run src/tdl/TdlMedia.cs -- <子命令> [选项]
//
//   子命令:
//     index       索引聊天消息/媒体 → JSON        --chat --output --batch --max-messages --only-media
//     download    按索引下载媒体                    --index --output --concurrency --type --max --limit --skip-existing --priority --start
//     split       按 /start 命令切分下载目录        --index --download-dir --output --chat-id --dry-run --limit --start --no-meta --remove-empty
//     group       按 Album/Session 分组本地文件     --index --download-dir --output --session-gap --no-junction --clean --mode
//     find-start  列出聊天中的 /start 命令消息      (无选项)
//
//   示例:
//     run tdlmedia index --chat @somechannel
//     run tdlmedia download --index data/tdl/media-index/0.json
//     run tdlmedia split --index data/tdl/media-index/0.json --download-dir data/tdl/downloads/0 --output data/tdl/sessions/0 --chat-id 0
//     run tdlmedia group --index data/tdl/media-index/0.json --download-dir data/tdl/downloads/0
//     run tdlmedia find-start
//
//   说明: 由 TdlMediaIndex.cs / TdlMediaDownloader.cs / TdlSessionGroup.cs /
//         TdlGroupMedia.cs / TdlFindStart.cs 合并而来，共享 Modules/TdlJsonRuntime.cs。
//
//   Tab 补全选项清单（与 Modules/Media/*.cs 保持一致）:
//   "--chat" "--output" "--batch" "--max-messages" "--only-media" "--index" "--concurrency" "--type" "--max" "--limit" "--skip-existing" "--priority" "--start" "--download-dir" "--chat-id" "--dry-run" "--no-meta" "--remove-empty" "--session-gap" "--no-junction" "--clean" "--mode"
// ============================================================================

using Spectre.Console;
using TdLib;
using TdLib.Bindings;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    AnsiConsole.WriteLine("TdlMedia — Telegram 媒体工具（TDLib JSON 接口）");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlMedia.cs -- <子命令> [选项]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("子命令:");
    AnsiConsole.MarkupLine("  [cyan]index[/]       索引聊天消息/媒体 → JSON (--chat, --output, --batch, --max-messages, --only-media)");
    AnsiConsole.MarkupLine("  [cyan]download[/]    按索引下载照片/视频 (--index, --output, --concurrency, --type, --max, --limit, --skip-existing, --priority, --start)");
    AnsiConsole.MarkupLine("  [cyan]split[/]       按 /start 命令切分下载目录 (--index, --download-dir, --output, --chat-id, --dry-run, --limit, --start, --no-meta, --remove-empty)");
    AnsiConsole.MarkupLine("  [cyan]group[/]       按 Album/Session 分组本地文件 (--index, --download-dir, --output, --session-gap, --no-junction, --clean, --mode)");
    AnsiConsole.MarkupLine("  [cyan]find-start[/]  列出聊天中的 /start 命令消息");
    AnsiConsole.WriteLine();
    return 0;
}

if (args[0] == "group") return await TdlMediaGroupFilesCommand.RunAsync(args[1..]);

using (var client = new TdJsonClient())
{
    client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":2}");
    return args[0] switch
    {
        "index" => await TdlMediaIndexCommand.RunAsync(client, args[1..]),
        "download" => await TdlMediaDownloadCommand.RunAsync(client, args[1..]),
        "split" => await TdlMediaSplitCommand.RunAsync(client, args[1..]),
        "find-start" => await TdlMediaFindStartCommand.RunAsync(client, args[1..]),
        _ => UnknownCommand(args[0])
    };
}

static int UnknownCommand(string name)
{
    AnsiConsole.MarkupLine($"[red]未知子命令: {name}[/]");
    AnsiConsole.MarkupLine("可用子命令: [cyan]index[/], [cyan]download[/], [cyan]split[/], [cyan]group[/], [cyan]find-start[/]");
    return 2;
}
