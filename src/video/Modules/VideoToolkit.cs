// ============================================================================
// VideoToolkit.cs — 视频脚本共享的文件发现 / ffprobe / ffmpeg 进度 / 格式化
//
// 由 src/video 下的入口脚本通过 #:include 引入，不单独运行。
// 各脚本仍保留自己的 CLI、编码参数、跳过条件和结果校验。
// ============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;

internal sealed class VideoProbeInfo
{
    public string FileName { get; set; } = "";
    public string? Codec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long Frames { get; set; }
    public long Bitrate { get; set; }
    public long OverallBitrate { get; set; }
    public long SizeBytes { get; set; }
    public long FileSize { get; set; }
    public double Duration { get; set; }
    public double Fps { get; set; }
    public string? Error { get; set; }
}

internal static class VideoToolkit
{
    static readonly string[] VideoExtensions =
        [".mp4", ".mkv", ".mov", ".avi", ".wmv", ".flv", ".ts", ".m4v", ".webm", ".mpg", ".mpeg"];

    public static List<string> CollectFiles(string path, bool recursive = false)
    {
        if (File.Exists(path))
            return VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? [path] : [];

        if (!Directory.Exists(path))
            return [];

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.GetFiles(path, "*", option)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ProcessStartInfo CreateStartInfo(string executable) => new()
    {
        FileName = executable,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    public static async Task<VideoProbeInfo> ProbeAsync(
        string ffprobe,
        string file,
        bool failOnExitCode = false)
    {
        var info = new VideoProbeInfo
        {
            FileName = Path.GetFileName(file),
            FileSize = new FileInfo(file).Length
        };

        using var process = Process.Start(CreateStartInfo(ffprobe));
        if (process is null)
        {
            info.Error = "无法启动 ffprobe";
            return info;
        }

        foreach (var arg in new[]
                 {
                     "-v", "error",
                     "-print_format", "json",
                     "-show_streams",
                     "-show_format",
                     file
                 })
            process.StartInfo.ArgumentList.Add(arg);

        var json = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            info.Error = "ffprobe 解析失败";
            if (failOnExitCode) return info;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("format", out var format))
            {
                info.Duration = ParseDouble(format, "duration");
                info.OverallBitrate = ParseLong(format, "bit_rate");
                info.SizeBytes = ParseLong(format, "size");
            }

            if (root.TryGetProperty("streams", out var streams))
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.TryGetProperty("codec_type", out var codecType) &&
                        codecType.GetString() != "video")
                        continue;

                    info.Codec = GetString(stream, "codec_name");
                    info.Width = (int)ParseLong(stream, "width");
                    info.Height = (int)ParseLong(stream, "height");
                    info.Bitrate = ParseLong(stream, "bit_rate");
                    info.Frames = ParseLong(stream, "nb_frames");
                    info.Fps = ParseFps(stream);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }

        return info;
    }

    public static async Task<bool> RunFfmpegWithProgressAsync(
        ProcessStartInfo startInfo,
        string progressDescription,
        double duration,
        bool benchmarkStyle = false)
    {
        using var process = Process.Start(startInfo);
        if (process is null) return false;

        var stderrTask = process.StandardError.ReadToEndAsync();

        await AnsiConsole.Progress()
            .AutoClear(true)
            .Columns(benchmarkStyle
                ? new ProgressColumn[]
                {
                    new SpinnerColumn(),
                    new ProgressBarColumn(),
                    new PercentageColumn(),
                    new TaskDescriptionColumn()
                }
                : new ProgressColumn[]
                {
                    new TaskDescriptionColumn(),
                    new ProgressBarColumn(),
                    new PercentageColumn(),
                    new RemainingTimeColumn(),
                    new SpinnerColumn()
                })
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask(progressDescription, maxValue: duration);

                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (!line.StartsWith("out_time_us=", StringComparison.Ordinal)) continue;
                    if (!long.TryParse(line["out_time_us=".Length..], out var microseconds)) continue;
                    task.Value = Math.Clamp(microseconds / 1_000_000.0, 0, duration);
                }

                await process.WaitForExitAsync();
                task.Value = task.MaxValue;
            });

        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            if (!string.IsNullOrWhiteSpace(stderr))
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(stderr.Trim())}[/]");
            return false;
        }

        return true;
    }

    public static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不影响主流程
        }
    }

    public static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB"
        : $"{bytes / 1024.0 / 1024.0:F0} MB";

    public static string FormatBitrate(long bitsPerSecond)
    {
        if (bitsPerSecond <= 0) return "-";
        return bitsPerSecond >= 1_000_000
            ? $"{bitsPerSecond / 1_000_000.0:F2} Mbps"
            : $"{bitsPerSecond / 1000.0:F0} Kbps";
    }

    static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    static double ParseDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return 0;
        return double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    static long ParseLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt64(out var number) ? number : 0;
        if (value.ValueKind != JsonValueKind.String) return 0;
        return long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    static double ParseFps(JsonElement stream)
    {
        var text = GetString(stream, "avg_frame_rate");
        if (string.IsNullOrEmpty(text)) return 0;

        var parts = text.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
            return num / den;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps) ? fps : 0;
    }
}
