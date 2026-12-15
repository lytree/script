#!/usr/bin/env dotnet

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*
#:package System.CommandLine@*
#:package Spectre.Console@*

#:include Modules/TdlJsonRuntime.cs
#:include Modules/TdlJsonEventLoop.cs
#:include Modules/BotMedia/BotMediaModels.cs
#:include Modules/BotMedia/BotMediaPipeline.cs

// ============================================================================
// TmpRecoverMessages.cs — 按消息 ID 精确探测 / 补下媒体
// 用于排查「下载超时」后被历史窗口淘汰、常规重跑补不到的消息
//
// 用法:
//   dotnet run src/tdl/TmpRecoverMessages.cs -- --chat https://t.me/jingji0213_bot --ids 96241451008,96242499584
//   dotnet run src/tdl/TmpRecoverMessages.cs -- --chat https://t.me/jingji0213_bot --ids ... --download
// ============================================================================

using System.CommandLine;
using System.Text.Json;
using TdLib;
using static TdlJsonRuntime;

await Main(args);

async Task Main(string[] args)
{
    var optChat = new Option<string>("--chat") { Description = "目标聊天 (t.me 链接 / ChatId)" };
    var optIds = new Option<string>("--ids") { Description = "消息 ID 列表, 逗号分隔" };
    var optDownload = new Option<bool>("--download") { Description = "对存在的消息直接下载其媒体" };
    var optOutput = new Option<string?>("--output") { Description = "下载根目录 (默认 data/tdl/by-start/<chatId>)" };
    var optConcurrency = new Option<int>("--concurrency") { DefaultValueFactory = _ => 2 };

    var root = new RootCommand("按消息 ID 探测 / 补下媒体");
    root.Options.Add(optChat);
    root.Options.Add(optIds);
    root.Options.Add(optDownload);
    root.Options.Add(optOutput);
    root.Options.Add(optConcurrency);

    var p = root.Parse(args);
    if (p.Errors.Count > 0)
    {
        foreach (var e in p.Errors) LogErr(e.Message);
        Environment.Exit(2);
        return;
    }

    var chatArg = p.GetValue(optChat);
    var idsRaw = p.GetValue(optIds);
    if (string.IsNullOrWhiteSpace(chatArg) || string.IsNullOrWhiteSpace(idsRaw))
    {
        LogErr("需要 --chat 与 --ids");
        Environment.Exit(2);
        return;
    }

    var ids = idsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(s => long.Parse(s)).ToArray();
    var download = p.GetValue(optDownload);
    var concurrency = Math.Clamp(p.GetValue(optConcurrency), 1, 8);

    using var client = new TdJsonClient();
    client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":0}");
    var loop = new EventLoop(client);
    loop.Start();

    if (!InitTdlib(loop, false, null)) return;
    var st = await WaitForReadyAsync(loop, 180);
    if (st != "Ready") { LogErr("未能进入 Ready: " + st); Environment.Exit(1); return; }

    var (chatId, chatTitle) = await BotMediaPipeline.ResolveChatAsync(loop, chatArg);
    if (chatId == 0) { LogErr("无法解析聊天: " + chatArg); Environment.Exit(1); return; }
    LogInfo("目标聊天: " + chatTitle + " (ChatId=" + chatId + ")");

    var outputRoot = BotMediaPaths.ResolveOutputRoot(p.GetValue(optOutput), chatId);
    var jobs = new List<DownloadJob>();
    int ok = 0, missing = 0, noMedia = 0;

    foreach (var id in ids)
    {
        var resp = await loop.RpcAsync("{\"@type\":\"getMessage\",\"chat_id\":" + chatId + ",\"message_id\":" + id + "}", 25);
        using var d = JsonDocument.Parse(resp);
        var el = d.RootElement;

        if (el.GetProperty("@type").GetString() == "error")
        {
            var code = el.TryGetProperty("code", out var c) ? c.GetInt32() : 0;
            var msg = el.TryGetProperty("message", out var m) ? (m.GetString() ?? "") : "";
            LogWarn("[" + id + "] 不存在 (code=" + code + " " + msg + ")");
            missing++;
            continue;
        }

        ok++;
        var date = DateTimeOffset.FromUnixTimeSeconds(el.GetProperty("date").GetInt64()).LocalDateTime;
        var caption = ProbeUtil.ExtractCaption(el);
        var media = ProbeUtil.ExtractMedia(el);
        if (media == null)
        {
            noMedia++;
            LogWarn("[" + id + "] 存在但无媒体 | " + date.ToString("yyyy-MM-dd HH:mm") + " | 文字: " + caption);
            continue;
        }
        LogInfo("[" + id + "] 存在: " + media.Type + " size=" + media.Size + " ext=" + media.Ext
                + " | " + date.ToString("yyyy-MM-dd HH:mm") + " | 文字: " + caption);

        var dir = Path.Combine(outputRoot, "0000_recovered_" + date.ToString("yyyyMMdd"));
        var name = "001_" + date.ToString("yyyyMMdd_HHmmss") + "_" + id + (string.IsNullOrEmpty(media.Ext) ? ".bin" : media.Ext);
        jobs.Add(new DownloadJob(Path.Combine(dir, name), media, id, date));
    }

    LogInfo("探测结果: 存在 " + ok + " / 不存在 " + missing + " / 无媒体 " + noMedia);

    if (download && jobs.Count > 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(jobs[0].TargetPath)!);
        var stats = new DownloadStats { Total = jobs.Count, PlannedBytes = jobs.Sum(j => j.Media.Size) };
        await BotMediaPipeline.RunJobsAsync(loop, jobs, concurrency, false, 16, stats);
        LogInfo("补下结果: 成功 " + stats.Completed + " / 失败 " + stats.Failed + " / " + stats.Bytes + " bytes");
        foreach (var j in jobs) LogInfo("  -> " + j.TargetPath);
    }
}

public static class ProbeUtil
{
    /// <summary>取消息文字 / 媒体 caption。</summary>
    public static string ExtractCaption(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out var content)) return "";
        if (content.TryGetProperty("caption", out var cap) && cap.TryGetProperty("text", out var t1))
            return (t1.GetString() ?? "").Replace('\n', ' ');
        if (content.TryGetProperty("text", out var t2) && t2.TryGetProperty("text", out var t3))
            return (t3.GetString() ?? "").Replace('\n', ' ');
        return "";
    }

    /// <summary>从 getMessage 结果提取主媒体。</summary>
    public static MediaInfo? ExtractMedia(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out var content)) return null;
        if (!content.TryGetProperty("@type", out var typeEl)) return null;
        var type = typeEl.GetString() ?? "";

        string mediaType, ext;
        JsonElement inner;
        switch (type)
        {
            case "messagePhoto":
                inner = content.GetProperty("photo");
                mediaType = "Photo"; ext = ".jpg"; break;
            case "messageVideo":
                inner = content.GetProperty("video");
                mediaType = "Video"; ext = ".mp4"; break;
            case "messageAnimation":
                inner = content.GetProperty("animation");
                mediaType = "Animation"; ext = ".mp4"; break;
            case "messageAudio":
                inner = content.GetProperty("audio");
                mediaType = "Audio"; ext = ".mp3"; break;
            case "messageVoiceNote":
                inner = content.GetProperty("voice_note");
                mediaType = "VoiceNote"; ext = ".ogg"; break;
            case "messageVideoNote":
                inner = content.GetProperty("video_note");
                mediaType = "VideoNote"; ext = ".mp4"; break;
            case "messageDocument":
                inner = content.GetProperty("document");
                mediaType = "Document"; ext = ".bin"; break;
            default:
                return null;
        }

        if (!inner.TryGetProperty("file", out var file)) return null;
        var fileId = file.TryGetProperty("id", out var fid) ? fid.GetInt32() : 0;
        var size = file.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        if (fileId <= 0) return null;

        return new MediaInfo
        {
            Type = mediaType,
            FileId = fileId,
            Size = size,
            Ext = ext,
        };
    }
}
