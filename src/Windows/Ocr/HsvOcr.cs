using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;

namespace XXB.Windows.Ocr;

/// <summary>
/// Thresholds an image by HSV color, groups nearby glyph fragments, then recognizes
/// each candidate with Paddle's recognition model only.
/// </summary>
public sealed record HsvOcrOptions(
    int HueMinimum,
    int HueMaximum,
    int SaturationMinimum = 0,
    int SaturationMaximum = 255,
    int ValueMinimum = 0,
    int ValueMaximum = 255)
{
    public int MinimumComponentArea { get; init; } = 3;
    public int MinimumComponentWidth { get; init; } = 1;
    public int MinimumComponentHeight { get; init; } = 2;
    public int CandidatePadding { get; init; } = 2;
    public int MergeGap { get; init; } = 2;
    public double? MaximumMaskCoverageRatio { get; init; }
    public bool UseMaskOnlyForRecognition { get; init; }

    internal void Validate()
    {
        if (HueMinimum is < 0 or > 179 || HueMaximum is < 0 or > 179 ||
            SaturationMinimum is < 0 or > 255 || SaturationMaximum is < 0 or > 255 ||
            ValueMinimum is < 0 or > 255 || ValueMaximum is < 0 or > 255 ||
            SaturationMinimum > SaturationMaximum || ValueMinimum > ValueMaximum ||
            MinimumComponentArea < 1 || MinimumComponentWidth < 1 || MinimumComponentHeight < 1 ||
            CandidatePadding is < 0 or > 1024 || MergeGap is < 0 or > 32 ||
            MaximumMaskCoverageRatio is { } maximumMaskCoverageRatio &&
            (!double.IsFinite(maximumMaskCoverageRatio) ||
             maximumMaskCoverageRatio is < 0 or > 1))
            throw new ArgumentOutOfRangeException(nameof(HsvOcrOptions), "HSV OCR 参数超出有效范围。");
    }
}

/// <summary>Recognized candidate text and its bounding rectangle in captured-frame pixels.</summary>
public readonly record struct HsvOcrResult(string Text, Rect Bounds);

/// <summary>HSVOCR: use caller-provided HSV bounds to locate glyphs before Paddle recognition.</summary>
public sealed class HsvOcr : IDisposable
{
    private readonly PaddleTextRecognizer? model;
    private readonly Func<Mat, string> recognizeLine;
    private int disposed;

    public HsvOcr(string modelDirectory)
    {
        var recognizer = new PaddleTextRecognizer(modelDirectory, loadDetector: false);
        model = recognizer;
        recognizeLine = recognizer.RecognizeLine;
    }

    internal HsvOcr(Func<Mat, string> recognizeLine)
    {
        this.recognizeLine = recognizeLine ?? throw new ArgumentNullException(nameof(recognizeLine));
    }

    /// <summary>
    /// Finds HSV-matching candidates within the supplied reference-space window region.
    /// HSV hue bounds may wrap around OpenCV's 0-179 hue scale.
    /// </summary>
    public IReadOnlyList<HsvOcrResult> Recognize(
        CapturedFrame frame, WindowRegion area, HsvOcrOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        area = area.Normalize();
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(
                frame, area, frame.Width, frame.Height, out var frameBounds))
            return [];

        using var image = CapturedFrameMat.Create(frame);
        using var frameArea = new Mat(image,
            new Rect(frameBounds.X, frameBounds.Y, frameBounds.Width, frameBounds.Height));
        using var bgr = new Mat();
        Cv2.CvtColor(frameArea, bgr, ColorConversionCodes.BGRA2BGR);
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = CreateMask(hsv, options);
        if (options.MaximumMaskCoverageRatio is { } maximumCoverage &&
            Cv2.CountNonZero(mask) / (double)mask.Total() >= maximumCoverage)
            return [];

        using var groupedMask = GroupNearbyPixels(mask, options.MergeGap);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var componentCount = Cv2.ConnectedComponentsWithStats(groupedMask, labels, stats, centers);
        var results = new List<HsvOcrResult>(componentCount - 1);
        for (var component = 1; component < componentCount; component++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var x = stats.At<int>(component, 0);
            var y = stats.At<int>(component, 1);
            var width = stats.At<int>(component, 2);
            var height = stats.At<int>(component, 3);
            if (stats.At<int>(component, 4) < options.MinimumComponentArea ||
                width < options.MinimumComponentWidth || height < options.MinimumComponentHeight)
                continue;

            var candidate = new Rect(x, y, width, height);
            var left = Math.Max(0, candidate.X - options.CandidatePadding);
            var top = Math.Max(0, candidate.Y - options.CandidatePadding);
            var right = Math.Min(bgr.Width, candidate.Right + options.CandidatePadding);
            var bottom = Math.Min(bgr.Height, candidate.Bottom + options.CandidatePadding);
            var crop = new Rect(left, top, right - left, bottom - top);
            if (crop.Width <= 0 || crop.Height <= 0)
                continue;

            using var candidateCrop = new Mat(
                options.UseMaskOnlyForRecognition ? mask : bgr, crop);
            using var recognitionInput = new Mat();
            if (options.UseMaskOnlyForRecognition)
                Cv2.CvtColor(candidateCrop, recognitionInput, ColorConversionCodes.GRAY2BGR);
            else
                candidateCrop.CopyTo(recognitionInput);

            var text = recognizeLine(recognitionInput).Trim();
            results.Add(new(text, new Rect(
                frameBounds.X + candidate.X,
                frameBounds.Y + candidate.Y,
                candidate.Width,
                candidate.Height)));
        }

        return results.OrderBy(result => result.Bounds.X).ThenBy(result => result.Bounds.Y).ToArray();
    }

    private static Mat CreateMask(Mat hsv, HsvOcrOptions options)
    {
        var mask = new Mat();
        var lower = new Scalar(options.HueMinimum, options.SaturationMinimum, options.ValueMinimum);
        var upper = new Scalar(options.HueMaximum, options.SaturationMaximum, options.ValueMaximum);
        if (options.HueMinimum <= options.HueMaximum)
        {
            Cv2.InRange(hsv, lower, upper, mask);
            return mask;
        }

        using var highHues = new Mat();
        using var lowHues = new Mat();
        Cv2.InRange(hsv,
            new Scalar(options.HueMinimum, options.SaturationMinimum, options.ValueMinimum),
            new Scalar(179, options.SaturationMaximum, options.ValueMaximum),
            highHues);
        Cv2.InRange(hsv,
            new Scalar(0, options.SaturationMinimum, options.ValueMinimum),
            new Scalar(options.HueMaximum, options.SaturationMaximum, options.ValueMaximum),
            lowHues);
        Cv2.BitwiseOr(highHues, lowHues, mask);
        return mask;
    }

    private static Mat GroupNearbyPixels(Mat mask, int mergeGap)
    {
        var grouped = new Mat();
        var diameter = mergeGap * 2 + 1;
        using var kernel = Cv2.GetStructuringElement(
            MorphShapes.Rect, new Size(diameter, diameter));
        Cv2.MorphologyEx(mask, grouped, MorphTypes.Close, kernel);
        return grouped;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            model?.Dispose();
    }
}
