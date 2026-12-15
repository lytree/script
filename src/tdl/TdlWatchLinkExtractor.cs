#!/usr/bin/env dotnet

#:include Modules/TdlJsonRuntime.cs
#:include Modules/TdlJsonEventLoop.cs

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*

// ============================================================================
// TdlWatchLinkExtractor.cs — 从频道消息中提取「点击观看完整内容」访问链接
//
// 用法:
//   dotnet run src/tdl/TdlWatchLinkExtractor.cs -- --link https://t.me/jingji021/18144 [--output xxx.json]
//
// 说明:
//   从起始消息（含）一直拉到频道最新消息，提取以下来源的链接：
//     1. 消息文本实体中的 URL / 文本超链接
//     2. 内联键盘按钮 URL
//     3. 链接预览 (link_preview_options.url)
//   优先保留文本包含「点击观看完整内容」的消息，可用 --all 输出全部含链接消息。
// ============================================================================

using System.CommandLine;
using System.Text;
using System.Text.Json;
using Spectre.Console;
using TdLib;
using static TdlJsonRuntime;

var optionLink = new Option<string>("--link") { Required = true, Description = "起始消息链接，如 https://t.me/jingji021/18144" };
var optionOutput = new Option<string?>("--output") { Description = "输出 JSON 路径 (默认 data/tdl/watch-links/<chat>_<msgId>.json)" };
var optionAll = new Option<bool>("--all") { DefaultValueFactory = _ => false, Description = "输出所有含链接消息 (默认只保留含「点击观看完整内容」的消息)" };
var optionMax = new Option<int>("--max-messages") { DefaultValueFactory = _ => 0, Description = "最多扫描消息数, 0=全部" };

var root = new RootCommand("从 Telegram 频道消息中提取「点击观看完整内容」访问链接");
root.Options.Add(optionLink);
root.Options.Add(optionOutput);
root.Options.Add(optionAll);
root.Options.Add(optionMax);

var p = root.Parse(args);
var link = p.GetValue(optionLink)!;
var outputArg = p.GetValue(optionOutput);
var allLinks = p.GetValue(optionAll);
var maxMessages = Math.Max(0, p.GetValue(optionMax));

var (channelName, linkMessageId) = ParseTelegramLink(link);
LogInfo($"目标频道: @{channelName}，链接中的消息号: {linkMessageId}");

using var client = new TdJsonClient();
client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":2}");
var state = new EventLoop(client);
state.Start();

try
{
    if (!InitTdlib(state)) return 2;
    var authState = await WaitForReadyAsync(state);
    if (authState != "Ready")
    {
        LogErr("未能进入 Ready 状态: " + authState);
        return 1;
    }

    long chatId;
    long startMessageId;
    var linkInfo = await state.RpcAsync("{\"@type\":\"getMessageLinkInfo\",\"url\":\"" + link + "\"}", 30);
    using (var ld = JsonDocument.Parse(linkInfo))
    {
        if (ld.RootElement.GetProperty("@type").GetString() == "error")
        {
            LogErr("解析消息链接失败: " + linkInfo);
            return 1;
        }
        var messageEl = ld.RootElement.GetProperty("message");
        chatId = ReadLong(messageEl.GetProperty("chat_id"));
        startMessageId = ReadLong(messageEl.GetProperty("id"));
    }
    LogInfo($"链接解析结果: ChatId={chatId}，起始消息 Id={startMessageId}");

    var chatInfo = await state.RpcAsync("{\"@type\":\"getChat\",\"chat_id\":" + chatId + "}", 30);
    using var cd = JsonDocument.Parse(chatInfo);
    var chatTitle = cd.RootElement.GetProperty("title").GetString() ?? "";
    LogInfo($"频道: [{chatTitle}] ChatId={chatId}");

    var messages = await FetchMessages(state, chatId, startMessageId, maxMessages);
    LogInfo($"扫描到 {messages.Count} 条消息 (消息 Id >= {startMessageId})");

    var items = new List<WatchLinkItem>();
    foreach (var msg in messages)
    {
        var item = BuildItem(msg);
        if (item.Links.Count == 0) continue;
        if (!allLinks && !item.Matched) continue;
        items.Add(item);
    }

    items = items.OrderBy(i => i.MessageId).ToList();
    LogInfo($"命中 {items.Count} 条含链接消息");

    outputArg ??= Path.Combine("data", "tdl", "watch-links", $"{channelName}_{startMessageId}.json");
    var dir = Path.GetDirectoryName(outputArg);
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    var export = new WatchLinkExport
    {
        ChatId = chatId,
        ChatTitle = chatTitle,
        Channel = channelName,
        StartMessageId = startMessageId,
        ExportTime = DateTime.UtcNow,
        ScannedMessages = messages.Count,
        Items = items
    };
    await File.WriteAllTextAsync(outputArg, JsonSerializer.Serialize(export, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));

    AnsiConsole.WriteLine();
    foreach (var item in items)
    {
        AnsiConsole.MarkupLine($"[cyan]#{item.MessageId}[/] {item.Date:yyyy-MM-dd HH:mm} [grey]{item.Text.Replace("\n", " ").EscapeMarkup()}[/]");
        foreach (var l in item.Links) AnsiConsole.MarkupLine($"    [green]{l.Url.EscapeMarkup()}[/] [grey]({l.Source})[/]");
    }
    AnsiConsole.WriteLine();
    LogInfo("已保存: " + outputArg);
}
finally
{
    state.Stop();
}

return 0;

// ─────────────────────────────────────────────────────────────────────────────

static (string Channel, long MessageId) ParseTelegramLink(string url)
{
    var uri = new Uri(url);
    var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 2 || !long.TryParse(parts[1], out var id))
        throw new ArgumentException("链接格式应为 https://t.me/<channel>/<messageId>");
    return (parts[0], id);
}

static async Task<List<JsonElement>> FetchMessages(EventLoop state, long chatId, long startMessageId, int maxMessages)
{
    var result = new List<JsonElement>();
    long fromMessageId = 0;
    int fetched = 0;

    while (true)
    {
        var req = "{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
                  ",\"from_message_id\":" + fromMessageId + ",\"offset\":0,\"limit\":100,\"only_local\":false}";
        var resp = await state.RpcAsync(req, 60);
        using var doc = JsonDocument.Parse(resp);
        if (doc.RootElement.GetProperty("@type").GetString() == "error")
        {
            LogErr("getChatHistory 失败: " + resp);
            break;
        }

        var arr = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.Clone()).ToList();
        if (arr.Count == 0) break;

        bool reachedStart = false;
        foreach (var m in arr)
        {
            var id = ReadLong(m.GetProperty("id"));
            fetched++;
            if (id < startMessageId)
            {
                reachedStart = true;
                break;
            }
            result.Add(m);
        }

        LogInfo($"拉取 {arr.Count} 条，累计 {result.Count}，当前最小 Id={ReadLong(arr[^1].GetProperty("id"))}");

        if (reachedStart) break;
        if (maxMessages > 0 && fetched >= maxMessages) break;

        var next = ReadLong(arr[^1].GetProperty("id"));
        if (next == fromMessageId) break;
        fromMessageId = next;
        await Task.Delay(300);
    }

    return result;
}

static WatchLinkItem BuildItem(JsonElement msg)
{
    var id = ReadLong(msg.GetProperty("id"));
    var date = DateTimeOffset.FromUnixTimeSeconds(ReadLong(msg.GetProperty("date"))).LocalDateTime;
    var content = msg.GetProperty("content");
    var text = ExtractText(content);
    var matched = text.Contains("点击观看完整内容", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("完整内容", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("点击观看", StringComparison.OrdinalIgnoreCase);

    var links = new List<WatchLink>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    void Add(string? url, string source)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        url = url.Trim();
        if (!seen.Add(url)) return;
        links.Add(new WatchLink { Url = url, Source = source });
    }

    // 1. 文本实体
    if (content.TryGetProperty("text", out var textObj) && textObj.ValueKind == JsonValueKind.Object &&
        textObj.TryGetProperty("entities", out var entities))
    {
        foreach (var e in entities.EnumerateArray())
        {
            if (!e.TryGetProperty("type", out var typeEl)) continue;
            var t = typeEl.GetProperty("@type").GetString();
            if (t == "textEntityTypeUrl")
            {
                var offset = ReadInt(e.GetProperty("offset"));
                var length = ReadInt(e.GetProperty("length"));
                Add(SubstringByUtf16(text, offset, length), "text-url");
            }
            else if (t == "textEntityTypeTextUrl" && typeEl.TryGetProperty("url", out var u))
            {
                Add(u.GetString(), "text-text-url");
            }
        }
    }

    // 2. 链接预览
    if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("link_preview_options", out var lpo) &&
        lpo.ValueKind == JsonValueKind.Object && lpo.TryGetProperty("url", out var lpUrl))
    {
        Add(lpUrl.GetString(), "link-preview");
    }

    // 3. 内联键盘按钮
    if (msg.TryGetProperty("reply_markup", out var markup) && markup.ValueKind == JsonValueKind.Object &&
        markup.GetProperty("@type").GetString() == "replyMarkupInlineKeyboard" &&
        markup.TryGetProperty("rows", out var rows))
    {
        foreach (var row in rows.EnumerateArray())
        {
            foreach (var button in row.EnumerateArray())
            {
                if (!button.TryGetProperty("type", out var bt)) continue;
                if (bt.GetProperty("@type").GetString() == "inlineKeyboardButtonTypeUrl" &&
                    bt.TryGetProperty("url", out var bu))
                {
                    Add(bu.GetString(), "button");
                }
            }
        }
    }

    return new WatchLinkItem
    {
        MessageId = id,
        Date = date,
        Text = text,
        Matched = matched,
        Links = links
    };
}

static string ExtractText(JsonElement content)
{
    if (content.ValueKind != JsonValueKind.Object) return "";
    if (content.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.Object &&
        t.TryGetProperty("text", out var inner))
        return inner.GetString() ?? "";
    if (content.TryGetProperty("caption", out var c) && c.ValueKind == JsonValueKind.Object &&
        c.TryGetProperty("text", out var cap))
        return cap.GetString() ?? "";
    return "";
}

static string SubstringByUtf16(string s, int offset, int length)
{
    if (offset < 0 || length <= 0 || offset >= s.Length) return "";
    return s.Substring(offset, Math.Min(length, s.Length - offset));
}

public class WatchLinkExport
{
    public long ChatId { get; set; }
    public string ChatTitle { get; set; } = "";
    public string Channel { get; set; } = "";
    public long StartMessageId { get; set; }
    public DateTime ExportTime { get; set; }
    public int ScannedMessages { get; set; }
    public List<WatchLinkItem> Items { get; set; } = [];
}

public class WatchLinkItem
{
    public long MessageId { get; set; }
    public DateTime Date { get; set; }
    public string Text { get; set; } = "";
    public bool Matched { get; set; }
    public List<WatchLink> Links { get; set; } = [];
}

public class WatchLink
{
    public string Url { get; set; } = "";
    public string Source { get; set; } = "";
}
