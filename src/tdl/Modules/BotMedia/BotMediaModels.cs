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
