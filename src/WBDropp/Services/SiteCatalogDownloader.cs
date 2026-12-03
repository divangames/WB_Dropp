using System.IO.Compression;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using WBDropp.Models;

namespace WBDropp.Services;

internal enum MediaSelection { Photos, PhotosAndVideos, Videos }

public sealed class SiteCatalogDownloader
{
    public const string CatalogUrl = "https://outmaxshop.ru/yml/all_yandex.yml";
    private static readonly Uri ShopRoot = new(new Uri(CatalogUrl), "/");
    private const int VideoConcurrency = 4;
    private static readonly SemaphoreSlim VideoSlots = new(VideoConcurrency);
    private static readonly string[] VideoExtensions = [".mp4", ".mov", ".webm", ".m4v"];
    internal static bool IsVideoFile(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Http = CreateHttpClient();

    internal sealed record Snapshot(DateTimeOffset CheckedAt, string? Tag, Dictionary<string, CatalogProduct> Products)
    {
        internal bool IsFresh => CheckedAt <= DateTimeOffset.UtcNow && CheckedAt > DateTimeOffset.UtcNow.AddDays(-1);
    }

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WBDropp", "catalog", "outmax-yandex-v2.json.gz");
    private volatile Snapshot? _cached;

    public async Task<IReadOnlyList<SiteDownloadResult>> DownloadAsync(
        IReadOnlyList<string> articles,
        string destinationRoot,
        IProgress<SiteDownloadProgress>? progress,
        CancellationToken cancellationToken, bool includeVideos = false)
    {
        var snapshot = await ReadCacheAsync(cancellationToken);
        var catalog = snapshot?.IsFresh == true ? snapshot.Products : (await RefreshAsync(snapshot, cancellationToken)).Products;
        return await DownloadAsync(articles, destinationRoot, progress, cancellationToken, catalog,
            includeVideos ? MediaSelection.PhotosAndVideos : MediaSelection.Photos);
    }

    internal static async Task<IReadOnlyList<SiteDownloadResult>> DownloadAsync(
        IReadOnlyList<string> articles, string destinationRoot, IProgress<SiteDownloadProgress>? progress,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, CatalogProduct> offers, MediaSelection media = MediaSelection.Photos)
    {
        Directory.CreateDirectory(destinationRoot);
        var items = articles.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var results = new SiteDownloadResult[items.Length];
        int completed = 0;
        var progressLock = new object();
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = media == MediaSelection.Videos ? VideoConcurrency : 1
        };
        progress?.Report(new SiteDownloadProgress(0, items.Length, "Загрузка…"));
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Length), options, async (index, token) =>
        {
            var article = items[index];
            SiteDownloadResult result;
            if (!offers.TryGetValue(article, out var offer))
            {
                result = new SiteDownloadResult { Article = article, ArticleNotFound = true, FailureReason = "Артикул не найден в каталоге OutmaxShop." };
            }
            else
            {
                try
                {
                    result = media == MediaSelection.Videos
                        ? await DownloadVideosOnlyAsync(article, offer, destinationRoot, token)
                        : await DownloadProductAsync(article, offer, destinationRoot, token, media == MediaSelection.PhotosAndVideos);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = new SiteDownloadResult
                    {
                        Article = article, ProductName = offer.Name, FailureReason = $"Ошибка обработки карточки: {ex.Message}"
                    };
                }
            }
            results[index] = result;
            lock (progressLock)
            {
                completed++;
                progress?.Report(new SiteDownloadProgress(completed, items.Length,
                    $"Артикул {article}: {result.FailureReason ?? "готово"}"));
            }
        });
        return results;
    }

    internal sealed class CatalogProduct(string name)
    {
        public string Name { get; } = name;
        public List<string> Pictures { get; init; } = [];
        public List<string> Videos { get; init; } = [];
        public List<string> Sizes { get; init; } = [];
    }

    internal async Task<Snapshot?> ReadCacheAsync(CancellationToken token)
    {
        if (_cached is {} memory) return memory;
        try
        {
            await using var file = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            var saved = await JsonSerializer.DeserializeAsync<Snapshot>(gzip, cancellationToken: token).ConfigureAwait(false);
            if (saved?.Products is not { Count: > 0 } || saved.Products.Values.Any(p =>
                p == null || p.Name == null || p.Pictures == null || p.Videos == null || p.Sizes == null)) return null;
            return _cached = saved;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<Snapshot> StoreAsync(Snapshot snapshot, CancellationToken token)
    {
        var temp = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
                await JsonSerializer.SerializeAsync(gzip, snapshot, cancellationToken: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Error("Не удалось сохранить каталог на диск", ex);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return _cached = snapshot;
    }

    internal async Task<Snapshot> RefreshAsync(Snapshot? previous, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var tempPath = Path.Combine(Path.GetTempPath(), $"wb-catalog-{Guid.NewGuid():N}.yml");
        await using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        EntityTagHeaderValue.TryParse(previous?.Tag, out var previousTag);
        var (unchanged, tag) = await FetchCatalogAsync(stream, previousTag, timeout.Token).ConfigureAwait(false);
        if (unchanged) return await StoreAsync(previous! with { CheckedAt = DateTimeOffset.UtcNow }, timeout.Token).ConfigureAwait(false);
        stream.Position = 0;
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(stream, settings);
        var products = new Dictionary<string, CatalogProduct>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "offer") continue;
            using var subtree = reader.ReadSubtree();
            var offer = await XElement.LoadAsync(subtree, LoadOptions.None, timeout.Token).ConfigureAwait(false);
            var article = ChildValue(offer, "vendorCode") ?? (string?)offer.Attribute("group_id") ?? (string?)offer.Attribute("id");
            if (string.IsNullOrWhiteSpace(article)) continue;
            if (!products.TryGetValue(article, out var product))
                products[article] = product = new CatalogProduct(ChildValue(offer, "name") ?? "Без названия");

            foreach (var child in offer.Elements())
            {
                if (child.Name.LocalName == "picture")
                {
                    var url = child.Value.Trim();
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !product.Pictures.Contains(url))
                        product.Pictures.Add(url);
                }
                else if (child.Name.LocalName == "video")
                {
                    var value = child.Value.Trim();
                    if (value.Length > 0 && Uri.TryCreate(ShopRoot, value, out var video) &&
                        video.Scheme is "http" or "https" && !product.Videos.Contains(video.AbsoluteUri))
                        product.Videos.Add(video.AbsoluteUri);
                }
                else if (child.Name.LocalName == "param" && string.Equals((string?)child.Attribute("name"), "Размер", StringComparison.OrdinalIgnoreCase))
                {
                    var size = child.Value.Trim();
                    if (size.Length > 0 && !product.Sizes.Contains(size)) product.Sizes.Add(size);
                }
            }
        }
        if (products.Count == 0) throw new InvalidDataException("В каталоге нет товаров.");
        timeout.Token.ThrowIfCancellationRequested();
        return await StoreAsync(new Snapshot(DateTimeOffset.UtcNow, tag?.ToString(), products), timeout.Token).ConfigureAwait(false);
    }

    private static async Task<(bool Unchanged, EntityTagHeaderValue? Tag)> FetchCatalogAsync(
        FileStream file, EntityTagHeaderValue? cachedTag, CancellationToken token)
    {
        const int chunkBytes = 4 * 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, CatalogUrl);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.Range = new RangeHeaderValue(0, chunkBytes - 1);
        if (cachedTag != null) request.Headers.IfNoneMatch.Add(cachedTag);
        using var first = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (first.StatusCode == HttpStatusCode.NotModified && cachedTag != null) return (true, cachedTag);
        first.EnsureSuccessStatusCode();
        var tag = first.Headers.ETag;
        if (first.StatusCode == HttpStatusCode.OK)
        {
            await first.Content.CopyToAsync(file, token).ConfigureAwait(false);
            return (false, tag);
        }
        var range = first.Content.Headers.ContentRange;
        if (range?.From != 0 || range.Length is not long length || range.To != Math.Min(length, chunkBytes) - 1)
            throw new InvalidDataException("Сервер вернул неверный фрагмент каталога.");
        if (tag is not { IsWeak: false })
        {
            using var full = await Http.GetAsync(CatalogUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            full.EnsureSuccessStatusCode();
            if (full.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Каталог получен не полностью.");
            await full.Content.CopyToAsync(file, token).ConfigureAwait(false);
            return (false, full.Headers.ETag);
        }

        await first.Content.CopyToAsync(file, token).ConfigureAwait(false);
        if (file.Position != range.To + 1) throw new IOException("Первый фрагмент каталога загружен не полностью.");
        await file.FlushAsync(token).ConfigureAwait(false);
        var chunks = checked((int)((length - 1) / chunkBytes));
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 };
        await Parallel.ForEachAsync(Enumerable.Range(1, chunks), options, async (chunk, ct) =>
        {
            long start = (long)chunk * chunkBytes;
            long end = Math.Min(start + chunkBytes, length) - 1;
            for (int attempt = 0; ; attempt++)
            {
                using var part = new HttpRequestMessage(HttpMethod.Get, CatalogUrl);
                part.Headers.Range = new RangeHeaderValue(start, end);
                part.Headers.AcceptEncoding.ParseAdd("identity");
                part.Headers.IfMatch.Add(tag);
                try
                {
                    using var response = await Http.SendAsync(part, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    var actual = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || actual?.From != start ||
                        actual.To != end || actual.Length != length || response.Headers.ETag != null && !tag.Equals(response.Headers.ETag))
                        throw new InvalidDataException("Содержимое каталога изменилось во время загрузки.");
                    var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.LongLength != end - start + 1) throw new IOException("Неполный фрагмент каталога.");
                    await RandomAccess.WriteAsync(file.SafeFileHandle, bytes, start, ct);
                    break;
                }
                catch (Exception ex) when (attempt < 3 && (ex is IOException || ex is HttpRequestException { StatusCode: null }))
                {
                    await Task.Delay(300 * (attempt + 1), ct);
                }
            }
        }).ConfigureAwait(false);
        return (false, tag);
    }

    private static async Task<SiteDownloadResult> DownloadProductAsync(
        string article,
        CatalogProduct offer,
        string destinationRoot,
        CancellationToken cancellationToken, bool includeVideos)
    {
        var productName = offer.Name;
        var pictureUrls = offer.Pictures;
        var sizes = offer.Sizes;

        var videoCount = includeVideos ? offer.Videos.Count : 0;
        if (pictureUrls.Count == 0 && videoCount == 0)
        {
            return new SiteDownloadResult
            {
                Article = article,
                ProductName = productName,
                Sizes = sizes,
                FailureReason = "В карточке товара нет фотографий."
            };
        }

        using var semaphore = new SemaphoreSlim(4);
        var tasks = pictureUrls.Select((url, index) => DownloadImageAsync(url, index, semaphore, cancellationToken)).ToArray();
        var downloads = await Task.WhenAll(tasks);
        var successful = downloads.Where(item => item.Bytes is not null).OrderBy(item => item.Index).ToList();
        var errors = downloads.Where(item => item.Bytes is null).Select(item => $"Фото {item.Index + 1}: {item.Error}").ToList();

        if (successful.Count == 0 && videoCount == 0)
        {
            return new SiteDownloadResult
            {
                Article = article,
                ProductName = productName,
                CatalogImageCount = pictureUrls.Count,
                FailedImageCount = pictureUrls.Count,
                Sizes = sizes,
                DownloadErrors = errors,
                FailureReason = "Не удалось скачать ни одной фотографии. " + string.Join("; ", errors.Take(3))
            };
        }

        var (firstWidth, firstHeight) = successful.Count > 0 ? ReadDimensions(successful[0].Bytes!) : (1400, 1050);
        var isLegacy = firstWidth < 1400 && firstHeight < 1050;
        var folderPath = Path.Combine(destinationRoot, article + (isLegacy ? "_legacy" : string.Empty));
        Directory.CreateDirectory(folderPath);

        var safeName = SanitizeFileName(productName);
        var writtenPaths = new List<string>();
        foreach (var item in successful)
        {
            var imagePath = Path.Combine(folderPath, $"{article}_{safeName}_{item.Index + 1}.jpg");
            await File.WriteAllBytesAsync(imagePath, item.Bytes!, cancellationToken);
            writtenPaths.Add(imagePath);
        }

        var failedImages = errors.Count;
        var (videosSaved, existingVideos) = includeVideos
            ? await SaveVideosAsync(article, offer.Videos, folderPath, errors, cancellationToken) : (0, 0);

        var infoPath = Path.Combine(folderPath, $"{article}_info.txt");
        var info = new StringBuilder()
            .AppendLine($"Артикул: {article}")
            .AppendLine($"Название: {productName}")
            .AppendLine()
            .AppendLine("Размеры:");
        foreach (var size in sizes) info.AppendLine($"\"{size}\"");
        await File.WriteAllTextAsync(infoPath, info.ToString(), new UTF8Encoding(true), cancellationToken);

        return new SiteDownloadResult
        {
            Article = article,
            ProductName = productName,
            FolderPath = folderPath,
            CatalogImageCount = pictureUrls.Count,
            DownloadedImageCount = writtenPaths.Count,
            FailedImageCount = failedImages,
            RequestedVideos = videoCount,
            DownloadedVideos = videosSaved,
            ExistingVideos = existingVideos,
            IsLegacy = isLegacy,
            DownloadedPaths = writtenPaths,
            Sizes = sizes,
            DownloadErrors = errors,
            FailureReason = errors.Count > 0 ? $"Ошибки загрузки: {string.Join("; ", errors.Take(3))}" : null
        };
    }

    private static async Task<SiteDownloadResult> DownloadVideosOnlyAsync(
        string article, CatalogProduct offer, string destinationRoot, CancellationToken token)
    {
        // An older video download may already have created a separate plain article folder.
        // Prefer the existing legacy pack so the video lands alongside its product photos.
        var legacyFolder = Path.Combine(destinationRoot, article + "_legacy");
        var folder = Directory.Exists(legacyFolder) ? legacyFolder : Path.Combine(destinationRoot, article);
        var errors = new List<string>();
        var (saved, existing) = await SaveVideosAsync(article, offer.Videos, folder, errors, token);
        return new SiteDownloadResult
        {
            Article = article, ProductName = offer.Name, FolderPath = saved + existing > 0 ? folder : null,
            RequestedVideos = offer.Videos.Count, DownloadedVideos = saved, ExistingVideos = existing, DownloadErrors = errors,
            FailureReason = offer.Videos.Count == 0 ? "В каталоге нет видео." :
                errors.Count > 0 ? string.Join("; ", errors) : null
        };
    }

    private static async Task<(int Saved, int Existing)> SaveVideosAsync(string article, IReadOnlyList<string> urls,
        string folderPath, List<string> errors, CancellationToken token)
    {
        var outcomes = await Task.WhenAll(urls.Select(async (url, index) =>
        {
            await VideoSlots.WaitAsync(token);
            try
            {
                var fileName = $"{article}_video_{index + 1}";
                foreach (var extension in VideoExtensions)
                {
                    var existing = new FileInfo(Path.Combine(folderPath, fileName + extension));
                    if (existing.Exists && existing.Length > 0) return (Saved: false, Error: (string?)null);
                }
                bool saved = await DownloadVideoAsync(new Uri(url), folderPath, fileName, token);
                return (Saved: saved, Error: (string?)null);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or UriFormatException)
            {
                return (Saved: false, Error: (string?)$"Видео {index + 1}: {ex.Message}");
            }
            finally { VideoSlots.Release(); }
        }));
        foreach (var outcome in outcomes)
            if (outcome.Error is not null) errors.Add(outcome.Error);
        return (outcomes.Count(o => o.Saved), outcomes.Count(o => !o.Saved && o.Error is null));
    }

    private static async Task<bool> DownloadVideoAsync(Uri url, string folder, string fileName, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var extension = mime switch
        {
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            null or "application/octet-stream" or "binary/octet-stream" => Path.GetExtension(url.AbsolutePath).ToLowerInvariant(),
            _ => throw new InvalidDataException($"Сервер вернул {mime} вместо видео.")
        };
        if (!VideoExtensions.Contains(extension))
            throw new InvalidDataException("Неизвестный формат видео.");
        var temp = Path.Combine(Path.GetDirectoryName(folder)!, $".wb-video-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await response.Content.CopyToAsync(file, timeout.Token);
                if (file.Length == 0 || response.Content.Headers.ContentLength is long length && file.Length != length)
                    throw new InvalidDataException("Видео загружено не полностью.");
            }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            var target = new FileInfo(Path.Combine(folder, fileName + extension));
            if (target.Exists && target.Length > 0) return false;
            try { File.Move(temp, target.FullName, overwrite: target.Exists); }
            catch (IOException) when (new FileInfo(target.FullName) is { Exists: true, Length: > 0 }) { return false; }
            return true;
        }
        finally { File.Delete(temp); }
    }

    private static async Task<ImageDownload> DownloadImageAsync(
        string url,
        int index,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken)
    {
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0) throw new InvalidDataException("сервер вернул пустой файл");
            return new ImageDownload(index, bytes, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ImageDownload(index, null, ex.Message);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private static (int Width, int Height) ReadDimensions(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return (decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight);
    }

    private static string? ChildValue(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(element => element.Name.LocalName == localName)?.Value.Trim();

    private static string SanitizeFileName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        return value.Trim().TrimEnd('.');
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131 Safari/537.36");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9,en;q=0.7");
        return client;
    }

    private sealed record ImageDownload(int Index, byte[]? Bytes, string? Error);
}
