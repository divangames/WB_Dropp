namespace WBDropp.Models;

public sealed record SiteDownloadResult
{
    public required string Article { get; init; }
    public string ProductName { get; init; } = string.Empty;
    public string? FolderPath { get; init; }
    public int CatalogImageCount { get; init; }
    public int DownloadedImageCount { get; init; }
    public int FailedImageCount { get; init; }
    public int RequestedVideos { get; init; }
    public int DownloadedVideos { get; init; }
    public int ExistingVideos { get; init; }
    public bool IsLegacy { get; init; }
    public string? FailureReason { get; init; }
    public IReadOnlyList<string> DownloadedPaths { get; init; } = [];
    public IReadOnlyList<string> Sizes { get; init; } = [];
    public IReadOnlyList<string> DownloadErrors { get; init; } = [];
    public bool ArticleNotFound { get; init; }
    public bool FromLocalCatalog { get; init; }
    public bool FolderCopied { get; init; }
    public bool HasFolder => FolderCopied || !string.IsNullOrWhiteSpace(FolderPath) && (DownloadedImageCount > 0 || DownloadedVideos > 0 || ExistingVideos > 0);
}

public sealed record SiteDownloadProgress(
    int CompletedArticles,
    int TotalArticles,
    string Message);
