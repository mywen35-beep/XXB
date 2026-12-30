using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal sealed class FriendlyDailyReviewGame : IFriendlyDailyReviewGame, IDisposable
{
    private static readonly WindowRegion EscapeArea = WindowRegion.FromEdges(0, 0, 120, 60);
    private static readonly WindowRegion RightEscapeArea =
        WindowRegion.FromEdges(WindowRegion.ReferenceWidth - 120, 0, WindowRegion.ReferenceWidth, 60);
    private static readonly WindowRegion PortraitArea = WindowRegion.FromEdges(44, 875, 1877, 1000);
    internal static readonly WindowRegion HouseMarkerArea = WindowRegion.FromEdges(500, 300, 1300, 800);
    internal static readonly WindowRegion ChatCheckArea = WindowRegion.FromEdges(1634, 648, 1678, 693);
    internal static readonly WindowRegion GiftCheckArea = WindowRegion.FromEdges(1643, 705, 1678, 733);
    private static readonly ImageSearchOptions MapImageOptions = new(Similarity: 85)
    {
        MinimumScalePercent = 70,
        MaximumScalePercent = 115
    };

    private readonly FriendlyDailyGame game;
    private readonly FishingImageSearch escape;
    private readonly FishingImageSearch? houseMarker;
    private readonly Dictionary<string, FishingImageSearch> portraits = new(StringComparer.Ordinal);
    private readonly Mat? checkMask;
    private readonly List<IDisposable> resources = [];

    public FriendlyDailyReviewGame(FriendlyDailyGame game, IReadOnlyList<string> names, bool navigate, bool reviewEnabled,
        CancellationToken ct)
    {
        this.game = game;
        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
            ct.ThrowIfCancellationRequested();
            escape = CreateEscapeSearch(assets);
            resources.Add(escape);
            if (navigate)
            {
                houseMarker = CreateHouseMarkerSearch(assets);
                resources.Add(houseMarker);
            }
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                var portrait = CreatePortraitSearch(assets, name);
                resources.Add(portrait);
                portraits.Add(name, portrait);
            }

            if (reviewEnabled)
            {
                using var check = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(assets, "map-check.png")), ImreadModes.Color);
                if (check.Empty())
                    throw new InvalidDataException("友邻核查：无法读取黄勾模板。");
                checkMask = new Mat();
                resources.Add(checkMask);
                ExtractYellow(check, checkMask);
                if (Cv2.CountNonZero(checkMask) == 0)
                    throw new InvalidDataException("友邻核查：黄勾模板中未找到黄色笔画。");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public CapturedFrame? LatestFrame => game.LatestFrame;

    internal static FishingImageSearch CreateEscapeSearch(string assets) =>
        new(File.ReadAllBytes(Path.Combine(assets, "map-esc.png")), MapImageOptions);

    internal static FishingImageSearch CreatePortraitSearch(string assets, string name) =>
        new(File.ReadAllBytes(name == FriendlyDailyNeighbor.KnowledgeQuizNeighbor
            ? Path.Combine(assets, "moersi-portrait.png")
            : HouseFamilyAutomationCatalog.FamilyAssetPath(name)), MapImageOptions);

    internal static FishingImageSearch CreateHouseMarkerSearch(string assets) =>
        new(File.ReadAllBytes(Path.Combine(assets, "map-house.png")), new ImageSearchOptions(Similarity: 90)
        {
            MinimumScalePercent = 50,
            MaximumScalePercent = 125
        });

    public bool HasHouseMarker(CapturedFrame frame, CancellationToken ct) =>
        houseMarker is not null && HasHouseMarker(frame, houseMarker, ct);

    internal static bool HasHouseMarker(CapturedFrame frame, FishingImageSearch search, CancellationToken ct)
    {
        using var native = FishingVision.NativeImage(frame);
        return search.Find(native, HouseMarkerArea, frame, ct).HasValue;
    }

    public bool HasEscapeHint(CapturedFrame frame, CancellationToken ct) =>
        HasEscapeHint(frame, escape, EscapeArea, ct);

    public bool HasRightEscapeHint(CapturedFrame frame, CancellationToken ct) =>
        HasEscapeHint(frame, escape, RightEscapeArea, ct);

    internal FriendlyDailyPreludeRoute ReadPreludeRoute(CapturedFrame frame, CancellationToken ct) =>
        ReadPreludeRoute(frame, escape, ct);

    internal static FriendlyDailyPreludeRoute ReadPreludeRoute(CapturedFrame frame, FishingImageSearch escape,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FriendlyDailyWaypointVision.Find(frame) is not null)
            return FriendlyDailyPreludeRoute.ResumeWaypoint;
        return HasEscapeHint(frame, escape, RightEscapeArea, ct)
            ? FriendlyDailyPreludeRoute.ResetWaypoint : FriendlyDailyPreludeRoute.Interact;
    }

    private static bool HasEscapeHint(CapturedFrame frame, FishingImageSearch escape,
        WindowRegion area, CancellationToken ct)
    {
        using var native = FishingVision.NativeImage(frame);
        return escape.Find(native, area, frame, ct).HasValue;
    }

    public FriendlyDailyPortraitHit? FindPortrait(CapturedFrame frame, string name, CancellationToken ct)
    {
        using var native = FishingVision.NativeImage(frame);
        return portraits[name].Find(native, PortraitArea, frame, ct) is { } hit &&
            CaptureCoordinateMapper.TryMapFramePointToReference(frame,
                hit.X + hit.Width / 2d, hit.Y + hit.Height / 2d, out var x, out var y)
                ? new(new(x, y), hit.Score) : null;
    }

    public string? ReadSelectedName(CapturedFrame frame, CancellationToken ct) => game.ReadMapNeighborName(frame, ct);

    public string? ReadMapUnavailableHint(CapturedFrame frame, CancellationToken ct) =>
        game.ReadMapUnavailableHint(frame, ct);

    public FriendlyDailyChecks ReadChecks(CapturedFrame frame, CancellationToken ct)
    {
        if (checkMask is null)
            throw new InvalidOperationException("友邻核查未启用。");
        using var native = FishingVision.NativeImage(frame);
        return MatchChecks(native, frame, checkMask, ct);
    }

    internal static FriendlyDailyChecks MatchChecks(Mat native, CapturedFrame frame, Mat mask, CancellationToken ct)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var area))
            throw new InvalidOperationException("友邻核查：无法确定游戏画面的坐标。");
        using var resized = new Mat();
        return new(Match(ChatCheckArea), Match(GiftCheckArea));

        bool Match(WindowRegion region)
        {
            ct.ThrowIfCancellationRequested();
            var bounds = FishingImageSearch.SearchBounds(region, native.Width, native.Height, frame);
            if (bounds.Width <= 0 || bounds.Height <= 0)
                throw new InvalidOperationException("友邻核查：任务状态区域不在游戏画面内。");
            using var crop = new Mat(native, bounds);
            using var yellow = new Mat();
            ExtractYellow(crop, yellow);
            var width = Math.Max(1, (int)Math.Round(mask.Width * area.Width / (double)WindowRegion.ReferenceWidth));
            var height = Math.Max(1, (int)Math.Round(mask.Height * area.Height / (double)WindowRegion.ReferenceHeight));
            Cv2.Resize(mask, resized, new Size(width, height), 0, 0, InterpolationFlags.Nearest);
            return HasCheckShape(yellow, resized);
        }
    }

    internal static void ExtractYellow(Mat image, Mat mask)
    {
        using var bgr = new Mat();
        using var hsv = new Mat();
        if (image.Channels() == 4)
            Cv2.CvtColor(image, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.CvtColor(image.Channels() == 4 ? bgr : image, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(19, 75, 175), new Scalar(40, 255, 255), mask);
    }

    private static bool HasCheckShape(Mat region, Mat mask)
    {
        if (region.Width < mask.Width || region.Height < mask.Height || Cv2.CountNonZero(region) == 0)
            return false;
        var pixels = Cv2.CountNonZero(mask);
        if (pixels == 0)
            return false;
        using var scores = new Mat();
        Cv2.MatchTemplate(region, mask, scores, TemplateMatchModes.SqDiff);
        Cv2.MinMaxLoc(scores, out double difference, out _);
        // The binary masks count missing and excess yellow pixels against the check's foreground area.
        return difference <= .25 * pixels * 255 * 255;
    }

    public Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct) => game.ActAsync(frame, action, point, ct);

    public void Dispose()
    {
        foreach (var resource in resources)
            resource.Dispose();
        resources.Clear();
    }
}
