// ============================================================================
// BotMediaHttpServer.cs — TdlBotMediaByStart.cs 的常驻 HTTP 运行时 API
//
// 由 TdlBotMediaByStart.cs 通过 #:include 引入，不单独运行。
// 只放类与静态方法，不能有 top-level 语句。
// ============================================================================

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static TdlJsonRuntime;

public static class BotMediaHttpServer
{
    // ─────────────────────────────────────────────────────────────
    // 运行时 HTTP API — 常驻进程, 多客户端共享同一个 TDLib 会话
    //
    // 目的: TDLib 的本地数据库 (~/.tdl/db) 同一时刻只允许一个进程持有,
    //       起多个 CLI 进程并发下载会互相锁库 / 抢占会话。这里把 TDLib
    //       收进一个常驻进程, 其它进程 (脚本 / curl / 另一个 Agent) 只发 HTTP 请求。
    // ─────────────────────────────────────────────────────────────

    public static async Task RunAsync(EventLoop loop, int port, string? defaultOutput,
        int defConcurrency, bool defOverwrite, int defPriority, bool noMeta, int maxJobs)
    {
        var jobs = new ConcurrentDictionary<string, ServerJob>(StringComparer.OrdinalIgnoreCase);
        // 同步队列: 默认 max-jobs=1, 任务按提交顺序排队, 前一个跑完才起下一个 (SemaphoreSlim 的异步等待按 FIFO 唤醒)。
        // 传 --max-jobs N (N>1) 才允许 N 个任务并行; 每个任务内部还能各自开 concurrency 路下载。
        var queue = new SemaphoreSlim(maxJobs, maxJobs);
        var startedAt = DateTime.Now;
        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (Exception ex)
        {
            LogErr($"HTTP API 端口 {port} 监听失败: {ex.Message}");
            return;
        }

        LogInfo($"HTTP API 已启动: http://127.0.0.1:{port}/   (Ctrl+C 停止)");
        LogInfo($"当前登录状态: {loop.GetAuthState()}" + (loop.GetAuthState() == "Ready" ? " (可直接使用)" : " (请先调用 /auth/* 完成登录)"));
        LogInfo($"并发策略: 最多 {maxJobs} 个任务并行, 每个任务默认 {defConcurrency} 路下载");
        LogInfo("  GET  /health        健康检查 (含登录状态)");
        LogInfo("  GET  /auth/state    登录状态 / QR 链接");
        LogInfo("  POST /auth/phone    {\"phone\":\"+8613800138000\"} 发起手机号登录");
        LogInfo("  POST /auth/code     {\"code\":\"12345\"} 提交验证码");
        LogInfo("  POST /auth/password {\"password\":\"...\"} 提交两步验证密码");
        LogInfo("  POST /auth/qr       申请扫码登录, 返回 tg://login 链接");
        LogInfo("  POST /auth/bot      {\"token\":\"...\"} 用 Bot Token 登录");
        LogInfo("  GET  /me            当前登录账号");
        LogInfo("  GET  /chats?q=@bot  解析聊天 → chatId/title");
        LogInfo("  POST /preview       拉历史 + 按 /start 切段预览 (不下载)");
        LogInfo("  POST /jobs          创建下载任务 (异步执行, 返回 jobId)");
        LogInfo("  GET  /jobs          任务列表");
        LogInfo("  GET  /jobs/{id}     任务详情 (进度随下载刷新)");
        LogInfo("  POST /jobs/{id}/cancel  取消任务");
        LogInfo("  GET  /jobs/{id}/files   已落盘文件清单");

        var shutdown = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.TrySetResult(); };

        var acceptTask = Task.Run(async () =>
        {
            while (!shutdown.Task.IsCompleted)
            {
                TcpClient conn;
                try { conn = await listener.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (conn)
                    {
                        try { await HandleAsync(conn.GetStream()); }
                        catch (Exception ex) { LogWarn("HTTP 连接处理异常: " + ex.Message); }
                    }
                });
            }
        });

        await shutdown.Task;
        listener.Stop();
        foreach (var j in jobs.Values)
            if (j.Status is "queued" or "running") j.Cts?.Cancel();
        LogInfo("HTTP API 已停止");

        // ── 路由 ────────────────────────────────────────────────
        async Task HandleAsync(NetworkStream stream)
        {
            var parsed = await ReadRequestAsync(stream);
            if (parsed == null) return;
            var (method, path, query, body) = parsed.Value;

            var segs = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var route = segs.Length == 0 ? "" : segs[0].ToLowerInvariant();

            try
            {
                switch (route)
                {
                    case "":
                        await WriteJsonAsync(stream, 200, new
                        {
                            name = "TdlBotMediaByStart HTTP API",
                            endpoints = new[]
                            {
                                "GET /health", "GET /auth/state", "POST /auth/phone", "POST /auth/code",
                                "POST /auth/password", "POST /auth/qr", "POST /auth/bot",
                                "GET /me", "GET /chats?q=", "POST /preview",
                                "POST /jobs", "GET /jobs", "GET /jobs/{id}", "POST /jobs/{id}/cancel",
                                "GET /jobs/{id}/files",
                            },
                            example = "POST /jobs {\"chat\":\"@haoren004_bot\",\"types\":\"Photo,Video\"}",
                        });
                        return;

                    case "health":
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            ready = loop.GetAuthState() == "Ready",
                            authState = loop.GetAuthState(),
                            pid = Environment.ProcessId,
                            uptimeSec = (int)(DateTime.Now - startedAt).TotalSeconds,
                            jobs = jobs.Count,
                            running = jobs.Values.Count(j => j.Status == "running"),
                        });
                        return;

                    case "auth":
                    {
                        var action = segs.Length >= 2 ? segs[1].ToLowerInvariant() : "state";

                        if (action == "state")
                        {
                            await WriteJsonAsync(stream, 200, new
                            {
                                authState = loop.GetAuthState(),
                                ready = loop.GetAuthState() == "Ready",
                                qrLink = loop.QrLink,
                                hint = AuthHint(loop.GetAuthState()),
                            });
                            return;
                        }

                        if (method != "POST")
                        {
                            await WriteJsonAsync(stream, 405, new { error = "登录操作请用 POST" });
                            return;
                        }

                        using var doc = ParseBody(body);
                        switch (action)
                        {
                            case "phone":
                            {
                                var phone = Str(doc.RootElement, "phone") ?? Q(query, "phone");
                                if (string.IsNullOrWhiteSpace(phone))
                                {
                                    await WriteJsonAsync(stream, 400, new { error = "缺少 phone, 例: {\"phone\":\"+8613800138000\"}" });
                                    return;
                                }
                                await SendAuthAsync(stream, "{\"@type\":\"setAuthenticationPhoneNumber\",\"phone_number\":" +
                                                             JsonSerializer.Serialize(phone) + "}");
                                return;
                            }
                            case "code":
                            {
                                var code = Str(doc.RootElement, "code") ?? Q(query, "code");
                                if (string.IsNullOrWhiteSpace(code))
                                {
                                    await WriteJsonAsync(stream, 400, new { error = "缺少 code" });
                                    return;
                                }
                                await SendAuthAsync(stream, "{\"@type\":\"checkAuthenticationCode\",\"code\":" +
                                                             JsonSerializer.Serialize(code) + "}");
                                return;
                            }
                            case "password":
                            {
                                var pwd = Str(doc.RootElement, "password") ?? Q(query, "password");
                                if (string.IsNullOrWhiteSpace(pwd))
                                {
                                    await WriteJsonAsync(stream, 400, new { error = "缺少 password" });
                                    return;
                                }
                                await SendAuthAsync(stream, "{\"@type\":\"checkAuthenticationPassword\",\"password\":" +
                                                             JsonSerializer.Serialize(pwd) + "}");
                                return;
                            }
                            case "bot":
                            {
                                var token = Str(doc.RootElement, "token") ?? Q(query, "token");
                                if (string.IsNullOrWhiteSpace(token))
                                {
                                    await WriteJsonAsync(stream, 400, new { error = "缺少 token" });
                                    return;
                                }
                                await SendAuthAsync(stream, "{\"@type\":\"checkAuthenticationBotToken\",\"token\":" +
                                                             JsonSerializer.Serialize(token) + "}");
                                return;
                            }
                            case "qr":
                            {
                                var resp = await loop.RpcAsync("{\"@type\":\"requestQrCodeAuthentication\"}", 30);
                                using (var d = JsonDocument.Parse(resp))
                                {
                                    if (d.RootElement.GetProperty("@type").GetString() == "error")
                                    {
                                        await WriteJsonAsync(stream, 400, new { error = BotMediaPipeline.TryStr(d.RootElement, "message") ?? resp });
                                        return;
                                    }
                                }
                                for (int i = 0; i < 24 && string.IsNullOrEmpty(loop.QrLink); i++)
                                    await Task.Delay(250);

                                await WriteJsonAsync(stream, 200, new
                                {
                                    ok = true,
                                    authState = loop.GetAuthState(),
                                    qrLink = loop.QrLink,
                                    tip = "在手机 Telegram: 设置 → 设备 → 扫描二维码, 或直接打开上面的 tg:// 链接",
                                });
                                return;
                            }
                            default:
                                await WriteJsonAsync(stream, 404, new { error = "未知登录操作: " + action });
                                return;
                        }
                    }

                    case "me":
                    {
                        if (!await EnsureReadyAsync(stream)) return;
                        var meJson = await loop.RpcAsync("{\"@type\":\"getMe\"}", 20);
                        using var doc = JsonDocument.Parse(meJson);
                        var root = doc.RootElement;
                        if (root.GetProperty("@type").GetString() == "error")
                        {
                            await WriteJsonAsync(stream, 502, new { error = meJson });
                            return;
                        }
                        await WriteJsonAsync(stream, 200, new
                        {
                            id = ReadLong(root, "id"),
                            firstName = BotMediaPipeline.TryStr(root, "first_name"),
                            lastName = BotMediaPipeline.TryStr(root, "last_name"),
                            username = BotMediaPipeline.TryStr(root, "usernames"),
                            phone = BotMediaPipeline.TryStr(root, "phone_number"),
                        });
                        return;
                    }

                    case "chats":
                    {
                        if (!await EnsureReadyAsync(stream)) return;
                        var q = Q(query, "q");
                        if (string.IsNullOrWhiteSpace(q))
                        {
                            await WriteJsonAsync(stream, 400, new { error = "缺少 q 参数, 例如 /chats?q=@haoren004_bot" });
                            return;
                        }
                        var (cid, title) = await BotMediaPipeline.ResolveChatAsync(loop, q);
                        if (cid == 0)
                        {
                            await WriteJsonAsync(stream, 404, new { error = "无法解析聊天: " + q });
                            return;
                        }
                        await WriteJsonAsync(stream, 200, new { chatId = cid, title });
                        return;
                    }

                    case "preview":
                    {
                        if (!await EnsureReadyAsync(stream)) return;
                        using var doc = ParseBody(body);
                        var chat = Str(doc.RootElement, "chat") ?? Q(query, "chat");
                        if (string.IsNullOrWhiteSpace(chat))
                        {
                            await WriteJsonAsync(stream, 400, new { error = "缺少 chat" });
                            return;
                        }
                        var types = BotMediaPipeline.ParseTypes(Str(doc.RootElement, "types"));
                        var maxMsgs = Math.Max(0, Int(doc.RootElement, "maxMessages") ?? 0);

                        var (cid, title) = await BotMediaPipeline.ResolveChatAsync(loop, chat);
                        if (cid == 0)
                        {
                            await WriteJsonAsync(stream, 404, new { error = "无法解析聊天: " + chat });
                            return;
                        }

                        var messages = await BotMediaPipeline.FetchHistoryAsync(loop, cid, maxMsgs);
                        var starts = BotMediaPipeline.StartMessages(messages);
                        var segments = BotMediaPipeline.BuildSegments(messages, starts, types);

                        await WriteJsonAsync(stream, 200, new
                        {
                            chatId = cid,
                            chatTitle = title,
                            messages = messages.Count,
                            mediaMessages = messages.Count(m => m.Media != null),
                            startCommands = starts.Count,
                            segments = segments.Count,
                            nonEmptySegments = segments.Count(s => s.Items.Count > 0),
                            totalFiles = segments.Sum(s => s.Items.Count),
                            totalBytes = segments.Sum(s => s.Items.Sum(i => i.Media!.Size)),
                            items = segments.Where(s => s.Items.Count > 0).Select(s => new
                            {
                                s.Index,
                                dir = BotMediaPipeline.DirName(s),
                                startDate = s.StartDate == DateTime.MinValue ? (DateTime?)null : s.StartDate,
                                files = s.Items.Count,
                                bytes = s.Items.Sum(i => i.Media!.Size),
                                photos = s.Items.Count(i => i.Media!.Type == "Photo"),
                                videos = s.Items.Count(i => i.Media!.Type == "Video"),
                            }),
                        });
                        return;
                    }

                    case "jobs":
                    {
                        // GET /jobs            列表
                        // GET /jobs/{id}       详情
                        // GET /jobs/{id}/files 文件清单
                        // POST /jobs           创建
                        // POST /jobs/{id}/cancel 取消
                        if (segs.Length == 1)
                        {
                            if (method == "GET")
                            {
                                await WriteJsonAsync(stream, 200, new
                                {
                                    total = jobs.Count,
                                    jobs = jobs.Values.OrderByDescending(j => j.CreatedAt).Select(Snapshot).ToList(),
                                });
                                return;
                            }
                            if (method != "POST")
                            {
                                await WriteJsonAsync(stream, 405, new { error = "只支持 GET / POST" });
                                return;
                            }

                            if (!await EnsureReadyAsync(stream)) return;

                            using var doc = ParseBody(body);
                            var root = doc.RootElement;
                            var chat = Str(root, "chat") ?? Q(query, "chat");
                            if (string.IsNullOrWhiteSpace(chat))
                            {
                                await WriteJsonAsync(stream, 400, new { error = "缺少 chat" });
                                return;
                            }

                            var job = new ServerJob
                            {
                                Id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4],
                                Chat = chat,
                                Output = Str(root, "output") ?? defaultOutput ?? "",
                                Types = Str(root, "types"),
                                Status = "queued",
                                CreatedAt = DateTime.Now,
                                DryRun = Bool(root, "dryRun") ?? false,
                                IncludeDownloaded = Bool(root, "includeDownloaded") ?? false,
                            };
                            var jobConcurrency = Math.Clamp(Int(root, "concurrency") ?? defConcurrency, 1, 16);
                            var jobOverwrite = Bool(root, "overwrite") ?? defOverwrite;
                            var jobPriority = Math.Clamp(Int(root, "priority") ?? defPriority, 1, 32);
                            var jobMax = Math.Max(0, Int(root, "max") ?? 0);
                            var jobMaxMsgs = Math.Max(0, Int(root, "maxMessages") ?? 0);
                            var jobSegFrom = Math.Max(0, Int(root, "segmentFrom") ?? 0);
                            var jobSegTo = Math.Max(0, Int(root, "segmentTo") ?? 0);   // 0 = 到末尾
                            var jobWait = Bool(root, "wait") ?? Bool(root, "sync") ?? false;

                            jobs[job.Id] = job;
                            var runTask = Task.Run(() => RunJobAsync(job, jobConcurrency, jobOverwrite, jobPriority, jobMax, jobMaxMsgs, jobSegFrom, jobSegTo));

                            if (jobWait)
                            {
                                // 同步模式: 请求挂到任务结束, 直接返回最终快照 (耗时任务记得加大客户端超时)
                                await runTask;
                                await WriteJsonAsync(stream, 200, Snapshot(job));
                                return;
                            }

                            await WriteJsonAsync(stream, 202, new
                            {
                                jobId = job.Id,
                                status = job.Status,
                                poll = $"/jobs/{job.Id}",
                            });
                            return;
                        }

                        if (!jobs.TryGetValue(segs[1], out var target))
                        {
                            await WriteJsonAsync(stream, 404, new { error = "任务不存在: " + segs[1] });
                            return;
                        }

                        if (segs.Length >= 3 && segs[2].Equals("files", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteJsonAsync(stream, 200, ListFiles(target));
                            return;
                        }

                        if (segs.Length >= 3 && segs[2].Equals("cancel", StringComparison.OrdinalIgnoreCase))
                        {
                            if (method != "POST")
                            {
                                await WriteJsonAsync(stream, 405, new { error = "请用 POST" });
                                return;
                            }
                            if (target.Status is "queued" or "running")
                            {
                                target.Cts?.Cancel();
                                target.Status = "cancelled";
                                Persist(target);
                            }
                            await WriteJsonAsync(stream, 200, new { jobId = target.Id, status = target.Status });
                            return;
                        }

                        await WriteJsonAsync(stream, 200, Snapshot(target));
                        return;
                    }

                    default:
                        await WriteJsonAsync(stream, 404, new { error = "未知路由: " + path });
                        return;
                }
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(stream, 500, new { error = ex.Message });
            }
        }

        // ── 任务执行 ────────────────────────────────────────────
        async Task RunJobAsync(ServerJob job, int concurrency, bool overwrite, int priority, int maxFiles, int maxMessages,
            int segmentFrom, int segmentTo)
        {
            await queue.WaitAsync();
            job.Cts = new CancellationTokenSource();
            var ct = job.Cts.Token;
            try
            {
                job.Status = "running";
                job.StartedAt = DateTime.Now;
                Persist(job);

                var (cid, title) = await BotMediaPipeline.ResolveChatAsync(loop, job.Chat);
                if (cid == 0) throw new InvalidOperationException("无法解析聊天: " + job.Chat);
                job.ChatId = cid;
                job.ChatTitle = title;
                if (string.IsNullOrWhiteSpace(job.Output))
                    job.Output = Path.Combine("data", "tdl", "by-start", cid.ToString());
                job.Output = BotMediaPaths.ResolveOutputRoot(job.Output, cid);
                Directory.CreateDirectory(job.Output);
                Persist(job);

                var messages = await BotMediaPipeline.FetchHistoryAsync(loop, cid, maxMessages);
                if (messages.Count == 0) throw new InvalidOperationException("聊天内没有任何消息");

                var segments = BotMediaPipeline.BuildSegments(messages, BotMediaPipeline.StartMessages(messages), BotMediaPipeline.ParseTypes(job.Types));

                // 排除此前已下载过的消息 (按消息 ID + 大小, 跨段目录识别); includeDownloaded=true 可关闭
                if (!job.IncludeDownloaded)
                {
                    var doneIdx = BotMediaPipeline.IndexDownloadedFiles(job.Output);
                    var removed = BotMediaPipeline.RemoveDownloaded(segments, doneIdx);
                    if (removed > 0)
                        LogInfo($"[job {job.Id}] 已排除此前下载过的消息: {removed} 个 (索引 {doneIdx.Count} 个文件)");
                }

                // 段区间切片: 同一聊天拆成多个任务并行下载 (segmentTo=0 表示到末尾)
                if (segmentFrom > 0 || segmentTo > 0)
                {
                    var keep = segments.Where(s => s.Index >= segmentFrom && (segmentTo == 0 || s.Index <= segmentTo)).ToList();
                    LogInfo($"[job {job.Id}] 段切片 {segmentFrom}~{(segmentTo == 0 ? "end" : segmentTo.ToString())}: " +
                            $"{keep.Count}/{segments.Count} 段");
                    segments = keep;
                }

                if (maxFiles > 0)
                {
                    int remain = maxFiles;
                    foreach (var s in segments)
                    {
                        if (remain <= 0) { s.Items.Clear(); continue; }
                        if (s.Items.Count > remain) s.Items = s.Items.Take(remain).ToList();
                        remain -= s.Items.Count;
                    }
                }

                job.Segments = segments.Count;
                job.NonEmptySegments = segments.Count(s => s.Items.Count > 0);
                job.TotalFiles = segments.Sum(s => s.Items.Count);
                job.PlannedBytes = segments.Sum(s => s.Items.Sum(i => i.Media!.Size));
                job.SegmentList = segments.Where(s => s.Items.Count > 0).Select(s => new JobSegmentInfo
                {
                    Index = s.Index,
                    Dir = BotMediaPipeline.DirName(s),
                    StartDate = s.StartDate == DateTime.MinValue ? null : s.StartDate,
                    Files = s.Items.Count,
                    Bytes = s.Items.Sum(i => i.Media!.Size),
                }).ToList();
                Persist(job);

                if (job.DryRun || job.TotalFiles == 0)
                {
                    job.Status = "done";
                    return;
                }

                var stats = new DownloadStats { Total = job.TotalFiles, PlannedBytes = job.PlannedBytes };
                var jobList = BotMediaPipeline.BuildJobs(segments, job.Output);

                using var repCts = new CancellationTokenSource();
                var reporter = Task.Run(async () =>
                {
                    while (!repCts.IsCancellationRequested)
                    {
                        job.Completed = stats.Completed;
                        job.Skipped = stats.Skipped;
                        job.Failed = stats.Failed;
                        job.Bytes = stats.Bytes;
                        Persist(job);
                        try { await Task.Delay(2000, repCts.Token); } catch { break; }
                    }
                });

                await BotMediaPipeline.RunJobsAsync(loop, jobList, concurrency, overwrite, priority, stats, null, ct);

                repCts.Cancel();
                try { await reporter; } catch { }

                job.Completed = stats.Completed;
                job.Skipped = stats.Skipped;
                job.Failed = stats.Failed;
                job.Bytes = stats.Bytes;

                if (!noMeta)
                    await BotMediaPipeline.WriteMetaAsync(job.Output, cid, title, job.Chat, segments, stats);

                job.Status = stats.Failed > 0 ? "failed" : "done";
                if (stats.Failed > 0) job.Error = $"{stats.Failed} 个文件下载失败";
            }
            catch (OperationCanceledException)
            {
                job.Status = "cancelled";
            }
            catch (Exception ex)
            {
                job.Status = "failed";
                job.Error = ex.Message;
                LogErr($"[job {job.Id}] {ex.Message}");
            }
            finally
            {
                job.FinishedAt = DateTime.Now;
                Persist(job);
                job.Cts?.Dispose();
                job.Cts = null;
                queue.Release();
            }
        }

        // ── 响应快照 / 持久化 / 文件清单 ─────────────────────────
        object Snapshot(ServerJob j) => new
        {
            j.Id, j.Chat, j.ChatId, j.ChatTitle, j.Output, j.Status, j.DryRun,
            j.CreatedAt, j.StartedAt, j.FinishedAt,
            j.TotalFiles, j.Completed, j.Skipped, j.Failed, j.Bytes, j.PlannedBytes,
            j.Segments, j.NonEmptySegments, j.Error, j.SegmentList,
        };

        void Persist(ServerJob j)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(j.Output)) return;
                Directory.CreateDirectory(j.Output);
                var path = Path.Combine(j.Output, "_job.json");
                File.WriteAllText(path, JsonSerializer.Serialize(Snapshot(j), jsonOpts));
            }
            catch { /* 落盘失败不影响任务 */ }
        }

        object ListFiles(ServerJob j)
        {
            if (string.IsNullOrWhiteSpace(j.Output) || !Directory.Exists(j.Output))
                return new { jobId = j.Id, total = 0, files = Array.Empty<object>() };

            var dir = Path.GetFullPath(j.Output);
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(p => !Path.GetFileName(p).StartsWith("_", StringComparison.Ordinal))
                .Select(p => new FileInfo(p))
                .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .Take(20000)
                .Select(f => new
                {
                    rel = Path.GetRelativePath(dir, f.FullName).Replace('\\', '/'),
                    size = f.Length,
                    mtime = f.LastWriteTime,
                })
                .ToList();

            return new
            {
                jobId = j.Id,
                root = dir,
                total = files.Count,
                bytes = files.Sum(f => f.size),
                files,
            };
        }

        // ── 登录辅助 ────────────────────────────────────────────
        async Task SendAuthAsync(NetworkStream stream, string requestJson)
        {
            var resp = await loop.RpcAsync(requestJson, 40);
            using var d = JsonDocument.Parse(resp);
            if (d.RootElement.GetProperty("@type").GetString() == "error")
            {
                var code = ReadInt(d.RootElement, "code");
                var msg = BotMediaPipeline.TryStr(d.RootElement, "message") ?? resp;
                LogWarn($"登录请求失败: {msg}");
                await WriteJsonAsync(stream, 400, new
                {
                    error = msg,
                    code,
                    authState = loop.GetAuthState(),
                    hint = code == 420 ? "触发限流, 请等待后重试" : AuthHint(loop.GetAuthState()),
                });
                return;
            }

            await WriteJsonAsync(stream, 200, new
            {
                ok = true,
                authState = loop.GetAuthState(),
                ready = loop.GetAuthState() == "Ready",
                hint = AuthHint(loop.GetAuthState()),
            });
        }

        async Task<bool> EnsureReadyAsync(NetworkStream stream)
        {
            if (loop.GetAuthState() == "Ready") return true;
            await WriteJsonAsync(stream, 409, new
            {
                error = "尚未登录",
                authState = loop.GetAuthState(),
                hint = AuthHint(loop.GetAuthState()),
            });
            return false;
        }

        static string AuthHint(string state) => state switch
        {
            "Ready" => "已登录",
            "Init" or "Key" => "TDLib 正在启动, 稍后重试",
            "Phone" => "POST /auth/phone {\"phone\":\"+86...\"} 发起登录, 或 POST /auth/qr 扫码",
            "Code" => "POST /auth/code {\"code\":\"...\"} 提交验证码",
            "Password" => "POST /auth/password {\"password\":\"...\"} 提交两步验证密码",
            "QR" => "GET /auth/state 查看 qrLink, 或 POST /auth/qr 重新申请",
            "Email" => "该账号需要邮箱验证, 请改用 TdlChat.cs 交互式登录",
            "Closed" => "TDLib 已关闭会话, 需重启服务",
            _ => "登录状态: " + state,
        };

        // ── HTTP 编解码 ────────────────────────────────────────
        async Task WriteJsonAsync(NetworkStream ns, int status, object payload)
        {
            var json = JsonSerializer.Serialize(payload, jsonOpts);
            var bodyBytes = Encoding.UTF8.GetBytes(json);
            var head = $"HTTP/1.1 {status} {StatusText(status)}\r\n" +
                       "Content-Type: application/json; charset=utf-8\r\n" +
                       $"Content-Length: {bodyBytes.Length}\r\n" +
                       "Cache-Control: no-store\r\n" +
                       "Connection: close\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(head));
            await ns.WriteAsync(bodyBytes);
            await ns.FlushAsync();
        }

        static async Task<(string Method, string Path, string Query, string Body)?> ReadRequestAsync(NetworkStream ns)
        {
            var buffer = new byte[8192];
            using var ms = new MemoryStream();
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int n = await ns.ReadAsync(buffer, 0, buffer.Length);
                if (n <= 0) return null;
                ms.Write(buffer, 0, n);
                headerEnd = IndexOfHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                if (ms.Length > 1024 * 1024) return null;
            }

            var all = ms.ToArray();
            var headerText = Encoding.UTF8.GetString(all, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;

            var method = first[0].ToUpperInvariant();
            var target = first[1];
            var qIdx = target.IndexOf('?');
            var path = qIdx >= 0 ? target[..qIdx] : target;
            var query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

            int contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                var ci = line.IndexOf(':');
                if (ci <= 0) continue;
                if (line[..ci].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line[(ci + 1)..].Trim(), out var cl))
                    contentLength = Math.Max(0, cl);
            }

            using var bodyMs = new MemoryStream();
            var bodyStart = headerEnd + 4;
            if (all.Length > bodyStart) bodyMs.Write(all, bodyStart, all.Length - bodyStart);
            while (bodyMs.Length < contentLength)
            {
                int n = await ns.ReadAsync(buffer, 0, buffer.Length);
                if (n <= 0) break;
                bodyMs.Write(buffer, 0, n);
            }

            var bodyLen = contentLength > 0 ? (int)Math.Min(bodyMs.Length, contentLength) : (int)bodyMs.Length;
            var body = bodyLen > 0 ? Encoding.UTF8.GetString(bodyMs.ToArray(), 0, bodyLen) : "";
            return (method, Uri.UnescapeDataString(path), query, body);
        }

        static int IndexOfHeaderEnd(byte[] buf, int len)
        {
            for (int i = 3; i < len; i++)
            {
                if (buf[i - 3] == 13 && buf[i - 2] == 10 && buf[i - 1] == 13 && buf[i] == 10)
                    return i - 3;
            }
            return -1;
        }

        static string Q(string query, string key)
        {
            foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = kv.IndexOf('=');
                var k = i < 0 ? kv : kv[..i];
                if (!k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                return i < 0 ? "" : Uri.UnescapeDataString(kv[(i + 1)..].Replace('+', ' '));
            }
            return "";
        }

        static JsonDocument ParseBody(string body) =>
            JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);

        static string? Str(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        static int? Int(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var m)) return m;
            return null;
        }

        static bool? Bool(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : null,
                _ => null,
            };
        }

        static string StatusText(int code) => code switch
        {
            200 => "OK",
            202 => "Accepted",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            500 => "Internal Server Error",
            502 => "Bad Gateway",
            _ => "OK",
        };
    }
}
