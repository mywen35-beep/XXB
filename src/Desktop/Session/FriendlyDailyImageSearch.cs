using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal sealed class FriendlyDailyImageSearch : IDisposable
{
    private const string ClientSizeQuery = "/tEXt/{str=XXBClientSize}";
    private static readonly FrameBounds ReferenceClient =
        new(0, 0, WindowRegion.ReferenceWidth, WindowRegion.ReferenceHeight);

    private readonly byte[] image;
    private readonly ImageSearchOptions options;
    private readonly bool screenshot;
    private readonly FrameBounds? sourceClient;
    private readonly string? label;
    private FishingImageSearch? search;
    private int? cachedScale;

    private FriendlyDailyImageSearch(byte[] image, ImageSearchOptions options, bool screenshot,
        FrameBounds? sourceClient, string? label = null)
    {
        this.image = image;
        this.options = options;
        this.screenshot = screenshot;
        this.sourceClient = sourceClient;
        this.label = label;
    }

    internal static FriendlyDailyImageSearch BuiltIn(string path, int similarity) =>
        new(File.ReadAllBytes(path), new(similarity) { MinimumScalePercent = 50 },
            screenshot: false, ReferenceClient);

    internal static FriendlyDailyImageSearch Screenshot(byte[] image, string? label = null)
    {
        var template = new FriendlyDailyImageSearch(image,
            new(Similarity: 90) { MinimumScalePercent = 95, MaximumScalePercent = 105 },
            screenshot: true, ReadClientSize(image), label);
        template.Prepare(template.options, template.sourceClient.HasValue ? 100 : null);
        return template;
    }

    internal static byte[] EncodeScreenshot(BitmapSource crop, int clientWidth, int clientHeight)
    {
        var metadata = new BitmapMetadata("png");
        metadata.SetQuery(ClientSizeQuery, FormattableString.Invariant($"{clientWidth}x{clientHeight}"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(crop, null, metadata, null));
        using var bytes = new MemoryStream();
        encoder.Save(bytes);
        return bytes.ToArray();
    }

    private static FrameBounds? ReadClientSize(byte[] image)
    {
        try
        {
            using var bytes = new MemoryStream(image, writable: false);
            var decoder = new PngBitmapDecoder(bytes, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            var parts = ((decoder.Frames[0].Metadata as BitmapMetadata)?.GetQuery(ClientSizeQuery) as string)?.Split('x');
            if (parts is { Length: 2 } &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width > 0 &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) && height > 0)
                return new(0, 0, width, height);
        }
        catch (Exception error) when (error is FileFormatException or NotSupportedException)
        {
            // Without readable metadata, the original-size screenshot search still applies.
        }
        return null;
    }

    internal ImageSearchHit? Find(Mat native, WindowRegion region, CapturedFrame frame, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var client))
            return null;
        int? expected = sourceClient is { } source
            ? (int)Math.Clamp(Math.Round(100 * Math.Min(
                client.Width / (double)source.Width, client.Height / (double)source.Height)),
                ImageSearchOptions.MinimumScalePercentLimit, ImageSearchOptions.MaximumScalePercentLimit)
            : null;
        var range = options;
        if (screenshot && expected is { } scale)
        {
            var limitMin = ImageSearchOptions.MinimumScalePercentLimit;
            var limitMax = ImageSearchOptions.MaximumScalePercentLimit;
            range = range with
            {
                MinimumScalePercent = Math.Clamp((int)Math.Floor(scale * .95), limitMin, limitMax),
                MaximumScalePercent = Math.Clamp((int)Math.Ceiling(scale * 1.05), limitMin, limitMax)
            };
        }
        if (expected.HasValue)
            expected = Math.Clamp(expected.Value, range.MinimumScalePercent, range.MaximumScalePercent);

        if (search is null || cachedScale != expected)
            Prepare(range, expected);
        return search!.Find(native, region, frame, ct);
    }

    private void Prepare(ImageSearchOptions range, int? expected)
    {
        search?.Dispose();
        search = null;
        try
        {
            search = new FishingImageSearch(image, range, useAlpha: !screenshot, preferredScalePercent: expected);
            cachedScale = expected;
        }
        catch (Exception error) when (label is not null && error is (InvalidDataException or OpenCVException))
        {
            throw new InvalidDataException($"{label}截图无法匹配，请重新截图。", error);
        }
    }

    public void Dispose() => search?.Dispose();
}
