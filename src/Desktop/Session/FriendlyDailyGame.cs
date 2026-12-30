using System.Diagnostics;
using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

namespace XXB.Desktop.Session;

internal sealed class FriendlyDailyGame : IFriendlyDailyGame, IDisposable
{
    private const ushort ScanF = 0x21;
    private const ushort ScanSpace = 0x39;
    private const ushort ScanEscape = 0x01;
    private const ushort ScanM = 0x32;
    private static readonly WindowRegion TextArea = WindowRegion.FromEdges(1320, 100, 1660, 700);
    private static readonly WindowRegion PromptArea = WindowRegion.FromEdges(1327, 640, 1515, 700);
    private static readonly WindowRegion TrafficQuizAnswerArea = WindowRegion.FromEdges(1330, 430, 1785, 760);
    internal static readonly WindowRegion KnowledgeQuizQuestionArea = WindowRegion.FromEdges(1460, 200, 1630, 250);
    private static readonly WindowRegion HeartArea = WindowRegion.FromEdges(1200, 400, 1287, 600);
    private static readonly WindowRegion MapNameArea = WindowRegion.FromEdges(1600, 510, 1800, 566);
    private static readonly WindowRegion MapUnavailableArea = WindowRegion.FromEdges(777, 248, 1137, 300);
    internal static readonly WindowRegion GiftListArea = WindowRegion.FromEdges(1800, 10, 1870, 80);
    internal static readonly WindowRegion GiftArea = WindowRegion.FromEdges(1325, 77, 1780, 970);
    internal static readonly WindowRegion ExpeditionScreenshotArea = WindowRegion.FromEdges(0, 0, 600, 1080);
    internal static readonly WindowRegion NavigationSpaceArea = WindowRegion.FromEdges(1800, 737, 1880, 777);
    internal static readonly WindowRegion DollExchangeCloseArea = WindowRegion.FromEdges(1770, 0, 1885, 108);
    internal static readonly WindowRegion DollCardMissingArea = WindowRegion.FromEdges(90, 200, 311, 306);
    internal static readonly WindowRegion StoneMissingArea = WindowRegion.FromEdges(90, 200, 200, 290);
    internal static readonly WindowRegion StoneResultArea = WindowRegion.FromEdges(800, 173, 1111, 315);
    internal static readonly WindowRegion StoneRevealTextArea = WindowRegion.FromEdges(760, 580, 1234, 720);
    private static readonly HsvOcrOptions WhiteText = new(0, 179, SaturationMaximum: 80, ValueMinimum: 190)
    {
        MinimumComponentWidth = 7,
        MinimumComponentHeight = 7,
        MergeGap = 4
    };
    private static readonly HsvOcrOptions PromptWhiteText = WhiteText with { MaximumMaskCoverageRatio = .45 };
    private static readonly HsvOcrOptions TrafficQuizBrownText = new(12, 28, SaturationMinimum: 75,
        ValueMinimum: 65, ValueMaximum: 165)
    {
        MinimumComponentWidth = 7,
        MinimumComponentHeight = 7,
        MergeGap = 4
    };
    private static readonly ReelVisionOptions ReelDefaults = new();

    private readonly Func<CapturedFrame?> latest;
    private readonly Func<bool> safeMode;
    private readonly object targetGate = new();
    private readonly FishingInput input = new();
    private readonly List<IDisposable> resources = [];
    private readonly HsvOcr dialogueOcr;
    private readonly HsvOcr promptOcr;
    private readonly FishingImageSearch heart;
    private readonly FishingImageSearch fullHeart;
    private readonly FishingImageSearch dialogue;
    private readonly WindowRegion dialogueRegion;
    private readonly FishingImageSearch giftListClose;
    private readonly FishingImageSearch? navigationSpace;
    private readonly FishingImageSearch? dollExchangeClose;
    private readonly FishingImageSearch? specialResourceMissing;
    private readonly FishingImageSearch? stoneResult;
    private readonly FishingImageSearch[]? expeditionScreenshots;
    private readonly Dictionary<string, FishingImageSearch> gifts = new(StringComparer.Ordinal);
    private (nint Window, uint Process)? target;

    public FriendlyDailyGame(Func<CapturedFrame?> latest, Func<bool> safeMode,
        IReadOnlyDictionary<string, byte[]> giftTemplates, bool navigate, CancellationToken ct,
        WindowRegion? dialogueRegion = null, bool enableDollExchange = false, bool enableStoneGuess = false,
        IReadOnlyList<byte[]>? expeditionTemplates = null)
    {
        this.latest = latest;
        this.safeMode = safeMode;
        this.dialogueRegion = dialogueRegion ?? ReelDefaults.NewCatchDialogueRegion;
        var assets = Path.Combine(AppContext.BaseDirectory, "assets");
        var friendlyAssets = Path.Combine(assets, "friendly-daily");
        var heartOptions = new ImageSearchOptions(Similarity: 75);
        try
        {
            heart = Own(new FishingImageSearch(File.ReadAllBytes(Path.Combine(assets, "friendly-daily", "心瓶.png")), heartOptions));
            fullHeart = Own(new FishingImageSearch(File.ReadAllBytes(Path.Combine(assets, "friendly-daily", "满心瓶.png")), heartOptions));
            dialogue = Own(new FishingImageSearch(File.ReadAllBytes(Path.Combine(assets, "templates", "new_catch_dialogue.png")),
                ReelDefaults.ImageSearch(FishingImageSlot.NewCatchDialogue)));
            giftListClose = Own(CreateGiftListCloseSearch(friendlyAssets));
            if (navigate)
                navigationSpace = Own(CreateNavigationSpaceSearch(friendlyAssets));
            if (enableDollExchange || enableStoneGuess || expeditionTemplates is not null)
                dollExchangeClose = Own(CreateSpecialSearch(friendlyAssets, FriendlyDailyImage.DollExchangeClose));
            if (enableDollExchange || enableStoneGuess)
                specialResourceMissing = Own(CreateSpecialSearch(friendlyAssets, FriendlyDailyImage.DollCardMissing));
            if (enableStoneGuess)
                stoneResult = Own(CreateSpecialSearch(friendlyAssets, FriendlyDailyImage.StoneResult));
            if (expeditionTemplates is not null)
                expeditionScreenshots = expeditionTemplates.Select((image, index) =>
                {
                    try { return Own(CreateScreenshotSearch(image)); }
                    catch (Exception error) when (error is InvalidDataException or OpenCVException)
                    {
                        var label = FriendlyDailyExpeditionScreenshots.GetLabel(index + 1);
                        throw new InvalidDataException($"萨飞里：{label}截图无法匹配，请重新截图。", error);
                    }
                }).ToArray();
            foreach (var (name, image) in giftTemplates)
            {
                try { gifts.Add(name, Own(CreateScreenshotSearch(image))); }
                catch (Exception error) when (error is InvalidDataException or OpenCVException)
                {
                    throw new InvalidDataException($"{name}：礼物截图无法匹配，请重新截图。", error);
                }
            }
            var model = Path.Combine(assets, "ocr");
            dialogueOcr = Own(new HsvOcr(model));
            promptOcr = Own(new HsvOcr(model));
        }
        catch
        {
            Dispose();
            throw;
        }

        T Own<T>(T resource) where T : IDisposable
        {
            resources.Add(resource);
            ct.ThrowIfCancellationRequested();
            return resource;
        }
    }

    internal static FishingImageSearch CreateScreenshotSearch(byte[] image) =>
        new(image, new ImageSearchOptions(Similarity: 90) { MinimumScalePercent = 95, MaximumScalePercent = 105 },
            useAlpha: false);

    internal static FishingImageSearch CreateGiftListCloseSearch(string directory) =>
        new(File.ReadAllBytes(Path.Combine(directory, "gift-list-close.png")),
            new ImageSearchOptions(Similarity: 90) { MinimumScalePercent = 70, MaximumScalePercent = 125 });

    internal static FishingImageSearch CreateNavigationSpaceSearch(string directory) =>
        new(File.ReadAllBytes(Path.Combine(directory, "navigation-space.png")),
            new ImageSearchOptions(Similarity: 90) { MinimumScalePercent = 50, MaximumScalePercent = 125 });

    internal static FishingImageSearch CreateSpecialSearch(string directory, FriendlyDailyImage image)
    {
        var file = image switch
        {
            FriendlyDailyImage.DollExchangeClose => "doll-exchange-close.png",
            FriendlyDailyImage.DollCardMissing or FriendlyDailyImage.StoneMissing => "doll-card-missing.png",
            FriendlyDailyImage.StoneResult => "stone-result.png",
            _ => throw new ArgumentOutOfRangeException(nameof(image))
        };
        return new(File.ReadAllBytes(Path.Combine(directory, file)),
            new ImageSearchOptions(Similarity: 90) { MinimumScalePercent = 50, MaximumScalePercent = 125 });
    }

    public CapturedFrame? LatestFrame =>
        LatestTargetFrame is { } frame && FishingInput.IsForeground(frame) ? frame : null;

    internal CapturedFrame? LatestTargetFrame
    {
        get
        {
            if (latest() is not { } frame || frame.Window == 0 || frame.ProcessId == 0 ||
                frame.CapturedContentTimestamp == 0 || !CaptureCoordinateMapper.TryGetClientArea(frame, out _))
                return null;
            lock (targetGate)
            {
                var identity = (frame.Window, frame.ProcessId);
                target ??= identity;
                if (target != identity)
                    throw new InvalidOperationException("游戏窗口已变化，已停止友邻日常。");
            }
            return frame;
        }
    }

    public IReadOnlyList<FriendlyDailyText> ReadText(CapturedFrame frame, bool prompt, CancellationToken ct)
    {
        var results = prompt
            ? promptOcr.Recognize(frame, PromptArea, PromptWhiteText, ct)
            : dialogueOcr.Recognize(frame, TextArea, WhiteText, ct);
        if (results.Count == 0)
            return [];
        using var image = prompt ? null : FishingVision.NativeImage(frame);
        return MapText(frame, results, cleanDialogue: !prompt, image, ct);
    }

    public IReadOnlyList<FriendlyDailyText> ReadTrafficQuizAnswers(CapturedFrame frame, CancellationToken ct) =>
        ReadTrafficQuizAnswers(frame, dialogueOcr, ct);

    internal static IReadOnlyList<FriendlyDailyText> ReadTrafficQuizAnswers(CapturedFrame frame, HsvOcr ocr,
        CancellationToken ct) =>
        MapText(frame, ocr.Recognize(frame, TrafficQuizAnswerArea, TrafficQuizBrownText, ct),
            cleanDialogue: true, image: null, ct);

    public bool HasKnowledgeQuizQuestion(CapturedFrame frame, CancellationToken ct) =>
        dialogueOcr.Recognize(frame, KnowledgeQuizQuestionArea, WhiteText, ct)
            .Any(result => MatchesKnowledgeQuizQuestion(result.Text));

    internal static bool MatchesKnowledgeQuizQuestion(string text) =>
        text.AsSpan().ContainsAny("猜它是谁".AsSpan());

    public FriendlyDailyPoint? FindStoneRevealText(CapturedFrame frame, CancellationToken ct)
    {
        var results = dialogueOcr.Recognize(frame, StoneRevealTextArea, WhiteText, ct)
            .Where(result => MatchesStoneRevealText(result.Text)).ToArray();
        var hits = MapText(frame, results, cleanDialogue: false, image: null, ct);
        return hits.Count == 0 ? null : hits.MinBy(hit => hit.Y).Center;
    }

    internal static bool MatchesStoneRevealText(string text) =>
        text.AsSpan().ContainsAny("热贝尔用独家手法敲开石料".AsSpan());

    private static IReadOnlyList<FriendlyDailyText> MapText(CapturedFrame frame, IReadOnlyList<HsvOcrResult> results,
        bool cleanDialogue, Mat? image, CancellationToken ct)
    {
        var found = new List<FriendlyDailyText>();
        foreach (var result in results)
        {
            ct.ThrowIfCancellationRequested();
            var rect = result.Bounds;
            var text = cleanDialogue ? CleanDialogueText(result.Text) : result.Text;
            if (string.IsNullOrWhiteSpace(text) ||
                (image is not null && !HasDarkBackground(image, rect)) ||
                !CaptureCoordinateMapper.TryMapFramePointToReference(frame,
                    rect.X + rect.Width / 2d, rect.Y + rect.Height / 2d, out var x, out var y))
                continue;
            found.Add(new(text, rect.Y, new(x, y)));
        }
        return found;
    }

    internal static bool IsPromptNameEcho(FriendlyDailyText text, string name) =>
        text.Text == name && PromptArea.Contains(text.Center.X, text.Center.Y);

    public string? ReadMapNeighborName(CapturedFrame frame, CancellationToken ct) =>
        dialogueOcr.Recognize(frame, MapNameArea, WhiteText, ct)
            .Where(result => result.Text.Length > 0)
            .OrderByDescending(result => result.Bounds.Width * result.Bounds.Height)
            .Select(result => result.Text)
            .FirstOrDefault();

    internal string? ReadMapUnavailableHint(CapturedFrame frame, CancellationToken ct) =>
        dialogueOcr.Recognize(frame, MapUnavailableArea, WhiteText, ct)
            .Select(result => result.Text)
            .FirstOrDefault(MatchesMapUnavailableHint);

    internal static bool MatchesMapUnavailableHint(string text) =>
        text.AsSpan().ContainsAny("该服务在当前区域不可用".AsSpan());

    internal static string CleanDialogueText(string text)
    {
        var cleaned = new string(text.Where(ch => !char.IsAsciiLetter(ch) && !char.IsDigit(ch) &&
            ch is not (>= '\uFF21' and <= '\uFF3A' or >= '\uFF41' and <= '\uFF5A')).ToArray());
        return cleaned.Any(ch => ch is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF') ? cleaned.Trim() : string.Empty;
    }

    internal static bool HasDarkBackground(Mat image, Rect text)
    {
        const int padding = 4;
        var valid = 0;
        var dark = 0;
        var bottom = Math.Min(image.Height, text.Bottom + padding);
        var right = Math.Min(image.Width, text.Right + padding);
        for (var y = Math.Max(0, text.Top - padding); y < bottom; y++)
        for (var x = Math.Max(0, text.Left - padding); x < right; x++)
        {
            if (x >= text.Left && x < text.Right && y >= text.Top && y < text.Bottom)
                continue;
            var pixel = image.At<Vec4b>(y, x);
            var value = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
            var minimum = Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
            if (value >= 190 && (value - minimum) * 255 <= value * 80)
                continue;
            valid++;
            if (value <= 90)
                dark++;
        }
        return valid > 0 && dark * 5 >= valid * 3;
    }

    public FriendlyDailyPoint? Find(CapturedFrame frame, FriendlyDailyImage image, string neighbor,
        CancellationToken ct)
    {
        using var native = FishingVision.NativeImage(frame);
        var hit = image switch
        {
            FriendlyDailyImage.Heart => heart.Find(native, HeartArea, frame, ct) ??
                                       fullHeart.Find(native, HeartArea, frame, ct),
            FriendlyDailyImage.Dialogue => dialogue.Find(native, dialogueRegion, frame, ct),
            FriendlyDailyImage.GiftListClose => giftListClose.Find(native, GiftListArea, frame, ct),
            FriendlyDailyImage.NavigationSpace => navigationSpace?.Find(native, NavigationSpaceArea, frame, ct),
            FriendlyDailyImage.DollExchangeClose => dollExchangeClose?.Find(native, DollExchangeCloseArea, frame, ct),
            FriendlyDailyImage.DollCardMissing => specialResourceMissing?.Find(native, DollCardMissingArea, frame, ct),
            FriendlyDailyImage.StoneMissing => specialResourceMissing?.Find(native, StoneMissingArea, frame, ct),
            FriendlyDailyImage.StoneResult => stoneResult?.Find(native, StoneResultArea, frame, ct),
            FriendlyDailyImage.Gift => gifts[neighbor].Find(native, GiftArea, frame, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(image))
        };
        return MapHit(frame, hit);
    }

    public FriendlyDailyPoint? FindExpeditionScreenshot(CapturedFrame frame, int slot, CancellationToken ct)
    {
        if (expeditionScreenshots is null)
            return null;
        using var native = FishingVision.NativeImage(frame);
        return MapHit(frame, expeditionScreenshots[slot - 1].Find(native, ExpeditionScreenshotArea, frame, ct));
    }

    private static FriendlyDailyPoint? MapHit(CapturedFrame frame, ImageSearchHit? hit) =>
        hit is { } match && CaptureCoordinateMapper.TryMapFramePointToReference(frame,
            match.X + match.Width / 2d, match.Y + match.Height / 2d, out var x, out var y)
            ? new(x, y) : null;

    internal bool TryMoveCamera(CapturedFrame frame, int x, int y, CancellationToken ct)
        => CurrentWaypointInputFrame(frame, ct) is { } live && FishingInput.TryMove(live, x, y, safeMode());

    internal bool TrySetWaypointKey(FriendlyDailyWaypointKey key, CapturedFrame? frame)
    {
        var scan = key switch
        {
            FriendlyDailyWaypointKey.Shift => (ushort)0x2A,
            FriendlyDailyWaypointKey.Forward => (ushort)0x11,
            FriendlyDailyWaypointKey.Left => (ushort)0x1E,
            FriendlyDailyWaypointKey.Right => (ushort)0x20,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        if (frame is null)
            return FishingInput.SendKey(scan, up: true);
        return CurrentWaypointInputFrame(frame, CancellationToken.None) is { } live &&
               FishingInput.IsForeground(live) && !safeMode() && FishingInput.SendKey(scan, up: false);
    }

    private CapturedFrame? CurrentWaypointInputFrame(CapturedFrame frame, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || safeMode() || latest() is not { } live ||
            live.Window != frame.Window || live.ProcessId != frame.ProcessId || live.CapturedContentTimestamp == 0 ||
            Stopwatch.GetElapsedTime(live.CapturedContentTimestamp) >= FriendlyDailyWaypointAlignment.FrameLifetime ||
            !CaptureCoordinateMapper.TryGetClientArea(frame, out var original) ||
            !CaptureCoordinateMapper.TryGetClientArea(live, out var current) || original != current)
            return null;
        return ct.IsCancellationRequested ? null : live;
    }

    public async Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LatestFrame is not { } current || current.Window != frame.Window ||
            current.ProcessId != frame.ProcessId ||
            !CaptureCoordinateMapper.TryGetClientArea(current, out var currentArea) ||
            !CaptureCoordinateMapper.TryGetClientArea(frame, out var area) || currentArea != area ||
            Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) > TimeSpan.FromSeconds(1) || safeMode())
            return false;

        ct.ThrowIfCancellationRequested();
        bool success;
        switch (action)
        {
            case FriendlyDailyAction.Click:
                success = input.ClickReferencePoint(frame, point.X, point.Y, safeMode());
                break;
            case FriendlyDailyAction.ClickAtCursor:
                return FishingInput.ClickAtCursor(frame, safeMode());
            case FriendlyDailyAction.Scroll:
                success = input.ScrollWheelDownReferencePoint(frame, point.X, point.Y, 3, safeMode());
                break;
            case FriendlyDailyAction.DragLeft:
            case FriendlyDailyAction.DragRight:
                var left = action == FriendlyDailyAction.DragLeft;
                return await FishingInput.DragReferencePointsAsync(frame, left ? 1770 : 150, left ? 150 : 1770, 938,
                    () => !safeMode() && LatestFrame is { } live &&
                        CaptureCoordinateMapper.TryGetClientArea(live, out var liveArea) && liveArea == area, ct);
            case FriendlyDailyAction.Interact:
            case FriendlyDailyAction.Space:
            case FriendlyDailyAction.Escape:
            case FriendlyDailyAction.Map:
                return await SendKeyTapsAsync(action,
                    () => !safeMode() && LatestFrame is { } live &&
                        live.Window == frame.Window && live.ProcessId == frame.ProcessId &&
                        CaptureCoordinateMapper.TryGetClientArea(live, out var liveArea) && liveArea == area,
                    FishingInput.SendKey, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
        if (!success && FishingInput.IsForeground(frame) && !safeMode())
            throw new InvalidOperationException("无法发送友邻鼠标操作。");
        return success;
    }

    internal static async Task<bool> SendKeyTapsAsync(FriendlyDailyAction action, Func<bool> canSend,
        Func<ushort, bool, bool> sendKey, CancellationToken ct)
    {
        var scan = action switch
        {
            FriendlyDailyAction.Interact => ScanF,
            FriendlyDailyAction.Space => ScanSpace,
            FriendlyDailyAction.Escape => ScanEscape,
            FriendlyDailyAction.Map => ScanM,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (!await TapAsync())
            return false;
        if (action == FriendlyDailyAction.Interact)
        {
            await Task.Delay(100, ct);
            // If the second tap is blocked, the first already counted as an interaction.
            await TapAsync();
        }
        return true;

        async Task<bool> TapAsync()
        {
            ct.ThrowIfCancellationRequested();
            if (!canSend())
                return false;
            ct.ThrowIfCancellationRequested();
            if (!sendKey(scan, false))
                throw new InvalidOperationException("无法发送友邻按键。");
            try { await Task.Delay(35, ct); }
            finally
            {
                if (!sendKey(scan, true))
                    sendKey(scan, true);
            }
            return true;
        }
    }

    public void Dispose()
    {
        foreach (var resource in resources)
            resource.Dispose();
        resources.Clear();
    }
}
