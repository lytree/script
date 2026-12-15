using System.CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spectre.Console;
sealed class CliOptions
{
    public string? Command;              // list | search | update
    public string? Keyword;
    public string? Lib;                  // --lib 指定资源库
    public int Pages = 1;                // --pages 每库最多翻页数
    public int Top;                      // --top 仅打印前 N 条
    public string? Sort;                 // --sort size|date|hot|title
    public bool Desc;                    // --desc 降序
    public bool Json;                    // --json
    public string? Csv;                  // --csv <file>
    public bool MagnetOnly;              // --magnet
    public bool ShowTorrent;             // --torrent 追加种子下载链接
    public long MinSizeBytes;            // --min-size 如 500MB / 2GB
    public string? Regex;                // --regex 标题正则
    public bool Precise;                 // --precise 精确匹配
    public bool NoHkw;                   // --no-hkw 关闭广告词清理
    public bool NoDedupe;                // --no-dedupe 关闭按磁链去重
    public bool NoIntel;                 // --no-intel 关闭智能滤词
    public bool NoReport;                // --no-report 忽略本地举报哈希
    public int TimeoutSec = 30;
    public int Concurrency = 8;
    public string? ConfigSource;         // --config <url|路径>
    public string? ApiMappingSource;     // --api-mapping <url|路径>
    public bool Offline;                 // --offline 仅用本地缓存配置
    public string? Proxy;                // --proxy http://host:port
    public bool Verbose;                 // --verbose
    public bool Help;
}

sealed class SearchResultItem
{
    public string Title = "";
    public string MagnetLink = "";
    public string Size = "";
    public string UpdateTime = "";
    public string Popularity = "";
    public string DetailUrl = "";
    public string Library = "";   // 来源资源库(脚本扩展字段)
}

sealed class ResourceConfig
{
    public string Name = "";
    public bool Enabled;
    public bool NeedProxy;
    public string SearchUrlTemplate = "";
    public string ResultSeparator = "";
    public string NextPageIndicator = "";
    public string UseWebView2Raw = "";   // 形如 "True/False[/True]"
    public string EncodeType = "UrlEncode";
    public bool IsApi;
    public string NavigationPage = "";
    public bool FixedRules;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool UseWebView2Enabled =>
        !string.IsNullOrEmpty(UseWebView2Raw) &&
        UseWebView2Raw.Split('/')[0].Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
}

sealed class ApiMapping
{
    public string Name = "";
    public string ListPath = "";
    public string TitleField = "";
    public string SizeField = "";
    public string HashField = "";
    public string DateField = "";
    public string TotalField = "";
    public string CodeField = "";
    public string SuccessValue = "";
    public int PageSize = 20;
    public string IdField = "";
    public string DetailUrlTemplate = "";
}

// ---------------------------------------------------------------------------
// 搜索源本地快照(解析后的结构化配置,sync/自动同步时写入 data/btsou/)
// ---------------------------------------------------------------------------

sealed class SourcesData
{
    public string Version = "";            // 配置版本号(ResPool 版本=)
    public string ResPoolUrl = "";         // 记录来源地址
    public string ApiMappingUrl = "";
    public string UpdateUrl = "";
    public string FetchedAt = "";          // 抓取时间 yyyy-MM-dd HH:mm:ss
    public string QrUrlPrefix = "";
    public string TorrentUrlPrefix = "";
    public string PreviewUrlPrefix = "";
    public string SubscribeUrl = "";
    public List<string> BlockedWords = [];
    public List<string> AdWords = [];
    public List<string> IntelWords = [];
    public List<ResourceConfig> Resources = [];
    public List<ApiMapping> ApiMappings = [];
}

// ---------------------------------------------------------------------------
// 正则模式(与 RegexPatterns.cs 一致)
// ---------------------------------------------------------------------------
