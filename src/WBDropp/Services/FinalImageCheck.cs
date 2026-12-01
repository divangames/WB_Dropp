using WBDropp.Models;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WBDropp.Services;

internal sealed class FinalImageCheck
{
    private const int Width = 900;
    private const int Height = 1200;
    internal const string Filter = "*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.bmp";
    private static readonly HashSet<string> Supported = new(Filter.Split(';').Select(p => p[1..]), StringComparer.OrdinalIgnoreCase);

    internal static bool IsSupportedFile(string path) => Supported.Contains(Path.GetExtension(path));

    internal int Correct { get; private set; }
    internal int Replaced { get; private set; }
    internal List<string> Errors { get; } = [];

    internal FinalFolderProgress? LastFolder { get; private set; }

    internal Dictionary<string, List<string>> FindFiles(IEnumerable<string> inputs, IProgress<int> progress, CancellationToken token)
    {
        var folders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        int found = 0;
        var pending = new Stack<string>(inputs.Reverse());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timer = Stopwatch.StartNew();
        while (pending.TryPop(out var path))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!seen.Add(path)) continue;
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(path))
                    {
                        token.ThrowIfCancellationRequested();
                        pending.Push(child);
                    }
                    continue;
                }
                if (!IsSupportedFile(path)) continue;
                var folder = Path.GetDirectoryName(path)!;
                if (!folders.TryGetValue(folder, out var files))
                    folders[folder] = files = [];
                files.Add(path);
                found++;
                if (timer.ElapsedMilliseconds >= 150)
                {
                    progress.Report(found);
                    timer.Restart();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Errors.Add($"{path} — {ex.Message}");
            }
        }
        return folders;
    }

    internal void RunFolder(FinalFolderProgress row, List<string> files, IProgress<FinalFolderProgress> progress, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        LastFolder = row;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            if (row.Done == 0 || timer.ElapsedMilliseconds >= 100)
            {
                progress.Report(row with { Status = "Проверка", CurrentFile = Path.GetFileName(path) });
                timer.Restart();
            }
            try
            {
                if (CheckFile(path, token))
                {
                    Replaced++;
                    row = row with { Replaced = row.Replaced + 1 };
                }
                else
                {
                    Correct++;
                    row = row with { Correct = row.Correct + 1 };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Errors.Add($"{path} — {ex.Message}");
                row = row with { Failed = row.Failed + 1 };
            }
            LastFolder = row;
        }
        LastFolder = row with { Status = row.Failed == 0 ? "Готово" : "Есть ошибки" };
    }

    private static bool CheckFile(string path, CancellationToken token)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = BitmapDecoder.Create(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        if (decoder.Frames.All(f => f.PixelWidth == Width && f.PixelHeight == Height && Orientation(f) < 5))
            return false;

        BitmapEncoder encoder = decoder switch
        {
            JpegBitmapDecoder => new JpegBitmapEncoder { QualityLevel = 95 },
            PngBitmapDecoder => new PngBitmapEncoder(),
            TiffBitmapDecoder => new TiffBitmapEncoder { Compression = TiffCompressOption.Zip },
            BmpBitmapDecoder => new BmpBitmapEncoder(),
            _ => throw new InvalidDataException("Формат содержимого не поддерживается.")
        };
        foreach (var frame in decoder.Frames)
        {
            token.ThrowIfCancellationRequested();
            encoder.Frames.Add(BitmapFrame.Create(Fit(frame)));
        }
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".wbdropp-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(output);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, path, null);
            return true;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static int Orientation(BitmapFrame frame)
    {
        if (frame.Metadata is not BitmapMetadata metadata) return 1;
        string? query = metadata.Format switch
        {
            "jpg" => "/app1/ifd/{ushort=274}",
            "tiff" => "/ifd/{ushort=274}",
            _ => null
        };
        return query != null && metadata.GetQuery(query) is ushort value ? value : 1;
    }

    private static BitmapSource Fit(BitmapFrame frame)
    {
        var transform = new TransformGroup();
        var orientation = Orientation(frame);
        if (orientation is 2 or 4 or 5 or 7) transform.Children.Add(new ScaleTransform(-1, 1));
        var angle = orientation switch { 3 or 4 => 180, 5 or 8 => 270, 6 or 7 => 90, _ => 0 };
        if (angle != 0) transform.Children.Add(new RotateTransform(angle));
        var swapped = orientation is >= 5 and <= 8;
        var scale = Math.Min((double)Width / (swapped ? frame.PixelHeight : frame.PixelWidth),
                             (double)Height / (swapped ? frame.PixelWidth : frame.PixelHeight));
        transform.Children.Add(new ScaleTransform(scale, scale));
        var scaled = new TransformedBitmap(frame, transform);
        var pixels = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        var canvas = new byte[Width * Height * 4];
        Array.Fill(canvas, (byte)255);
        var x = (Width - pixels.PixelWidth) / 2;
        var y = (Height - pixels.PixelHeight) / 2;
        pixels.CopyPixels(Int32Rect.Empty, canvas, Width * 4, (y * Width + x) * 4);
        return BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, canvas, Width * 4);
    }
}
