using System.CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spectre.Console;
static class CmdDefs
{
    public static readonly Option<string> OptLib = new("--lib") { Description = "仅搜索指定资源库(默认搜索全部启用库)" };
    public static readonly Option<int> OptPages = new("--pages") { Description = "每个库最多翻页数(默认 1)" };
    public static readonly Option<int> OptTop = new("--top") { Description = "仅显示前 N 条(表格/磁链输出;JSON/CSV 导出全部)" };
    public static readonly Option<string> OptSort = new("--sort") { Description = "排序字段: size|date|hot|title" };
    public static readonly Option<bool> OptDesc = new("--desc") { Description = "降序(默认升序)" };
    public static readonly Option<string> OptMinSize = new("--min-size") { Description = "过滤小于该大小的结果,如 500MB / 2GB" };
    public static readonly Option<string> OptRegex = new("--regex") { Description = "标题正则过滤" };
    public static readonly Option<bool> OptPrecise = new("--precise") { Description = "标题必须包含关键词" };
    public static readonly Option<bool> OptNoHkw = new("--no-hkw") { Description = "关闭广告词清理" };
    public static readonly Option<bool> OptNoIntel = new("--no-intel") { Description = "关闭智能滤词" };
    public static readonly Option<bool> OptNoDedupe = new("--no-dedupe") { Description = "关闭按磁链去重" };
    public static readonly Option<bool> OptNoReport = new("--no-report") { Description = "忽略本地 Report.dll 举报哈希" };
    public static readonly Option<bool> OptMagnet = new("--magnet") { Description = "仅输出磁链(可配合 --torrent 附种子链接)" };
    public static readonly Option<bool> OptJson = new("--json") { Description = "JSON 输出" };
    public static readonly Option<string> OptCsv = new("--csv") { Description = "导出 CSV 文件路径(Excel 可直接打开)" };
    public static readonly Option<bool> OptTorrent = new("--torrent") { Description = "输出里附种子下载地址" };
    public static readonly Option<int> OptTimeout = new("--timeout") { Description = "HTTP 超时(秒,默认 30)" };
    public static readonly Option<int> OptConcurrency = new("--concurrency") { Description = "并发库数(默认 8)" };
    public static readonly Option<string> OptProxy = new("--proxy") { Description = "HTTP 代理,如 http://127.0.0.1:7890" };
    public static readonly Option<string> OptConfig = new("--config") { Description = "指定 ResPool.txt 来源(URL 或路径)" };
    public static readonly Option<string> OptApiMapping = new("--api-mapping") { Description = "指定 ApiMapping.txt 来源(URL 或路径)" };
    public static readonly Option<bool> OptOffline = new("--offline") { Description = "仅使用本地缓存配置(data/btsou/)" };
    public static readonly Option<bool> OptVerbose = new("--verbose") { Description = "输出调试信息" };

    public static readonly Argument<string> ArgKeyword = new("关键词") { Description = "要搜索的关键词" };

    static readonly Option[] SharedOptions =
    {
        OptLib, OptPages, OptTop, OptSort, OptDesc, OptMinSize, OptRegex, OptPrecise,
        OptNoHkw, OptNoIntel, OptNoDedupe, OptNoReport, OptMagnet, OptJson, OptCsv,
        OptTorrent, OptTimeout, OptConcurrency, OptProxy, OptConfig, OptApiMapping,
        OptOffline, OptVerbose,
    };

    public static async Task<int> InvokeAsync(string[] args)
    {
        var pr = BuildRootCommand().Parse(args);
        if (pr.Errors.Count > 0) return 1;   // 未识别命令/参数等解析错误
        return await pr.InvokeAsync(new InvocationConfiguration(), CancellationToken.None);
    }

    public static RootCommand BuildRootCommand()
    {
        var listCmd = new Command("list", "列出资源库");
        var searchCmd = new Command("search", "搜索资源")
        {
            ArgKeyword
        };
        var syncCmd = new Command("sync", "拉取并解析搜索源,存储本地(sources.json/txt)并记录地址");
        var updateCmd = new Command("update", "检查版本更新");

        // 全部子命令共享全部选项
        foreach (var cmd in new[] { listCmd, searchCmd, syncCmd, updateCmd })
            foreach (var opt in SharedOptions)
                cmd.Add(opt);

        listCmd.SetAction(pr => RunCheckedAsync(BuildOptions(pr, "list", null)));
        searchCmd.SetAction(pr => RunCheckedAsync(BuildOptions(pr, "search", pr.GetValue(ArgKeyword))));
        syncCmd.SetAction(pr => RunCheckedAsync(BuildOptions(pr, "sync", null)));
        updateCmd.SetAction(pr => RunCheckedAsync(BuildOptions(pr, "update", null)));

        var root = new RootCommand("BTSOU_Plus 命令行版 — BT 资源聚合搜索(单文件脚本)")
        {
            listCmd,
            searchCmd,
            syncCmd,
            updateCmd
        };
        root.SetAction(pr => { CliHelp.Print(); return 0; });   // 无子命令时打印说明
        return root;
    }

    static Task<int> RunCheckedAsync(CliOptions o)
        => o.Help ? FailHelpAsync() : BtsouApp.RunAsync(o);

    static Task<int> FailHelpAsync()
    {
        CliHelp.Print();
        return Task.FromResult(1);
    }

    static CliOptions BuildOptions(ParseResult pr, string command, string? keyword)
    {
        int pages = pr.GetValue(OptPages);
        int top = pr.GetValue(OptTop);
        int timeout = pr.GetValue(OptTimeout);
        int cc = pr.GetValue(OptConcurrency);

        var o = new CliOptions
        {
            Command = command,
            Keyword = keyword,
            Lib = pr.GetValue(OptLib),
            Pages = pages <= 0 ? 1 : pages,                       // 未提供时兜底默认值
            Top = top < 0 ? 0 : top,
            Desc = pr.GetValue(OptDesc),
            Json = pr.GetValue(OptJson),
            Csv = pr.GetValue(OptCsv),
            MagnetOnly = pr.GetValue(OptMagnet),
            ShowTorrent = pr.GetValue(OptTorrent),
            Regex = pr.GetValue(OptRegex),
            Precise = pr.GetValue(OptPrecise),
            NoHkw = pr.GetValue(OptNoHkw),
            NoDedupe = pr.GetValue(OptNoDedupe),
            NoIntel = pr.GetValue(OptNoIntel),
            NoReport = pr.GetValue(OptNoReport),
            TimeoutSec = timeout <= 0 ? 30 : Math.Max(5, timeout),
            Concurrency = cc <= 0 ? 8 : Math.Clamp(cc, 1, 32),
            ConfigSource = pr.GetValue(OptConfig),
            ApiMappingSource = pr.GetValue(OptApiMapping),
            Offline = pr.GetValue(OptOffline),
            Proxy = pr.GetValue(OptProxy),
            Verbose = pr.GetValue(OptVerbose),
        };

        string? sort = pr.GetValue(OptSort);
        if (!string.IsNullOrEmpty(sort))
        {
            sort = sort.ToLower();
            if (sort is not ("size" or "date" or "hot" or "title"))
            {
                Console.Error.WriteLine($"错误: --sort 可选 size|date|hot|title,收到「{sort}」");
                o.Help = true;
            }
            o.Sort = sort;
        }

        string ms = (pr.GetValue(OptMinSize) ?? "").Trim().ToUpper();
        if (ms.Length > 0)
        {
            Match mm = Regex.Match(ms, "([\\d.]+)([KMGT]?B?)");
            if (!mm.Success)
            {
                Console.Error.WriteLine("错误: --min-size 格式如 500MB / 2GB");
                o.Help = true;
            }
            else
            {
                double v = double.Parse(mm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                string u = mm.Groups[2].Value;
                long mult = u.StartsWith("T") ? 1099511627776L : u.StartsWith("G") ? 1073741824L
                         : u.StartsWith("M") ? 1048576L : u.StartsWith("K") ? 1024L : 1L;
                o.MinSizeBytes = (long)(v * mult);
            }
        }
        return o;
    }
}

static class CliHelp
{
    public static void Print()
    {
        Console.WriteLine("""
        BTSOU_Plus 命令行版 — BT 资源聚合搜索(单文件脚本)

        用法:
          dotnet run src/btsou.cs -- list                      列出资源库
          dotnet run src/btsou.cs -- search <关键词> [选项]    搜索资源
          dotnet run src/btsou.cs -- sync                      拉取并解析搜索源,存储本地(sources.json/txt)
          dotnet run src/btsou.cs -- update                    检查版本更新

        search 选项:
          --lib <名称>        仅搜索指定资源库(默认搜索全部启用库)
          --pages <N>         每个库最多翻页数(默认 1)
          --top <N>           仅显示前 N 条(表格/磁链输出;JSON/CSV 导出全部)
          --sort size|date|hot|title   排序字段(默认按抓取顺序)
          --desc              降序(默认升序)
          --min-size <大小>   过滤小于该大小的结果,如 500MB / 2GB
          --regex <模式>      标题正则过滤
          --precise           标题必须包含关键词
          --no-hkw            关闭广告词清理
          --no-intel          关闭智能滤词
          --no-dedupe         关闭按磁链去重
          --no-report         忽略本地 Report.dll 举报哈希
          --magnet            仅输出磁链(可配合 --torrent 附种子链接)
          --json              JSON 输出
          --csv <文件>        导出 CSV(Excel 可直接打开)
          --torrent           输出里附种子下载地址
          --timeout <秒>      HTTP 超时(默认 30)
          --concurrency <N>   并发库数(默认 8)
          --proxy <URL>       HTTP 代理,如 http://127.0.0.1:7890
          --config <URL|路径> 指定 ResPool.txt 来源
          --offline           仅使用本地缓存配置(data/btsou/)
          --verbose           输出调试信息

        示例:
          dotnet run src/btsou.cs -- search 星际穿越 --sort size --desc --top 10
          dotnet run src/btsou.cs -- search ubuntu --lib 1024BT --pages 2 --min-size 1GB
          dotnet run src/btsou.cs -- search debian --magnet > mags.txt
        """);
    }
}
