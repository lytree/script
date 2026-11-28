// ============================================================================
// TdlMediaFindStartCommand.cs — TdlMedia.cs 的 find-start 子命令
//
// 原文件: src/tdl/TdlFindStart.cs（列出聊天中的 /start 命令消息）
// 由 TdlMedia.cs 通过 #:include 引入，不单独运行。
// ============================================================================

using System.Text.Json;
using TdLib;
using static TdlJsonRuntime;

public static class TdlMediaFindStartCommand
{
    public static async Task<int> RunAsync(TdJsonClient client, string[] args)
    {
        var state = new EventLoop(client);
        state.Start();

        if (!InitTdlib(state, warnWhenMessageDbOff: true)) return 0;

        await WaitForStateAsync(state, "Ready", 60);

        // 搜索 /start 命令
        var searchReq = "{\"@type\":\"searchChatMessages\",\"chat_id\":" + 0 + ",\"query\":\"/start\",\"from_message_id\":0,\"offset\":0,\"limit\":1000,\"filter\":null}";
        var result = await state.RpcAsync(searchReq, 30);
        using var doc = JsonDocument.Parse(result);
        if (doc.RootElement.GetProperty("@type").GetString() == "error")
        {
            Console.Error.WriteLine("[ERROR] " + result);
            Environment.Exit(1);
            return 0;
        }

        var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Console.WriteLine($"找到 {msgs.Count} 条 /start 命令:");
        foreach (var m in msgs)
        {
            var id = ReadLong(m.GetProperty("id"));
            var date = ReadLong(m.GetProperty("date"));
            var dt = DateTimeOffset.FromUnixTimeSeconds(date).ToLocalTime();
            var content = m.GetProperty("content");
            var text = "";
            if (content.TryGetProperty("text", out var t) && t.TryGetProperty("text", out var tt))
                text = tt.GetString() ?? "";
            Console.WriteLine($"  msg_id={id}  {dt:yyyy-MM-dd HH:mm:ss}  text={text}");
        }

        state.Stop();
        return 0;
    }
}
