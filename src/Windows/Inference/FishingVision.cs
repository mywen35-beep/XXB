using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Capture;
using XXB.Windows.Storage;

namespace XXB.Windows.Inference;

public sealed class FishingVision : IDisposable
{
    private const double RedLineSlopeToleranceRadians = Math.PI / 18;
    private const double RedLineSlopeBoundaryToleranceRadians = Math.PI / 60;
    private const int RedLinePointTolerance = 4;

    private readonly record struct RedLineDetectionProfile(
        int VoteThreshold, double ThetaResolution, double SlopeBoundaryToleranceRadians,
        int MinimumCoverageSamples);

    private static readonly RedLineDetectionProfile[] RedLineDetectionProfiles =
    [
        new(40, Math.PI / 180, 0, 28),
        new(24, Math.PI / 180, RedLineSlopeBoundaryToleranceRadians, 26),
        new(12, Math.PI / 360, RedLineSlopeBoundaryToleranceRadians, 24)
    ];

    private readonly ReelVisionOptions options;
    private string? newCatchDialogueCue;
    public static readonly WindowRegion ToolLabelRegion = new(1774, 885, 114, 60);
    public static readonly WindowRegion NewCatchRegion = new(422, 734, 1075, 335);
    private readonly Dictionary<FishingImageSlot, FishingImageSearch> searches = [];

    public FishingVision(string directory, ReelVisionOptions? settings = null,
        bool reelEnabled = true, string? dataDirectory = null, bool toolDetectionEnabled = false,
        bool monthCardDetectionEnabled = false, bool jumpDetectionEnabled = false)
    {
        options = settings ?? new();
        if (!reelEnabled && !toolDetectionEnabled && !monthCardDetectionEnabled && !jumpDetectionEnabled)
            return;
        try
        {
            var searchableSlots = new List<FishingImageSlot>(4);
            if (reelEnabled)
            {
                searchableSlots.Add(FishingImageSlot.Bite);
                searchableSlots.Add(FishingImageSlot.NewCatchDialogue);
            }
            if (reelEnabled || toolDetectionEnabled)
                searchableSlots.Add(FishingImageSlot.Tool);
            if (monthCardDetectionEnabled)
                searchableSlots.Add(FishingImageSlot.MonthCard);
            if (jumpDetectionEnabled)
                searchableSlots.Add(FishingImageSlot.Jump);

            if (searchableSlots.Count > 0)
            {
                var assets = new FishingImageAssets(directory, dataDirectory);
                foreach (var slot in searchableSlots)
                {
                    var config = options.ImageSearch(slot);
                    searches.Add(slot, new(assets.Read(slot, config.Asset), config, config.Asset is not null));
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static WindowRegion SearchRegion(FishingImageSlot slot, ReelVisionOptions options) => slot switch
    {
        FishingImageSlot.Bite => options.BiteRegion,
        FishingImageSlot.Tool => ToolLabelRegion,
        FishingImageSlot.NewCatchDialogue => options.NewCatchDialogueRegion,
        FishingImageSlot.MonthCard => options.MonthCardRegion,
        FishingImageSlot.Jump => WindowRegion.Full,
        _ => NewCatchRegion
    };

    internal static Mat ReferenceImage(CapturedFrame frame)
    {
        using var source = NativeImage(frame);
        return ReferenceImage(source);
    }

    internal static Mat NativeImage(CapturedFrame frame) =>
        CapturedFrameMat.Create(frame);

    private static Mat ReferenceImage(Mat source)
    {
        using var scaled = new Mat();
        Cv2.Resize(source, scaled, new Size(WindowRegion.ReferenceWidth, WindowRegion.ReferenceHeight));
        var bgr = new Mat();
        Cv2.CvtColor(scaled, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr;
    }

    public FishingFrame Observe(CapturedFrame frame, FishingStage stage, FishingPoint? fish, FishingPoint? bobber,
        bool listenForBite = false)
    {
        if (stage != FishingStage.Reel)
            newCatchDialogueCue = null;
        if (stage is not (FishingStage.Bite or FishingStage.Reel) && !listenForBite)
            return new(fish, bobber, false, false, false);
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return new(fish, bobber, false, false, false);

        var reeling = stage == FishingStage.Reel;
        var checkingBite = !reeling && (stage == FishingStage.Bite || listenForBite);
        using var native = NativeImage(frame);
        if (!reeling)
        {
            return new(fish, bobber, checkingBite && Match(FishingImageSlot.Bite, native, frame),
                false, false);
        }

        newCatchDialogueCue ??= Match(FishingImageSlot.NewCatchDialogue, native, frame) ? "对话框图标模板" : null;
        var newCatch = newCatchDialogueCue is not null;
        var tool = Match(FishingImageSlot.Tool, native, frame);
        var redLine = false;
        if (!newCatch)
        {
            using var client = new Mat(native,
                new Rect(clientArea.X, clientArea.Y, clientArea.Width, clientArea.Height));
            using var reference = ReferenceImage(client);
            using var red = new Mat(reference, Crop(options.TensionRegion));
            redLine = HasRedLine(red, options);
        }
        return new(fish, bobber, false, tool, redLine,
            NewCatch: newCatch, NewCatchCue: newCatchDialogueCue);
    }

    public bool DetectTool(CapturedFrame frame)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _))
            return false;
        using var native = NativeImage(frame);
        return Match(FishingImageSlot.Tool, native, frame);
    }

    /// <summary>白线寻路的「跳」提示：全屏灰度模板匹配，命中即按空格。</summary>
    public bool DetectJump(CapturedFrame frame)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _))
            return false;
        using var native = NativeImage(frame);
        return Match(FishingImageSlot.Jump, native, frame);
    }

    /// <summary>月卡图标检测：与咬钩共用灰度模板匹配与多尺度缩放。</summary>
    public bool DetectMonthCard(CapturedFrame frame)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _))
            return false;
        using var native = NativeImage(frame);
        return Match(FishingImageSlot.MonthCard, native, frame);
    }

    public static bool DetectStamina(CapturedFrame frame, StaminaVisionOptions settings)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _))
            return false;

        using var native = NativeImage(frame);
        var region = settings.Region.Normalize();
        var bounds = FishingImageSearch.SearchBounds(region, native.Width, native.Height, frame);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return false;
        using var source = new Mat(native, bounds);
        using var scaled = new Mat();
        using var stamina = new Mat();
        Cv2.Resize(source, scaled, new Size(region.Width, region.Height));
        Cv2.CvtColor(scaled, stamina, ColorConversionCodes.BGRA2BGR);
        return HasStaminaWarning(stamina);
    }

    private static Rect Crop(WindowRegion region)
    {
        region = region.Normalize();
        return new(region.X, region.Y, region.Width, region.Height);
    }

    private bool Match(FishingImageSlot slot, Mat image, CapturedFrame frame) =>
        searches.TryGetValue(slot, out var search) &&
        search.Find(image, SearchRegion(slot, options), frame) is not null;

    public void Dispose()
    {
        foreach (var search in searches.Values)
            search.Dispose();
        searches.Clear();
    }

    private static bool HasStaminaWarning(Mat stamina)
    {
        const int hueMin = 8, hueMax = 28, saturationMin = 110, valueMin = 130;
        const int holeMin = 15, holeMax = 60;

        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(stamina, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(hueMin, saturationMin, valueMin), new Scalar(hueMax, 255, 255), mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        var zeroes = 0;
        for (var component = 1; component < count; component++)
        {
            var x = stats.At<int>(component, 0);
            var y = stats.At<int>(component, 1);
            var width = stats.At<int>(component, 2);
            var height = stats.At<int>(component, 3);
            if (stats.At<int>(component, 4) is < 60 or > 800 || (double)width / height is < .35 or > .85)
                continue;
            using var blob = new Mat(height, width, MatType.CV_8UC1);
            for (var row = 0; row < height; row++)
            for (var col = 0; col < width; col++)
                blob.Set(row, col, labels.At<int>(y + row, x + col) == component ? (byte)255 : (byte)0);
            Cv2.FindContours(blob, out Point[][] contours, out HierarchyIndex[] hierarchy,
                RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
            var holes = contours.Where((_, index) => hierarchy[index].Parent >= 0).ToArray();
            if (holes.Length != 1)
                continue;
            var holePercent = Cv2.ContourArea(holes[0]) * 100 / (width * height);
            if (holePercent < holeMin || holePercent > holeMax)
                continue;
            var moments = Cv2.Moments(holes[0]);
            if (moments.M00 > 0 && Math.Abs(moments.M10 / moments.M00 / width - .5) <= .18 &&
                Math.Abs(moments.M01 / moments.M00 / height - .5) <= .18)
                zeroes++;
        }
        return zeroes == 1;
    }

    private static bool HasRedLine(Mat image, ReelVisionOptions options)
    {
        using var hsv = new Mat();
        using var high = new Mat();
        using var low = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        var highHueStart = Math.Clamp(options.RedLineHueHighStart,
            ReelVisionOptions.MinimumRedLineHue + 1, ReelVisionOptions.MaximumRedLineHue);
        var lowHueEnd = Math.Clamp(options.RedLineHueLowEnd,
            ReelVisionOptions.MinimumRedLineHue, highHueStart - 1);
        Cv2.InRange(hsv, new Scalar(highHueStart, 60, 100),
            new Scalar(ReelVisionOptions.MaximumRedLineHue, 255, 255), high);
        // 低段覆盖橙红鱼线（实测 H 4–12、S 115–160、V 255）。饱和度门槛 190 只能命中洋红段，
        // 放到 100 才能吃进橙红；亮度提到 195 是为了把橙色天空和水面（V 200–240）挡在外面。
        Cv2.InRange(hsv, new Scalar(ReelVisionOptions.MinimumRedLineHue, 100, 195),
            new Scalar(lowHueEnd, 255, 255), low);
        if (HasRedLineMask(high, options) || HasRedLineMask(low, options))
            return true;

        using var combined = new Mat();
        Cv2.BitwiseOr(high, low, combined);
        return HasRedLineMask(combined, options);
    }

    private static bool HasRedLineMask(Mat red, ReelVisionOptions options)
    {
        if (Cv2.CountNonZero(red) == 0)
            return false;
        using var dilated = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(red, dilated, kernel);
        using var lineCorridor = new Mat(red.Rows, red.Cols, MatType.CV_8UC1, new Scalar(0));
        using var candidatePixels = new Mat();
        using var nonzero = new Mat();

        foreach (var profile in RedLineDetectionProfiles)
        {
            var lines = Cv2.HoughLines(dilated, 1, profile.ThetaResolution, profile.VoteThreshold);
            var candidates = lines
                .Where(line => IsRedLineSlopeInRange(GetLineSlope(line), profile.SlopeBoundaryToleranceRadians))
                .Take(128)
                .ToArray();
            foreach (var line in candidates)
            {
                lineCorridor.SetTo(new Scalar(0));
                var theta = (double)line.Theta;
                var normalX = Math.Cos(theta);
                var normalY = Math.Sin(theta);
                var directionX = normalY;
                var directionY = -normalX;
                var reach = 2 * Math.Sqrt(red.Cols * (double)red.Cols + red.Rows * (double)red.Rows);
                var centerX = line.Rho * normalX;
                var centerY = line.Rho * normalY;
                var start = new Point(
                    (int)Math.Round(centerX - directionX * reach),
                    (int)Math.Round(centerY - directionY * reach));
                var end = new Point(
                    (int)Math.Round(centerX + directionX * reach),
                    (int)Math.Round(centerY + directionY * reach));
                Cv2.Line(lineCorridor, start, end, new Scalar(255), RedLinePointTolerance * 2 + 1);
                Cv2.BitwiseAnd(red, lineCorridor, candidatePixels);
                Cv2.FindNonZero(candidatePixels, nonzero);
                nonzero.GetArray(out Point[] matchedPixels);
                var segmentCount = Math.Clamp(options.LineSegments, 2, 30);
                var segmentPoints = PartitionPointsByImageSegment(matchedPixels, red.Rows, segmentCount);
                var points = segmentPoints.SelectMany(segment => segment).ToArray();
                if (HasCollinearRedPixelSupport(
                    red, points, GetLineSlope(line), options, profile.MinimumCoverageSamples))
                    return true;
            }
        }

        return false;
    }

    private static bool HasCollinearRedPixelSupport(
        Mat red, IReadOnlyList<Point> candidatePoints, double candidateSlope, ReelVisionOptions options,
        int minimumCoverageSamples)
    {
        var segmentCount = Math.Clamp(options.LineSegments, 2, 30);
        var allowedOutliers = Math.Max(0, options.LooseSegments);
        var minimumSupportedSegments = Math.Min(segmentCount, Math.Max(4, allowedOutliers + 1));
        if (candidatePoints.Count < minimumSupportedSegments * options.SegmentPixels)
            return false;

        var fittedSlope = EstimateSlope(candidatePoints);
        if (!double.IsFinite(fittedSlope) ||
            Math.Abs(Math.Atan(fittedSlope) - Math.Atan(candidateSlope)) > RedLineSlopeToleranceRadians)
            return false;

        var meanX = candidatePoints.Average(point => (double)point.X);
        var meanY = candidatePoints.Average(point => (double)point.Y);
        var intercept = meanY - fittedSlope * meanX;
        var normalLength = Math.Sqrt(1 + fittedSlope * fittedSlope);
        var inlierPoints = candidatePoints
            .Where(point => Math.Abs(point.Y - (fittedSlope * point.X + intercept)) / normalLength <= 4)
            .ToArray();
        if (inlierPoints.Length < minimumSupportedSegments * options.SegmentPixels ||
            inlierPoints.Length < candidatePoints.Count * 0.7)
            return false;

        fittedSlope = EstimateSlope(inlierPoints);
        if (!IsRedLineSlopeInRange(fittedSlope, RedLineSlopeBoundaryToleranceRadians))
            return false;

        meanX = inlierPoints.Average(point => (double)point.X);
        meanY = inlierPoints.Average(point => (double)point.Y);
        var scale = Math.Sqrt(1 + fittedSlope * fittedSlope);
        var directionX = 1 / scale;
        var directionY = fittedSlope / scale;
        var projections = inlierPoints
            .Select(point => (point.X - meanX) * directionX + (point.Y - meanY) * directionY)
            .Order()
            .ToArray();
        var first = projections[Math.Min(projections.Length - 1, projections.Length / 100)];
        var last = projections[Math.Max(0, projections.Length - 1 - projections.Length / 100)];
        var span = last - first;
        if (span < 150)
            return false;

        var segmentPoints = PartitionPointsByImageSegment(inlierPoints, red.Rows, segmentCount);
        var segmentSlopes = segmentPoints
            .Select(points => points.Count < options.SegmentPixels ? double.NaN : EstimateSlope(points))
            .ToArray();
        if (segmentSlopes.Count(double.IsFinite) < minimumSupportedSegments)
            return false;
        if (!AreRedLineSegmentSlopesConsistent(segmentSlopes, fittedSlope, options.LooseSegments))
            return false;

        int CrossSection(double projection, int radius)
        {
            var centerX = meanX + directionX * projection;
            var centerY = meanY + directionY * projection;
            var filled = 0;
            for (var offset = -radius; offset <= radius; offset++)
            {
                var x = (int)Math.Round(centerX - directionY * offset);
                var y = (int)Math.Round(centerY + directionX * offset);
                if (x >= 0 && x < red.Cols && y >= 0 && y < red.Rows && red.At<byte>(y, x) != 0)
                    filled++;
            }
            return filled;
        }

        var thickness = Enumerable.Range(1, 9)
            .Select(sample => CrossSection(first + span * sample / 10, 10))
            .Order()
            .ElementAt(4);
        if (thickness > options.RedLineThicknessThreshold)
            return false;

        var coverage = Enumerable.Range(1, 40)
            .Count(sample => CrossSection(first + span * sample / 41, 2) > 0);
        return coverage >= minimumCoverageSamples;
    }

    private static List<Point>[] PartitionPointsByImageSegment(
        IReadOnlyList<Point> points, int imageHeight, int segmentCount)
    {
        var segments = Enumerable.Range(0, segmentCount)
            .Select(_ => new List<Point>())
            .ToArray();
        var segmentHeight = imageHeight / (double)segmentCount;
        foreach (var point in points)
        {
            var segment = Math.Clamp((int)(point.Y / segmentHeight), 0, segmentCount - 1);
            segments[segment].Add(point);
        }
        return segments;
    }

    private static double GetLineSlope(LineSegmentPolar line)
    {
        var sine = Math.Sin(line.Theta);
        return Math.Abs(sine) < 1e-9 ? double.PositiveInfinity : -Math.Cos(line.Theta) / sine;
    }

    private static bool IsRedLineSlopeInRange(double slope, double toleranceRadians)
    {
        if (!double.IsFinite(slope))
            return false;
        var angle = Math.Atan(Math.Abs(slope));
        var minimumAngle = Math.Atan(ReelVisionOptions.MinimumRedLineSlope);
        var maximumAngle = Math.Atan(ReelVisionOptions.MaximumRedLineSlope);
        return angle >= minimumAngle - toleranceRadians &&
            angle <= maximumAngle + toleranceRadians;
    }

    internal static bool AreRedLineSegmentSlopesConsistent(
        IReadOnlyList<double> segmentSlopes, double candidateSlope, int looseSegments)
    {
        var referenceAngle = Math.Atan(candidateSlope);
        var supported = 0;
        var consistent = 0;
        foreach (var slope in segmentSlopes)
        {
            if (!double.IsFinite(slope))
                continue;

            supported++;
            if (Math.Abs(Math.Atan(slope) - referenceAngle) <= RedLineSlopeToleranceRadians)
                consistent++;
        }

        var allowedOutliers = Math.Max(0, looseSegments);
        var unsupported = segmentSlopes.Count - supported;
        return consistent > allowedOutliers &&
            consistent >= supported - allowedOutliers &&
            unsupported <= allowedOutliers;
    }

    private static double EstimateSlope(IReadOnlyList<Point> points)
    {
        var meanX = points.Average(point => (double)point.X);
        var meanY = points.Average(point => (double)point.Y);
        double varianceX = 0;
        double varianceY = 0;
        double covariance = 0;
        foreach (var point in points)
        {
            var x = point.X - meanX;
            var y = point.Y - meanY;
            varianceX += x * x;
            varianceY += y * y;
            covariance += x * y;
        }

        var angle = Math.Atan2(2 * covariance, varianceX - varianceY) / 2;
        return Math.Tan(angle);
    }
}
