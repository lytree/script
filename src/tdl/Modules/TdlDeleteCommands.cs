// ============================================================================
// TdlDeleteCommands.cs — TdlDelete.cs 的子命令实现（clear / range）
//
// 由 TdlDelete.cs 通过 #:include 引入，不单独运行。
// 原 TdlClearmMessage.cs / TdlDeleteByMessageIdRange.cs 合并到此，共享重试与文本提取逻辑。
// ============================================================================

using System.CommandLine;
using Framework.ZLogging;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using TdLib;
using ZLogger;

public static partial class TdlDeleteCommands
{
    /// <summary>按内容匹配清理消息。</summary>
    public static async Task<int> ClearAsync(TdClient client, string[] args)
    {
        var logger = TdlEnv.CreateLogger("tdl-clear.log", "tdl-clear");

        var optionChannel = new Option<string?>("--channel") { Required = false, Description = "频道/群聊链接或用户名 (默认: 收藏夹)" };
        var optionContains = new Option<string>("--contains") { DefaultValueFactory = _ => "This channel can't be displayed", Description = "匹配消息中包含的文本内容" };
        var optionSilent = new Option<bool>("--silent") { DefaultValueFactory = _ => false, Description = "静默删除，不询问确认" };
        var optionLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 0, Description = "最大处理数量, 0=全部" };

        var rootCommand = new RootCommand("清理频道中包含指定内容的消息");
        rootCommand.Options.Add(optionChannel);
        rootCommand.Options.Add(optionContains);
        rootCommand.Options.Add(optionSilent);
        rootCommand.Options.Add(optionLimit);

        var parseResult = rootCommand.Parse(args);
        var channelLink = parseResult.GetValue(optionChannel);
        var containsText = parseResult.GetValue(optionContains);
        var silent = parseResult.GetValue(optionSilent);
        var limit = parseResult.GetValue(optionLimit);

        var env = new TdlEnv(client, logger, onFileUpdate: HandleFileUpdate);
        env.WaitReady();

        if (env.AuthNeeded)
        {
            await env.AuthenticateAsync();
        }

        var currentUser = await env.GetCurrentUserAsync();
        var fullUserName = $"{currentUser.FirstName} {currentUser.LastName}".Trim();
        logger.ZLogInformation($"成功登录为 [[{currentUser.Id}]] / [[@{currentUser.Usernames?.ActiveUsernames[0]}]] / [[{fullUserName}]]");

        long chatId = await env.ResolveChatIdAsync(channelLink);
        if (chatId == 0)
        {
            chatId = currentUser.Id;
            logger.ZLogInformation($"未指定频道，默认使用收藏夹 (ChatId={chatId})");
        }

        var chat = await client.GetChatAsync(chatId);
        logger.ZLogInformation($"目标: [{chat.Title}] ChatId={chatId}");
        logger.ZLogInformation($"匹配内容: \"{containsText}\"");
        logger.ZLogInformation($"删除模式: {(silent ? "静默删除" : "交互确认")}");

        int totalDeleted = await CleanMessages(client, chatId, containsText, silent, limit, logger);

        logger.ZLogInformation($"清理完成，共删除 {totalDeleted} 条消息");

        Console.WriteLine("按 ENTER 键退出");
        Console.ReadLine();
        return 0;

        async Task<int> CleanMessages(TdClient client, long chatId, string containsText, bool silent, int limit, ILogger logger)
        {
            int totalDeleted = 0;
            long fromMessageId = 0;
            bool hasMore = true;
            var matchedMessages = new List<(long MsgId, string Text)>();

            logger.ZLogInformation($"开始扫描消息...");

            while (hasMore)
            {
                try
                {
                    var history = await client.GetChatHistoryAsync(chatId, fromMessageId, 0, 100, false);
                    if (history.Messages_ == null || history.Messages_.Length == 0)
                    {
                        hasMore = false;
                        break;
                    }

                    foreach (var msg in history.Messages_)
                    {
                        string? text = ExtractMessageText(msg);
                        if (text != null && text.Contains(containsText, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedMessages.Add((msg.Id, text.Length > 80 ? text[..80] + "..." : text));
                        }

                        if (limit > 0 && matchedMessages.Count >= limit)
                        {
                            hasMore = false;
                            break;
                        }
                    }

                    fromMessageId = history.Messages_.Last().Id;
                    await Task.Delay(300);
                }
                catch (TdException ex) when (ex.Error.Code == 429)
                {
                    int retryAfter = TdlEnv.ParseRetryAfter(ex);
                    logger.ZLogWarning($"触发频率限制，等待 {retryAfter} 秒后继续...");
                    await Task.Delay(retryAfter * 1000);
                }
                catch (Exception ex)
                {
                    logger.ZLogError(ex, $"扫描消息时发生异常");
                    await Task.Delay(5000);
                }
            }

            if (matchedMessages.Count == 0)
            {
                logger.ZLogInformation($"未找到包含 \"{containsText}\" 的消息");
                return 0;
            }

            logger.ZLogInformation($"共找到 {matchedMessages.Count} 条匹配消息");

            if (!silent)
            {
                var table = new Table();
                table.AddColumn("序号");
                table.AddColumn("消息ID");
                table.AddColumn("内容预览");
                for (int i = 0; i < Math.Min(matchedMessages.Count, 50); i++)
                {
                    table.AddRow((i + 1).ToString(), matchedMessages[i].MsgId.ToString(), matchedMessages[i].Text.EscapeMarkup());
                }
                if (matchedMessages.Count > 50)
                {
                    table.AddRow("...", $"...共{matchedMessages.Count}条", "...");
                }
                AnsiConsole.Write(table);

                if (!AnsiConsole.Confirm($"确认删除以上 {matchedMessages.Count} 条消息?"))
                {
                    logger.ZLogInformation($"用户取消删除操作");
                    return 0;
                }
            }

            int batchSize = 100;
            for (int i = 0; i < matchedMessages.Count; i += batchSize)
            {
                var batch = matchedMessages.Skip(i).Take(batchSize).Select(m => m.MsgId).ToArray();
                try
                {
                    await client.DeleteMessagesAsync(chatId, batch, revoke: true);
                    totalDeleted += batch.Length;
                    logger.ZLogInformation($"已删除 {totalDeleted}/{matchedMessages.Count} 条消息");
                    await Task.Delay(500);
                }
                catch (TdException ex) when (ex.Error.Code == 429)
                {
                    int retryAfter = TdlEnv.ParseRetryAfter(ex);
                    logger.ZLogWarning($"触发频率限制，等待 {retryAfter} 秒后继续...");
                    await Task.Delay(retryAfter * 1000);
                    i -= batchSize;
                }
                catch (Exception ex)
                {
                    logger.ZLogError(ex, $"批量删除消息时发生异常");
                }
            }

            return totalDeleted;
        }

        string? ExtractMessageText(TdApi.Message msg)
        {
            return msg.Content switch
            {
                TdApi.MessageContent.MessageText t => t.Text?.Text,
                TdApi.MessageContent.MessagePhoto p => p.Caption?.Text,
                TdApi.MessageContent.MessageVideo v => v.Caption?.Text,
                TdApi.MessageContent.MessageAudio a => a.Caption?.Text,
                TdApi.MessageContent.MessageDocument d => d.Caption?.Text,
                TdApi.MessageContent.MessageVoiceNote vn => vn.Caption?.Text,
                TdApi.MessageContent.MessageAnimation ani => ani.Caption?.Text,
                TdApi.MessageContent.MessagePinMessage pm => $"[PinMessage] MsgId={pm.MessageId}",
                TdApi.MessageContent.MessageUnsupported u => "This channel can't be displayed",
                _ => null
            };
        }

        Task HandleFileUpdate(TdApi.File file, string outputPath, ILogger cbLogger)
        {
            if (file.Local.IsDownloadingActive)
            {
                double percent = (double)file.Local.DownloadedSize / file.ExpectedSize * 100;
                cbLogger.ZLogTrace($"文件 {file.Id} 进度: {percent:F1}%");
            }
            else if (file.Local.IsDownloadingCompleted)
            {
                cbLogger.ZLogInformation($"文件下载完成！本地路径: {file.Local.Path}");
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>按消息 ID 区间删除消息（t.me/c 链接）。</summary>
    public static async Task<int> RangeAsync(TdClient client, string[] args)
    {
        var logger = TdlEnv.CreateLogger("tdl-delete-range.log", "tdl_delete_range");

        var optFromUrl = new Option<string>("--from") { Required = true, Description = "起始消息链接 (https://t.me/c/<chat_id>/<msg_id>)" };
        var optToUrl = new Option<string>("--to") { Required = true, Description = "结束消息链接 (https://t.me/c/<chat_id>/<msg_id>)" };
        var optSilent = new Option<bool>("--silent") { DefaultValueFactory = _ => false, Description = "静默删除，不询问确认" };
        var optBatch = new Option<int>("--batch") { DefaultValueFactory = _ => 100, Description = "每批删除的消息数" };
        var optDryRun = new Option<bool>("--dry-run") { DefaultValueFactory = _ => false, Description = "只扫描, 不实际删除" };

        var root = new RootCommand("按消息 ID 区间删除 Telegram 消息 (基于 t.me/c/<chat>/<id> 链接, 自动解析为全局 message id)");
        root.Options.Add(optFromUrl);
        root.Options.Add(optToUrl);
        root.Options.Add(optSilent);
        root.Options.Add(optBatch);
        root.Options.Add(optDryRun);

        if (args.Contains("--help") || args.Contains("-h"))
        {
            AnsiConsole.WriteLine("用法: dotnet run src/tdl/TdlDelete.cs -- range --from <URL> --to <URL> [options]");
            AnsiConsole.WriteLine();
            AnsiConsole.WriteLine("选项:");
            foreach (var o in root.Options)
            {
                var name = $"--{o.Name}";
                AnsiConsole.MarkupLine($"  [cyan]{name,-30}[/] {o.Description}");
            }
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[grey]示例:[/]");
            AnsiConsole.MarkupLine("  [grey]--from https://t.me/c/4416946055/2342 --to https://t.me/c/4416946055/3705 --silent[/]");
            AnsiConsole.MarkupLine("  [grey]--from <URL> --to <URL> --dry-run[/]");
            return 0;
        }

        var pr = root.Parse(args);
        var fromUrl = pr.GetValue(optFromUrl)!;
        var toUrl = pr.GetValue(optToUrl)!;
        var silent = pr.GetValue(optSilent);
        var batchSize = pr.GetValue(optBatch);
        var dryRun = pr.GetValue(optDryRun);

        var env = new TdlEnv(client, logger);
        env.WaitReady();
        if (env.AuthNeeded) await env.AuthenticateAsync();

        var me = await env.GetCurrentUserAsync();
        var myUserName = me.Usernames?.ActiveUsernames?.FirstOrDefault() ?? "";
        AnsiConsole.MarkupLine($"[green]已登录[/] {me.Id} @{myUserName.EscapeMarkup()}");

        // 把两个链接解析成真实全局 message id
        var liFrom = await client.GetMessageLinkInfoAsync(fromUrl);
        var liTo = await client.GetMessageLinkInfoAsync(toUrl);
        if (liFrom.Message == null || liTo.Message == null)
        {
            AnsiConsole.MarkupLine("[red]链接无法解析为消息[/]");
            Environment.Exit(2);
            return 2;
        }
        if (liFrom.ChatId != liTo.ChatId)
        {
            AnsiConsole.MarkupLine($"[red]两个链接属于不同的聊天: from={liFrom.ChatId}, to={liTo.ChatId}[/]");
            Environment.Exit(2);
            return 2;
        }

        long chatId = liFrom.ChatId;
        long fromId = Math.Min(liFrom.Message.Id, liTo.Message.Id);
        long toId = Math.Max(liFrom.Message.Id, liTo.Message.Id);

        string chatTitle;
        try
        {
            var chat = await client.GetChatAsync(chatId);
            chatTitle = chat.Title ?? $"chat_{chatId}";
        }
        catch
        {
            chatTitle = $"chat_{chatId}";
        }

        AnsiConsole.MarkupLine($"[green]目标:[/] {chatTitle.EscapeMarkup()} ({chatId})");
        AnsiConsole.MarkupLine($"[green]锚点区间:[/] [yellow]{fromId}[/] ~ [yellow]{toId}[/]  (按这两个全局 id 之间的所有真实消息进行筛选与删除)");

        // ─────────────────────────────────────────────────────
        //  步骤 1: 拉取该 chat 全量历史 (分页), 找出 [fromId, toId] 区间内的真实消息 id
        // ─────────────────────────────────────────────────────
        AnsiConsole.MarkupLine("[cyan]步骤 1: 拉取聊天历史, 找出区间内的真实消息...[/]");
        var matched = new SortedSet<long>();
        long cursor = 0; // 0 = 最新消息
        int page = 0;
        bool done = false;
        while (!done)
        {
            try
            {
                var hist = await client.GetChatHistoryAsync(chatId, cursor, 0, 200, false);
                page++;
                if (hist.Messages_ == null || hist.Messages_.Length == 0) break;

                long smallest = long.MaxValue;
                foreach (var m in hist.Messages_)
                {
                    smallest = Math.Min(smallest, m.Id);
                    if (m.Id < fromId)
                    {
                        // 已经到达锚点之前, 可以停
                        done = true;
                        break;
                    }
                    if (m.Id <= toId) matched.Add(m.Id);
                }

                if (done) break;
                if (smallest == long.MaxValue) break;
                cursor = smallest;
                AnsiConsole.MarkupLine($"  [grey]page {page}[/]  scanned up to {cursor}  matched={matched.Count}");

                if (cursor <= fromId) break;

                await Task.Delay(300);
            }
            catch (TdException ex) when (ex.Error.Code == 429)
            {
                int retryAfter = TdlEnv.ParseRetryAfter(ex);
                AnsiConsole.MarkupLine($"[yellow]扫描触发频率限制, 等待 {retryAfter}s...[/]");
                await Task.Delay(retryAfter * 1000);
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]扫描异常: {ex.Message.EscapeMarkup()}[/]");
                break;
            }
        }

        AnsiConsole.MarkupLine($"[green]扫描完成:[/] 命中 [yellow]{matched.Count}[/] 条真实消息 (锚点区间内的全部)");
        if (matched.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]没有可删除的消息[/]");
            AnsiConsole.MarkupLine("按 ENTER 退出");
            Console.ReadLine();
            return 0;
        }

        if (dryRun)
        {
            AnsiConsole.MarkupLine("[yellow]--dry-run: 仅显示命中 id, 不删除[/]");
            var ids = matched.ToList();
            AnsiConsole.MarkupLine($"  first 10: {string.Join(", ", ids.Take(10))}");
            AnsiConsole.MarkupLine($"  last 10:  {string.Join(", ", ids.TakeLast(10))}");
            AnsiConsole.MarkupLine("按 ENTER 退出");
            Console.ReadLine();
            return 0;
        }

        if (!silent)
        {
            AnsiConsole.MarkupLine("[yellow]直接开始删除 (加 --silent 标志以静默模式运行; 此版本默认总是执行)[/]");
        }

        int totalDeleted = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var idArr = matched.ToArray();

        for (int i = 0; i < idArr.Length; i += batchSize)
        {
            var batch = idArr.Skip(i).Take(batchSize).ToArray();
            try
            {
                await client.DeleteMessagesAsync(chatId, batch, revoke: true);
                totalDeleted += batch.Length;
                AnsiConsole.MarkupLine($"[green]已删除 {totalDeleted}/{idArr.Length}[/]");
                await Task.Delay(500);
            }
            catch (TdException ex) when (ex.Error.Code == 429)
            {
                int retryAfter = TdlEnv.ParseRetryAfter(ex);
                AnsiConsole.MarkupLine($"[yellow]触发频率限制, 等待 {retryAfter}s...[/]");
                await Task.Delay(retryAfter * 1000);
                i -= batchSize;
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]批量删除失败 (跳过 {batch.Length} 条): {ex.Message.EscapeMarkup()}[/]");
            }
        }

        sw.Stop();
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold green]完成[/]").LeftJustified());
        AnsiConsole.MarkupLine($"目标聊天:    [cyan]{chatTitle.EscapeMarkup()}[/] ({chatId})");
        AnsiConsole.MarkupLine($"锚点区间:    [yellow]{fromId}[/] ~ [yellow]{toId}[/]");
        AnsiConsole.MarkupLine($"扫描命中:    [cyan]{matched.Count}[/] 条");
        AnsiConsole.MarkupLine($"成功删除:    [green]{totalDeleted}[/]");
        AnsiConsole.MarkupLine($"总耗时:      [yellow]{sw.Elapsed:hh\\:mm\\:ss}[/]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("按 ENTER 退出");
        Console.ReadLine();
        return 0;
    }
}
