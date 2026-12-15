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
    static void WriteTable(List<SearchResultItem> items, CliOptions o)
    {
        if (items.Count == 0) { Console.WriteLine("没有匹配结果。"); return; }

        // 非交互(管道/重定向):纯文本
        if (!AnsiConsole.Profile.Capabilities.Interactive)
        {
            int shown = 0;
            foreach (var it in items)
            {
                if (o.Top > 0 && shown >= o.Top) break;
                shown++;
                string torrent = o.ShowTorrent && TorrentUrl(it.MagnetLink).Length > 0
                    ? $"\n      种子: {TorrentUrl(it.MagnetLink)}" : "";
                Console.WriteLine($"{shown,3}. [{it.Library}] {it.Title}");
                Console.WriteLine($"      大小: {(it.Size.Length > 0 ? it.Size : "-"),-10}日期: {(it.UpdateTime.Length > 0 ? it.UpdateTime : "-"),-12}热度: {(it.Popularity.Length > 0 ? it.Popularity : "-")}");
                if (it.MagnetLink.Length > 0) Console.WriteLine($"      磁链: {it.MagnetLink}{torrent}");
                else if (it.DetailUrl.Length > 0) Console.WriteLine($"      详情: {it.DetailUrl}");
            }
            Console.WriteLine();
            Console.WriteLine($"共 {items.Count} 条结果" + (o.Top > 0 && shown < items.Count ? $",显示前 {shown} 条" : "") + "。");
            return;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]搜索结果[/]")
            .AddColumn(new TableColumn("#").RightAligned())
            .AddColumn(new TableColumn("库").NoWrap())
            .AddColumn(new TableColumn("大小").RightAligned())
            .AddColumn(new TableColumn("日期").NoWrap())
            .AddColumn(new TableColumn("热度").RightAligned())
            .AddColumn(new TableColumn("标题").Width(70))
            .AddColumn(new TableColumn("磁链 / 详情").NoWrap());
        int row = 0;
        foreach (var it in items)
        {
            if (o.Top > 0 && row >= o.Top) break;
            row++;
            string torrent = o.ShowTorrent && TorrentUrl(it.MagnetLink).Length > 0
                ? $"\n种子: {TorrentUrl(it.MagnetLink)}" : "";
            string link = it.MagnetLink.Length > 0 ? it.MagnetLink : it.DetailUrl;
            table.AddRow(
                row.ToString(),
                Markup.Escape(it.Library),
                Markup.Escape(it.Size.Length > 0 ? it.Size : "-"),
                Markup.Escape(it.UpdateTime.Length > 0 ? it.UpdateTime : "-"),
                Markup.Escape(it.Popularity.Length > 0 ? it.Popularity : "-"),
                Markup.Escape(it.Title),
                Markup.Escape(link.Length > 0 ? link + torrent : "-"));
        }
        AnsiConsole.Write(table);
        Console.WriteLine();
        AnsiConsole.MarkupLine(o.Top > 0 && row < items.Count
            ? $"[grey]共 [bold]{items.Count}[/] 条结果,显示前 {row} 条。[/]"
            : $"[green]共 [bold]{items.Count}[/] 条结果。[/]");
    }

    static void WriteJson(List<SearchResultItem> items)
    {
        var arr = items.Select(it => new
        {
            library = it.Library, title = it.Title, size = it.Size,
            updateTime = it.UpdateTime, popularity = it.Popularity,
            magnet = it.MagnetLink, detailUrl = it.DetailUrl,
            torrent = TorrentUrl(it.MagnetLink),
        }).ToList();
        Console.WriteLine(JsonSerializer.Serialize(arr, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    static void WriteMagnets(List<SearchResultItem> items, CliOptions o)
    {
        int shown = 0;
        foreach (var it in items)
        {
            if (o.Top > 0 && shown >= o.Top) break;
            if (it.MagnetLink.Length == 0) continue;
            shown++;
            Console.WriteLine(it.MagnetLink);
            if (o.ShowTorrent && TorrentUrl(it.MagnetLink).Length > 0)
                Console.WriteLine(TorrentUrl(it.MagnetLink));
        }
    }

    static void WriteCsv(List<SearchResultItem> items, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("大小,更新时间,热度,标题,磁链");   // 与原程序导出列一致
        foreach (var it in items)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                Csv(it.Size), Csv(it.UpdateTime), Csv(it.Popularity), Csv(it.Title), Csv(it.MagnetLink),
            }));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));   // 带 BOM,Excel 中文不乱码
        Console.Error.WriteLine($"已导出 CSV: {path} ({items.Count} 条)");
    }

    static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // ======================================================================
    // HTTP
    // ======================================================================
}
