// ============================================================================
// TdlForwardDeepCommand.cs — TdlForward.cs 的 deep 子命令实现
//
// 由 TdlForward.cs 通过 #:include 引入，不单独运行。
// 与 topics / json 共用 TdlForwardCommands 分部类、TdlForwardService 和 ForwardDbContext。
// ============================================================================

using System.CommandLine;
using System.Text.Json;
using System.Text.RegularExpressions;
using Framework.ZLogging;
using Microsoft.Extensions.Logging;
using TdLib;
using ZLogger;

public static partial class TdlForwardCommands
{
    /// <summary>把浅转发消息转换为深度 Copy（原 TdlForward.cs）。</summary>
    public static async Task<int> DeepAsync(TdClient client, string[] args)
    {
        var logger = TdlEnv.CreateLogger("tdl-forward.log", "tdl-forward");

        var optionSource = new Option<string?>("--source") { Required = false, Description = "源频道/群聊链接或用户名 (默认: 收藏夹)" };
        var optionLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 0, Description = "最大处理数量, 0=全部" };
        var optionComments = new Option<bool>("--comments") { DefaultValueFactory = _ => true, Description = "是否转发评论" };

        var rootCommand = new RootCommand("将浅转发消息转换为深度Copy");
        rootCommand.Options.Add(optionSource);
        rootCommand.Options.Add(optionLimit);
        rootCommand.Options.Add(optionComments);

        var parseResult = rootCommand.Parse(args);
        var sourceLink = parseResult.GetValue(optionSource);
        var limit = parseResult.GetValue(optionLimit);
        var forwardComments = parseResult.GetValue(optionComments);

        string tdlRoot = TdlEnv.InitTdlRoot(logger);
        var service = new TdlForwardService(client, logger, tdlRoot);
        await service.WaitReadyAsync();

        if (service.AuthNeeded)
        {
            await service.AuthenticateAsync();
        }

        var currentUser = await service.GetCurrentUserAsync();
        var fullUserName = $"{currentUser.FirstName} {currentUser.LastName}".Trim();
        logger.ZLogInformation($"成功登录为 [[{currentUser.Id}]] / [[@{currentUser.Usernames?.ActiveUsernames[0]}]] / [[{fullUserName}]]");

        long sourceChatId = string.IsNullOrWhiteSpace(sourceLink)
            ? 0
            : await service.ResolveTargetLinkAsync(sourceLink);
        if (sourceChatId == 0)
        {
            sourceChatId = currentUser.Id;
            logger.ZLogInformation($"未指定源频道，默认使用收藏夹 (ChatId={currentUser.Id})");
        }

        var sourceChat = await client.GetChatAsync(sourceChatId);
        logger.ZLogInformation($"源: [[{sourceChat.Title}]] ChatId={sourceChatId}");

        using var db = new ForwardDbContext(sourceChatId, Path.Combine(Path.EntryPointFileDirectoryPath(), "data"));
        await db.Database.EnsureCreatedAsync();
        logger.ZLogInformation($"数据库已就绪: forward-{sourceChatId}.db");

        int totalForwarded = await service.DeepCopyForward(db, sourceChatId, 0, sourceChatId, limit, forwardComments);

        logger.ZLogInformation($"全部完成，共深度Copy {totalForwarded} 条消息");

        Console.WriteLine("按 ENTER 键退出");
        Console.ReadLine();
        return 0;
    }
}
