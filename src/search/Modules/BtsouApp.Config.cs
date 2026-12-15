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
    public const string ResPoolUrl = "https://www.pc936.com/u/UpData/BTSOU_Plus/ResPool.txt";
    public const string ApiMappingUrl = "https://www.pc936.com/u/UpData/BTSOU_Plus/ApiMapping.txt";
    public const string UpdateInfoUrl = "http://www.pc936.com/u/Updata/BTSOU_Plus/UpData.txt";

    // ---- 状态(由配置加载填充) ----
    static readonly List<ResourceConfig> Resources = [];
    static readonly Dictionary<string, ApiMapping> ApiMappings = new(StringComparer.OrdinalIgnoreCase);
    static readonly List<string> BlockedWords = [];
    static readonly List<string> AdWords = [];
    static readonly List<string> IntelWords = [];
    static string QrUrlPrefix = "";
    static string TorrentUrlPrefix = "";
    static string PreviewUrlPrefix = "";
    static string SubscribeUrl = "";
    static string ConfigVersion = "";

    static HttpClient? _http;
    static readonly HashSet<string> ReportedHashes = new(StringComparer.OrdinalIgnoreCase);

    // Spectre 绑定到 stderr 的控制台:进度条/日志走它,避免污染 stdout 的 JSON/磁链/CSV 机器输出
    static readonly IAnsiConsole Err = AnsiConsole.Create(new AnsiConsoleSettings
    {
        Out = new AnsiConsoleOutput(Console.Error),
    });

    public static async Task<int> RunAsync(CliOptions o)
    {
        _http = CreateHttpClient(o);
        LoadReportedHashes();   // 本地 Report.dll(存在才生效)

        switch (o.Command)
        {
            case "list":
                if (!await LoadConfigAsync(o)) return 1;
                PrintList();
                return 0;
            case "sync":
                return await SyncSourcesAsync(o);
            case "update":
                await CheckUpdateAsync(o);
                return 0;
            case "search":
                if (string.IsNullOrEmpty(o.Keyword)) { Console.Error.WriteLine("错误: search 需要关键词,如: search 星际穿越"); return 1; }
                if (!await LoadConfigAsync(o)) return 1;
                return await SearchAsync(o);
            default:
                Console.Error.WriteLine($"未知命令: {o.Command}");
                CliHelp.Print();
                return 1;
        }
    }

    // ======================================================================
    // 配置加载:远程优先 -> 本地缓存回退 -> 显式 --config
    // ======================================================================
    static async Task<bool> LoadConfigAsync(CliOptions o)
    {
        string resContent = "", apiContent = "";
        bool fromRemote = false;

        // 1) 显式指定来源
        if (!string.IsNullOrEmpty(o.ConfigSource))
        {
            resContent = await ReadSourceAsync(o.ConfigSource, o.TimeoutSec) ?? "";
            if (resContent.Length == 0) { Console.Error.WriteLine($"错误: 无法读取 --config 指定来源: {o.ConfigSource}"); return false; }
        }
        else if (!o.Offline)
        {
            // 2) 远程(短超时)
            resContent = await ReadSourceAsync(ResPoolUrl, Math.Min(10, o.TimeoutSec)) ?? "";
            if (resContent.Length > 0)
            {
                fromRemote = true;
                TryWriteCache("ResPool.txt", resContent);   // 顺手刷新原始缓存
            }
        }
        if (resContent.Length == 0)
        {
            // 3) 本地回退:优先已解析快照 sources.json,其次原始 ResPool.txt
            string? snapshot = FindCacheFile("sources.json");
            if (snapshot != null)
            {
                if (LoadFromSourcesFile(snapshot))
                {
                    if (o.Verbose) Console.Error.WriteLine($"[配置] 使用本地解析快照: {snapshot}");
                    return true;
                }
            }
            string? cache = FindCacheFile("ResPool.txt");
            if (cache == null) { Console.Error.WriteLine("错误: 无法获取 ResPool.txt 配置(网络不可用且无本地缓存)。可用 --offline 或 --config 指定。"); return false; }
            resContent = File.ReadAllText(cache);
            if (o.Verbose) Console.Error.WriteLine($"[配置] 使用本地缓存: {cache}");
        }

        // API 映射(可选,仅 API 库需要)
        if (!string.IsNullOrEmpty(o.ApiMappingSource))
            apiContent = await ReadSourceAsync(o.ApiMappingSource, o.TimeoutSec) ?? "";
        else if (!o.Offline)
        {
            apiContent = await ReadSourceAsync(ApiMappingUrl, Math.Min(10, o.TimeoutSec)) ?? "";
            if (apiContent.Length > 0) TryWriteCache("ApiMapping.txt", apiContent);
        }
        if (apiContent.Length == 0)
        {
            string? c = FindCacheFile("ApiMapping.txt");
            if (c != null) apiContent = File.ReadAllText(c);
        }

        ParseResPool(resContent);
        ParseApiMapping(apiContent);

        // 远程(或 --config)加载成功 → 解析结果直接存储到本地并记录地址
        if (fromRemote || o.ConfigSource != null || o.ApiMappingSource != null)
            TrySaveSources(SnapshotSources());

        if (o.Verbose)
            Console.Error.WriteLine($"[配置] 版本={ConfigVersion},资源库 {Resources.Count} 个,屏蔽词 {BlockedWords.Count} 个,API 映射 {ApiMappings.Count} 个");
        return true;
    }

    // ======================================================================
    // 搜索源本地快照:解析结果持久化 + 地址清单
    // ======================================================================
    static SourcesData SnapshotSources() => new()
    {
        Version = ConfigVersion,
        ResPoolUrl = ResPoolUrl,
        ApiMappingUrl = ApiMappingUrl,
        UpdateUrl = UpdateInfoUrl,
        FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        QrUrlPrefix = QrUrlPrefix,
        TorrentUrlPrefix = TorrentUrlPrefix,
        PreviewUrlPrefix = PreviewUrlPrefix,
        SubscribeUrl = SubscribeUrl,
        BlockedWords = BlockedWords.ToList(),
        AdWords = AdWords.ToList(),
        IntelWords = IntelWords.ToList(),
        Resources = Resources.ToList(),
        ApiMappings = ApiMappings.Values.ToList(),
    };

    static readonly JsonSerializerOptions SourceJsonOpts = new()
    {
        WriteIndented = true,
        IncludeFields = true,   // ResourceConfig/ApiMapping 使用公共字段
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static bool TrySaveSources(SourcesData data)
    {
        try
        {
            string? dir = FindOrCreateCacheDir();
            if (dir == null) return false;
            File.WriteAllText(Path.Combine(dir, "sources.json"), JsonSerializer.Serialize(data, SourceJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "sources.txt"), BuildSourcesTxt(data), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"提示: 搜索源快照写入失败(不影响本次运行): {ex.Message}");
            return false;
        }
    }

    static bool LoadFromSourcesFile(string path)
    {
        try
        {
            var data = JsonSerializer.Deserialize<SourcesData>(File.ReadAllText(path), SourceJsonOpts);
            if (data == null) return false;
            ConfigVersion = data.Version;
            QrUrlPrefix = data.QrUrlPrefix; TorrentUrlPrefix = data.TorrentUrlPrefix;
            PreviewUrlPrefix = data.PreviewUrlPrefix; SubscribeUrl = data.SubscribeUrl;
            BlockedWords.Clear(); BlockedWords.AddRange(data.BlockedWords);
            AdWords.Clear(); AdWords.AddRange(data.AdWords);
            IntelWords.Clear(); IntelWords.AddRange(data.IntelWords);
            Resources.Clear(); Resources.AddRange(data.Resources);
            ApiMappings.Clear();
            foreach (var m in data.ApiMappings) ApiMappings[m.Name] = m;
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[配置] sources.json 解析失败({ex.Message}),回退原始缓存");
            return false;
        }
    }

    static string BuildSourcesTxt(SourcesData d)
    {
        var sb = new StringBuilder();
        sb.AppendLine("BTSOU_Plus 搜索源清单(本地解析快照)");
        sb.AppendLine($"配置版本: {d.Version}");
        sb.AppendLine($"抓取时间: {d.FetchedAt}");
        sb.AppendLine("来源地址:");
        sb.AppendLine($"  ResPool    : {d.ResPoolUrl}");
        sb.AppendLine($"  ApiMapping : {d.ApiMappingUrl}");
        sb.AppendLine($"  更新检测   : {d.UpdateUrl}");
        sb.AppendLine();
        sb.AppendLine($"资源库 {d.Resources.Count} 个:");
        sb.AppendLine();
        int i = 0;
        foreach (var r in d.Resources)
        {
            i++;
            sb.AppendLine($"[{i}] {r.Name}{(r.Enabled ? "  启用" : "  停用")}{(r.NeedProxy ? "  需代理" : "")}{(r.IsApi ? "  API" : "")}");
            sb.AppendLine($"    搜索地址: {r.SearchUrlTemplate.Replace("{keyword}", "<关键词>").Replace("{page}", "<页码>")}");
            if (r.NavigationPage.Length > 0) sb.AppendLine($"    导航页  : {r.NavigationPage}");
        }
        if (d.TorrentUrlPrefix.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"种子地址前缀: {d.TorrentUrlPrefix}");
        }
        if (d.BlockedWords.Count > 0)
            sb.AppendLine($"屏蔽词 {d.BlockedWords.Count} 个、广告词 {d.AdWords.Count} 个、智能滤词 {d.IntelWords.Count} 个(详见 sources.json)");
        return sb.ToString();
    }

    // 输出"记录地址"摘要(sync 命令 / --verbose 使用)
    static void PrintSourcesSummary(SourcesData d, string dir)
    {
        Err.MarkupLine($"[bold]搜索源已解析并存储到本地[/]");
        Err.MarkupLine($"  配置版本: [yellow]{d.Version}[/]  抓取时间: [cyan]{d.FetchedAt}[/]");
        Err.MarkupLine($"  来源地址: [blue]{d.ResPoolUrl}[/]");
        if (d.Resources.Count > 0)
        {
            Err.MarkupLine($"  资源库 {d.Resources.Count} 个:");
            int i = 0;
            foreach (var r in d.Resources)
            {
                i++;
                string addr = r.SearchUrlTemplate.Replace("{keyword}", "<关键词>").Replace("{page}", "<页码>");
                Err.MarkupLine($"    [[{i,2}]] [green]{Markup.Escape(r.Name)}[/] {(r.Enabled ? "" : "[grey](停用)[/] ")}{Markup.Escape(addr)}");
            }
        }
        Err.MarkupLine($"  文件: [green]{Path.Combine(dir, "sources.json")}[/] / [green]sources.txt[/]");
    }

    static async Task<string?> ReadSourceAsync(string urlOrPath, int timeoutSec)
    {
        if (urlOrPath.StartsWith("http://") || urlOrPath.StartsWith("https://"))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
                return await _http!.GetStringAsync(urlOrPath, cts.Token);
            }
            catch { return null; }
        }
        return File.Exists(urlOrPath) ? File.ReadAllText(urlOrPath) : null;
    }

    static void ParseResPool(string content)
    {
        Resources.Clear(); BlockedWords.Clear(); AdWords.Clear(); IntelWords.Clear();
        QrUrlPrefix = ""; TorrentUrlPrefix = ""; PreviewUrlPrefix = ""; SubscribeUrl = ""; ConfigVersion = "";

        bool inLibrary = false;
        foreach (string rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.TrimEnd('\t').Trim();
            if (line == "库=") { inLibrary = true; continue; }

            if (!inLibrary)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                switch (key)
                {
                    case "版本": ConfigVersion = val; break;
                    case "二维码": QrUrlPrefix = val; break;
                    case "种子": TorrentUrlPrefix = val; break;
                    case "预览": PreviewUrlPrefix = val; break;
                    case "订阅": SubscribeUrl = val; break;
                    case "广告词": SplitWords(val, AdWords); break;
                    case "屏蔽词": SplitWords(val, BlockedWords); break;
                    case "智能滤": SplitWords(val, IntelWords); break;
                    case "女优": SplitWords(val, IntelWords); break;   // 与原程序一致:并入智能滤词
                }
            }
            else
            {
                string[] p = rawLine.Split('\t');
                if (p.Length < 5) continue;
                Resources.Add(new ResourceConfig
                {
                    Name = p[0].Trim(),
                    Enabled = p[1].Trim().Equals("True", StringComparison.OrdinalIgnoreCase),
                    NeedProxy = p[2].Trim().Equals("True", StringComparison.OrdinalIgnoreCase),
                    SearchUrlTemplate = p[3].Trim(),
                    ResultSeparator = p[4].Trim(),
                    NextPageIndicator = p.Length > 5 ? p[5].Trim() : "",
                    UseWebView2Raw = p.Length > 6 ? p[6].Trim() : "",
                    EncodeType = p.Length > 7 ? p[7].Trim() : "UrlEncode",
                    IsApi = p.Length > 8 && p[8].Trim().Equals("True", StringComparison.OrdinalIgnoreCase),
                    NavigationPage = p.Length > 9 ? p[9].Trim() : "",
                    FixedRules = p.Length > 10 && p[10].Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                });
            }
        }
    }

    static void SplitWords(string val, List<string> target)
    {
        foreach (string w in val.Split(','))
        {
            string t = w.Trim();
            if (t.Length > 0) target.Add(t);
        }
    }

    static void ParseApiMapping(string content)
    {
        ApiMappings.Clear();
        if (string.IsNullOrEmpty(content)) return;
        foreach (string line in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#")) continue;
            string[] p = line.Split('\t');
            if (p.Length < 12) continue;
            if (p[0].Trim() == "Name" || p[0].TrimStart().StartsWith("对应")) continue;   // 跳过表头行
            ApiMappings[p[0].Trim()] = new ApiMapping
            {
                Name = p[0].Trim(),
                ListPath = p[1].Trim(),
                TitleField = p[2].Trim(),
                SizeField = p[3].Trim(),
                HashField = p[4].Trim(),
                DateField = p[5].Trim(),
                TotalField = p[6].Trim(),
                CodeField = p[7].Trim(),
                SuccessValue = p[8].Trim(),
                PageSize = int.TryParse(p[9].Trim(), out int ps) ? ps : 20,
                IdField = p[10].Trim(),
                DetailUrlTemplate = p[11].Trim(),
            };
        }
    }

    static void LoadReportedHashes()
    {
        if (!File.Exists("Report.dll")) return;
        try
        {
            foreach (string line in File.ReadAllLines("Report.dll", Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] p = line.Split('\t');
                if (p.Length >= 4)
                {
                    string h = p[3].Trim();
                    if (h.Length > 0) ReportedHashes.Add(h);
                }
            }
        }
        catch { /* 本地举报文件损坏则忽略 */ }
    }

    // ======================================================================
    // list
    // ======================================================================
    static void PrintList()
    {
        // 非交互(管道/重定向):纯文本,避免 Spectre 表格在窄宽度下错位
        if (!AnsiConsole.Profile.Capabilities.Interactive)
        {
            Console.WriteLine($"BTSOU_Plus 资源库配置 (版本={ConfigVersion})  共 {Resources.Count} 个库");
            Console.WriteLine();
            Console.WriteLine($"{"名称",-10}{"启用",-5}{"代理",-5}{"API",-5}{"编码",-13}{"下一页指示",-12}URL 模板");
            foreach (var r in Resources.OrderByDescending(x => x.Enabled).ThenBy(x => x.Name))
            {
                Console.WriteLine($"{r.Name,-10}{(r.Enabled ? "✓" : "✗"),-5}{(r.NeedProxy ? "✓" : "-"),-5}{(r.IsApi ? "✓" : "-"),-5}{r.EncodeType,-13}{r.NextPageIndicator,-12}{r.SearchUrlTemplate}");
            }
            Console.WriteLine();
            Console.WriteLine("提示: search 默认搜索全部启用库;用 --lib <名称> 指定单个库;--pages N 控制翻页。");
            return;
        }

        AnsiConsole.MarkupLine($"[bold]BTSOU_Plus 资源库配置[/] [grey](版本={ConfigVersion})[/]  共 [yellow]{Resources.Count}[/] 个库");
        Console.WriteLine();

        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("资源库")
            .AddColumn(new TableColumn("名称").NoWrap())
            .AddColumn(new TableColumn("启用").Centered())
            .AddColumn(new TableColumn("代理").Centered())
            .AddColumn(new TableColumn("API").Centered())
            .AddColumn(new TableColumn("编码").NoWrap())
            .AddColumn(new TableColumn("下一页指示").NoWrap())
            .AddColumn(new TableColumn("URL 模板").NoWrap());
        foreach (var r in Resources.OrderByDescending(x => x.Enabled).ThenBy(x => x.Name))
        {
            table.AddRow(
                Markup.Escape(r.Name),
                r.Enabled ? "[green]✓[/]" : "[grey]✗[/]",
                r.NeedProxy ? "[yellow]✓[/]" : "[grey]-[/]",
                r.IsApi ? "[blue]✓[/]" : "[grey]-[/]",
                Markup.Escape(r.EncodeType),
                Markup.Escape(r.NextPageIndicator),
                Markup.Escape(r.SearchUrlTemplate));
        }
        AnsiConsole.Write(table);
        Console.WriteLine();
        AnsiConsole.MarkupLine("[grey]提示: search 默认搜索全部启用库;用 --lib <名称> 指定单个库;--pages N 控制翻页。[/]");
    }

    // ======================================================================
    // sync:拉取远程搜索源 -> 解析 -> 存储本地(sources.json/txt)并记录地址
    // ======================================================================
    static async Task<int> SyncSourcesAsync(CliOptions o)
    {
        if (o.Offline)
            Console.Error.WriteLine("提示: --offline 下 sync 仅加载本地快照并打印地址清单,不联网。");

        bool ok = await LoadConfigAsync(o);
        if (!ok) return 1;

        // 无论远程/本地来源,都确保快照落盘(--offline 时本地已存在则无需重写,但重写也无害)
        bool saved = false;
        if (!o.Offline || FindCacheFile("sources.json") == null)
            saved = TrySaveSources(SnapshotSources());
        else
            saved = true;

        string? dir = FindCacheDir() ?? FindOrCreateCacheDir() ?? ".";
        if (saved)
        {
            PrintSourcesSummary(SnapshotSources(), dir ?? ".");
            Console.Error.WriteLine($"地址清单: {Path.Combine(dir ?? ".", "sources.txt")}");
        }
        else
        {
            Console.Error.WriteLine("错误: 搜索源快照写入失败。");
            return 1;
        }
        return 0;
    }

    // ======================================================================
    // update(检查更新,脚本不自替换,仅输出信息)
    // ======================================================================
    static async Task CheckUpdateAsync(CliOptions o)
    {
        string content = await ReadSourceAsync(UpdateInfoUrl, o.TimeoutSec) ?? "";
        if (content.Length == 0) { Console.WriteLine("检查更新失败:无法获取更新信息。"); return; }
        string version = MidStrEx(content, "版本号=", "\r\n");
        string url = MidStrEx(content, "链接=", "\r\n");
        if (version.Length == 0 || url.Length == 0)
        {
            foreach (string line in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("版本号=")) version = line["版本号=".Length..].Trim();
                else if (line.StartsWith("链接=")) url = line["链接=".Length..].Trim();
            }
        }
        Console.WriteLine($"远程版本: {version}");
        Console.WriteLine($"下载地址: {url}");
        Console.WriteLine("本脚本不参与自更新,请自行下载新版程序。");
    }

    static string MidStrEx(string source, string start, string end)
    {
        if (string.IsNullOrEmpty(source)) return "";
        int i = source.IndexOf(start, StringComparison.Ordinal);
        if (i == -1) return "";
        i += start.Length;
        int j = source.IndexOf(end, i, StringComparison.Ordinal);
        return j == -1 ? source[i..] : source[i..j];
    }

    // ======================================================================
    // search
    // ======================================================================
}
