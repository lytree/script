using System.CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spectre.Console;
static partial class BtsouApp
{
    static async Task<int> SearchAsync(CliOptions o)
    {
        string keyword = o.Keyword!.Trim();

        // 1) 关键词屏蔽词检查(与原程序一致,无开关)
        string? blockedHit = BlockedWords.FirstOrDefault(w => w.Length > 0 && keyword.ToLower().Contains(w.ToLower()));
        if (blockedHit != null)
        {
            Console.Error.WriteLine($"警告: 关键词包含违规词「{blockedHit}」,已拒绝搜索。请更换关键词。");
            return 1;
        }

        // 2) 确定搜索目标库
        List<ResourceConfig> targets;
        if (!string.IsNullOrEmpty(o.Lib))
        {
            var lib = Resources.FirstOrDefault(r => r.Name.Equals(o.Lib, StringComparison.OrdinalIgnoreCase));
            if (lib == null) { Console.Error.WriteLine($"错误: 资源库「{o.Lib}」不存在。可用 list 查看。"); return 1; }
            if (!lib.Enabled) Console.Error.WriteLine($"提示: 资源库「{lib.Name}」未启用,仍将尝试搜索。");
            targets = [lib];
        }
        else
        {
            targets = Resources.Where(r => r.Enabled).ToList();
            if (targets.Count == 0) { Console.Error.WriteLine("错误: 没有启用的资源库。"); return 1; }
        }

        var webViewLibs = targets.Where(r => r.UseWebView2Enabled).ToList();
        var httpLibs = targets.Where(r => !r.UseWebView2Enabled).ToList();
        foreach (var w in webViewLibs)
            Console.Error.WriteLine($"提示: 资源库「{w.Name}」标记为 WebView2 渲染,脚本不支持,已跳过。");

        if (o.Verbose)
            Console.Error.WriteLine($"正在搜索「{keyword}」: {httpLibs.Count} 个资源库 × 最多 {o.Pages} 页(并发 {o.Concurrency})");

        // 3) 并发搜索(Spectre 进度条走 stderr,stdout 留给结果/机器可读输出)
        var results = new ConcurrentBag<SearchResultItem>();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = o.Concurrency, CancellationToken = cts.Token };
            if (AnsiConsole.Profile.Capabilities.Interactive && httpLibs.Count > 0)
            {
                // 交互终端:Spectre 进度条(stderr)
                var progress = Err.Progress()
                    .AutoClear(false)
                    .Columns(new TaskDescriptionColumn(), new ProgressBarColumn(), new PercentageColumn(), new ElapsedTimeColumn());
                await progress.StartAsync(async ctx =>
                {
                    int total = httpLibs.Count;
                    var progressTask = ctx.AddTask($"[green]搜索 {total} 个资源库[/]");
                    progressTask.MaxValue = total;
                    int completed = 0;
                    await Parallel.ForEachAsync(httpLibs, parallelOptions, async (lib, ct) =>
                    {
                        await SearchLibAsync(lib, keyword, o, results, ct);
                        int done = Interlocked.Increment(ref completed);
                        progressTask.Value = done;
                        progressTask.Description = $"[green]{done}/{total}[/] 个资源库已完成";
                    });
                    progressTask.StopTask();
                });
            }
            else
            {
                // 非交互(管道/重定向):不渲染进度,直接并发抓取
                await Parallel.ForEachAsync(httpLibs, parallelOptions,
                    async (lib, ct) => await SearchLibAsync(lib, keyword, o, results, ct));
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
        }
        sw.Stop();

        var all = results.ToList();
        Err.MarkupLine($"抓取完成: [bold]原始 {all.Count} 条[/],耗时 [cyan]{sw.Elapsed.TotalSeconds:0.0}s[/]");

        // 4) 过滤
        var filtered = ApplyFilters(all, keyword, o);

        // 5) 排序
        filtered = SortResults(filtered, o);

        // 6) 输出
        if (o.Csv != null) WriteCsv(filtered, o.Csv);
        if (o.Json) WriteJson(filtered);
        if (o.MagnetOnly) WriteMagnets(filtered, o);
        else if (!o.Json) WriteTable(filtered, o);

        Err.MarkupLine($"最终结果: [green]{filtered.Count} 条[/]");
        return 0;
    }

    // ---- 单库搜索:翻页直到下一页指示消失 / 结果为空 / 达到 --pages ----
    static async Task SearchLibAsync(ResourceConfig lib, string keyword, CliOptions o,
        ConcurrentBag<SearchResultItem> results, CancellationToken ct)
    {
        int page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (page > o.Pages) break;

            string url = BuildSearchUrl(lib, keyword, page);
            try
            {
                string? content = await FetchHtmlAsync(url);
                if (content == null) { Console.Error.WriteLine($"[{lib.Name}] 第{page}页 请求失败,停止。"); break; }

                List<SearchResultItem> items;
                bool hasNext = false;

                if (lib.IsApi)
                {
                    if (!ApiMappings.TryGetValue(lib.Name, out var m))
                    { Console.Error.WriteLine($"[{lib.Name}] 缺少 API 映射,跳过。"); break; }
                    (items, hasNext) = ParseApiResults(content, m, page, lib.Name);
                    if (o.Verbose) Console.Error.WriteLine($"[{lib.Name}] API 第{page}页 解析 {items.Count} 条,hasNext={hasNext}");
                }
                else
                {
                    items = ParseResults(content, lib.ResultSeparator, url, lib.Name);
                    bool anyMagnet = items.Any(i => i.MagnetLink.Length > 0);
                    if (anyMagnet)
                        items = items.Where(i => i.MagnetLink.Length > 0).ToList();
                    else if (items.Count > 0)
                        items = await FetchDetailsAsync(items);   // 列表页无磁链 -> 详情页补全

                    if (lib.NextPageIndicator.Length > 0)
                    {
                        string decoded = WebUtility.HtmlDecode(lib.NextPageIndicator);
                        hasNext = content.Contains(lib.NextPageIndicator, StringComparison.OrdinalIgnoreCase)
                               || content.Contains(decoded, StringComparison.OrdinalIgnoreCase);
                    }
                    if (o.Verbose) Console.Error.WriteLine($"[{lib.Name}] 第{page}页 解析 {items.Count} 条,hasNext={hasNext}");
                }

                if (items.Count == 0) break;
                foreach (var it in items) { it.Library = lib.Name; results.Add(it); }
                if (!hasNext) break;
                page++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{lib.Name}] 第{page}页 出错: {ex.Message}");
                break;
            }
        }
    }

    // ======================================================================
    // URL 构造 / 关键词编码
    // ======================================================================
    static string EncodeKeyword(string keyword, string encodeType)
    {
        if (string.IsNullOrEmpty(encodeType) || encodeType == "UrlEncode")
            return Uri.EscapeDataString(keyword);
        if (encodeType == "Base64UrlSafe")
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(keyword)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        if (encodeType == "Hex")
            return Convert.ToHexString(Encoding.UTF8.GetBytes(keyword)).ToLowerInvariant();
        if (encodeType == "Raw")
            return keyword;
        return Uri.EscapeDataString(keyword);
    }

    static string BuildSearchUrl(ResourceConfig config, string keyword, int page)
        => config.SearchUrlTemplate.Replace("{keyword}", EncodeKeyword(keyword, config.EncodeType))
                                   .Replace("{page}", page.ToString());

    // ======================================================================
    // HTML 列表解析(与 ParseResults 一致)
    // ======================================================================
    public static List<SearchResultItem> ParseResults(string html, string separator, string baseUrl, string resourceName)
    {
        var list = new List<SearchResultItem>();
        if (string.IsNullOrEmpty(html) || string.IsNullOrEmpty(separator)) return list;

        var categorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "XXX", "Video", "Hentai", "Pictures", "Doujinshi", "Games", "Lossless", "Audio" };

        foreach (string chunk in html.Split(new[] { separator }, StringSplitOptions.RemoveEmptyEntries))
        {
            string text = chunk.Trim();
            if (text.Length == 0 || text == "</tr>") continue;

            var item = new SearchResultItem();
            Match m = Patterns.ATag.Match(text);
            string? href = null, linkText = null;
            while (m.Success)
            {
                href = m.Groups[1].Value;
                linkText = Regex.Replace(m.Groups[2].Value, "<[^>]+>", "").Trim();
                if (!string.IsNullOrEmpty(linkText) && !categorySet.Contains(linkText)) break;
                m = m.NextMatch();
            }
            if (string.IsNullOrEmpty(href) && string.IsNullOrEmpty(linkText)) continue;

            Match m2 = Patterns.TitleAttr.Match(m.Value);
            string titleAttr = m2.Success ? m2.Groups[1].Value.Trim() : "";
            linkText = WebUtility.HtmlDecode(linkText);
            titleAttr = WebUtility.HtmlDecode(titleAttr);
            item.Title = resourceName == "U3C3" ? linkText
                        : (!string.IsNullOrEmpty(titleAttr) ? titleAttr : linkText);

            if (!string.IsNullOrEmpty(href))
            {
                if (!href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    if (href.StartsWith("//")) href = "https:" + href;
                    else href = new Uri(new Uri(baseUrl), href).ToString();
                }
                item.DetailUrl = href;
            }

            Match mm = Patterns.Magnet.Match(text);
            if (mm.Success)
                item.MagnetLink = WebUtility.HtmlDecode(mm.Groups[1].Value);   // 解码 &amp; 等实体,保证磁链可用
            else
            {
                Match hm = Patterns.Hash.Match(text);
                if (hm.Success)
                {
                    int idx = hm.Index;
                    bool ok = false;
                    if (idx > 0 && (text[idx - 1] == ':' || text[idx - 1] == '/') && idx + 40 < text.Length)
                    {
                        char c = text[idx + 40];
                        if (c == '&' || c == '"' || c == '.' || c == '>') ok = true;
                    }
                    if (ok) item.MagnetLink = "magnet:?xt=urn:btih:" + hm.Value.ToUpper();
                }
            }

            string size = "";
            Match sm = Patterns.Size.Match(text);
            if (sm.Success) size = sm.Groups[1].Value.Trim();
            else
            {
                Match st = Patterns.SizeTd.Match(text);
                if (st.Success) size = st.Groups[1].Value.Replace(",", "") + " " + st.Groups[2].Value.ToUpper();
                else
                {
                    Match sc = Patterns.SizeCenter.Match(text);
                    if (sc.Success) size = sc.Groups[1].Value.Replace(",", "") + " " + sc.Groups[2].Value.ToUpper();
                }
            }
            if (size.Length > 0) item.Size = size;

            string time = "";
            Match tm = Patterns.Time.Match(text);
            if (tm.Success) time = ConvertToAbsoluteDate(tm.Groups[1].Value.Trim());
            else
            {
                Match dc = Patterns.DateColl.Match(text);
                if (dc.Success) time = ConvertEnglishDate(dc.Groups[1].Value.Trim());
                else
                {
                    Match df = Patterns.DateFallback.Match(text);
                    if (df.Success) time = ConvertEnglishDate(df.Groups[1].Value.Trim());
                    else
                    {
                        Match dy = Patterns.DateYmd.Match(text);
                        if (dy.Success) time = dy.Groups[1].Value;
                    }
                }
            }
            item.UpdateTime = time;

            Match hot = Patterns.Hot.Match(text);
            if (hot.Success) item.Popularity = hot.Groups[1].Value.Trim();

            if (item.Title.Length > 0 || item.MagnetLink.Length > 0 || item.DetailUrl.Length > 0)
                list.Add(item);
        }
        return list;
    }

    // ======================================================================
    // API JSON 解析(点分隔路径)
    // ======================================================================
    static (List<SearchResultItem>, bool) ParseApiResults(string json, ApiMapping m, int page, string libName)
    {
        var list = new List<SearchResultItem>();
        try
        {
            JsonNode? root = JsonNode.Parse(json);
            if (root == null) return (list, false);

            JsonNode? codeNode = GetJsonNode(root, m.CodeField);
            if (codeNode?.ToString() != m.SuccessValue) return (list, false);

            JsonNode? listNode = GetJsonNode(root, m.ListPath);
            if (listNode is not JsonArray arr) return (list, false);

            foreach (JsonNode? node in arr)
            {
                if (node is not JsonObject o) continue;
                string hash = GetStr(o, m.HashField);
                string id = GetStr(o, m.IdField);
                long bytes = 0;
                JsonNode? sz = GetJsonNode(o, m.SizeField);
                if (sz != null)
                {
                    if (sz is JsonValue v)
                    {
                        if (!v.TryGetValue<long>(out bytes)) long.TryParse(sz.ToString(), out bytes);
                    }
                    else long.TryParse(sz.ToString(), out bytes);
                }
                string date = GetStr(o, m.DateField).Split(new[] { ' ', 'T' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                list.Add(new SearchResultItem
                {
                    Title = CleanTitle(GetStr(o, m.TitleField)),
                    Size = FormatFileSize(bytes),
                    UpdateTime = date,
                    MagnetLink = hash.Length > 0 ? "magnet:?xt=urn:btih:" + hash : "",
                    DetailUrl = m.DetailUrlTemplate.Length > 0 && id.Length > 0 ? m.DetailUrlTemplate.Replace("{id}", id) : "",
                    Library = libName,
                });
            }

            int total = 0;
            JsonNode? totalNode = GetJsonNode(root, m.TotalField);
            if (totalNode != null) int.TryParse(totalNode.ToString(), out total);
            int pageSize = m.PageSize > 0 ? m.PageSize : 20;
            return (list, page * pageSize < total);
        }
        catch
        {
            return (list, false);
        }
    }

    static JsonNode? GetJsonNode(JsonNode? node, string? path)
    {
        if (string.IsNullOrEmpty(path) || node == null) return null;
        foreach (string seg in path.Split('.'))
        {
            if (node is not JsonObject o || !o.TryGetPropertyValue(seg, out JsonNode? child)) return null;
            node = child;
        }
        return node;
    }

    static string GetStr(JsonObject o, string field)
        => o.TryGetPropertyValue(field, out JsonNode? v) && v != null ? v.ToString() : "";

    static string CleanTitle(string title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        title = WebUtility.HtmlDecode(title);
        title = Regex.Replace(title, "<[^>]+>", "");
        return title.Trim();
    }

    // ======================================================================
    // 详情页磁链补全(并发 10,与 FetchDetailsAsync 一致)
    // ======================================================================
    static async Task<List<SearchResultItem>> FetchDetailsAsync(List<SearchResultItem> items)
    {
        var valid = new List<SearchResultItem>();
        using var sem = new SemaphoreSlim(10);
        var tasks = items.Select(async item =>
        {
            await sem.WaitAsync();
            try
            {
                if (string.IsNullOrEmpty(item.DetailUrl)) return;
                string? html = await FetchHtmlAsync(item.DetailUrl);
                if (html == null) return;

                Match m = Patterns.InputMagnet.Match(html);
                if (!m.Success) m = Patterns.AMagnet.Match(html);
                if (!m.Success) m = Patterns.Magnet.Match(html);
                if (!m.Success) return;

                item.MagnetLink = WebUtility.HtmlDecode(m.Groups[1].Value);

                Match sm = Patterns.SizeDetail.Match(html);
                if (sm.Success)
                    item.Size = sm.Groups[1].Value.Replace(",", "") + " " + sm.Groups[2].Value.ToUpper();

                string ut = "";
                Match dm = Patterns.DateDetail.Match(html);
                if (dm.Success) ut = dm.Groups[1].Value;
                else
                {
                    Match fb = Patterns.DateYmd.Match(html);
                    if (fb.Success) ut = fb.Groups[1].Value;
                }
                if (ut.Length > 0) item.UpdateTime = ut;

                lock (valid) valid.Add(item);
            }
            catch { /* 单条详情失败忽略 */ }
            finally { sem.Release(); }
        }).ToList();
        await Task.WhenAll(tasks);
        return valid;
    }

    // ======================================================================
    // 日期转换
    // ======================================================================
    static string ConvertEnglishDate(string dateStr)
    {
        if (string.IsNullOrEmpty(dateStr)) return "";
        Match m = Regex.Match(dateStr, "([A-Za-z]+)\\.?\\s*(\\d{1,2})(?:st|nd|rd|th)?\\s*'(\\d{2})");
        if (m.Success)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                { "Jan",1 },{ "Feb",2 },{ "Mar",3 },{ "Apr",4 },{ "May",5 },{ "Jun",6 },
                { "Jul",7 },{ "Aug",8 },{ "Sep",9 },{ "Oct",10 },{ "Nov",11 },{ "Dec",12 },
            };
            if (map.TryGetValue(m.Groups[1].Value, out int month))
            {
                try
                {
                    var dt = new DateTime(2000 + int.Parse(m.Groups[3].Value), month, int.Parse(m.Groups[2].Value));
                    return dt.ToString("yyyy-MM-dd");
                }
                catch { }
            }
        }
        foreach (string fmt in new[] { "MMM. dd 'yy", "MMM dd 'yy", "MMM. dd yy", "MMM dd yy" })
        {
            if (DateTime.TryParseExact(dateStr, fmt, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out DateTime d))
                return d.ToString("yyyy-MM-dd");
        }
        return "";
    }

    static string ConvertToAbsoluteDate(string timeStr)
    {
        if (string.IsNullOrEmpty(timeStr)) return "";
        if (DateTime.TryParseExact(timeStr, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime d))
            return d.ToString("yyyy-MM-dd");

        Match m = Regex.Match(timeStr, "(\\d+)\\s*(年前|个月前|天前|小时前|分钟前)");
        if (m.Success)
        {
            int n = int.Parse(m.Groups[1].Value);
            DateTime now = DateTime.Now;
            DateTime r = m.Groups[2].Value switch
            {
                "年前" => now.AddYears(-n),
                "个月前" => now.AddMonths(-n),
                "天前" => now.AddDays(-n),
                "小时前" => now.AddHours(-n),
                "分钟前" => now.AddMinutes(-n),
                _ => now,
            };
            return r.ToString("yyyy-MM-dd");
        }
        return timeStr;
    }

    // ======================================================================
    // 大小 / 热度
    // ======================================================================
    static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double v = bytes;
        while (v >= 1024 && i < units.Length - 1) { i++; v /= 1024; }
        return $"{v:0.##} {units[i]}";
    }

    static long ParseSizeToBytes(string sizeStr)
    {
        if (string.IsNullOrEmpty(sizeStr)) return 0;
        Match m = Regex.Match(sizeStr, "([\\d.]+)\\s*([TtGgMmKk]?B?)");
        if (!m.Success) return 0;
        double v = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        string u = m.Groups[2].Value.ToUpper();
        long mult = u.StartsWith("T") ? 1099511627776L
                  : u.StartsWith("G") ? 1073741824L
                  : u.StartsWith("M") ? 1048576L
                  : u.StartsWith("K") ? 1024L : 1L;
        return (long)(v * mult);
    }

    static int CompareSize(string s1, string s2)
    {
        if (string.IsNullOrEmpty(s1) && string.IsNullOrEmpty(s2)) return 0;
        if (string.IsNullOrEmpty(s1)) return 1;
        if (string.IsNullOrEmpty(s2)) return -1;
        return ParseSizeToBytes(s1).CompareTo(ParseSizeToBytes(s2));
    }

    static int ComparePopularity(string p1, string p2)
    {
        if (string.IsNullOrEmpty(p1) && string.IsNullOrEmpty(p2)) return 0;
        if (string.IsNullOrEmpty(p1)) return 1;
        if (string.IsNullOrEmpty(p2)) return -1;
        if (int.TryParse(p1, out int a) && int.TryParse(p2, out int b)) return a.CompareTo(b);
        return string.Compare(p1, p2, StringComparison.Ordinal);
    }

    static string ExtractHash(string magnet)
    {
        if (string.IsNullOrEmpty(magnet)) return "";
        Match m = Regex.Match(magnet, "btih:([a-fA-F0-9]{40})", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }

    static string TorrentUrl(string magnet)
        => TorrentUrlPrefix.Length > 0 && ExtractHash(magnet).Length > 0
            ? TorrentUrlPrefix + ExtractHash(magnet) + ".torrent" : "";

    // ======================================================================
    // 过滤(与 ApplyFilters 顺序一致)
    // ======================================================================
    static List<SearchResultItem> ApplyFilters(List<SearchResultItem> source, string keyword, CliOptions o)
    {
        var list = source.ToList();

        // 1) HKW 广告词清理
        if (!o.NoHkw)
        {
            const string domainPattern =
                @"\b[a-zA-Z0-9][a-zA-Z0-9.-]*\.(com|net|org|cn|tv|cc|xyz|top|club|site|vip|wang|ren|shop|online|tech|live|video|fun|art|space|host|cloud|app|dev|io|me|co|uk|de|jp|fr|ru|au|ca|in|id|ph|sg|hk|tw|kr|nl|se|no|fi|dk|pl|it|es|pt|br|mx|ar|cl|nz|za|ng|eg|sa|ae|tr|il|my|th|vn)\b";
            var brackets = new (string, string)[] {
                (@"\(", @"\)"), (@"\[", @"\]"), (@"\{", @"\}"), ("<", ">"),
                ("（", "）"), ("【", "】"), ("《", "》"),
            };
            foreach (var item in list)
            {
                if (string.IsNullOrEmpty(item.Title)) continue;
                string t = item.Title;
                foreach (var (open, close) in brackets)
                {
                    bool replaced;
                    do
                    {
                        replaced = false;
                        t = Regex.Replace(t, open + "(.*?)" + close, mm =>
                        {
                            string inner = mm.Groups[1].Value;
                            if (string.IsNullOrWhiteSpace(inner) || Regex.IsMatch(inner, domainPattern, RegexOptions.IgnoreCase))
                            { replaced = true; return ""; }
                            return mm.Value;
                        }, RegexOptions.IgnoreCase);
                    } while (replaced);
                }
                t = Regex.Replace(t, domainPattern, "", RegexOptions.IgnoreCase);
                foreach (string w in AdWords)
                    if (w.Length > 0) t = Regex.Replace(t, Regex.Escape(w), "", RegexOptions.IgnoreCase);
                t = Regex.Replace(t, @"\s+", " ").Trim();
                item.Title = t;
            }
        }

        // 2) 屏蔽词(标题过滤,与原程序一致,无开关)
        if (BlockedWords.Count > 0)
        {
            list = list.Where(item =>
            {
                if (string.IsNullOrEmpty(item.Title)) return true;
                string lower = item.Title.ToLower();
                return !BlockedWords.Any(w => w.Length > 0 && lower.Contains(w.ToLower()));
            }).ToList();
        }

        // 3) 精确匹配
        if (o.Precise && keyword.Length > 0)
            list = list.Where(item => item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        // 4) 智能滤词
        if (!o.NoIntel && IntelWords.Count > 0)
        {
            list = list.Where(item => string.IsNullOrEmpty(item.Title) ||
                !IntelWords.Any(w => w.Length > 0 && item.Title.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        }

        // 5) 自定义正则
        if (!string.IsNullOrEmpty(o.Regex))
        {
            try
            {
                var re = new Regex(o.Regex);
                list = list.Where(item => re.IsMatch(item.Title)).ToList();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"警告: 正则表达式错误,已忽略正则过滤: {ex.Message}");
            }
        }

        // 6) 最小大小
        if (o.MinSizeBytes > 0)
            list = list.Where(item => ParseSizeToBytes(item.Size) >= o.MinSizeBytes).ToList();

        // 7) 按磁链去重
        if (!o.NoDedupe)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            list = list.Where(item =>
            {
                if (string.IsNullOrEmpty(item.MagnetLink)) return true;
                return seen.Add(item.MagnetLink);
            }).ToList();
        }

        // 8) 本地举报哈希
        if (ReportedHashes.Count > 0 && !o.NoReport)
            list = list.Where(item => string.IsNullOrEmpty(item.MagnetLink) ||
                !ReportedHashes.Contains(ExtractHash(item.MagnetLink))).ToList();

        return list;
    }

    // ======================================================================
    // 排序
    // ======================================================================
    static List<SearchResultItem> SortResults(List<SearchResultItem> source, CliOptions o)
    {
        if (string.IsNullOrEmpty(o.Sort)) return source;
        var list = source.ToList();
        Comparison<SearchResultItem> cmp = o.Sort switch
        {
            "size" => (a, b) => CompareSize(a.Size, b.Size),
            "date" => (a, b) => string.Compare(a.UpdateTime ?? "", b.UpdateTime ?? "", StringComparison.Ordinal),
            "hot" => (a, b) => ComparePopularity(a.Popularity, b.Popularity),
            "title" => (a, b) => string.Compare(a.Title ?? "", b.Title ?? "", StringComparison.Ordinal),
            _ => (a, b) => 0,
        };
        list.Sort(cmp);
        if (o.Desc) list.Reverse();
        return list;
    }

    // ======================================================================
    // 输出
    // ======================================================================
}
