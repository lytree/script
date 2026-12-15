#!/usr/bin/env dotnet
#:package Spectre.Console@*
#:package System.CommandLine@*
#:package CliWrap@*
#:include Modules/M3u8DownloadCore.cs

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using CliWrap;
using static M3u8DownloadCore;

var optionUrl = new Option<string[]>("--url")
{
    Description = "M3U8 URLs (can be multiple)",
    Arity = ArgumentArity.OneOrMore
};

var optionOutput = new Option<string[]>("--output")
{
    Description = "Output files (must match url count)",
    Arity = ArgumentArity.ZeroOrMore
};

var optionConcurrency = new Option<int>("--concurrency")
{
    Description = "Number of concurrent downloads (default: 8)",
    DefaultValueFactory = (res) => 8
};

var optionQuality = new Option<string>("--quality")
{
    Description = "Video quality: best, worst, or resolution/bandwidth (default: best)"
};

var optionHeaders = new Option<string[]>("--header")
{
    Description = "HTTP headers in format key=value (can be specified multiple times)"
};

var optionFfmpegPath = new Option<string>("--ffmpeg-path")
{
    Description = "Path to ffmpeg executable (default: ffmpeg)"
};

var optionRetryCount = new Option<int>("--retry")
{
    Description = "Number of retry attempts for failed segments (default: 3)",
    DefaultValueFactory = (res) => 3
};

var optionSpeedLimit = new Option<long>("--speed-limit")
{
    Description = "Download speed limit in bytes per second, 0 = unlimited (default: 0)"
};

var rootCommand = new RootCommand("M3u8 Downloader - Download m3u8 videos")
{
    optionUrl,
    optionOutput,
    optionConcurrency,
    optionQuality,
    optionHeaders,
    optionFfmpegPath,
    optionRetryCount,
    optionSpeedLimit
};

var tempDir = "";
var speedContainer = new SpeedContainer();

rootCommand.SetAction((ParseResult parseResult) =>
{
    var urls = parseResult.GetValue(optionUrl) ?? [];
    var outputs = parseResult.GetValue(optionOutput) ?? [];
    var concurrency = parseResult.GetValue(optionConcurrency);
    var quality = parseResult.GetValue(optionQuality) ?? "best";
    var headerPairs = parseResult.GetValue(optionHeaders);
    var ffmpegPath = parseResult.GetValue(optionFfmpegPath) ?? "ffmpeg";
    var retryCount = parseResult.GetValue(optionRetryCount);
    var speedLimit = parseResult.GetValue(optionSpeedLimit);

    var jobs = urls
        .Select((url, index) =>
        {
            var output = index < outputs.Length
                ? outputs[index]
                : ExtractFileNameFromUrl(url);

            return (Url: url, Output: output);
        })
        .ToList();
    foreach (var job in jobs)
    {
        speedContainer.SpeedLimit = speedLimit;

        var headers = new Dictionary<string, string>();
        if (headerPairs != null)
        {
            foreach (var pair in headerPairs)
            {
                var idx = pair.IndexOf('=');
                if (idx > 0)
                {
                    var key = pair[..idx];
                    var value = pair[(idx + 1)..];
                    headers[key] = value;
                }
            }
        }

        var outputDir = Path.GetDirectoryName(Path.GetFullPath(job.Output));
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        tempDir = Path.Combine(string.IsNullOrEmpty(outputDir) ? "." : outputDir, $".tmp_{timestamp}");

        try
        {
            Directory.CreateDirectory(tempDir);

            using var client = CreateHttpClient(headers);

            AnsiConsole.Markup($"[yellow]Fetching m3u8...[/]");
            var masterContent = FetchM3u8Async(client, job.Url).GetAwaiter().GetResult();
            var streams = ParseMasterM3u8(masterContent, job.Url);

            string targetUrl;
            M3u8Info? m3u8Info = null;

            if (streams.Count > 0)
            {
                var videoStreams = streams.Where(s => IsVideoStream(s.Codecs)).ToList();
                var displayStreams = videoStreams.Count > 0 ? videoStreams : streams;
                AnsiConsole.Markup($"[green]Found {streams.Count} quality options, {displayStreams.Count} video streams[/]");
                foreach (var s in streams)
                {
                    var isVideo = IsVideoStream(s.Codecs);
                    var qualityLabel = GetQualityLabel(s.Resolution, s.Bandwidth);
                    var videoTag = isVideo ? "" : " [dim](audio only)[/]";
                    AnsiConsole.Markup($"  - {qualityLabel} ({FormatBandwidth(s.Bandwidth)}){videoTag}");
                }
                targetUrl = SelectStreamUrl(streams, quality, job.Url);
                AnsiConsole.Markup($"[cyan]Using: {targetUrl}[/]\n");

                var m3u8Content = FetchM3u8Async(client, targetUrl).GetAwaiter().GetResult();
                m3u8Info = ParseM3u8(m3u8Content, targetUrl);
            }
            else
            {
                targetUrl = job.Url;
                m3u8Info = ParseM3u8(masterContent, job.Url);
            }

            AnsiConsole.Markup($"[green]Found {m3u8Info.Segments.Count} segments[/]");

            if (m3u8Info.KeyInfo != null)
            {
                AnsiConsole.Markup($"[yellow]Encryption: {m3u8Info.KeyInfo.Method}[/]");
                if (m3u8Info.KeyInfo.Method == "AES-128")
                {
                    var aesKey = FetchAesKeyAsync(client, m3u8Info.KeyInfo).GetAwaiter().GetResult();
                    AnsiConsole.Markup("[green]AES-128 key fetched successfully[/]");
                    DownloadSegmentsAsync(client, m3u8Info, tempDir, aesKey, m3u8Info.KeyInfo.Method, retryCount, concurrency).GetAwaiter().GetResult();
                }
                else if (m3u8Info.KeyInfo.Method == "AES-128-ECB")
                {
                    var aesKey = FetchAesKeyAsync(client, m3u8Info.KeyInfo).GetAwaiter().GetResult();
                    AnsiConsole.Markup("[green]AES-128 ECB key fetched successfully[/]");
                    DownloadSegmentsAsync(client, m3u8Info, tempDir, aesKey, m3u8Info.KeyInfo.Method, retryCount, concurrency).GetAwaiter().GetResult();
                }
                else if (m3u8Info.KeyInfo.Method == "SAMPLE-AES")
                {
                    throw new NotSupportedException("SAMPLE-AES (FairPlay) encryption requires license server.");
                }
                else if (m3u8Info.KeyInfo.Method == "CHACHA20")
                {
                    var key = FetchAesKeyAsync(client, m3u8Info.KeyInfo).GetAwaiter().GetResult();
                    AnsiConsole.Markup("[green]CHACHA20 key fetched successfully[/]");
                    DownloadSegmentsAsync(client, m3u8Info, tempDir, key, m3u8Info.KeyInfo.Method, retryCount, concurrency).GetAwaiter().GetResult();
                }
                else
                {
                    throw new NotSupportedException($"Encryption method '{m3u8Info.KeyInfo.Method}' is not supported.");
                }
            }
            else
            {
                DownloadSegmentsAsync(client, m3u8Info, tempDir, null, null, retryCount, concurrency).GetAwaiter().GetResult();
            }

            WriteConcatListAsync(m3u8Info, tempDir).GetAwaiter().GetResult();
            MergeWithFFmpegAsync(tempDir, job.Output, ffmpegPath).GetAwaiter().GetResult();

            AnsiConsole.Markup($"[bold green]Done: {job.Output}[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.Markup($"[bold red]Error: {ex.Message}[/]");
            throw;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

});

rootCommand.Parse(args).Invoke();



HttpClient CreateHttpClient(Dictionary<string, string> headers)
{
    var handler = new HttpClientHandler();
    var client = new HttpClient(handler);
    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
    foreach (var kv in headers)
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation(kv.Key, kv.Value);
    }
    return client;
}

string ExtractFileNameFromUrl(string url)
{
    try
    {
        var uri = new Uri(url);
        var path = uri.AbsolutePath;
        var lastSlash = path.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            var fileName = path[(lastSlash + 1)..];
            if (!string.IsNullOrEmpty(fileName))
            {
                var queryIndex = fileName.IndexOf('?');
                if (queryIndex >= 0)
                {
                    fileName = fileName[..queryIndex];
                }
                if (!string.IsNullOrEmpty(fileName))
                {
                    if (fileName.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        fileName = fileName[..^5] + ".mp4";
                    }
                    else if (!Path.HasExtension(fileName))
                    {
                        fileName += ".mp4";
                    }
                    return fileName;
                }
            }
        }
    }
    catch { }
    return "output.mp4";
}


class SpeedContainer
{
    public long SpeedLimit { get; set; }
    public long ResponseLength { get; set; }
    public bool SingleSegment { get; set; }
    public bool ShouldStop { get; set; }
    public int LowSpeedCount { get; set; }

    public void ResetLowSpeedCount()
    {
        LowSpeedCount = 0;
    }
}
