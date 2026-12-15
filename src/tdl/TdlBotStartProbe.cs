#!/usr/bin/env dotnet

#:include Modules/TdlJsonRuntime.cs
#:include Modules/TdlJsonEventLoop.cs

#:package TDLib@*
#:package tdlib.native@*
#:package tdlib.native.win-x64@*

// 临时诊断脚本：向 bot 发送 /start <payload>，并把机器人回复的原始内容打印出来
// 用法: dotnet run src/tdl/TdlBotStartProbe.cs -- "https://t.me/jinjai021_bot?start=folder_xxx"

using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using static TdlJsonRuntime;

if (args.Length < 1)
{
    LogErr("用法: dotnet run src/tdl/TdlBotStartProbe.cs -- <bot-start-url>");
    return 2;
}

var uri = new Uri(args[0]);
var botName = uri.AbsolutePath.Trim('/');
var payload = System.Web.HttpUtility.ParseQueryString(uri.Query)["start"] ?? "";
if (string.IsNullOrWhiteSpace(botName) || string.IsNullOrWhiteSpace(payload))
{
    LogErr("无效的 bot start 链接");
    return 2;
}

using var client = new TdJsonClient();
client.Send("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":1}");
var state = new EventLoop(client);
state.Start();

try
{
    if (!InitTdlib(state, warnWhenMessageDbOff: false)) return 2;
    var auth = await WaitForReadyAsync(state);
    if (auth != "Ready") { LogErr("未进入 Ready: " + auth); return 1; }

    var search = await state.RpcAsync("{\"@type\":\"searchPublicChat\",\"username\":\"" + botName + "\"}", 30);
    using var sd = JsonDocument.Parse(search);
    if (sd.RootElement.GetProperty("@type").GetString() == "error")
    {
        LogErr("找不到 bot: " + search);
        return 1;
    }
    var chatId = ReadLong(sd.RootElement.GetProperty("id"));
    LogInfo($"bot @{botName} chatId={chatId} payload={payload}");

    var before = await state.RpcAsync("{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
        ",\"from_message_id\":0,\"offset\":0,\"limit\":1,\"only_local\":false}", 30);
    long lastId = 0;
    using (var bd = JsonDocument.Parse(before))
        if (bd.RootElement.GetProperty("messages").GetArrayLength() > 0)
            lastId = ReadLong(bd.RootElement.GetProperty("messages")[0].GetProperty("id"));

    var send = new JsonObject
    {
        ["@type"] = "sendMessage",
        ["chat_id"] = chatId,
        ["input_message_content"] = new JsonObject
        {
            ["@type"] = "inputMessageText",
            ["text"] = new JsonObject
            {
                ["@type"] = "formattedText",
                ["text"] = "/start " + payload,
                ["entities"] = new JsonArray()
            }
        }
    };
    var sendResp = await state.RpcAsync(send.ToJsonString(), 30);
    using (var sr = JsonDocument.Parse(sendResp))
        if (sr.RootElement.GetProperty("@type").GetString() == "error")
        {
            LogErr("发送失败: " + sendResp);
            return 1;
        }

    var seen = new HashSet<long>();
    var deadline = DateTime.UtcNow.AddSeconds(25);
    while (DateTime.UtcNow < deadline)
    {
        var hist = await state.RpcAsync("{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
            ",\"from_message_id\":0,\"offset\":0,\"limit\":30,\"only_local\":false}", 30);
        using (var hd = JsonDocument.Parse(hist))
        {
            if (hd.RootElement.GetProperty("@type").GetString() != "error")
            {
                foreach (var m in hd.RootElement.GetProperty("messages").EnumerateArray())
                {
                    var id = ReadLong(m.GetProperty("id"));
                    if (id <= lastId || !seen.Add(id)) continue;
                    if (m.TryGetProperty("is_outgoing", out var io) && io.ValueKind == JsonValueKind.True) continue;
                    LogInfo($"--- 回复 id={id} ---");
                    if (m.TryGetProperty("reply_markup", out var rm) && rm.ValueKind != JsonValueKind.Null)
                    {
                        LogInfo("reply_markup:");
                        Console.WriteLine(rm.GetRawText());
                    }
                    Console.WriteLine(m.TryGetProperty("content", out var c) ? c.GetRawText() : "(no content)");
                }
            }
        }
        await Task.Delay(1500);
    }
    LogInfo("探测结束");
}
finally
{
    state.Stop();
}

return 0;
