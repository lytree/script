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
    static HttpClient CreateHttpClient(CliOptions o)
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = !string.IsNullOrEmpty(o.Proxy),
        };
        if (!string.IsNullOrEmpty(o.Proxy))
        {
            try { handler.Proxy = new WebProxy(o.Proxy); }
            catch (Exception ex) { Console.Error.WriteLine($"警告: 代理地址无效({ex.Message}),将直连。"); handler.UseProxy = false; }
        }
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(o.TimeoutSec) };
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    static async Task<string?> FetchHtmlAsync(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        var u = new Uri(url);
        req.Headers.Referrer = new Uri(u.Scheme + "://" + u.Host + "/");
        using var resp = await _http!.SendAsync(req, HttpCompletionOption.ResponseContentRead);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    // ======================================================================
    // 本地缓存(data/btsou/,向上查找)
    // ======================================================================
    static string? FindCacheFile(string name)
    {
        string dir = Directory.GetCurrentDirectory();
        for (int i = 0; i < 6; i++)
        {
            string candidate = Path.Combine(dir, "data", "btsou", name);
            if (File.Exists(candidate)) return candidate;
            string parent = Directory.GetParent(dir)?.FullName ?? "";
            if (parent.Length == 0 || parent == dir) break;
            dir = parent;
        }
        return null;
    }

    static void TryWriteCache(string name, string content)
    {
        try
        {
            string? dir = FindCacheDir();
            if (dir != null)
                File.WriteAllText(Path.Combine(dir, name), content, new UTF8Encoding(false));
        }
        catch { /* 缓存写入失败不影响运行 */ }
    }

    // 定位 data/btsou/(从 cwd 向上找,最多 6 层)
    static string? FindCacheDir()
    {
        string dir = Directory.GetCurrentDirectory();
        for (int i = 0; i < 6; i++)
        {
            string candidate = Path.Combine(dir, "data", "btsou");
            if (Directory.Exists(candidate)) return candidate;
            string parent = Directory.GetParent(dir)?.FullName ?? "";
            if (parent.Length == 0 || parent == dir) break;
            dir = parent;
        }
        return null;
    }

    // 定位或创建 data/btsou/(优先已有目录,否则在 cwd 下创建)
    static string? FindOrCreateCacheDir()
    {
        string? existing = FindCacheDir();
        if (existing != null) return existing;
        try
        {
            string path = Path.Combine(Directory.GetCurrentDirectory(), "data", "btsou");
            Directory.CreateDirectory(path);
            return path;
        }
        catch { return null; }
    }
}
