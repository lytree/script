#!/usr/bin/env dotnet

#:include ../../env.cs
#:include TdlUpdateHandler.cs
#:include TdlEnv.cs
#:include Modules/Upload/TdlUploadFilesCommand.cs
#:include Modules/Upload/TdlUploadFolderCommand.cs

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
// TdlUpload.cs — Telegram 上传工具（多子命令）
//
//   用法:
//     dotnet run src/tdl/TdlUpload.cs -- files  --path <文件/目录> [--path ...] [--chat <目标>] [选项]
//     dotnet run src/tdl/TdlUpload.cs -- folder --src <根目录> [--chat <目标>] [选项]
//
//   示例:
//     run tdlupload files --path ./photos --chat @mychannel --photo
//     run tdlupload folder --src ./data/tdl/by-start --chat https://t.me/+XXX --dry-run
//
//   说明: 由原 TdlUpload.cs / TdlUploadByFolder.cs 合并而来。
//
//   Tab 补全选项清单（与 Modules/Upload/*.cs 保持一致）:
//   "--path" "--chat" "--topic" "--threads" "--limit" "--caption" "--include" "--exclude"
//   "--rm" "--photo" "--src" "--parallel" "--skip-meta" "--dry-run" "--from"
// ============================================================================

using Spectre.Console;
using TdLib;
using TdLib.Bindings;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    AnsiConsole.WriteLine("TdlUpload — Telegram 上传工具");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlUpload.cs -- <子命令> [选项]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("子命令:");
    AnsiConsole.MarkupLine("  [cyan]files[/]    上传指定文件/目录 (--path, --chat, --topic, --threads, --limit, --caption, --include, --exclude, --rm, --photo)");
    AnsiConsole.MarkupLine("  [cyan]folder[/]   按子文件夹分组上传 (--src, --chat, --topic, --include, --exclude, --skip-meta, --rm, --dry-run, --from)");
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[grey]查看子命令选项: TdlUpload.cs folder --help[/]");
    return 0;
}

using (var client = new TdClient())
{
    client.Bindings.SetLogVerbosityLevel(TdLogLevel.Fatal);
    return args[0] switch
    {
        "files" => await TdlUploadCommands.FilesAsync(client, args[1..]),
        "folder" => await TdlUploadCommands.FolderAsync(client, args[1..]),
        _ => UnknownCommand(args[0])
    };
}

static int UnknownCommand(string name)
{
    AnsiConsole.MarkupLine($"[red]未知子命令: {name}[/]");
    AnsiConsole.MarkupLine("可用子命令: [cyan]files[/], [cyan]folder[/]");
    return 2;
}
