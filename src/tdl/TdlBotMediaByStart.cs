#!/usr/bin/env dotnet

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*

#:include Modules/TdlJsonRuntime.cs
#:include Modules/TdlJsonEventLoop.cs
#:include Modules/BotMedia/BotMediaModels.cs
#:include Modules/BotMedia/BotMediaPipeline.cs
#:include Modules/BotMedia/BotMediaHttpServer.cs

// ============================================================================
// TdlBotMediaByStart.cs — 下载指定 bot / 聊天的全部媒体, 并按 /start 命令 (或指定文本) 分组落盘
//
// 一次性完成三件事 (不需要 TdlMediaIndex + TdlMediaDownloader + TdlSessionGroup 三连):
//   1. 拉取聊天全部历史消息 (getChatHistory, 走服务端, 不依赖本地消息库)
//   2. 以「我方发出的 /start」为切分点, 或用 --split-text 指定任意文本消息作切分点, 把消息流切成语义会话段
//   3. 按段下载媒体, 直接写入 <out>/0001_start_20261125_215500/ 之类的目录
//
// 用法:
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --dry-run
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat https://t.me/c/123456/551 --split-text 拿资源
//
// 示例:
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat https://t.me/haoren004_bot --concurrency 6
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --types Photo,Video
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --no-proxy
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat https://t.me/c/123456/551 --split-text 拿资源 --from-message 551 --dry-run
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --output data/tdl/by-start   # 增量: 已下载过的自动跳过
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --include-downloaded          # 强制全量重下
//
// 运行时 HTTP API (多进程共享同一个 TDLib 会话, 避免多个进程抢 ~/.tdl/db):
//   dotnet run src/tdl/TdlBotMediaByStart.cs -- --serve --port 8788 [--max-jobs 1]
//   任务默认进同步队列: 一次只跑一个, 按提交顺序排队; --max-jobs N (N>1) 才并行
//   想在同一个请求里等到下载结束: POST /jobs 里加 "wait": true, 响应直接返回最终快照
//   curl http://127.0.0.1:8788/health
//   curl "http://127.0.0.1:8788/chats?q=jijizhiijia_bot"
//   curl -X POST http://127.0.0.1:8788/preview -d "{\"chat\":\"@haoren004_bot\"}"
//   curl -X POST http://127.0.0.1:8788/jobs -d "{\"chat\":\"@haoren004_bot\",\"types\":\"Photo,Video\"}"
//   curl -X POST http://127.0.0.1:8788/jobs -d "{\"chat\":\"@x_bot\",\"segmentFrom\":0,\"segmentTo\":120}"
//   curl http://127.0.0.1:8788/jobs/<jobId>
//   curl http://127.0.0.1:8788/jobs/<jobId>/files
// ============================================================================

using System.Collections.Concurrent;
using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Spectre.Console;
using TdLib;
using static TdlJsonRuntime;

await Main(args);

async Task Main(string[] args)
{
    // System.CommandLine 会把 "@xxx" 当成响应文件, 这里先把 @username 转成 t.me 链接形式
    args = args.Select(a => a.Length > 1 && a[0] == '@' ? "https://t.me/" + a[1..] : a).ToArray();
    var optChat = new Option<string?>("--chat") { Description = "目标: t.me 链接 / @username / ChatId (--serve 模式下可省略)" };
    var optServe = new Option<bool>("--serve") { Description = "启动常驻 HTTP 运行时 API, 供多个进程提交/查询下载任务" };
    var optPort = new Option<int>("--port") { DefaultValueFactory = _ => 8788, Description = "HTTP API 监听端口 (仅绑定 127.0.0.1)" };
    var optMaxJobs = new Option<int>("--max-jobs") { DefaultValueFactory = _ => 1, Description = "同时执行的下载任务数上限: 1(默认)=同步队列, 任务按提交顺序逐个跑; >1 才并行" };
    var optOutput = new Option<string?>("--output") { Description = "输出根目录 (默认 data/tdl/by-start/<chatId>; 相对路径按项目根目录解析, 不是进程 CWD)" };
    var optConcurrency = new Option<int>("--concurrency") { DefaultValueFactory = _ => 4, Description = "并发下载数 (1-16)" };
    var optTypes = new Option<string?>("--types") { Description = "只下载指定类型, 逗号分隔 (Photo,Video,Document,Animation,Audio,VoiceNote,VideoNote); 默认全部" };
    var optMax = new Option<int>("--max") { DefaultValueFactory = _ => 0, Description = "最多下载 N 个文件 (0=全部)" };
    var optMaxMessages = new Option<int>("--max-messages") { DefaultValueFactory = _ => 0, Description = "最多拉取 N 条历史消息 (0=全部)" };
    var optDryRun = new Option<bool>("--dry-run") { Description = "只拉取并列出分组方案, 不下载" };
    var optOverwrite = new Option<bool>("--overwrite") { Description = "已存在的目标文件也重新下载" };
    var optPriority = new Option<int>("--priority") { DefaultValueFactory = _ => 16, Description = "TDLib 下载优先级 (1-32)" };
    var optNoProxy = new Option<bool>("--no-proxy") { Description = "不使用代理, 直连 Telegram" };
    var optProxy = new Option<string?>("--proxy") { Description = "代理 host:port (默认取 env tdl_proxy, 否则 127.0.0.1:7897)" };
    var optNoMeta = new Option<bool>("--no-meta") { Description = "不写 _meta.json / _summary.json" };
    var optSplitText = new Option<string[]>("--split-text") { Description = "以包含/匹配该文本的消息为分割点 (可重复指定; 不填则按我方 /start)" };
    var optSplitMode = new Option<string>("--split-mode") { DefaultValueFactory = _ => "start", Description = "--split-text 的匹配方式: start(前缀, 默认) / contains(包含) / regex(正则)" };
    var optFromMessage = new Option<string?>("--from-message") { Description = "只处理该消息及其之后的内容: 消息 ID 或 t.me 消息链接" };
    var optIncludeDownloaded = new Option<bool>("--include-downloaded") { Description = "连此前已下载过的消息一起重下 (默认按「消息 ID + 大小」跳过, 不论文件落在哪个段目录)" };

    var root = new RootCommand("下载 bot/聊天的全部媒体, 并按 /start 命令 (或指定文本) 分组到独立目录");
    root.Options.Add(optChat);
    root.Options.Add(optServe);
    root.Options.Add(optPort);
    root.Options.Add(optMaxJobs);
    root.Options.Add(optOutput);
    root.Options.Add(optConcurrency);
    root.Options.Add(optTypes);
    root.Options.Add(optMax);
    root.Options.Add(optMaxMessages);
    root.Options.Add(optDryRun);
    root.Options.Add(optOverwrite);
    root.Options.Add(optPriority);
    root.Options.Add(optNoProxy);
    root.Options.Add(optProxy);
    root.Options.Add(optNoMeta);
    root.Options.Add(optSplitText);
    root.Options.Add(optSplitMode);
    root.Options.Add(optFromMessage);
    root.Options.Add(optIncludeDownloaded);

    if (args.Length == 0 || args.Any(a => a is "-h" or "--help" or "-?" or "/?" or "help"))
    {
        BotMediaPipeline.PrintUsage(root);
        return;
    }

    var p = root.Parse(args);
    if (p.Errors.Count > 0)
    {
        foreach (var e in p.Errors) LogErr(e.Message);
        BotMediaPipeline.PrintUsage(root);
        Environment.Exit(2);
        return;
    }

    var chatArg = p.GetValue(optChat);
    var serve = p.GetValue(optServe);
    var port = Math.Clamp(p.GetValue(optPort), 1, 65535);
    var maxJobs = Math.Clamp(p.GetValue(optMaxJobs), 1, 16);
    var outputArg = p.GetValue(optOutput);
    var concurrency = Math.Clamp(p.GetValue(optConcurrency), 1, 16);
    var typeFilter = BotMediaPipeline.ParseTypes(p.GetValue(optTypes));
    var maxFiles = Math.Max(0, p.GetValue(optMax));
    var maxMessages = Math.Max(0, p.GetValue(optMaxMessages));
    var dryRun = p.GetValue(optDryRun);
    var overwrite = p.GetValue(optOverwrite);
    var priority = Math.Clamp(p.GetValue(optPriority), 1, 32);
    var noProxy = p.GetValue(optNoProxy);
    var proxyArg = p.GetValue(optProxy);
    var noMeta = p.GetValue(optNoMeta);
    var splitTexts = (p.GetValue(optSplitText) ?? [])
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(s => s.Trim())
        .ToArray();
    var splitMode = (p.GetValue(optSplitMode) ?? "start").Trim().ToLowerInvariant();
    var fromMessageArg = p.GetValue(optFromMessage);
    var includeDownloaded = p.GetValue(optIncludeDownloaded);

    if (!serve && string.IsNullOrWhiteSpace(chatArg))
    {
        LogErr("缺少 --chat (或使用 --serve 启动 HTTP API)");
        BotMediaPipeline.PrintUsage(root);
        Environment.Exit(2);
        return;
    }

    if (typeFilter != null)
        LogInfo("类型过滤: " + string.Join(", ", typeFilter));

    // ── 1. 启动 TDLib ────────────────────────────────────────────
    using var client = new TdJsonClient();
    // TDLib 内部日志级别: 默认 0 静默; 排查连接/登录问题时可设 env tdl_tdlib_verbose=1~5
    var tdlibVerbose = int.TryParse(Environment.GetEnvironmentVariable("tdl_tdlib_verbose"), out var lv)
        ? Math.Clamp(lv, 0, 5) : 0;
    client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":" + tdlibVerbose + "}");

    var loop = new EventLoop(client);
    loop.Start();

    try
    {
        if (!InitTdlib(loop, noProxy, proxyArg)) return;

        // ── 1.5 HTTP 运行时 API 模式 ─────────────────────────────
        // 不要求事先登录: 服务常驻后由 /auth/* 端点自行完成登录 (手机号 / 验证码 / 二步密码 / QR / Bot Token),
        // 这样多进程调用方永远不需要碰 ~/.tdl/db, 也不会因互踢会话导致状态丢失。
        if (serve)
        {
            await BotMediaHttpServer.RunAsync(loop, port, outputArg, concurrency, overwrite, priority, noMeta, maxJobs);
            return;
        }

        // 走代理时首次建连 + 大库恢复偶尔会超过 90s, 给到 180s 再判失败
        var authState = await WaitForReadyAsync(loop, 180);
        if (authState != "Ready")
        {
            LogErr("未能进入 Ready 状态: " + authState);
            LogErr("会话可能已失效, 请先跑一次带交互登录的脚本 (如 TdlChat.cs) 完成登录");
            Environment.Exit(1);
            return;
        }

        var me = await loop.RpcAsync("{\"@type\":\"getMe\"}", 20);
        using (var md = JsonDocument.Parse(me))
        {
            if (md.RootElement.TryGetProperty("id", out var idEl))
                LogInfo($"已登录: {md.RootElement.GetProperty("first_name").GetString()} (@{BotMediaPipeline.TryStr(md.RootElement, "usernames")}) id={ReadLong(idEl)}");
        }

        // ── 2. 解析聊天 ──────────────────────────────────────────
        var (chatId, chatTitle) = await BotMediaPipeline.ResolveChatAsync(loop, chatArg!);
        if (chatId == 0)
        {
            LogErr("无法解析聊天: " + chatArg);
            Environment.Exit(1);
            return;
        }
        LogInfo($"目标聊天: {chatTitle} (ChatId={chatId})");

        // ── 2.5 起点消息 (可选) ──────────────────────────────────
        long fromMessageId = 0;
        if (!string.IsNullOrWhiteSpace(fromMessageArg))
        {
            if (long.TryParse(fromMessageArg, out var mid) && mid > 0)
            {
                fromMessageId = mid;
            }
            else
            {
                var li = await loop.RpcAsync(
                    "{\"@type\":\"getMessageLinkInfo\",\"url\":\"" + fromMessageArg.Replace("\"", "") + "\"}", 30);
                using var ld = JsonDocument.Parse(li);
                if (ld.RootElement.GetProperty("@type").GetString() != "error" &&
                    ld.RootElement.TryGetProperty("message", out var lm) && lm.ValueKind == JsonValueKind.Object)
                {
                    fromMessageId = ReadLong(lm.GetProperty("id"));
                }
                else
                {
                    LogErr("无法解析 --from-message: " + li);
                    Environment.Exit(2);
                    return;
                }
            }
            LogInfo($"起点消息: {fromMessageId} (更早的消息将被忽略)");
        }

        // 输出根目录先定下来: 后面「排除已下载」要扫它
        // 相对路径按项目根目录解析 (而非进程 CWD), 避免被下载到宿主安装目录下
        var outputRoot = BotMediaPaths.ResolveOutputRoot(outputArg, chatId);

        // ── 3. 拉取全部历史消息 ──────────────────────────────────
        LogInfo("拉取历史消息 (getChatHistory)...");
        var messages = await BotMediaPipeline.FetchHistoryAsync(loop, chatId, maxMessages);
        if (fromMessageId > 0)
        {
            messages = messages.Where(m => m.Id >= fromMessageId).ToList();
            LogInfo($"按起点消息过滤后: {messages.Count} 条");
        }
        LogInfo($"共拉取消息: {messages.Count} 条 (媒体 {messages.Count(m => m.Media != null)} 条)");

        if (messages.Count == 0)
        {
            LogErr("聊天内没有任何消息 (可能从未与该 bot 交互过)");
            Environment.Exit(1);
            return;
        }

        // ── 4. 切段: 指定文本锚点 或 我方 /start ─────────────────
        List<MessageInfo> anchors;
        string anchorKind;
        string previewTitle;

        if (splitTexts.Length > 0)
        {
            anchorKind = "text";
            if (splitMode is not ("start" or "contains" or "regex"))
            {
                LogErr($"--split-mode 只能是 start / contains / regex, 收到: {splitMode}");
                Environment.Exit(2);
                return;
            }
            previewTitle = $"按 [{string.Join(" / ", splitTexts)}] 分组预览 ({splitMode})";

            bool Hit(string pattern, string raw)
            {
                var text = raw.TrimStart();
                return splitMode switch
                {
                    "contains" => text.Contains(pattern, StringComparison.OrdinalIgnoreCase),
                    "regex" => System.Text.RegularExpressions.Regex.IsMatch(raw, pattern,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                    _ => text.StartsWith(pattern, StringComparison.OrdinalIgnoreCase),
                };
            }

            anchors = messages
                .Where(m => !string.IsNullOrWhiteSpace(m.Text) && splitTexts.Any(t => Hit(t, m.Text)))
                .ToList();

            if (anchors.Count == 0)
            {
                LogWarn($"未找到匹配「{string.Join(" / ", splitTexts)}」的消息, 全部媒体归入 single 段");
                anchors.Add(new MessageInfo { Id = 0, Date = DateTime.MinValue, Text = "single (implicit)" });
            }
            LogInfo($"找到「{string.Join(" / ", splitTexts)}」分割消息: {anchors.Count} 条");
        }
        else
        {
            anchorKind = "start";
            previewTitle = "按 /start 分组预览";
            anchors = messages
                .Where(m => m.IsOutgoing && m.Text.TrimStart().StartsWith("/start", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (anchors.Count == 0)
            {
                LogWarn("未找到 /start 命令, 全部媒体归入 single 段");
                anchors.Add(new MessageInfo { Id = 0, Date = DateTime.MinValue, Text = "/start (implicit)" });
            }
            LogInfo($"找到 /start 命令: {anchors.Count} 条");
        }

        var segments = BotMediaPipeline.BuildSegments(messages, anchors, typeFilter, anchorKind);

        // ── 4.5 排除此前已下载过的消息 ───────────────────────────
        // 按「消息 ID + 文件大小」在输出根目录里反查, 因此分段重新编号 / 换段目录 / 多段目录并存都不会重复下载。
        int alreadyDone = 0;
        if (!includeDownloaded)
        {
            var doneIndex = BotMediaPipeline.IndexDownloadedFiles(outputRoot);
            alreadyDone = BotMediaPipeline.RemoveDownloaded(segments, doneIndex);
            if (alreadyDone > 0)
                LogInfo($"已排除此前下载过的消息: {alreadyDone} 个" +
                        $" (扫描目录 {Path.GetFullPath(outputRoot)}, 索引 {doneIndex.Count} 个文件)");
            else if (doneIndex.Count > 0)
                LogInfo($"扫描到 {doneIndex.Count} 个已落盘文件, 但与本次待下载消息都不匹配 (无跳过)");
        }

        var totalFiles = segments.Sum(s => s.Items.Count);
        var totalBytes = segments.Sum(s => s.Items.Sum(i => i.Media!.Size));
        LogInfo($"切分结果: {segments.Count} 段 (空段 {segments.Count(s => s.Items.Count == 0)} 个), 待下载 {totalFiles} 个文件 / {FormatBytes(totalBytes)}");

        // ── 5. 预览 ──────────────────────────────────────────────
        BotMediaPipeline.PrintPreview(chatTitle, chatId, segments, previewTitle);

        if (dryRun)
        {
            AnsiConsole.MarkupLine("[yellow]Dry-run 模式, 未下载任何文件[/]");
            return;
        }

        if (totalFiles == 0)
        {
            LogWarn("没有可下载的文件, 退出");
            return;
        }

        // ── 6. 下载 ──────────────────────────────────────────────
        Directory.CreateDirectory(outputRoot);
        LogInfo("输出目录: " + Path.GetFullPath(outputRoot));

        if (maxFiles > 0)
        {
            // 只保留前 N 个文件 (按段顺序)
            int remain = maxFiles;
            foreach (var s in segments)
            {
                if (remain <= 0) { s.Items.Clear(); continue; }
                if (s.Items.Count > remain) s.Items = s.Items.Take(remain).ToList();
                remain -= s.Items.Count;
            }
            totalFiles = segments.Sum(s => s.Items.Count);
            LogInfo("按 --max 截断后: " + totalFiles + " 个文件");
        }

        var stats = await BotMediaPipeline.DownloadAllAsync(loop, segments, outputRoot, concurrency, overwrite, priority, totalFiles);

        // ── 7. 元数据 ────────────────────────────────────────────
        if (!noMeta)
            await BotMediaPipeline.WriteMetaAsync(outputRoot, chatId, chatTitle, chatArg!, segments, stats);

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold green]完成[/]").LeftJustified());
        AnsiConsole.MarkupLine("聊天:       [cyan]" + chatTitle.EscapeMarkup() + "[/] (" + chatId + ")");
        AnsiConsole.MarkupLine("会话段:     [green]" + segments.Count(s => s.Items.Count > 0) + "[/] 非空 / [grey]" +
                               segments.Count(s => s.Items.Count == 0) + "[/] 空");
        AnsiConsole.MarkupLine("下载成功:   [green]" + stats.Completed + "[/]");
        AnsiConsole.MarkupLine("已存在跳过: [yellow]" + stats.Skipped + "[/]");
        AnsiConsole.MarkupLine("失败:       [red]" + stats.Failed + "[/]");
        AnsiConsole.MarkupLine("总大小:     [yellow]" + FormatBytes(stats.Bytes) + "[/]");
        AnsiConsole.MarkupLine("耗时:       [grey]" + stats.Elapsed.ToString(@"hh\:mm\:ss") + "[/]");
        AnsiConsole.MarkupLine("输出目录:   [green]" + Path.GetFullPath(outputRoot) + "[/]");
        AnsiConsole.WriteLine();

        if (stats.Failed > 0) Environment.Exit(1);
    }
    finally
    {
        loop.Stop();
    }
}
