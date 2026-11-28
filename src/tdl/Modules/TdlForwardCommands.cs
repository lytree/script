// ============================================================================
// TdlForwardCommands.cs — TdlForward.cs 的子命令实现（deep / topics / json）
//
// 由 TdlForward.cs 通过 #:include 引入，不单独运行。
// 原 TdlForward.cs / TdlForwardForumTopics.cs / TdlForwardJson.cs 合并到此，
// 三者统一复用 TdlForwardService + ForwardDbContext。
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

    /// <summary>逐话题转发论坛群组（原 TdlForwardForumTopics.cs）。</summary>
    public static async Task<int> TopicsAsync(TdClient client, string[] args)
    {
        var logger = TdlEnv.CreateLogger("tdl-forward-forum-topics.log", "tdl-forward-forum-topics");

        var optSource = new Option<string>("--source")
        {
            DefaultValueFactory = _ => "https://t.me/gs1d3g1s5",
            Description = "源群组链接"
        };
        var optTarget = new Option<string>("--target")
        {
            DefaultValueFactory = _ => "https://t.me/+_Y2bXsGZzswzMDFl",
            Description = "目标群组链接/邀请链接"
        };
        var optTopic = new Option<string?>("--topic") { Description = "只处理指定名称的话题" };
        var optLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 0, Description = "每个话题最多转发最近 N 条消息 (0=全部)" };
        var optComments = new Option<bool>("--comments") { DefaultValueFactory = _ => false, Description = "是否同时转发评论" };
        var optDryRun = new Option<bool>("--dry-run") { DefaultValueFactory = _ => false, Description = "只检查不执行" };

        var root = new RootCommand("将源论坛群组的全部话题逐话题转发到目标论坛群组, 目标缺失话题自动创建");
        root.Options.Add(optSource);
        root.Options.Add(optTarget);
        root.Options.Add(optTopic);
        root.Options.Add(optLimit);
        root.Options.Add(optComments);
        root.Options.Add(optDryRun);

        root.SetAction(async (parseResult, ct) =>
        {
            string sourceLink = parseResult.GetValue(optSource)!;
            string targetLink = parseResult.GetValue(optTarget)!;
            string? topicFilter = parseResult.GetValue(optTopic);
            int perTopicLimit = Math.Max(0, parseResult.GetValue(optLimit));
            bool forwardComments = parseResult.GetValue(optComments);
            bool dryRun = parseResult.GetValue(optDryRun);

            string tdlRoot = TdlEnv.InitTdlRoot(logger);
            var service = new TdlForwardService(client, logger, tdlRoot);
            await service.WaitReadyAsync();

            if (service.AuthNeeded)
            {
                await service.AuthenticateAsync();
            }

            var me = await service.GetCurrentUserAsync();
            logger.ZLogInformation($"登录账号: [[{me.FirstName}]] Id={me.Id}");

            // ── 解析源群组 ──
            long sourceChatId = await ResolveChatAsync(client, service, logger, sourceLink, allowJoin: false);
            if (sourceChatId == 0)
            {
                logger.ZLogError($"无法解析源群组: {sourceLink}");
                return 1;
            }

            var sourceChat = await client.GetChatAsync(sourceChatId);
            if (sourceChat.Type is not TdApi.ChatType.ChatTypeSupergroup sourceSg)
            {
                logger.ZLogError($"源群组不是超级群组, 无法读取话题: {sourceChat.Title}");
                return 1;
            }

            var sourceInfo = await client.GetSupergroupAsync(sourceSg.SupergroupId);
            if (!sourceInfo.IsForum)
            {
                logger.ZLogError($"源群组未开启话题功能, 没有可转发话题: {sourceChat.Title}");
                return 1;
            }

            logger.ZLogInformation($"源群组: [[{sourceChat.Title}]] ChatId={sourceChatId}");

            // ── 解析目标群组 (dry-run 不会加入新群组) ──
            long targetChatId = await ResolveChatAsync(client, service, logger, targetLink, allowJoin: !dryRun);
            var targetTopics = new List<TdApi.ForumTopicInfo>();

            if (targetChatId != 0)
            {
                var targetChat = await client.GetChatAsync(targetChatId);
                if (targetChat.Type is not TdApi.ChatType.ChatTypeSupergroup targetSg)
                {
                    logger.ZLogError($"目标不是超级群组: {targetChat.Title}");
                    return 1;
                }

                var targetInfo = await client.GetSupergroupAsync(targetSg.SupergroupId);
                logger.ZLogInformation($"目标群组: [[{targetChat.Title}]] ChatId={targetChatId}");

                if (!targetInfo.IsForum)
                {
                    if (dryRun)
                    {
                        logger.ZLogWarning($"目标群组未开启话题, 实际执行时会自动开启");
                    }
                    else
                    {
                        logger.ZLogInformation($"目标群组未开启话题, 正在开启...");
                        await client.ToggleSupergroupIsForumAsync(targetSg.SupergroupId, true);
                        for (int i = 0; i < 20; i++)
                        {
                            await Task.Delay(500);
                            targetInfo = await client.GetSupergroupAsync(targetSg.SupergroupId);
                            if (targetInfo.IsForum) break;
                        }

                        if (!targetInfo.IsForum)
                        {
                            logger.ZLogError($"目标群组开启话题失败 (需要管理员权限)");
                            return 1;
                        }
                    }
                }

                if (targetInfo.IsForum)
                {
                    targetTopics = await LoadTopicsAsync(client, targetChatId, logger);
                    logger.ZLogInformation($"目标已有话题 {targetTopics.Count} 个");
                }
            }
            else if (dryRun)
            {
                logger.ZLogWarning($"目标群组未解析 (dry-run 不会加入新群组): {targetLink}");
            }
            else
            {
                logger.ZLogError($"无法解析或加入目标群组: {targetLink}");
                return 1;
            }

            // ── 读取源话题列表 ──
            var sourceTopics = await LoadTopicsAsync(client, sourceChatId, logger);
            logger.ZLogInformation($"源话题共 {sourceTopics.Count} 个");

            // 目标话题缓存: 普通话题按名称匹配; General 话题按 IsGeneral 匹配
            var topicCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int? targetGeneralId = null;
            foreach (var info in targetTopics)
            {
                if (info.IsGeneral)
                {
                    targetGeneralId = info.ForumTopicId;
                }
                else
                {
                    topicCache[info.Name.Trim()] = info.ForumTopicId;
                }
            }

            // 按 源群组+目标群组 隔离去重记录
            string dbPath = Path.Combine(tdlRoot, $"forward-{sourceChatId}-{targetChatId}.db");
            using var db = dryRun ? null : new ForwardDbContext(dbPath);
            if (db != null)
            {
                await db.Database.EnsureCreatedAsync(ct);
            }

            int topicSucceeded = 0;
            int topicFailed = 0;
            int topicSkipped = 0;
            int totalForwarded = 0;

            foreach (var sourceTopic in sourceTopics)
            {
                string name = sourceTopic.Name.Trim();
                if (topicFilter != null && !string.Equals(name, topicFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                logger.ZLogInformation($"===== 话题 [[{name}]] (ForumTopicId={sourceTopic.ForumTopicId}) =====");

                try
                {
                    // ── 收集源话题消息 ID (时间正序, 跳过服务消息与不可转发消息) ──
                    var messageIds = await CollectTopicMessageIdsAsync(
                        client, sourceChatId, sourceTopic.ForumTopicId, perTopicLimit, logger, ct);

                    if (messageIds.Count == 0)
                    {
                        logger.ZLogInformation($"话题 [[{name}]] 没有可转发消息, 跳过");
                        topicSkipped++;
                        continue;
                    }

                    if (dryRun)
                    {
                        bool exists = sourceTopic.IsGeneral
                            ? targetGeneralId != null
                            : topicCache.ContainsKey(name);
                        logger.ZLogInformation($"话题 [[{name}]]: 待转发 {messageIds.Count} 条, " +
                            $"目标{(exists ? "已存在" : "不存在(将新建)")}");
                        topicSucceeded++;
                        continue;
                    }

                    // ── 定位或创建目标话题 ──
                    int? targetTopicId = await FindOrCreateTopicAsync(
                        client, targetChatId, sourceTopic, name, topicCache, targetGeneralId, logger);

                    if (targetTopicId == null)
                    {
                        topicFailed++;
                        continue;
                    }

                    var topic = new TdApi.MessageTopic.MessageTopicForum { ForumTopicId = targetTopicId.Value };
                    int forwarded = await service.ForwardMessagesByIdsAsync(
                        db!, sourceChatId, targetChatId, messageIds, topic, forwardComments);

                    totalForwarded += forwarded;
                    logger.ZLogInformation($"[{name}] 完成, 本次转发 {forwarded} 条");
                    topicSucceeded++;
                }
                catch (TdException ex)
                {
                    logger.ZLogError($"[{name}] 失败: {ex.Error.Code} {ex.Error.Message}");
                    topicFailed++;
                }
                catch (Exception ex)
                {
                    logger.ZLogError(ex, $"[{name}] 异常");
                    topicFailed++;
                }

                await Task.Delay(2000, ct);
            }

            logger.ZLogInformation(
                $"全部结束: 话题成功 {topicSucceeded} 个, 跳过 {topicSkipped} 个, 失败 {topicFailed} 个, 共转发 {totalForwarded} 条消息");
            return topicFailed == 0 ? 0 : 1;
        });

        return await root.Parse(args).InvokeAsync();

        /// <summary>
        /// 解析聊天链接: 已加入的邀请链接直接返回 ChatId; allowJoin 为 true 时自动加入未加入的邀请链接.
        /// </summary>
        async Task<long> ResolveChatAsync(
            TdClient client, TdlForwardService service, ILogger logger, string link, bool allowJoin)
        {
            long chatId = await service.ResolveTargetLinkAsync(link);
            if (chatId != 0) return chatId;

            if (!IsInviteLink(link)) return 0;

            try
            {
                var invite = await client.CheckChatInviteLinkAsync(link);
                logger.ZLogInformation($"邀请链接指向: [[{invite.Title}]] 成员 {invite.MemberCount} 人");

                if (invite.ChatId != 0) return invite.ChatId;

                if (!allowJoin)
                {
                    logger.ZLogWarning($"尚未加入 [[{invite.Title}]], 需要先加入再执行");
                    return 0;
                }

                if (invite.CreatesJoinRequest)
                {
                    logger.ZLogError($"[[{invite.Title}]] 需要管理员审批才能加入");
                    return 0;
                }

                logger.ZLogInformation($"正在加入 [[{invite.Title}]]...");
                var joinResult = await client.JoinChatByInviteLinkAsync(link);
                if (joinResult is TdApi.ChatJoinResult.ChatJoinResultSuccess success)
                {
                    return success.ChatId;
                }

                logger.ZLogError($"加入 [[{invite.Title}]] 失败: {joinResult.DataType}");
                return 0;
            }
            catch (TdException ex)
            {
                logger.ZLogError($"邀请链接处理失败: {ex.Error.Code} {ex.Error.Message}");
                return 0;
            }
        }

        bool IsInviteLink(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return false;
            var trimmed = input.Trim();
            return Regex.IsMatch(trimmed, @"(?:t\.me|telegram\.me)/(?:\+|joinchat/)", RegexOptions.IgnoreCase);
        }

        /// <summary>分页读取群组全部话题.</summary>
        async Task<List<TdApi.ForumTopicInfo>> LoadTopicsAsync(TdClient client, long chatId, ILogger logger)
        {
            var result = new List<TdApi.ForumTopicInfo>();
            int offsetDate = 0;
            long offsetMessageId = 0;
            int offsetTopicId = 0;

            for (int page = 0; page < 100; page++)
            {
                var chunk = await client.GetForumTopicsAsync(chatId, "", 0, false, false, offsetDate, offsetMessageId, offsetTopicId, 100);
                foreach (var topic in chunk.Topics)
                {
                    result.Add(topic.Info);
                }

                if (chunk.Topics.Length == 0 || result.Count >= chunk.TotalCount)
                {
                    break;
                }

                if (chunk.NextOffsetDate == offsetDate
                    && chunk.NextOffsetMessageId == offsetMessageId
                    && chunk.NextOffsetForumTopicId == offsetTopicId)
                {
                    break;
                }

                offsetDate = chunk.NextOffsetDate;
                offsetMessageId = chunk.NextOffsetMessageId;
                offsetTopicId = chunk.NextOffsetForumTopicId;
            }

            return result;
        }

        /// <summary>
        /// 分页拉取某话题的消息 ID, 返回按消息 ID 升序 (即时间正序) 的列表.
        /// limit > 0 时只保留最近 limit 条.
        /// </summary>
        async Task<List<long>> CollectTopicMessageIdsAsync(
            TdClient client, long chatId, int forumTopicId, int limit, ILogger logger, CancellationToken ct)
        {
            var ids = new List<long>();
            long fromMessageId = 0;
            int skippedUnforwardable = 0;

            while (true)
            {
                TdApi.Messages page;
                try
                {
                    page = await client.GetForumTopicHistoryAsync(chatId, forumTopicId, fromMessageId, 0, 100);
                }
                catch (TdException ex) when (ex.Error.Code == 400)
                {
                    logger.ZLogWarning($"读取话题历史失败 (ForumTopicId={forumTopicId}): {ex.Error.Message}");
                    break;
                }

                var messages = page.Messages_ ?? [];
                if (messages.Length == 0) break;

                long oldestId = messages.Min(m => m.Id);
                foreach (var message in messages)
                {
                    // Content 为 null 表示服务消息; CanBeSaved=false 的消息无法深拷贝
                    if (message.Content == null || !message.CanBeSaved)
                    {
                        skippedUnforwardable++;
                        continue;
                    }

                    ids.Add(message.Id);
                }

                if (limit > 0 && ids.Count >= limit) break;
                if (messages.Length < 100) break;
                if (oldestId == fromMessageId || oldestId <= 1) break; // 无进展时兜底, 防止死循环

                // 频道/论坛消息 ID 不连续, 不能使用 oldestId-1;
                // 用 oldestId 作为下一页起点, 重复消息由最终 Distinct 去重
                fromMessageId = oldestId;
                await Task.Delay(500, ct);
            }

            if (skippedUnforwardable > 0)
            {
                logger.ZLogInformation($"跳过不可转发消息 {skippedUnforwardable} 条 (服务消息/禁止保存)");
            }

            var ordered = ids.Distinct().OrderBy(id => id).ToList();
            if (limit > 0 && ordered.Count > limit)
            {
                ordered = ordered.Skip(ordered.Count - limit).ToList();
            }

            return ordered;
        }

        /// <summary>
        /// 找到同名目标话题, 不存在则创建. General 话题按 IsGeneral 匹配.
        /// 返回 null 表示创建失败.
        /// </summary>
        async Task<int?> FindOrCreateTopicAsync(
            TdClient client, long chatId, TdApi.ForumTopicInfo sourceTopic, string name,
            Dictionary<string, int> topicCache, int? targetGeneralId, ILogger logger)
        {
            if (sourceTopic.IsGeneral)
            {
                if (targetGeneralId != null)
                {
                    logger.ZLogInformation($"General 话题已存在: ForumTopicId={targetGeneralId}");
                    return targetGeneralId;
                }

                logger.ZLogWarning($"目标群组没有可用的 General 话题, 跳过 [[{name}]]");
                return null;
            }

            if (topicCache.TryGetValue(name, out int existingId))
            {
                logger.ZLogInformation($"话题已存在: [[{name}]] ForumTopicId={existingId}");
                return existingId;
            }

            logger.ZLogInformation($"话题不存在, 新建: [[{name}]]");
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                try
                {
                    var icon = new TdApi.ForumTopicIcon
                    {
                        Color = sourceTopic.Icon?.Color ?? 0x6FB9F0,
                        CustomEmojiId = sourceTopic.Icon?.CustomEmojiId ?? 0,
                    };

                    var created = await client.CreateForumTopicAsync(chatId, name, false, icon);
                    topicCache[name] = created.ForumTopicId;
                    logger.ZLogInformation($"新建话题成功: [[{created.Name}]] ForumTopicId={created.ForumTopicId}");
                    return created.ForumTopicId;
                }
                catch (TdException ex) when (ex.Error.Code == 429 && attempt < 10)
                {
                    int retryAfter = TdlEnv.ParseRetryAfter(ex);
                    logger.ZLogWarning($"新建话题触发频率限制 (第{attempt}次), 等待 {retryAfter} 秒...");
                    await Task.Delay(retryAfter * 1000);
                }
                catch (TdException ex)
                {
                    logger.ZLogError($"新建话题 [[{name}]] 失败: {ex.Error.Code} {ex.Error.Message}");
                    return null;
                }
            }

            return null;
        }
    }

    /// <summary>按标签 JSON / 目录 / 源聊天扫描结果转发（原 TdlForwardJson.cs）。</summary>
    public static async Task<int> JsonAsync(TdClient client, string[] args)
    {
        var logger = TdlEnv.CreateLogger("tdl-forward-json.log", "tdl-forward-json");

        var optJson = new Option<string?>("--json") { Description = "单个标签导出 JSON 路径" };
        var optDir = new Option<string?>("--dir") { Description = "按作者拆分的目录, 每个文件转发到同名话题" };
        var optSource = new Option<string?>("--source") { Description = "源聊天链接/用户名 (仅 --search-tag 模式)" };
        var optSearchTag = new Option<string?>("--search-tag") { Description = "直接从源聊天历史中扫描 #标签 并转发" };
        var optLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 0, Description = "--search-tag 模式最多扫描最近 N 条消息, 0=全部" };
        var optTarget = new Option<string>("--target")
        {
            DefaultValueFactory = _ => "https://t.me/+CDfEHAp_CuNiYjQ1",
            Description = "目标链接 (邀请链接或 t.me/c/<群组内部id>/<话题消息id>)"
        };
        var optTopic = new Option<string>("--topic")
        {
            DefaultValueFactory = _ => "",
            Description = "目标话题名称 (--json 默认用文件名; --dir 默认取目录名去掉 _by_author)"
        };
        var optComments = new Option<bool>("--comments") { DefaultValueFactory = _ => true, Description = "是否转发评论" };
        var optPerFileTopic = new Option<bool>("--per-file-topic") { DefaultValueFactory = _ => false, Description = "目录模式下每个文件用文件名作为独立话题" };
        var optDryRun = new Option<bool>("--dry-run") { DefaultValueFactory = _ => false, Description = "只检查分组/评论数量/话题是否存在, 不实际转发" };
        var optDeleteTopic = new Option<int?>("--delete-topic") { Description = "删除指定 ForumTopicId 后退出 (清理用, 不需要 --json/--dir)" };

        var root = new RootCommand("读取标签 JSON, 将消息按相册分组转发到指定聊天/话题");
        root.Options.Add(optJson);
        root.Options.Add(optDir);
        root.Options.Add(optSource);
        root.Options.Add(optSearchTag);
        root.Options.Add(optLimit);
        root.Options.Add(optTarget);
        root.Options.Add(optTopic);
        root.Options.Add(optComments);
        root.Options.Add(optPerFileTopic);
        root.Options.Add(optDryRun);
        root.Options.Add(optDeleteTopic);

        root.SetAction(async (parseResult, ct) =>
        {
            string? jsonPath = parseResult.GetValue(optJson);
            string? dirPath = parseResult.GetValue(optDir);
            string? sourceLink = parseResult.GetValue(optSource);
            string? searchTag = parseResult.GetValue(optSearchTag);
            int searchLimit = Math.Max(0, parseResult.GetValue(optLimit));
            string targetLink = parseResult.GetValue(optTarget)!;
            string topicName = parseResult.GetValue(optTopic)!;
            bool forwardComments = parseResult.GetValue(optComments);
            bool perFileTopic = parseResult.GetValue(optPerFileTopic);
            bool dryRun = parseResult.GetValue(optDryRun);
            int? deleteTopicId = parseResult.GetValue(optDeleteTopic);

            bool searchMode = !string.IsNullOrWhiteSpace(searchTag);
            if (deleteTopicId == null)
            {
                int modes = (jsonPath != null ? 1 : 0) + (dirPath != null ? 1 : 0) + (searchMode ? 1 : 0);
                if (modes != 1)
                {
                    logger.ZLogError($"--json / --dir / --search-tag 必须且只能指定一个");
                    return 2;
                }
            }

            if (searchMode && string.IsNullOrWhiteSpace(sourceLink))
            {
                logger.ZLogError($"--search-tag 模式必须指定 --source");
                return 2;
            }

            if (perFileTopic && dirPath == null)
            {
                logger.ZLogError($"--per-file-topic 只能和 --dir 一起使用");
                return 2;
            }

            var jobs = new List<(string File, string Topic)>();
            if (deleteTopicId == null && jsonPath != null)
            {
                if (!File.Exists(jsonPath))
                {
                    logger.ZLogError($"JSON 文件不存在: {jsonPath}");
                    return 2;
                }

                string singleTopic = string.IsNullOrWhiteSpace(topicName)
                    ? Path.GetFileNameWithoutExtension(jsonPath)
                    : topicName.Trim();
                jobs.Add((jsonPath, singleTopic));
            }
            else if (deleteTopicId == null && dirPath != null)
            {
                if (!Directory.Exists(dirPath))
                {
                    logger.ZLogError($"目录不存在: {dirPath}");
                    return 2;
                }

                var files = Directory.GetFiles(dirPath!, "*.json")
                    .Where(f => !string.Equals(Path.GetFileName(f), "index.json", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (files.Count == 0)
                {
                    logger.ZLogError($"目录中没有 JSON 文件: {dirPath}");
                    return 2;
                }

                if (perFileTopic)
                {
                    // 每个文件以文件名(去扩展名)作为独立话题
                    foreach (string file in files)
                    {
                        jobs.Add((file, Path.GetFileNameWithoutExtension(file)));
                    }
                }
                else
                {
                    // 目录模式下所有文件统一转发到同一个话题
                    string dirTopic = string.IsNullOrWhiteSpace(topicName)
                        ? Path.GetFileName(Path.TrimEndingDirectorySeparator(dirPath!))
                            .Replace("_by_author", "", StringComparison.OrdinalIgnoreCase)
                        : topicName.Trim();
                    if (string.IsNullOrWhiteSpace(dirTopic))
                    {
                        dirTopic = "推特";
                    }

                    foreach (string file in files)
                    {
                        jobs.Add((file, dirTopic));
                    }
                }
            }

            if (searchMode)
            {
                logger.ZLogInformation($"待扫描源聊天 [[{sourceLink}]] 中的 #{searchTag!.Trim().TrimStart('#')}");
            }
            else
            {
                logger.ZLogInformation($"待处理 {jobs.Count} 个文件");
            }

            string tdlRoot = TdlEnv.InitTdlRoot(logger);
            var service = new TdlForwardService(client, logger, tdlRoot);
            await service.WaitReadyAsync();

            if (service.AuthNeeded)
            {
                await service.AuthenticateAsync();
            }

            var currentUser = await service.GetCurrentUserAsync();
            logger.ZLogInformation($"成功登录为 [[{currentUser.Id}]] / [[{currentUser.FirstName}]]");

            var (targetChatId, fixedTopic) = await ResolveTargetChatAsync(service, client, logger, targetLink);
            if (targetChatId == 0)
            {
                return 1;
            }

            if (deleteTopicId is int deleteId)
            {
                await client.GetChatAsync(targetChatId);
                await client.DeleteForumTopicAsync(targetChatId, deleteId);
                logger.ZLogInformation($"已删除话题 ForumTopicId={deleteId}");
                return 0;
            }

            var topicCache = await LoadTopicsAsync(client, targetChatId, logger);
            if (topicCache == null && fixedTopic == null)
            {
                logger.ZLogError($"目标聊天不是论坛或无法读取话题列表");
                return 1;
            }

            bool singleFileMode = jsonPath != null;
            var linkCache = new Dictionary<string, (long ChatId, long MessageId)>(StringComparer.OrdinalIgnoreCase);
            string dataDir = Path.Combine(Path.EntryPointFileDirectoryPath(), "data");
            int succeeded = 0;
            int failed = 0;
            int totalForwarded = 0;

            if (searchMode)
            {
                string tag = searchTag!.Trim();
                string jobTopicName = string.IsNullOrWhiteSpace(topicName) ? tag.TrimStart('#') : topicName.Trim();

                long sourceChatId = await service.ResolveTargetLinkAsync(sourceLink!);
                if (sourceChatId == 0)
                {
                    logger.ZLogError($"无法解析源聊天: {sourceLink}");
                    return 1;
                }

                var sourceChat = await client.GetChatAsync(sourceChatId);
                logger.ZLogInformation($"源频道: [[{sourceChat.Title}]] ChatId={sourceChatId}");

                var sourceMessageIds = await ScanMessagesByTagAsync(client, sourceChatId, tag, searchLimit, logger, ct);
                if (sourceMessageIds.Count == 0)
                {
                    logger.ZLogWarning($"源聊天中没有找到 #{tag.TrimStart('#')} 的消息");
                    return 1;
                }

                if (dryRun)
                {
                    var messages = await service.LoadMessagesWithAlbumsAsync(sourceChatId, sourceMessageIds);
                    PrintGroups(messages, sourceMessageIds, logger);

                    bool exists = topicCache != null
                        ? topicCache.ContainsKey(jobTopicName.Trim())
                        : fixedTopic != null;
                    logger.ZLogInformation($"话题 [[{jobTopicName}]]: {(exists ? "已存在" : "不存在(将新建)")}");
                    return 0;
                }

                TdApi.MessageTopic? topic = fixedTopic != null
                    ? fixedTopic
                    : await FindOrCreateTopicAsync(client, targetChatId, jobTopicName, topicCache!, logger);

                if (topic == null)
                {
                    return 1;
                }

                using var db = new ForwardDbContext(BuildDbPath(dataDir, sourceChatId, jobTopicName));
                await db.Database.EnsureCreatedAsync(ct);

                int forwarded = await service.ForwardMessagesByIdsAsync(
                    db, sourceChatId, targetChatId, sourceMessageIds, topic, forwardComments);

                logger.ZLogInformation($"全部结束: 话题 [[{jobTopicName}]], 共转发 {forwarded} 条消息 (转发评论: {forwardComments})");
                return 0;
            }

            foreach (var (file, jobTopicName) in jobs)
            {
                logger.ZLogInformation($"===== 处理 [{Path.GetFileName(file)}] → 话题 [[{jobTopicName}]] =====");

                try
                {
                    var export = JsonSerializer.Deserialize<TagExport>(
                        await File.ReadAllTextAsync(file, ct),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (export?.Messages == null || export.Messages.Count == 0)
                    {
                        logger.ZLogWarning($"JSON 中没有消息, 跳过: {Path.GetFileName(file)}");
                        failed++;
                        continue;
                    }

                    var urls = export.Messages
                        .Select(m => m.Url)
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .Select(u => u!)
                        .Distinct()
                        .ToList();

                    if (urls.Count == 0)
                    {
                        logger.ZLogWarning($"JSON 中没有消息链接, 跳过: {Path.GetFileName(file)}");
                        failed++;
                        continue;
                    }

                    var (sourceChatId, sourceMessageIds) = await ResolveMessagesAsync(client, urls, linkCache, logger, ct);
                    if (sourceChatId == 0 || sourceMessageIds.Count == 0)
                    {
                        logger.ZLogWarning($"无法解析源消息, 跳过: {Path.GetFileName(file)}");
                        failed++;
                        continue;
                    }

                    var sourceChat = await client.GetChatAsync(sourceChatId);
                    logger.ZLogInformation($"源频道: [[{sourceChat.Title}]] ChatId={sourceChatId} 消息 {sourceMessageIds.Count} 条");

                    if (dryRun)
                    {
                        var messages = await service.LoadMessagesWithAlbumsAsync(sourceChatId, sourceMessageIds);
                        PrintGroups(messages, sourceMessageIds, logger);

                        bool exists = topicCache != null
                            ? topicCache.ContainsKey(jobTopicName.Trim())
                            : fixedTopic != null;
                        logger.ZLogInformation($"话题 [[{jobTopicName}]]: {(exists ? "已存在" : "不存在(将新建)")}");
                        succeeded++;
                        continue;
                    }

                    TdApi.MessageTopic? topic = singleFileMode && fixedTopic != null
                        ? fixedTopic
                        : await FindOrCreateTopicAsync(client, targetChatId, jobTopicName, topicCache!, logger);

                    if (topic == null)
                    {
                        failed++;
                        continue;
                    }

                    using var db = new ForwardDbContext(BuildDbPath(dataDir, sourceChatId, jobTopicName));
                    await db.Database.EnsureCreatedAsync(ct);

                    int forwarded = await service.ForwardMessagesByIdsAsync(
                        db, sourceChatId, targetChatId, sourceMessageIds, topic, forwardComments);

                    totalForwarded += forwarded;
                    logger.ZLogInformation($"[{Path.GetFileName(file)}] 完成, 转发 {forwarded} 条消息");
                    succeeded++;
                }
                catch (TdException ex)
                {
                    logger.ZLogError($"[{Path.GetFileName(file)}] 失败: {ex.Error.Code} {ex.Error.Message}");
                    failed++;
                }
                catch (Exception ex)
                {
                    logger.ZLogError($"[{Path.GetFileName(file)}] 异常: {ex.Message}");
                    failed++;
                }
            }

            logger.ZLogInformation($"全部结束: 成功 {succeeded} 个文件, 失败 {failed} 个, 共转发 {totalForwarded} 条消息 (转发评论: {forwardComments})");
            return failed == 0 ? 0 : 1;
        });

        return await root.Parse(args).InvokeAsync();

        async Task<(long chatId, TdApi.MessageTopic? topic)> ResolveTargetChatAsync(
            TdlForwardService service, TdClient client, ILogger logger, string targetLink)
        {
            var privateMatch = Regex.Match(targetLink, @"t\.me/c/(\d+)/(\d+)", RegexOptions.IgnoreCase);
            if (privateMatch.Success)
            {
                long internalId = long.Parse(privateMatch.Groups[1].Value);
                int topicMessageId = int.Parse(privateMatch.Groups[2].Value);
                long chatId = -(1_000_000_000_000L + internalId);

                var chat = await client.GetChatAsync(chatId);
                logger.ZLogInformation($"目标: [[{chat.Title}]] ChatId={chatId} 话题消息={topicMessageId}");

                // 校验话题存在, 不存在会抛 TdException
                await client.GetForumTopicAsync(chatId, topicMessageId);
                var topic = new TdApi.MessageTopic.MessageTopicForum { ForumTopicId = topicMessageId };
                return (chatId, topic);
            }

            bool isInvite = Regex.IsMatch(targetLink,
                @"(?:t\.me|telegram\.me)/(?:\+|joinchat/)", RegexOptions.IgnoreCase);
            if (isInvite)
            {
                long chatId;
                try
                {
                    var invite = await client.CheckChatInviteLinkAsync(targetLink);
                    chatId = invite.ChatId;
                    logger.ZLogInformation($"邀请链接: [[{invite.Title}]] ChatId={chatId}");

                    if (chatId == 0)
                    {
                        logger.ZLogInformation($"尚未加入 [[{invite.Title}]], 正在加入...");
                        var joinResult = await client.JoinChatByInviteLinkAsync(targetLink);
                        if (joinResult is TdApi.ChatJoinResult.ChatJoinResultSuccess joinSuccess)
                        {
                            chatId = joinSuccess.ChatId;
                        }
                        else if (joinResult is TdApi.ChatJoinResult.ChatJoinResultRequestSent)
                        {
                            logger.ZLogError($"已提交加入申请, 需管理员审批后重试: {invite.Title}");
                            return (0, null);
                        }
                        else
                        {
                            logger.ZLogError($"加入失败: {joinResult.DataType}");
                            return (0, null);
                        }
                    }
                }
                catch (TdException ex)
                {
                    logger.ZLogError($"邀请链接处理失败: {ex.Error.Code} {ex.Error.Message}");
                    return (0, null);
                }

                var chat = await client.GetChatAsync(chatId);
                logger.ZLogInformation($"目标: [[{chat.Title}]] ChatId={chatId}");
                return (chatId, null);
            }

            long resolved = await service.ResolveTargetLinkAsync(targetLink);
            if (resolved == 0)
            {
                logger.ZLogError($"无法解析目标链接: {targetLink}");
                return (0, null);
            }

            var targetChat = await client.GetChatAsync(resolved);
            logger.ZLogInformation($"目标: [[{targetChat.Title}]] ChatId={resolved}");
            return (resolved, null);
        }

        async Task<(long chatId, List<long> messageIds)> ResolveMessagesAsync(
            TdClient client, List<string> urls, Dictionary<string, (long ChatId, long MessageId)> cache,
            ILogger logger, CancellationToken ct)
        {
            long chatId = 0;
            var ids = new List<long>();

            foreach (string url in urls)
            {
                if (!cache.TryGetValue(url, out var hit))
                {
                    try
                    {
                        var linkInfo = await client.GetMessageLinkInfoAsync(url);
                        if (linkInfo.Message == null)
                        {
                            logger.ZLogWarning($"消息链接未关联到消息: {url}");
                            continue;
                        }

                        hit = (linkInfo.Message.ChatId, linkInfo.Message.Id);
                        cache[url] = hit;
                    }
                    catch (TdException ex)
                    {
                        logger.ZLogWarning($"解析消息链接失败: {url} ({ex.Error.Code} {ex.Error.Message})");
                        continue;
                    }

                    await Task.Delay(200, ct);
                }

                if (chatId == 0)
                {
                    chatId = hit.ChatId;
                }
                else if (hit.ChatId != chatId)
                {
                    logger.ZLogWarning($"跳过其他聊天中的消息: {url}");
                    continue;
                }

                ids.Add(hit.MessageId);
            }

            return (chatId, ids.Distinct().OrderBy(id => id).ToList());
        }

        async Task<List<long>> ScanMessagesByTagAsync(
            TdClient client, long chatId, string tag, int limit, ILogger logger, CancellationToken ct)
        {
            string needle = "#" + tag.Trim().TrimStart('#');
            var ids = new List<long>();
            long fromMessageId = 0;
            int scanned = 0;
            int stalled = 0;

            for (int page = 0; page < 5000; page++)
            {
                TdApi.Messages history;
                try
                {
                    history = await client.GetChatHistoryAsync(chatId, fromMessageId, 0, 100, false);
                }
                catch (TdException ex) when (ex.Error.Code == 429)
                {
                    int retryAfter = TdlEnv.ParseRetryAfter(ex);
                    logger.ZLogWarning($"读取历史触发频率限制, 等待 {retryAfter} 秒...");
                    await Task.Delay(retryAfter * 1000, ct);
                    continue;
                }

                var messages = history.Messages_ ?? [];
                if (messages.Length == 0)
                {
                    // 刚加入频道时服务端历史可能尚未就绪, 短暂重试
                    if (stalled++ < 3)
                    {
                        await Task.Delay(2000, ct);
                        continue;
                    }
                    break;
                }

                foreach (var message in messages)
                {
                    scanned++;
                    if (GetMessageText(message.Content)?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        ids.Add(message.Id);
                    }
                }

                if (limit > 0 && scanned >= limit) break;

                long oldestId = messages.Min(m => m.Id);
                if (oldestId == fromMessageId || oldestId <= 1)
                {
                    if (stalled++ < 3)
                    {
                        await Task.Delay(2000, ct);
                        continue;
                    }
                    break;
                }

                stalled = 0;
                fromMessageId = oldestId;
                await Task.Delay(300, ct);
            }

            var ordered = ids.Distinct().OrderBy(id => id).ToList();
            logger.ZLogInformation($"扫描 {scanned} 条消息, 匹配 {needle} 的 {ordered.Count} 条");
            return ordered;
        }

        string? GetMessageText(TdApi.MessageContent? content)
        {
            return content switch
            {
                TdApi.MessageContent.MessageText t => t.Text?.Text,
                TdApi.MessageContent.MessagePhoto p => p.Caption?.Text,
                TdApi.MessageContent.MessageVideo v => v.Caption?.Text,
                TdApi.MessageContent.MessageAudio a => a.Caption?.Text,
                TdApi.MessageContent.MessageDocument d => d.Caption?.Text,
                TdApi.MessageContent.MessageVoiceNote vn => vn.Caption?.Text,
                TdApi.MessageContent.MessageAnimation ani => ani.Caption?.Text,
                _ => null
            };
        }

        string BuildDbPath(string dataDir, long sourceChatId, string topicName)
        {
            // 按 源聊天+目标话题 隔离去重记录, 避免不同话题之间互相跳过
            string safeName = Regex.Replace(topicName, @"[\\/:*?""<>|\s]+", "_").Trim('_');
            if (string.IsNullOrEmpty(safeName)) safeName = "topic";
            return Path.Combine(dataDir, $"forward-{sourceChatId}-{safeName}.db");
        }

        async Task<Dictionary<string, int>?> LoadTopicsAsync(TdClient client, long chatId, ILogger logger)
        {
            try
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int offsetDate = 0;
                long offsetMessageId = 0;
                int offsetTopicId = 0;
                int totalCount = 0;

                // 分页拉取全部话题，避免超过 100 个话题后重复创建
                for (int page = 0; page < 100; page++)
                {
                    var result = await client.GetForumTopicsAsync(chatId, "", 0, false, false, offsetDate, offsetMessageId, offsetTopicId, 100);
                    totalCount = result.TotalCount;
                    foreach (var topic in result.Topics)
                    {
                        map[topic.Info.Name.Trim()] = topic.Info.ForumTopicId;
                    }

                    if (result.Topics.Length == 0 || map.Count >= totalCount
                        || (result.NextOffsetDate == offsetDate
                            && result.NextOffsetMessageId == offsetMessageId
                            && result.NextOffsetForumTopicId == offsetTopicId))
                    {
                        break;
                    }

                    offsetDate = result.NextOffsetDate;
                    offsetMessageId = result.NextOffsetMessageId;
                    offsetTopicId = result.NextOffsetForumTopicId;
                }

                logger.ZLogInformation($"目标论坛话题 ({totalCount}): {string.Join(" | ", map.Keys)}");
                return map;
            }
            catch (TdException ex)
            {
                logger.ZLogError($"读取论坛话题失败: {ex.Error.Code} {ex.Error.Message}");
                return null;
            }
        }

        async Task<TdApi.MessageTopic?> FindOrCreateTopicAsync(
            TdClient client, long chatId, string name, Dictionary<string, int> topicCache, ILogger logger)
        {
            string key = name.Trim();

            if (topicCache.TryGetValue(key, out int existingId))
            {
                logger.ZLogInformation($"话题已存在: [[{key}]] ForumTopicId={existingId}");
                return new TdApi.MessageTopic.MessageTopicForum { ForumTopicId = existingId };
            }

            logger.ZLogInformation($"话题不存在, 新建: [[{key}]]");
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var created = await client.CreateForumTopicAsync(
                        chatId, key, false, new TdApi.ForumTopicIcon { Color = 0x6FB9F0, CustomEmojiId = 0 });

                    topicCache[key] = created.ForumTopicId;
                    logger.ZLogInformation($"新建话题成功: [[{created.Name}]] ForumTopicId={created.ForumTopicId}");
                    return new TdApi.MessageTopic.MessageTopicForum { ForumTopicId = created.ForumTopicId };
                }
                catch (TdException ex) when (ex.Error.Code == 429 && attempt <= 5)
                {
                    int retryAfter = TdlEnv.ParseRetryAfter(ex);
                    logger.ZLogWarning($"新建话题触发频率限制 (第{attempt}次)，等待 {retryAfter} 秒后重试...");
                    await Task.Delay(retryAfter * 1000);
                }
            }
        }

        void PrintGroups(List<TdApi.Message> messages, List<long> requestedIds, ILogger logger)
        {
            var foundIds = messages.Select(m => m.Id).ToHashSet();
            var missing = requestedIds.Where(id => !foundIds.Contains(id)).ToList();

            var groups = new List<List<TdApi.Message>>();
            foreach (var msg in messages.OrderBy(m => m.Id))
            {
                if (groups.Count > 0 && msg.MediaAlbumId != 0 && groups[^1][0].MediaAlbumId == msg.MediaAlbumId)
                {
                    groups[^1].Add(msg);
                }
                else
                {
                    groups.Add([msg]);
                }
            }

            var withReplyInfo = messages.Where(m => m.InteractionInfo?.ReplyInfo != null).ToList();
            long replyCount = withReplyInfo.Sum(m => m.InteractionInfo!.ReplyInfo.ReplyCount);

            logger.ZLogInformation($"源消息 {messages.Count} 条, 分组 {groups.Count} 组, 缺失 {missing.Count} 条");
            if (missing.Count > 0)
            {
                logger.ZLogWarning($"缺失消息 ID: {string.Join(",", missing)}");
            }
            logger.ZLogInformation($"可读取评论数的消息 {withReplyInfo.Count} 条, 评论合计 {replyCount} 条");

            foreach (var group in groups)
            {
                var label = group[0].MediaAlbumId != 0 ? $"相册:{group[0].MediaAlbumId}" : "单条";
                var replies = group.Sum(m => m.InteractionInfo?.ReplyInfo?.ReplyCount ?? 0);
                logger.ZLogInformation($"  {label} 消息 {group[0].Id}~{group[^1].Id} 数量={group.Count} 评论={replies}");
            }
        }
    }
}

public class TagExport
{
    public string Tag { get; set; } = "";
    public int Count { get; set; }
    public List<TagMessage> Messages { get; set; } = [];
}

public class TagMessage
{
    public long Id { get; set; }
    public string? Url { get; set; }
}
