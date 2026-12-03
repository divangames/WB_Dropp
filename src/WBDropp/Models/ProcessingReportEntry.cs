namespace WBDropp.Models;

public sealed class ProcessingReportEntry
{
    public string Source { get; set; } = "Папка";
    public bool ArticleNotFound { get; set; }
    public string Article { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string DownloadStatus { get; set; } = "Не требуется";
    public int DownloadedVideos { get; set; }
    public int ExistingVideos { get; set; }
    public int RequestedVideos { get; set; }
    public int CatalogImages { get; set; }
    public int DownloadedImages { get; set; }
    public int DownloadErrors { get; set; }
    public int ScanErrors { get; set; }
    public bool HasInputErrors => DownloadErrors > 0 || DownloadedVideos + ExistingVideos < RequestedVideos || ScanErrors > 0;
    public int InputImages { get; set; }
    public int ReadyImages { get; set; }
    public int CloseUpImages { get; set; }
    public int UnsupportedImages { get; set; }
    public int ProcessedImages { get; set; }
    public int ProcessingErrors { get; set; }
    public string Formats { get; set; } = string.Empty;
    public string Status { get; set; } = "Ожидает";
    public string Reason { get; set; } = string.Empty;
}

public sealed record ReportFiles(string TextPath);

public sealed record ReportRunSummary(
    DateTime StartedAt,
    DateTime FinishedAt,
    TimeSpan WorkDuration,
    bool DownloadOnly = false);
