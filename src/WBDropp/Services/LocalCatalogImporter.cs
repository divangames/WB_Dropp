using WBDropp.Models;

namespace WBDropp.Services;

public static class LocalCatalogImporter
{
    private static readonly EnumerationOptions SearchOptions = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    public static IReadOnlyList<SiteDownloadResult> ResolveMissing(
        IReadOnlyList<SiteDownloadResult> online, string sourceRoot, string destinationRoot,
        IProgress<SiteDownloadProgress>? progress, CancellationToken token, bool videosOnly = false)
    {
        var missing = online.Where(item => item.ArticleNotFound).Select(item => item.Article).ToArray();
        if (missing.Length == 0) return online;
        IReadOnlyList<SiteDownloadResult> local;
        try
        {
            local = Copy(missing, sourceRoot, destinationRoot, progress, token, videosOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            local = missing.Select(article => new SiteDownloadResult
            {
                Article = article, FromLocalCatalog = true, ArticleNotFound = true,
                FailureReason = $"Артикул отсутствует на сайте. Проверить локальный каталог не удалось: {ex.Message}"
            }).ToArray();
        }
        var byArticle = local.ToDictionary(item => item.Article);
        return online.Select(item => item.ArticleNotFound ? byArticle[item.Article] : item).ToArray();
    }

    public static IReadOnlyList<SiteDownloadResult> Copy(
        IReadOnlyList<string> articles, string sourceRoot, string destinationRoot,
        IProgress<SiteDownloadProgress>? progress, CancellationToken token, bool videosOnly = false)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Каталог для поиска недоступен.");
        RejectLinkedDirectories(source);
        RejectLinkedDirectories(destination);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Для копий выберите папку, отличную от каталога поиска.");

        var matches = articles.Distinct().ToDictionary(article => article, _ => new List<string>());
        var pending = new Stack<string>();
        pending.Push(source);
        while (pending.TryPop(out var parent))
        {
            token.ThrowIfCancellationRequested();
            foreach (var dir in Directory.EnumerateDirectories(parent, "*", SearchOptions))
            {
                token.ThrowIfCancellationRequested();
                if (string.Equals(dir, destination, StringComparison.OrdinalIgnoreCase)) continue;
                var article = ArticleParser.Parse(Path.GetFileName(dir)).FirstOrDefault();
                if (article != null && matches.TryGetValue(article, out var folders)) folders.Add(dir);
                pending.Push(dir);
            }
        }

        Directory.CreateDirectory(destination);
        var results = new List<SiteDownloadResult>();
        foreach (var (article, folders) in matches)
        {
            token.ThrowIfCancellationRequested();
            SiteDownloadResult result;
            if (folders.Count == 0)
                result = new() { Article = article, ArticleNotFound = true, FailureReason = "Папка артикула не найдена в каталоге." };
            else if (folders.Count > 1)
                result = new() { Article = article, FailureReason = "Найдено несколько папок: " + string.Join("; ", folders) };
            else
            {
                try { result = CopyPack(article, folders[0], destination, token, videosOnly); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result = new() { Article = article, FailureReason = ex.Message };
                }
            }
            results.Add(result with { FromLocalCatalog = true });
            progress?.Report(new(results.Count, matches.Count, article));
        }
        return results;
    }

    private static void RejectLinkedDirectories(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Выберите обычную папку вместо ссылки: {dir.FullName}");
    }

    private static SiteDownloadResult CopyPack(string article, string source, string destination, CancellationToken token, bool videosOnly)
    {
        var target = Path.Combine(destination, Path.GetFileName(source));
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"Имя уже занято в папке назначения: {target}");
        var relativeDestination = Path.GetRelativePath(source, destination);
        if (!Path.IsPathRooted(relativeDestination) && relativeDestination != ".."
            && !relativeDestination.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Папка назначения находится внутри копируемого пака.");

        var stage = Path.Combine(destination, ".wb-copy-" + Guid.NewGuid().ToString("N"));
        var photos = new List<string>();
        int videos = 0;
        Directory.CreateDirectory(stage);
        try
        {
            var pending = new Stack<string>();
            pending.Push(source);
            while (pending.TryPop(out var parent))
            {
                token.ThrowIfCancellationRequested();
                foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException($"Пак содержит ссылку: {entry.FullName}");
                    var relative = Path.GetRelativePath(source, entry.FullName);
                    var stagedPath = Path.Combine(stage, relative);
                    if (entry is DirectoryInfo)
                    {
                        if (!videosOnly) Directory.CreateDirectory(stagedPath);
                        pending.Push(entry.FullName);
                    }
                    else
                    {
                        var isVideo = SiteCatalogDownloader.IsVideoFile(entry.Name);
                        if (videosOnly)
                        {
                            if (!isVideo) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
                        }
                        File.Copy(entry.FullName, stagedPath);
                        if (isVideo) videos++;
                        if (ImageClassifier.IsImageFile(entry.Name)) photos.Add(Path.Combine(target, relative));
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (videosOnly && videos == 0)
                return new() { Article = article, FailureReason = "В папке артикула нет видео." };
            Directory.Move(stage, target);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
        return new() { Article = article, FolderPath = target, FolderCopied = true,
            DownloadedVideos = videos, RequestedVideos = videos, DownloadedPaths = photos, CatalogImageCount = photos.Count, DownloadedImageCount = photos.Count };
    }
}
