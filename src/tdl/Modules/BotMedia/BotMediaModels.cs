// ============================================================================
// BotMediaModels.cs — TdlBotMediaByStart.cs 的数据类型
//
// 由 TdlBotMediaByStart.cs 通过 #:include 引入，不单独运行。
// 只放类型定义，不能有 top-level 语句。
// ============================================================================

using System.Text.Json.Serialization;

public enum DownloadStatus { Completed, Skipped, Failed }

/// <summary>一条待下载的媒体任务 (CLI 与服务端共用)。</summary>
public record DownloadJob(string TargetPath, MediaInfo Media, long MessageId, DateTime Date);

/// <summary>HTTP API 中的一个下载任务。</summary>
public class ServerJob
{
    public string Id { get; set; } = "";
    public string Chat { get; set; } = "";
    public long ChatId { get; set; }
    public string ChatTitle { get; set; } = "";
    public string Output { get; set; } = "";
    public string? Types { get; set; }
    public string Status { get; set; } = "queued";   // queued | running | done | failed | cancelled
    public bool DryRun { get; set; }
    public bool IncludeDownloaded { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int TotalFiles { get; set; }
    public int Completed { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public long Bytes { get; set; }
    public long PlannedBytes { get; set; }
    public int Segments { get; set; }
    public int NonEmptySegments { get; set; }
    public string? Error { get; set; }
    public List<JobSegmentInfo> SegmentList { get; set; } = new();

    [JsonIgnore]
    public CancellationTokenSource? Cts { get; set; }
}

public class JobSegmentInfo
{
    public int Index { get; set; }
    public string Dir { get; set; } = "";
    public DateTime? StartDate { get; set; }
    public int Files { get; set; }
    public long Bytes { get; set; }
}

public class MessageInfo
{
    public long Id { get; set; }
    public DateTime Date { get; set; }
    public bool IsOutgoing { get; set; }
    public long SenderUserId { get; set; }
    public string Text { get; set; } = "";
    public MediaInfo? Media { get; set; }
}

public class MediaInfo
{
    public string Type { get; set; } = "";
    public int FileId { get; set; }
    public long Size { get; set; }
    public string Mime { get; set; } = "";
    public string Ext { get; set; } = "";
    public string? FileName { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Duration { get; set; }
}

public class Segment
{
    public int Index { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public long StartMessageId { get; set; }
    public string StartArgs { get; set; } = "";
    public string? Label { get; set; }
    public List<MessageInfo> Items { get; set; } = new();
}

public class DownloadStats
{
    public int Total { get; set; }
    public int Completed { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public long Bytes { get; set; }
    public long PlannedBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
}

/// <summary>
/// 输出目录解析。相对路径不能直接交给 Path.GetFullPath —— 那会按进程 CWD 解析,
/// 而进程 CWD 往往是被宿主拉起的安装目录 (例如 D:\WorkBuddy\versions\x.y.z),
/// 结果媒体被下载到程序安装目录下。这里统一按「项目根目录」解析。
/// </summary>
public static class BotMediaPaths
{
    /// <summary>
    /// 项目根目录: 优先取宿主注入的工作区环境变量, 都没有则退回进程 CWD。
    /// </summary>
    public static string ProjectRoot { get; } = ResolveProjectRoot();

    static string ResolveProjectRoot()
    {
        // CODEBUDDY_PROJECT_DIR / CLAUDE_PROJECT_DIR 由宿主 (WorkBuddy / Claude Code) 注入
        foreach (var name in new[] { "CODEBUDDY_PROJECT_DIR", "CLAUDE_PROJECT_DIR" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value) && Directory.Exists(value))
            {
                return Path.GetFullPath(value);
            }
        }
        return Directory.GetCurrentDirectory();
    }

    /// <summary>
    /// 解析输出根目录: 绝对路径原样规范化; 相对路径按项目根目录拼接;
    /// 未指定时用默认值 data/tdl/by-start/&lt;chatId&gt;。
    /// </summary>
    public static string ResolveOutputRoot(string? outputArg, long chatId)
    {
        var raw = string.IsNullOrWhiteSpace(outputArg)
            ? Path.Combine("data", "tdl", "by-start", chatId.ToString())
            : outputArg;

        return Path.IsPathRooted(raw)
            ? Path.GetFullPath(raw)
            : Path.GetFullPath(Path.Combine(ProjectRoot, raw));
    }
}
