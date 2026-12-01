// ============================================================================
// BotMediaPipeline.cs — TdlBotMediaByStart.cs 的拉取 / 切段 / 下载 / 元数据
//
// 由 TdlBotMediaByStart.cs 通过 #:include 引入，不单独运行。
// 只放类与静态方法，不能有 top-level 语句。
// ============================================================================

using System.CommandLine;
using System.Text.Json;
using Spectre.Console;
using static TdlJsonRuntime;

public static class BotMediaPipeline
{
    // ─────────────────────────────────────────────────────────────
    // TDLib 初始化 / 认证
    // ─────────────────────────────────────────────────────────────

    public static async Task<(long Id, string Title)> ResolveChatAsync(EventLoop loop, string input)
    {
        input = input.Trim();

        // 1. 纯数字 → ChatId
        if (long.TryParse(input, out var directId))
        {
            var chat = await loop.RpcAsync("{\"@type\":\"getChat\",\"chat_id\":" + directId + "}", 20);
            using var cd0 = JsonDocument.Parse(chat);
            if (cd0.RootElement.GetProperty("@type").GetString() != "error")
                return (directId, TryStr(cd0.RootElement, "title") ?? "unknown");
        }

        // 2. 提取 username → searchPublicChat
        var username = ExtractUsername(input);
        if (!string.IsNullOrEmpty(username))
        {
            var resp = await loop.RpcAsync("{\"@type\":\"searchPublicChat\",\"username\":\"" + username + "\"}", 30);
            using var d = JsonDocument.Parse(resp);
            if (d.RootElement.GetProperty("@type").GetString() != "error")
            {
                var id = ReadLong(d.RootElement.GetProperty("id"));
                var title = TryStr(d.RootElement, "title") ?? username;
                return (id, title);
            }
            LogWarn($"searchPublicChat 失败: {resp}");
        }

        // 3. 消息链接 (t.me/xxx/123)
        var li = await loop.RpcAsync("{\"@type\":\"getMessageLinkInfo\",\"url\":\"" + input.Replace("\"", "") + "\"}", 30);
        using (var d2 = JsonDocument.Parse(li))
        {
            if (d2.RootElement.GetProperty("@type").GetString() != "error" &&
                d2.RootElement.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.Object)
            {
                var cid = ReadLong(msg.GetProperty("chat_id"));
                var chat = await loop.RpcAsync("{\"@type\":\"getChat\",\"chat_id\":" + cid + "}", 20);
                using var cd = JsonDocument.Parse(chat);
                return (cid, TryStr(cd.RootElement, "title") ?? input);
            }
        }

        return (0, "");
    }

    private static string? ExtractUsername(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        if (input.StartsWith("@")) return input[1..].Trim();

        // 裸用户名 (HTTP API 里常这么传): jijizhiijia_bot
        if (!input.Contains('/') && System.Text.RegularExpressions.Regex.IsMatch(input, @"^[A-Za-z][A-Za-z0-9_]{3,31}$"))
            return input.Trim();

        var m = System.Text.RegularExpressions.Regex.Match(input,
            @"(?:https?:\/\/)?(?:t\.me|telegram\.me)\/(?<name>[^\/\?#]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var name = m.Groups["name"].Value;
        if (name.StartsWith("+") || name.Equals("joinchat", StringComparison.OrdinalIgnoreCase)) return null;
        // t.me/c/<id>/<msg> (私聊/私有超级群) 与 t.me/s/<name> (预览页) 不是用户名, 交给 getMessageLinkInfo 解析
        if (name.Equals("c", StringComparison.OrdinalIgnoreCase) || name.Equals("s", StringComparison.OrdinalIgnoreCase)) return null;
        return name;
    }

    // ─────────────────────────────────────────────────────────────
    // 历史消息拉取 (服务端, newest → oldest)
    // ─────────────────────────────────────────────────────────────

    public static async Task<List<MessageInfo>> FetchHistoryAsync(EventLoop loop, long chatId, int maxMessages)
    {
        var all = new List<MessageInfo>();
        long fromId = 0;
        int round = 0;

        while (true)
        {
            var req = "{\"@type\":\"getChatHistory\",\"chat_id\":" + chatId +
                      ",\"from_message_id\":" + fromId + ",\"offset\":0,\"limit\":100,\"only_local\":false}";
            var resp = await loop.RpcAsync(req, 60);

            using var doc = JsonDocument.Parse(resp);
            var rootEl = doc.RootElement;
            if (rootEl.GetProperty("@type").GetString() == "error")
            {
                LogErr("getChatHistory 失败: " + resp);
                break;
            }
            if (!rootEl.TryGetProperty("messages", out var arrEl)) break;

            var batch = arrEl.EnumerateArray().ToList();
            if (batch.Count == 0) break;

            foreach (var m in batch)
            {
                var mi = ParseMessage(m);
                if (mi != null) all.Add(mi);
            }
            round++;

            if (round % 10 == 0)
                AnsiConsole.MarkupLine($"  [grey]... 已拉取 {all.Count} 条[/]");

            if (maxMessages > 0 && all.Count >= maxMessages)
            {
                all = all.Take(maxMessages).ToList();
                break;
            }

            long lastId = batch[^1].TryGetProperty("id", out var lid) ? ReadLong(lid) : 0;
            if (lastId == 0 || lastId == fromId) break;
            fromId = lastId;

            await Task.Delay(120);
        }

        // 按时间正序 (同秒按 id)
        return all.OrderBy(m => m.Date).ThenBy(m => m.Id).ToList();
    }

    private static MessageInfo? ParseMessage(JsonElement m)
    {
        if (!m.TryGetProperty("id", out var idEl)) return null;

        var mi = new MessageInfo
        {
            Id = ReadLong(idEl),
            Date = DateTimeOffset.FromUnixTimeSeconds(ReadLong(m.GetProperty("date"))).UtcDateTime,
            IsOutgoing = m.TryGetProperty("is_outgoing", out var io) && io.ValueKind == JsonValueKind.True,
        };

        // 发送者 (新旧字段兼容)
        if (m.TryGetProperty("sender_id", out var sid) && sid.ValueKind == JsonValueKind.Object)
            mi.SenderUserId = sid.TryGetProperty("user_id", out var uid) ? ReadLong(uid) : 0;
        else if (m.TryGetProperty("sender_user_id", out var suid))
            mi.SenderUserId = ReadLong(suid);

        if (!m.TryGetProperty("content", out var content)) return mi;

        var contentType = content.GetProperty("@type").GetString() ?? "";

        if (contentType == "messageText")
        {
            mi.Text = GetFormattedText(content, "text");
            return mi;
        }

        mi.Media = ParseMedia(content, contentType);
        if (mi.Media != null)
            mi.Text = GetFormattedText(content, "caption");

        return mi;
    }

    private static MediaInfo? ParseMedia(JsonElement content, string contentType)
    {
        try
        {
            switch (contentType)
            {
                case "messagePhoto":
                {
                    var photo = content.GetProperty("photo");
                    if (!photo.TryGetProperty("sizes", out var sizes)) return null;
                    JsonElement best = default;
                    long bestArea = -1;
                    foreach (var s in sizes.EnumerateArray())
                    {
                        if (!s.TryGetProperty("photo", out _)) continue;
                        var area = (long)ReadInt(s, "width") * ReadInt(s, "height");
                        if (area > bestArea) { bestArea = area; best = s.Clone(); }
                    }
                    if (bestArea < 0) return null;
                    var pf = best.GetProperty("photo");
                    return new MediaInfo
                    {
                        Type = "Photo",
                        FileId = ReadInt(pf, "id"),
                        Size = ReadLong(pf, "size"),
                        Mime = "image/jpeg",
                        Ext = ".jpg",
                        Width = ReadInt(best, "width"),
                        Height = ReadInt(best, "height"),
                    };
                }
                case "messageVideo":
                {
                    var video = content.GetProperty("video");
                    var vf = video.GetProperty("video");
                    var mime = TryStr(vf, "mime_type") ?? "video/mp4";
                    return new MediaInfo
                    {
                        Type = "Video",
                        FileId = ReadInt(vf, "id"),
                        Size = ReadLong(vf, "size"),
                        Mime = mime,
                        Ext = PickExt(TryStr(vf, "file_name"), mime, ".mp4"),
                        FileName = TryStr(vf, "file_name"),
                        Width = ReadInt(video, "width"),
                        Height = ReadInt(video, "height"),
                        Duration = ReadInt(video, "duration"),
                    };
                }
                case "messageDocument":
                {
                    var document = content.GetProperty("document");
                    var df = document.GetProperty("document");
                    var mime = TryStr(df, "mime_type") ?? "application/octet-stream";
                    return new MediaInfo
                    {
                        Type = "Document",
                        FileId = ReadInt(df, "id"),
                        Size = ReadLong(df, "size"),
                        Mime = mime,
                        Ext = PickExt(TryStr(df, "file_name"), mime, ".bin"),
                        FileName = TryStr(df, "file_name"),
                    };
                }
                case "messageAnimation":
                {
                    var ani = content.GetProperty("animation");
                    var af = ani.GetProperty("animation");
                    var mime = TryStr(af, "mime_type") ?? "video/mp4";
                    return new MediaInfo
                    {
                        Type = "Animation",
                        FileId = ReadInt(af, "id"),
                        Size = ReadLong(af, "size"),
                        Mime = mime,
                        Ext = PickExt(TryStr(af, "file_name"), mime, ".mp4"),
                        FileName = TryStr(af, "file_name"),
                        Width = ReadInt(ani, "width"),
                        Height = ReadInt(ani, "height"),
                        Duration = ReadInt(ani, "duration"),
                    };
                }
                case "messageAudio":
                {
                    var audio = content.GetProperty("audio");
                    var af = audio.GetProperty("audio");
                    var mime = TryStr(af, "mime_type") ?? "audio/mpeg";
                    return new MediaInfo
                    {
                        Type = "Audio",
                        FileId = ReadInt(af, "id"),
                        Size = ReadLong(af, "size"),
                        Mime = mime,
                        Ext = PickExt(TryStr(af, "file_name"), mime, ".mp3"),
                        FileName = TryStr(af, "file_name"),
                        Duration = ReadInt(audio, "duration"),
                    };
                }
                case "messageVoiceNote":
                {
                    var vn = content.GetProperty("voice_note");
                    var vf = vn.GetProperty("voice_note");
                    return new MediaInfo
                    {
                        Type = "VoiceNote",
                        FileId = ReadInt(vf, "id"),
                        Size = ReadLong(vf, "size"),
                        Mime = "audio/ogg",
                        Ext = ".ogg",
                        Duration = ReadInt(vn, "duration"),
                    };
                }
                case "messageVideoNote":
                {
                    var vn = content.GetProperty("video_note");
                    var vf = vn.GetProperty("video_note");
                    return new MediaInfo
                    {
                        Type = "VideoNote",
                        FileId = ReadInt(vf, "id"),
                        Size = ReadLong(vf, "size"),
                        Mime = "video/mp4",
                        Ext = ".mp4",
                        Duration = ReadInt(vn, "duration"),
                        Width = ReadInt(vn, "length"),
                        Height = ReadInt(vn, "length"),
                    };
                }
                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static string GetFormattedText(JsonElement content, string field)
    {
        if (!content.TryGetProperty(field, out var ft)) return "";
        if (ft.ValueKind != JsonValueKind.Object) return "";
        return ft.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
    }

    // ─────────────────────────────────────────────────────────────
    // 分段
    // ─────────────────────────────────────────────────────────────

    /// <param name="anchorKind">"start" = 按我方 /start 切段; 其它值 = 按任意文本锚点切段 (目录名取锚点文本)。</param>
    public static List<Segment> BuildSegments(List<MessageInfo> messages, List<MessageInfo> starts, HashSet<string>? typeFilter, string anchorKind = "start")
    {
        var segs = new List<Segment>();
        var textAnchor = !string.Equals(anchorKind, "start", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < starts.Count; i++)
        {
            var from = starts[i].Date;
            var to = i + 1 < starts.Count ? starts[i + 1].Date : DateTime.MaxValue;

            var items = messages
                .Where(m => m.Media != null &&
                            m.Date >= from && m.Date < to &&
                            (typeFilter == null || typeFilter.Contains(m.Media.Type)))
                .ToList();

            segs.Add(new Segment
            {
                Index = i + 1,
                StartDate = from,
                EndDate = to,
                StartMessageId = starts[i].Id,
                StartArgs = textAnchor ? TrimForDisplay(starts[i].Text, 60) : ExtractStartArgs(starts[i].Text),
                Label = textAnchor ? AnchorLabel(starts[i].Text) : null,
                Items = items,
            });
        }

        // 第一个 /start (或第一个文本锚点) 之前的媒体
        if (starts.Count > 0 && starts[0].Date > DateTime.MinValue)
        {
            var before = messages
                .Where(m => m.Media != null && m.Date < starts[0].Date &&
                            (typeFilter == null || typeFilter.Contains(m.Media.Type)))
                .ToList();
            if (before.Count > 0)
            {
                LogWarn($"第一个锚点之前还有 {before.Count} 条媒体, 归为 pre_start 段");
                segs.Insert(0, new Segment
                {
                    Index = 0,
                    StartDate = DateTime.MinValue,
                    EndDate = starts[0].Date,
                    StartMessageId = 0,
                    Label = "pre_start",
                    Items = before,
                });
            }
        }

        for (int i = 0; i < segs.Count; i++) segs[i].Index = i;
        return segs;
    }

    private static string ExtractStartArgs(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("/start", StringComparison.OrdinalIgnoreCase)) t = t[6..].Trim();
        // 去掉 /start@botname 形式
        if (t.StartsWith("@")) { var sp = t.IndexOf(' '); t = sp < 0 ? "" : t[(sp + 1)..].Trim(); }
        return t;
    }

    /// <summary>把锚点文本压成安全的目录名片段 (单行, 去掉尾随链接, 去非法字符, 限长)。</summary>
    public static string AnchorLabel(string text)
    {
        var t = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        // 锚点常写成「拿资源https://t.me/...」, 链接部分不进目录名
        var http = t.IndexOf("http", StringComparison.OrdinalIgnoreCase);
        if (http > 0) t = t[..http];
        foreach (var ch in Path.GetInvalidFileNameChars()) t = t.Replace(ch, ' ');
        t = string.Join(" ", t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (t.Length > 20) t = t[..20].TrimEnd();
        return string.IsNullOrEmpty(t) ? "anchor" : t;
    }

    /// <summary>单行化并截断, 用于表格/元数据展示。</summary>
    public static string TrimForDisplay(string text, int max)
    {
        var t = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (t.Length <= max) return t;
        return t[..max].TrimEnd() + "…";
    }

    public static void PrintPreview(string chatTitle, long chatId, List<Segment> segments, string? titleSuffix = null)
    {
        var title = titleSuffix ?? "按 /start 分组预览";
        var table = new Table().Border(TableBorder.Rounded)
            .Title($"[bold cyan]{chatTitle.EscapeMarkup()}[/] {title.EscapeMarkup()}")
            .AddColumn(new TableColumn("[bold]#[/]").RightAligned())
            .AddColumn(new TableColumn("[bold]目录[/]"))
            .AddColumn(new TableColumn("[bold]起始时间[/]"))
            .AddColumn(new TableColumn("[bold]文件[/]").RightAligned())
            .AddColumn(new TableColumn("[bold]大小[/]").RightAligned())
            .AddColumn(new TableColumn("[bold]首条说明[/]"));

        int shown = 0;
        foreach (var s in segments)
        {
            if (s.Items.Count == 0) continue;
            var firstCaption = s.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Text))?.Text ?? "";
            firstCaption = firstCaption.Replace("\n", " ").Replace("\r", " ");
            if (firstCaption.Length > 32) firstCaption = firstCaption[..32] + "…";
            if (s.StartArgs.Length > 0) firstCaption = $"[{s.StartArgs}] " + firstCaption;

            table.AddRow(
                s.Index.ToString(),
                DirName(s).EscapeMarkup(),
                s.StartDate == DateTime.MinValue ? "-" : s.StartDate.ToString("yyyy-MM-dd HH:mm"),
                s.Items.Count.ToString(),
                FormatBytes(s.Items.Sum(i => i.Media!.Size)),
                firstCaption.EscapeMarkup());
            shown++;
            if (shown >= 40) break;
        }

        AnsiConsole.Write(table);

        var nonEmpty = segments.Count(s => s.Items.Count > 0);
        if (nonEmpty > 40) AnsiConsole.MarkupLine($"[grey]... 省略其余 {nonEmpty - 40} 个非空段[/]");
        if (segments.Count(s => s.Items.Count == 0) > 0)
            AnsiConsole.MarkupLine($"[grey]另有 {segments.Count(s => s.Items.Count == 0)} 个空段 (该锚点后没有媒体)[/]");
    }

    public static string DirName(Segment s)
    {
        var label = s.Label ?? $"start_{s.StartDate:yyyyMMdd_HHmmss}";
        // 文本锚点目录名统一带上锚点时间, 便于按时间排序辨认
        if (s.Label != null && s.StartDate > DateTime.MinValue && s.Label != "pre_start")
            label += $"_{s.StartDate:yyyyMMdd_HHmm}";
        return $"{s.Index:D4}_{label}";
    }

    // ─────────────────────────────────────────────────────────────
    // 下载
    // ─────────────────────────────────────────────────────────────

    public static List<DownloadJob> BuildJobs(List<Segment> segments, string outputRoot)
    {
        var jobs = new List<DownloadJob>();
        foreach (var seg in segments)
        {
            var segDir = Path.Combine(outputRoot, DirName(seg));
            int seq = 0;
            foreach (var it in seg.Items)
            {
                seq++;
                var ext = string.IsNullOrEmpty(it.Media!.Ext) ? ".bin" : it.Media.Ext;
                var name = $"{seq:D3}_{it.Date.ToLocalTime():yyyyMMdd_HHmmss}_{it.Id}{ext}";
                jobs.Add(new DownloadJob(Path.Combine(segDir, name), it.Media, it.Id, it.Date));
            }
        }
        return jobs;
    }

    /// <summary>
    /// 扫描输出根目录下已落盘的文件, 建「消息 ID + 文件大小」索引。
    /// 文件名约定是 {段内序号}_{yyyyMMdd_HHmmss}_{消息ID}{ext}, 所以按末尾数字段就能反查;
    /// 带上大小是为了避免「别的聊天里恰好同号的消息」被误判成已下载 (跨聊天目录共用同一输出根时)。
    /// 0 字节文件 (下载中断的残留) 不计入。
    /// </summary>
    public static HashSet<(long Id, long Size)> IndexDownloadedFiles(string outputRoot)
    {
        var done = new HashSet<(long, long)>();
        if (string.IsNullOrWhiteSpace(outputRoot) || !Directory.Exists(outputRoot)) return done;

        foreach (var path in Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories))
        {
            long size;
            try
            {
                var fi = new FileInfo(path);
                size = fi.Length;
            }
            catch { continue; }
            if (size <= 0) continue;

            var name = Path.GetFileNameWithoutExtension(path);
            var cut = name.LastIndexOf('_');
            if (cut < 0 || cut >= name.Length - 1) continue;
            if (!long.TryParse(name[(cut + 1)..], out var msgId) || msgId <= 0) continue;
            done.Add((msgId, size));
        }
        return done;
    }

    /// <summary>把「已下载过的消息」从待下载清单里剔除, 返回剔除数量 (已下载 = 消息 ID 与大小都对得上)。</summary>
    public static int RemoveDownloaded(List<Segment> segments, HashSet<(long Id, long Size)> done)
    {
        if (done.Count == 0) return 0;
        int removed = 0;
        foreach (var s in segments)
        {
            var keep = new List<MessageInfo>(s.Items.Count);
            foreach (var it in s.Items)
            {
                // 大小未知时不做跳过判断, 宁可重下一遍也不漏文件
                if (it.Media != null && it.Media.Size > 0 && done.Contains((it.Id, it.Media.Size)))
                {
                    removed++;
                    continue;
                }
                keep.Add(it);
            }
            s.Items = keep;
        }
        return removed;
    }

    public static async Task<DownloadStats> DownloadAllAsync(
        EventLoop loop, List<Segment> segments, string outputRoot,
        int concurrency, bool overwrite, int priority, int totalFiles)
    {
        var stats = new DownloadStats { Total = totalFiles };
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var jobs = BuildJobs(segments, outputRoot);
        stats.PlannedBytes = jobs.Sum(j => j.Media.Size);

        await AnsiConsole.Progress()
            .AutoRefresh(false)
            .Columns(
                new TaskDescriptionColumn(),
                new ProgressBarColumn { CompletedStyle = new Style(foreground: Color.Green) },
                new PercentageColumn(),
                new RemainingTimeColumn(),
                new SpinnerColumn(Spinner.Known.Dots))
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask($"[green]下载 ({concurrency} 并发)[/]", maxValue: Math.Max(1, jobs.Count));
                using var reporterCts = new CancellationTokenSource();

                // 进度刷新协程 (由 reporterCts 结束, 不依赖 ctx.IsFinished 以免死锁)
                var reporter = Task.Run(async () =>
                {
                    while (!reporterCts.IsCancellationRequested)
                    {
                        var b = stats.Bytes;
                        task.Description = $"[green]下载[/] {FormatBytes(b)} / {FormatBytes(stats.PlannedBytes)}";
                        try { ctx.Refresh(); } catch { break; }
                        try { await Task.Delay(500, reporterCts.Token); } catch { break; }
                    }
                });

                await RunJobsAsync(loop, jobs, concurrency, overwrite, priority, stats, () => task.Increment(1));

                reporterCts.Cancel();
                try { await reporter; } catch { }
                task.Value = task.MaxValue;
                ctx.Refresh();
            });

        sw.Stop();
        stats.Elapsed = sw.Elapsed;
        return stats;
    }

    /// <summary>
    /// 下载核心: 按并发度跑完所有 job, 每完成一个回调一次 onEachDone。
    /// CLI 与 HTTP 服务共用, 保证两条路径行为一致。
    /// </summary>
    public static async Task RunJobsAsync(
        EventLoop loop, List<DownloadJob> jobs, int concurrency, bool overwrite, int priority,
        DownloadStats stats, Action? onEachDone = null, CancellationToken ct = default)
    {
        var gate = new object();
        using var sem = new SemaphoreSlim(concurrency, concurrency);
        var tasks = new List<Task>();
        long bytesAcc = 0;

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            await sem.WaitAsync(ct);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(job.TargetPath)!);
                    var (status, bytes) = await DownloadOneAsync(loop, job.Media, job.TargetPath, overwrite, priority, job.MessageId, ct);
                    lock (gate)
                    {
                        switch (status)
                        {
                            case DownloadStatus.Completed: stats.Completed++; break;
                            case DownloadStatus.Skipped: stats.Skipped++; break;
                            case DownloadStatus.Failed: stats.Failed++; break;
                        }
                    }
                    if (status == DownloadStatus.Completed) Interlocked.Add(ref bytesAcc, bytes);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    lock (gate) stats.Failed++;
                    LogErr($"[{job.MessageId}] 任务异常: {ex.Message}");
                }
                finally
                {
                    stats.Bytes = Interlocked.Read(ref bytesAcc);
                    sem.Release();
                    onEachDone?.Invoke();
                }
            }, CancellationToken.None));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }

        stats.Bytes = Interlocked.Read(ref bytesAcc);
    }

    private static async Task<(DownloadStatus, long)> DownloadOneAsync(
        EventLoop loop, MediaInfo media, string targetPath, bool overwrite, int priority, long messageId,
        CancellationToken ct = default)
    {
        if (!overwrite && File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
            return (DownloadStatus.Skipped, 0);

        ct.ThrowIfCancellationRequested();

        if (media.FileId <= 0)
        {
            LogErr($"[{messageId}] 无有效 file_id");
            return (DownloadStatus.Failed, 0);
        }

        // 发起下载 (带 429 重试)
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var req = "{\"@type\":\"downloadFile\",\"file_id\":" + media.FileId +
                      ",\"priority\":" + priority + ",\"offset\":0,\"limit\":0,\"synchronous\":false}";
            var resp = await loop.RpcAsync(req, 30);
            using var d = JsonDocument.Parse(resp);
            if (d.RootElement.GetProperty("@type").GetString() != "error")
                break;

            var code = d.RootElement.TryGetProperty("code", out var c) ? ReadInt(c) : 0;
            if (code == 429)
            {
                var wait = d.RootElement.TryGetProperty("retry_after", out var ra) ? ReadInt(ra) : 10;
                LogWarn($"[{messageId}] 触发限流, {wait}s 后重试");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait + 2, 120)), ct);
                continue;
            }
            if (code == 400 && resp.Contains("file_id", StringComparison.OrdinalIgnoreCase))
            {
                // file_id 失效 (文件被 Telegram 回收) — 无法恢复
                LogErr($"[{messageId}] file_id 失效: {resp}");
                return (DownloadStatus.Failed, 0);
            }
            await Task.Delay(2000, ct);
        }

        // 轮询直到本地完成
        var deadline = DateTime.UtcNow.AddMinutes(20);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var resp = await loop.RpcAsync("{\"@type\":\"getFile\",\"file_id\":" + media.FileId + "}", 20);
            try
            {
                using var d = JsonDocument.Parse(resp);
                if (d.RootElement.GetProperty("@type").GetString() == "error")
                    return (DownloadStatus.Failed, 0);

                if (d.RootElement.TryGetProperty("local", out var local))
                {
                    var done = local.TryGetProperty("is_downloading_completed", out var ic) && ic.ValueKind == JsonValueKind.True;
                    var path = local.TryGetProperty("path", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;

                    if (done && !string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        long size = new FileInfo(path).Length;
                        try
                        {
                            if (File.Exists(targetPath)) File.Delete(targetPath);
                            File.Move(path, targetPath);
                        }
                        catch
                        {
                            File.Copy(path, targetPath, true);
                        }
                        return (DownloadStatus.Completed, size);
                    }

                    var hasError = local.TryGetProperty("is_downloading_active", out var act) && act.ValueKind == JsonValueKind.False
                                   && (!local.TryGetProperty("downloaded_size", out var ds) || ReadLong(ds) == 0);
                    if (hasError && done == false && local.TryGetProperty("downloaded_prefix_size", out _))
                    {
                        // 下载已中止且无进度
                        return (DownloadStatus.Failed, 0);
                    }
                }
            }
            catch { }
            await Task.Delay(1200, ct);
        }

        ct.ThrowIfCancellationRequested();
        LogErr($"[{messageId}] 下载超时 (file_id={media.FileId})");
        return (DownloadStatus.Failed, 0);
    }

    // ─────────────────────────────────────────────────────────────
    // 元数据
    // ─────────────────────────────────────────────────────────────

    public static async Task WriteMetaAsync(string outputRoot, long chatId, string chatTitle, string chatArg,
        List<Segment> segments, DownloadStats stats)
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        foreach (var seg in segments)
        {
            if (seg.Items.Count == 0) continue;
            var segDir = Path.Combine(outputRoot, DirName(seg));
            if (!Directory.Exists(segDir)) continue;

            var meta = new
            {
                seg.Index,
                Label = seg.Label ?? "start",
                StartMessageId = seg.StartMessageId,
                StartArgs = seg.StartArgs,
                StartDate = seg.StartDate == DateTime.MinValue ? (DateTime?)null : seg.StartDate,
                EndDate = seg.EndDate == DateTime.MaxValue ? (DateTime?)null : seg.EndDate,
                FileCount = seg.Items.Count,
                Photos = seg.Items.Count(i => i.Media!.Type == "Photo"),
                Videos = seg.Items.Count(i => i.Media!.Type == "Video"),
                TotalBytes = seg.Items.Sum(i => i.Media!.Size),
                Files = seg.Items.Select((i, n) => new
                {
                    Seq = n + 1,
                    MessageId = i.Id,
                    i.Date,
                    Type = i.Media!.Type,
                    Size = i.Media.Size,
                    MimeType = i.Media.Mime,
                    FileName = i.Media.FileName,
                    i.Text,
                }),
            };
            await File.WriteAllTextAsync(Path.Combine(segDir, "_meta.json"), JsonSerializer.Serialize(meta, opts));
        }

        var summary = new
        {
            ChatId = chatId,
            ChatTitle = chatTitle,
            Source = chatArg,
            GeneratedAt = DateTimeOffset.Now,
            TotalSegments = segments.Count,
            NonEmptySegments = segments.Count(s => s.Items.Count > 0),
            EmptySegments = segments.Count(s => s.Items.Count == 0),
            TotalFiles = segments.Sum(s => s.Items.Count),
            PlannedBytes = segments.Sum(s => s.Items.Sum(i => i.Media!.Size)),
            stats.Completed,
            stats.Skipped,
            stats.Failed,
            DownloadedBytes = stats.Bytes,
            ElapsedSec = Math.Round(stats.Elapsed.TotalSeconds, 1),
        };
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "_summary.json"), JsonSerializer.Serialize(summary, opts));
    }

    /// <summary>
    /// 把消息流里的「我方 /start」抽出来, 没有则造一个隐式起点。
    /// </summary>
    public static List<MessageInfo> StartMessages(List<MessageInfo> messages)
    {
        var starts = messages
            .Where(m => m.IsOutgoing && m.Text.TrimStart().StartsWith("/start", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (starts.Count == 0)
            starts.Add(new MessageInfo { Id = 0, Date = DateTime.MinValue, Text = "/start (implicit)" });
        return starts;
    }

    // ─────────────────────────────────────────────────────────────
    // 工具函数
    // ─────────────────────────────────────────────────────────────

    public static void PrintUsage(RootCommand cmd)
    {
        Console.WriteLine("下载 bot / 聊天的全部媒体, 并按 /start 命令或 --split-text 指定的文本消息分组到独立目录");
        Console.WriteLine();
        Console.WriteLine("用法:");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat <@username|t.me链接|ChatId> [选项]");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --serve [--port 8788]   # 常驻 HTTP API");
        Console.WriteLine();
        Console.WriteLine("示例:");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat @haoren004_bot --dry-run");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat https://t.me/haoren004_bot --concurrency 6");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --chat https://t.me/c/123/551 --split-text 拿资源 --dry-run");
        Console.WriteLine("  dotnet run src/tdl/TdlBotMediaByStart.cs -- --serve --port 8788");
        Console.WriteLine("  curl -X POST http://127.0.0.1:8788/jobs -d \"{\\\"chat\\\":\\\"@haoren004_bot\\\"}\"");
        Console.WriteLine();
        Console.WriteLine("选项:");
        foreach (var o in cmd.Options)
            Console.WriteLine($"  {string.Join(", ", o.Aliases),-16} {o.Description ?? ""}");
    }

    public static HashSet<string>? ParseTypes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // 兼容 messagePhoto 写法
            var name = t.StartsWith("message", StringComparison.OrdinalIgnoreCase) ? t[7..] : t;
            set.Add(name);
        }
        return set;
    }

    private static string PickExt(string? fileName, string mime, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var e = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(e) && e.Length <= 6) return e;
        }
        return mime switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            "audio/mpeg" => ".mp3",
            "audio/ogg" => ".ogg",
            "audio/mp4" => ".m4a",
            "application/pdf" => ".pdf",
            "application/zip" => ".zip",
            _ => fallback,
        };
    }

    public static string? TryStr(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Object)
        {
            if (v.TryGetProperty("active_usernames", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var first = arr.EnumerateArray().FirstOrDefault();
                return first.ValueKind == JsonValueKind.String ? first.GetString() : null;
            }
            if (v.TryGetProperty("editable_username", out var eu)) return eu.GetString();
        }
        return null;
    }
}
