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
// TdlWatchMediaDownloader.cs — 逐条访问「点击观看完整内容」链接并下载媒体
//
// 输入是 TdlWatchLinkExtractor.cs 生成的 JSON。每条链接形如：
//   https://t.me/<bot>?start=<payload>
// 脚本会向对应 bot 发送 /start <payload>，等待机器人回传媒体消息，
// 把媒体逐个下载到本地，一条链接（一个文件夹）下载完后再处理下一条。
//
// 用法:
//   dotnet run src/tdl/TdlWatchMediaDownloader.cs -- --links <json> [--output <dir>]
//   dotnet run src/tdl/TdlWatchMediaDownloader.cs -- --test <url> [--output <dir>]
//
// 选项:
//   --links     TdlWatchLinkExtractor 生成的 JSON 路径
//   --test      只处理单条 bot start 链接（用于验证）
//   --output    下载根目录 (默认 data/tdl/watch-downloads/<channel>)
//   --limit     最多处理多少条链接 (0=全部)
//   --wait      单条链接等待机器人回复的最长秒数 (默认 90)
//   --delay     两条链接之间的间隔毫秒 (默认 3000)
//   --start     从第 N 条链接开始 (1-based，用于断点续跑)
//
// 断点续跑: 输出目录下会维护 progress.json，已完成的链接不会重复下载。
// ============================================================================

using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using TdLib;
using static TdlJsonRuntime;

var optionLinks = new Option<string?>("--links") { Description = "TdlWatchLinkExtractor 生成的 JSON" };
var optionTest = new Option<string?>("--test") { Description = "只处理单条 bot start 链接" };
var optionOutput = new Option<string?>("--output") { Description = "显式指定某个 bot 会话的拆分根目录 (覆盖 --by-start-root/<chatId>)" };
var optionByStartRoot = new Option<string>("--by-start-root") { DefaultValueFactory = _ => Path.Combine("data", "tdl", "by-start"), Description = "TDL 按 start 拆分的根目录 (默认 data/tdl/by-start)" };
var optionLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 0, Description = "最多处理链接数, 0=全部" };
var optionWait = new Option<int>("--wait") { DefaultValueFactory = _ => 90, Description = "单条链接等待机器人回复的最长秒数" };
var optionDelay = new Option<int>("--delay") { DefaultValueFactory = _ => 3000, Description = "两条链接之间的间隔(ms)" };
var optionStart = new Option<int>("--start") { DefaultValueFactory = _ => 1, Description = "从第 N 条链接开始 (1-based)" };

var root = new RootCommand("逐条访问「点击观看完整内容」链接并下载媒体");
root.Options.Add(optionLinks);
root.Options.Add(optionTest);
root.Options.Add(optionOutput);
root.Options.Add(optionByStartRoot);
root.Options.Add(optionLimit);
root.Options.Add(optionWait);
root.Options.Add(optionDelay);
root.Options.Add(optionStart);

var p = root.Parse(args);
var linksPath = p.GetValue(optionLinks);
var testLink = p.GetValue(optionTest);
var outputRoot = p.GetValue(optionOutput);
var byStartRoot = p.GetValue(optionByStartRoot);
var limit = Math.Max(0, p.GetValue(optionLimit));
var waitSec = Math.Max(10, p.GetValue(optionWait));
var delayMs = Math.Max(0, p.GetValue(optionDelay));
var startIndex = Math.Max(1, p.GetValue(optionStart));

if (linksPath == null && testLink == null)
{
    LogErr("需要 --links 或 --test 参数");
    return 2;
}

// 构建待处理列表
var jobs = new List<WatchJob>();
string channel = "test";
if (testLink != null)
{
    jobs.Add(new WatchJob { MessageId = 0, Date = DateTime.Now, Url = testLink, Title = "test" });
}
else
{
    if (!File.Exists(linksPath))
    {
        LogErr("链接 JSON 不存在: " + linksPath);
        return 1;
    }
    using var jd = JsonDocument.Parse(await File.ReadAllTextAsync(linksPath));
    var rootEl = jd.RootElement;
    channel = rootEl.TryGetProperty("Channel", out var ch) ? ch.GetString() ?? "channel" : "channel";
    foreach (var item in rootEl.GetProperty("Items").EnumerateArray())
    {
        var msgId = ReadLong(item.GetProperty("MessageId"));
        var date = DateTime.TryParse(item.GetProperty("Date").GetString(), out var d) ? d : DateTime.Now;
        var text = item.TryGetProperty("Text", out var t) ? t.GetString() ?? "" : "";
        foreach (var l in item.GetProperty("Links").EnumerateArray())
        {
            var url = l.GetProperty("Url").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (!url.Contains("?start=", StringComparison.OrdinalIgnoreCase)) continue;
            jobs.Add(new WatchJob { MessageId = msgId, Date = date, Url = url, Title = text });
        }
    }
}

// 同一条链接只处理一次（保留最早的消息 Id）
jobs = jobs.GroupBy(j => j.Url, StringComparer.OrdinalIgnoreCase)
           .Select(g => g.OrderBy(j => j.MessageId).First())
           .OrderBy(j => j.MessageId)
           .ThenBy(j => j.Date)
           .ToList();

// 进度状态固定放在 watch-downloads 下，与输出目录解耦
var stateRoot = Path.Combine("data", "tdl", "watch-downloads", channel);
Directory.CreateDirectory(stateRoot);
var progressPath = Path.Combine(stateRoot, "progress.json");
var progress = LoadProgress(progressPath);

// 已下载台账：按链接 URL 记录，跨运行/跨进度文件都能去重
Directory.CreateDirectory(byStartRoot);
var ledgerPath = Path.Combine(byStartRoot, "_downloaded.json");
var ledger = LoadLedger(ledgerPath);
var seeded = SeedLedgerFromMeta(byStartRoot, ledger);
if (seeded > 0) SaveLedger(ledgerPath, ledger);

var pending = jobs.Skip(startIndex - 1)
    .Where(j => !progress.Completed.Contains(j.MessageId) && !ledger.ContainsKey(j.Url))
    .ToList();
if (limit > 0) pending = pending.Take(limit).ToList();

LogInfo($"总链接 {jobs.Count} 条，已完成 {progress.Completed.Count} 条，台账已记录 {ledger.Count} 条，本次待处理 {pending.Count} 条");
if (pending.Count == 0) return 0;

using var client = new TdJsonClient();
client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":1}");
var state = new EventLoop(client);
state.Start();

try
{
    if (!InitTdlib(state, warnWhenMessageDbOff: true)) return 2;
    var auth = await WaitForReadyAsync(state);
    if (auth != "Ready")
    {
        LogErr("未能进入 Ready 状态: " + auth);
        return 1;
    }

    var botChatCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    int jobIndex = 0;

    foreach (var job in pending)
    {
        jobIndex++;
        LogInfo($"[{jobIndex}/{pending.Count}] 处理消息 #{job.MessageId} {job.Url}");

        try
        {
            var result = await ProcessOneAsync(state, botChatCache, job, byStartRoot, outputRoot, waitSec);
            if (result.Success)
            {
                progress.Completed.Add(job.MessageId);
                ledger[job.Url] = new DownloadedEntry
                {
                    Url = job.Url,
                    MessageId = job.MessageId,
                    SegmentDir = result.SegmentDir ?? "",
                    FileCount = result.MediaCount,
                    TotalBytes = result.Bytes,
                    CompletedAt = DateTime.UtcNow
                };
                SaveLedger(ledgerPath, ledger);
                LogInfo($"[{jobIndex}/{pending.Count}] 完成，媒体 {result.MediaCount} 个，共 {FormatBytes(result.Bytes)}");
            }
            else
            {
                progress.Failed.Add(job.MessageId);
                LogWarn($"[{jobIndex}/{pending.Count}] 未获取到媒体: {result.Message}");
            }
            SaveProgress(progressPath, progress);
        }
        catch (Exception ex)
        {
            progress.Failed.Add(job.MessageId);
            SaveProgress(progressPath, progress);
            LogErr($"[{jobIndex}/{pending.Count}] 异常: {ex.Message}");
        }

        if (jobIndex < pending.Count && delayMs > 0)
            await Task.Delay(delayMs);
    }

    AnsiConsole.WriteLine();
    LogInfo($"全部处理完毕。成功 {progress.Completed.Count}，失败 {progress.Failed.Count}");
    LogInfo("输出根目录: " + Path.GetFullPath(outputRoot ?? byStartRoot));
}
finally
{
    state.Stop();
}

return 0;

// ─────────────────────────────────────────────────────────────────────────────

static async Task<ProcessResult> ProcessOneAsync(
    EventLoop state,
    Dictionary<string, long> botChatCache,
    WatchJob job,
    string byStartRoot,
    string? explicitOutput,
    int waitSec)
{
    var parsed = ParseBotLink(job.Url);
    if (parsed == null) return new ProcessResult(false, 0, 0, "链接不是 bot start 链接");

    var (botName, payload) = parsed.Value;

    if (!botChatCache.TryGetValue(botName, out var chatId))
    {
        var search = await state.RpcAsync("{\"@type\":\"searchPublicChat\",\"username\":\"" + botName + "\"}", 30);
        using var sd = JsonDocument.Parse(search);
        if (sd.RootElement.GetProperty("@type").GetString() == "error")
            return new ProcessResult(false, 0, 0, "找不到 bot @" + botName);
        chatId = ReadLong(sd.RootElement.GetProperty("id"));
        botChatCache[botName] = chatId;
    }

    // 记录发送前的最后一条消息
    var lastIdBefore = await GetLatestMessageIdAsync(state, chatId);

    var sendJson = new JsonObject
    {
        ["@type"] = "sendMessage",
        ["chat_id"] = chatId,
        ["message_thread_id"] = 0,
        ["reply_to"] = null,
        ["options"] = null,
        ["reply_markup"] = null,
        ["input_message_content"] = new JsonObject
        {
            ["@type"] = "inputMessageText",
            ["text"] = new JsonObject
            {
                ["@type"] = "formattedText",
                ["text"] = "/start " + payload,
                ["entities"] = new JsonArray()
            },
            ["link_preview_options"] = null,
            ["clear_draft"] = false
        }
    };

    var sendResp = await state.RpcAsync(sendJson.ToJsonString(), 30);
    using (var sd = JsonDocument.Parse(sendResp))
    {
        if (sd.RootElement.GetProperty("@type").GetString() == "error")
            return new ProcessResult(false, 0, 0, "发送 /start 失败: " + sendResp);
    }

    // 轮询机器人回复，直到出现「发送完毕」并且安静 2 秒，或超时
    var replies = new List<JsonElement>();
    var seen = new HashSet<long>();
    var deadline = DateTime.UtcNow.AddSeconds(waitSec);
    var lastNewAt = DateTime.UtcNow;
    bool sawCompletion = false;

    while (DateTime.UtcNow < deadline)
    {
        var hist = await state.RpcAsync("{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
            ",\"from_message_id\":0,\"offset\":0,\"limit\":50,\"only_local\":false}", 30);
        using var hd = JsonDocument.Parse(hist);
        if (hd.RootElement.GetProperty("@type").GetString() == "error")
        {
            await Task.Delay(1000);
            continue;
        }

        foreach (var m in hd.RootElement.GetProperty("messages").EnumerateArray())
        {
            var id = ReadLong(m.GetProperty("id"));
            if (id <= lastIdBefore || !seen.Add(id)) continue;
            if (m.TryGetProperty("is_outgoing", out var io) && io.ValueKind == JsonValueKind.True) continue;

            var clone = m.Clone();
            replies.Add(clone);
            lastNewAt = DateTime.UtcNow;

            var text = ExtractMessageText(clone);
            if (text.Contains("发送完毕", StringComparison.OrdinalIgnoreCase))
                sawCompletion = true;
        }

        if (sawCompletion && (DateTime.UtcNow - lastNewAt).TotalSeconds >= 2) break;
        await Task.Delay(1000);
    }

    replies = replies.OrderBy(r => ReadLong(r.GetProperty("id"))).ToList();
    var media = replies.Where(r => PickMedia(r) != null).ToList();
    LogInfo($"  机器人回复 {replies.Count} 条，媒体 {media.Count} 个");

    if (media.Count == 0)
        return new ProcessResult(false, 0, 0, "机器人回复中没有媒体");

    var chatRoot = explicitOutput ?? Path.Combine(byStartRoot, chatId.ToString());
    Directory.CreateDirectory(chatRoot);

    var label = "start_" + (job.MessageId > 0 ? job.Date : DateTime.Now).ToString("yyyyMMdd_HHmmss");
    var segIndex = GetNextSegmentIndex(chatRoot);
    var dirName = $"{segIndex:D4}_{label}";
    var targetDir = Path.Combine(chatRoot, dirName);
    Directory.CreateDirectory(targetDir);

    int mediaIndex = 0;
    long totalBytes = 0;
    var fileMetas = new List<JsonObject>();
    foreach (var msg in media)
    {
        mediaIndex++;
        var picked = PickMedia(msg);
        if (picked == null) continue;
        var (fileId, ext, suggestedName) = picked.Value;

        var baseName = string.IsNullOrWhiteSpace(suggestedName)
            ? mediaIndex.ToString("D2") + ext
            : SanitizeFileName(suggestedName);
        var fileName = mediaIndex.ToString("D3") + "_" + baseName;
        var targetPath = Path.Combine(targetDir, fileName);
        if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
        {
            var existingSize = new FileInfo(targetPath).Length;
            totalBytes += existingSize;
            fileMetas.Add(BuildFileMeta(msg, fileName, existingSize));
            continue;
        }

        LogInfo($"  下载 {mediaIndex}/{media.Count}: fileId={fileId} -> {fileName}");
        var localPath = await DownloadFileAsync(state, fileId, TimeSpan.FromMinutes(15));
        if (localPath == null)
        {
            LogWarn($"  fileId={fileId} 下载失败或超时");
            continue;
        }

        File.Copy(localPath, targetPath, true);
        var size = new FileInfo(targetPath).Length;
        totalBytes += size;
        fileMetas.Add(BuildFileMeta(msg, fileName, size));
        LogInfo($"  完成: {FormatBytes(size)}");
    }

    if (fileMetas.Count == 0)
    {
        // 全部下载失败时不保留空段目录
        try { Directory.Delete(targetDir); } catch { }
    }
    else
    {
        var meta = new JsonObject
        {
            ["Index"] = segIndex,
            ["Label"] = label,
            ["StartMessageId"] = job.MessageId,
            ["StartDate"] = job.Date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["EndDate"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["FileCount"] = fileMetas.Count,
            ["Photos"] = fileMetas.Count(f => (string?)f["Type"] == "Photo"),
            ["Videos"] = fileMetas.Count(f => (string?)f["Type"] == "Video"),
            ["TotalBytes"] = totalBytes,
            ["SourceUrl"] = job.Url,
            ["Files"] = new JsonArray(fileMetas.Select(f => (JsonNode)f).ToArray())
        };
        await File.WriteAllTextAsync(
            Path.Combine(targetDir, "_meta.json"),
            meta.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
    }

    LogInfo($"  输出段: {dirName}");
    return new ProcessResult(fileMetas.Count > 0, fileMetas.Count, totalBytes, "ok", targetDir);
}

static int GetNextSegmentIndex(string chatRoot)
{
    int max = -1;
    foreach (var dir in Directory.EnumerateDirectories(chatRoot))
    {
        var name = Path.GetFileName(dir);
        if (name.Length >= 5 && name[4] == '_' &&
            int.TryParse(name.AsSpan(0, 4), out var n) && n > max)
            max = n;
    }
    return max + 1;
}

static JsonObject BuildFileMeta(JsonElement message, string fileName, long size)
{
    var meta = new JsonObject
    {
        ["MessageId"] = message.TryGetProperty("id", out var id) ? ReadLong(id) : 0,
        ["Date"] = message.TryGetProperty("date", out var dtVal)
            ? DateTimeOffset.FromUnixTimeSeconds(ReadLong(dtVal)).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
            : "",
        ["FileName"] = fileName,
        ["Size"] = size
    };

    if (!message.TryGetProperty("content", out var content))
    {
        meta["Type"] = "Other";
        return meta;
    }

    var type = content.GetProperty("@type").GetString();
    string kind;
    string? mime = null;
    string? origName = null;
    switch (type)
    {
        case "messageVideo":
            kind = "Video";
            var v = content.GetProperty("video");
            mime = v.TryGetProperty("mime_type", out var vm) ? vm.GetString() : null;
            origName = v.TryGetProperty("file_name", out var vn) ? vn.GetString() : null;
            break;
        case "messageAnimation":
            kind = "Animation";
            var a = content.GetProperty("animation");
            mime = a.TryGetProperty("mime_type", out var am) ? am.GetString() : null;
            origName = a.TryGetProperty("file_name", out var an) ? an.GetString() : null;
            break;
        case "messageDocument":
            kind = "Document";
            var d = content.GetProperty("document");
            mime = d.TryGetProperty("mime_type", out var dm) ? dm.GetString() : null;
            origName = d.TryGetProperty("file_name", out var dn) ? dn.GetString() : null;
            break;
        case "messagePhoto":
            kind = "Photo";
            break;
        case "messageAudio":
            kind = "Audio";
            var au = content.GetProperty("audio");
            mime = au.TryGetProperty("mime_type", out var aum) ? aum.GetString() : null;
            origName = au.TryGetProperty("file_name", out var aun) ? aun.GetString() : null;
            break;
        case "messageVideoNote":
            kind = "VideoNote";
            break;
        default:
            kind = "Other";
            break;
    }
    meta["Type"] = kind;
    meta["MimeType"] = mime;
    meta["OriginalName"] = origName;
    return meta;
}

static (string Bot, string Payload)? ParseBotLink(string url)
{
    try
    {
        var uri = new Uri(url);
        var bot = uri.AbsolutePath.Trim('/');
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var payload = query["start"];
        if (string.IsNullOrWhiteSpace(bot) || string.IsNullOrWhiteSpace(payload)) return null;
        return (bot, payload);
    }
    catch
    {
        return null;
    }
}

static async Task<long> GetLatestMessageIdAsync(EventLoop state, long chatId)
{
    var resp = await state.RpcAsync("{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
        ",\"from_message_id\":0,\"offset\":0,\"limit\":1,\"only_local\":false}", 30);
    using var doc = JsonDocument.Parse(resp);
    if (doc.RootElement.GetProperty("@type").GetString() == "error") return 0;
    var arr = doc.RootElement.GetProperty("messages");
    return arr.GetArrayLength() > 0 ? ReadLong(arr[0].GetProperty("id")) : 0;
}

static async Task<string?> DownloadFileAsync(EventLoop state, int fileId, TimeSpan timeout)
{
    var dl = await state.RpcAsync("{\"@type\":\"downloadFile\",\"file_id\":" + fileId +
        ",\"priority\":32,\"offset\":0,\"limit\":0,\"synchronous\":false}", 20);
    using (var dd = JsonDocument.Parse(dl))
    {
        if (dd.RootElement.GetProperty("@type").GetString() == "error")
        {
            LogErr("  downloadFile 失败: " + dl);
            return null;
        }
    }

    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.Elapsed < timeout)
    {
        var resp = await state.RpcAsync("{\"@type\":\"getFile\",\"file_id\":" + fileId + "}", 20);
        try
        {
            using var doc = JsonDocument.Parse(resp);
            if (doc.RootElement.GetProperty("@type").GetString() == "error") return null;
            if (doc.RootElement.TryGetProperty("local", out var local))
            {
                var completed = local.TryGetProperty("is_downloading_completed", out var done) &&
                                done.ValueKind == JsonValueKind.True;
                if (completed && local.TryGetProperty("path", out var pathEl) &&
                    pathEl.ValueKind == JsonValueKind.String)
                {
                    var path = pathEl.GetString();
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                }
            }
        }
        catch { }
        await Task.Delay(1000);
    }
    return null;
}

static (int FileId, string Ext, string? Name)? PickMedia(JsonElement message)
{
    try
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        var type = content.GetProperty("@type").GetString();
        switch (type)
        {
            case "messageVideo":
            {
                var v = content.GetProperty("video");
                var fid = ReadInt(v.GetProperty("video").GetProperty("id"));
                var name = v.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
                return (fid, ".mp4", string.IsNullOrWhiteSpace(name) ? null : name);
            }
            case "messageAnimation":
            {
                var a = content.GetProperty("animation");
                var fid = ReadInt(a.GetProperty("animation").GetProperty("id"));
                var name = a.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
                return (fid, ".mp4", string.IsNullOrWhiteSpace(name) ? null : name);
            }
            case "messageDocument":
            {
                var d = content.GetProperty("document");
                var fid = ReadInt(d.GetProperty("document").GetProperty("id"));
                var name = d.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
                var ext = Path.GetExtension(name);
                return (fid, string.IsNullOrWhiteSpace(ext) ? ".bin" : ext, name);
            }
            case "messagePhoto":
            {
                var sizes = content.GetProperty("photo").GetProperty("sizes").EnumerateArray().ToList();
                var largest = sizes.OrderByDescending(s => ReadInt(s.GetProperty("width"))).FirstOrDefault();
                if (largest.ValueKind == JsonValueKind.Undefined) return null;
                return (ReadInt(largest.GetProperty("photo").GetProperty("id")), ".jpg", null);
            }
            case "messageAudio":
            {
                var a = content.GetProperty("audio");
                var fid = ReadInt(a.GetProperty("audio").GetProperty("id"));
                var name = a.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
                var ext = Path.GetExtension(name);
                return (fid, string.IsNullOrWhiteSpace(ext) ? ".mp3" : ext, name);
            }
            case "messageVideoNote":
            {
                var vn = content.GetProperty("video_note");
                return (ReadInt(vn.GetProperty("video").GetProperty("id")), ".mp4", null);
            }
        }
    }
    catch { }
    return null;
}

static string ExtractMessageText(JsonElement message)
{
    if (!message.TryGetProperty("content", out var content)) return "";
    if (content.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.Object &&
        t.TryGetProperty("text", out var inner))
        return inner.GetString() ?? "";
    if (content.TryGetProperty("caption", out var c) && c.ValueKind == JsonValueKind.Object &&
        c.TryGetProperty("text", out var cap))
        return cap.GetString() ?? "";
    return "";
}

static string SanitizeFileName(string name)
{
    foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
    return name;
}

static ProgressData LoadProgress(string path)
{
    try
    {
        if (!File.Exists(path)) return new ProgressData();
        return JsonSerializer.Deserialize<ProgressData>(File.ReadAllText(path)) ?? new ProgressData();
    }
    catch
    {
        return new ProgressData();
    }
}

static void SaveProgress(string path, ProgressData data)
{
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    File.Move(tmp, path, true);
}

static Dictionary<string, DownloadedEntry> LoadLedger(string path)
{
    var ledger = new Dictionary<string, DownloadedEntry>(StringComparer.OrdinalIgnoreCase);
    try
    {
        if (!File.Exists(path)) return ledger;
        var parsed = JsonSerializer.Deserialize<Dictionary<string, DownloadedEntry>>(File.ReadAllText(path));
        if (parsed != null)
            foreach (var kv in parsed) ledger[kv.Key] = kv.Value;
    }
    catch { }
    return ledger;
}

static void SaveLedger(string path, Dictionary<string, DownloadedEntry> ledger)
{
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(ledger, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    File.Move(tmp, path, true);
}

// 从已有的 _meta.json 回填台账（含手工迁移进 by-start 的段）
static int SeedLedgerFromMeta(string byStartRoot, Dictionary<string, DownloadedEntry> ledger)
{
    if (!Directory.Exists(byStartRoot)) return 0;
    int added = 0;
    foreach (var chatDir in Directory.EnumerateDirectories(byStartRoot))
    {
        foreach (var segDir in Directory.EnumerateDirectories(chatDir))
        {
            var metaPath = Path.Combine(segDir, "_meta.json");
            if (!File.Exists(metaPath)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var r = doc.RootElement;
                if (!r.TryGetProperty("SourceUrl", out var su) || su.ValueKind != JsonValueKind.String) continue;
                var url = su.GetString();
                if (string.IsNullOrWhiteSpace(url) || ledger.ContainsKey(url)) continue;
                ledger[url] = new DownloadedEntry
                {
                    Url = url,
                    MessageId = r.TryGetProperty("StartMessageId", out var sm) ? ReadLong(sm) : 0,
                    SegmentDir = segDir,
                    FileCount = r.TryGetProperty("FileCount", out var fc) ? ReadInt(fc) : 0,
                    TotalBytes = r.TryGetProperty("TotalBytes", out var tb) ? ReadLong(tb) : 0,
                    CompletedAt = DateTime.UtcNow
                };
                added++;
            }
            catch { }
        }
    }
    return added;
}

// ─────────────────────────────────────────────────────────────────────────────

public class DownloadedEntry
{
    public string Url { get; set; } = "";
    public long MessageId { get; set; }
    public string SegmentDir { get; set; } = "";
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public DateTime CompletedAt { get; set; }
}

public class WatchJob
{
    public long MessageId { get; set; }
    public DateTime Date { get; set; }
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
}

public record ProcessResult(bool Success, int MediaCount, long Bytes, string Message, string? SegmentDir = null);

public class ProgressData
{
    public HashSet<long> Completed { get; set; } = [];
    public HashSet<long> Failed { get; set; } = [];
}
