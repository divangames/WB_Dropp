using System.Windows.Media;
using System.Windows.Media.Imaging;
using WBDropp.Models;

namespace WBDropp.Services;

public sealed class ImageClassifier
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".tif", ".tiff"
    };

    public static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    private const int SampleWidth = 200;
    private const int SampleHeight = 150;
    private const int EdgeBand = 5;

    public PhotoItem Classify(string path, string relativePath)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;

        var format = (width, height) switch
        {
            (1400, 1050) => PhotoFormat.Modern,
            (1000, 750) => PhotoFormat.Legacy,
            _ => PhotoFormat.Unsupported
        };

        if (format == PhotoFormat.Unsupported)
            return new PhotoItem(path, relativePath, width, height, format, false, 0, 0);

        var (isCloseUp, foregroundRatio, edgeTouchScore) = AnalyzeComposition(frame);
        return new PhotoItem(path, relativePath, width, height, format, isCloseUp, foregroundRatio, edgeTouchScore);
    }

    private static (bool IsCloseUp, double ForegroundRatio, double EdgeTouchScore) AnalyzeComposition(BitmapSource source)
    {
        var scaleX = (double)SampleWidth / source.PixelWidth;
        var scaleY = (double)SampleHeight / source.PixelHeight;
        var sampled = new TransformedBitmap(source, new ScaleTransform(scaleX, scaleY));
        var converted = new FormatConvertedBitmap(sampled, PixelFormats.Bgra32, null, 0);
        var stride = SampleWidth * 4;
        var pixels = new byte[stride * SampleHeight];
        converted.CopyPixels(pixels, stride, 0);

        var borderPixels = new List<(byte R, byte G, byte B, int Brightness)>();

        for (var y = 0; y < SampleHeight; y++)
            for (var x = 0; x < SampleWidth; x++)
            {
                if (x >= 6 && x < SampleWidth - 6 && y >= 6 && y < SampleHeight - 6) continue;
                var offset = y * stride + x * 4;
                var b = pixels[offset];
                var g = pixels[offset + 1];
                var r = pixels[offset + 2];
                borderPixels.Add((r, g, b, r + g + b));
            }

        // A low-contrast rim is usually the backdrop, including its soft shadows.
        // On a high-contrast rim the product may fill several edges; sample the lightest fifth there.
        borderPixels.Sort((left, right) => left.Brightness.CompareTo(right.Brightness));
        var dim = borderPixels[borderPixels.Count / 10].Brightness;
        var bright = borderPixels[borderPixels.Count * 9 / 10].Brightness;
        const int backdropLuminanceRange = 32;
        var smoothBackdrop = bright - dim <= 3 * backdropLuminanceRange;
        var backgroundStart = smoothBackdrop ? 0 : borderPixels.Count * 4 / 5;
        var backgroundPixels = borderPixels.Skip(backgroundStart).ToArray();
        var borderR = backgroundPixels.Select(pixel => pixel.R).Order().ToList();
        var borderG = backgroundPixels.Select(pixel => pixel.G).Order().ToList();
        var borderB = backgroundPixels.Select(pixel => pixel.B).Order().ToList();

        var bgR = borderR[borderR.Count / 2];
        var bgG = borderG[borderG.Count / 2];
        var bgB = borderB[borderB.Count / 2];
        const int shadowTolerance = 25;
        // A neutral shadow shifts all three channels together on a smooth backdrop.
        var colorDistanceThreshold = smoothBackdrop ? 3 * shadowTolerance * shadowTolerance : 35 * 35;

        var foreground = new bool[SampleWidth * SampleHeight];
        var foregroundCount = 0;

        for (var y = 0; y < SampleHeight; y++)
        {
            int rowR = bgR, rowG = bgG, rowB = bgB;
            // Uneven studio lighting can darken both margins of a full-product shot.
            // Estimate the local backdrop only when both sides agree with each other and the border.
            var leftSample = y * stride + (EdgeBand / 2) * 4;
            var rightSample = y * stride + (SampleWidth - 1 - EdgeBand / 2) * 4;
            if (BackdropChannel(pixels[leftSample], pixels[rightSample], bgB) &&
                BackdropChannel(pixels[leftSample + 1], pixels[rightSample + 1], bgG) &&
                BackdropChannel(pixels[leftSample + 2], pixels[rightSample + 2], bgR))
            {
                rowB = (pixels[leftSample] + pixels[rightSample]) / 2;
                rowG = (pixels[leftSample + 1] + pixels[rightSample + 1]) / 2;
                rowR = (pixels[leftSample + 2] + pixels[rightSample + 2]) / 2;
            }
            var darkThreshold = Math.Min(190, (rowR + rowG + rowB) / 3.0 - shadowTolerance);
            for (var x = 0; x < SampleWidth; x++)
            {
                var offset = y * stride + x * 4;
                var b = pixels[offset];
                var g = pixels[offset + 1];
                var r = pixels[offset + 2];
                var dr = r - rowR;
                var dg = g - rowG;
                var db = b - rowB;
                var distanceSquared = dr * dr + dg * dg + db * db;
                var luminance = (r + g + b) / 3.0;
                var isForeground = distanceSquared > colorDistanceThreshold || luminance < darkThreshold;
                foreground[y * SampleWidth + x] = isForeground;
                if (isForeground) foregroundCount++;
            }
        }

        var top = EdgeRate(foreground, 0, EdgeBand, 0, SampleWidth);
        var bottom = EdgeRate(foreground, SampleHeight - EdgeBand, SampleHeight, 0, SampleWidth);
        var left = EdgeRate(foreground, 0, SampleHeight, 0, EdgeBand);
        var right = EdgeRate(foreground, 0, SampleHeight, SampleWidth - EdgeBand, SampleWidth);
        var edgeRates = new[] { top, bottom, left, right };
        var edgeTouchScore = edgeRates.Average();
        var touchedEdges = edgeRates.Count(rate => rate >= 0.08);
        var foregroundRatio = foregroundCount / (double)(SampleWidth * SampleHeight);

        // Product close-ups reliably occupy a third of the frame and touch at least
        // two borders. This separates the supplied detail shots from regular cards.
        var isCloseUp = foregroundRatio >= 0.32 && edgeTouchScore >= 0.12 && touchedEdges >= 2;
        return (isCloseUp, foregroundRatio, edgeTouchScore);
    }

    private static bool BackdropChannel(int left, int right, int background) =>
        Math.Abs(left - right) <= 30 && Math.Abs(left - background) <= 60 && Math.Abs(right - background) <= 60;

    private static double EdgeRate(bool[] mask, int fromY, int toY, int fromX, int toX)
    {
        var hits = 0;
        var total = 0;
        for (var y = fromY; y < toY; y++)
            for (var x = fromX; x < toX; x++)
            {
                total++;
                if (mask[y * SampleWidth + x]) hits++;
            }
        return total == 0 ? 0 : hits / (double)total;
    }
}
