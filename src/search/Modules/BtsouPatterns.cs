using System.CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spectre.Console;
static class Patterns
{
    public static readonly Regex ATag = new("<a[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    public static readonly Regex Magnet = new("(magnet:\\?xt=urn:btih:[a-fA-F0-9]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex Hash = new("[a-fA-F0-9]{40}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex Size = new("(?:大小|文档大小|文件大小|length|size)\\s*[:：]\\s*(?:<[^>]+>)?([\\d.]+\\s*(?:TB|T|GB|G|MB|M|KB|K))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex SizeTd = new("<td[^>]*>\\s*([\\d.,]+)\\s*(GB|MB|KB|TB)\\s*</td>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex SizeCenter = new("<td\\s+class=\"text-center\">([\\d,]+(?:\\.\\d+)?)\\s*(GB|MB|KB|TB)</td>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex Time = new("(?:添加时间|添加時間|收录时间|收錄時間|创建时间|創建時間|时间|date|发布日期)\\s*[:：]\\s*(?:<[^>]+>)?((?:\\d+)\\s*(?:个月前|年前|天前|小时前|分钟前|\\d{4}-\\d{2}-\\d{2}))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex DateColl = new("<td[^>]*class=\"[^\"]*coll-date[^\"]*\"[^>]*>\\s*(.*?)\\s*</td>", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    public static readonly Regex DateFallback = new("([A-Za-z]{3}\\.\\s*\\d{1,2}(?:st|nd|rd|th)?\\s*'\\d{2})", RegexOptions.Compiled);
    public static readonly Regex DateYmd = new("(\\d{4}-\\d{2}-\\d{2})", RegexOptions.Compiled);
    public static readonly Regex Hot = new("(?:热度|熱度|人气|人氣|点击|hits|views|clicks)\\s*[:：]\\s*(?:<[^>]+>)?(\\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex InputMagnet = new("<input[^>]*id=\"(?:input-magnet|magnet|m_link)\"[^>]*value=\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex AMagnet = new("<a\\s+href=\"(magnet:[^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex SizeDetail = new("(?:种子大小|大小)\\s*[:：]\\s*(?:<[^>]+>)*\\s*([\\d,.]+)\\s*(TB|T|GB|G|MB|M|KB|K)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex DateDetail = new("(?:收录时间|发布日期|创建时间)\\s*[:：]\\s*(\\d{4}-\\d{2}-\\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly Regex TitleAttr = new("title=\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

// ---------------------------------------------------------------------------
// 核心实现
// ---------------------------------------------------------------------------
