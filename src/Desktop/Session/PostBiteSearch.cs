using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Desktop.Session;

internal enum PostBiteDestination { Original, Search, Align, Advance }

internal sealed class PostBiteSearch((nint Window, uint ProcessId) target, FishingOptions options)
{
    private static readonly TimeSpan FishLossGrace = TimeSpan.FromMilliseconds(300);
    private readonly TimeSpan dwell = TimeSpan.FromSeconds(options.RangeDwell);
    private TimeSpan? alignedSince;
    private MovementKeys alignedSide;
    private TimeSpan? lostSince;
    private TimeSpan? lastFishSeen;
    private bool trackingFish;
    private bool hasPreparedView;
    private WhiteLinePatrol? whiteLine;

    public bool ViewPrepared { get; private set; }
    public bool ShouldScanWhiteLine =>
        options.PatrolMethod == PatrolMethod.WhiteLine && hasPreparedView && !trackingFish;
    public bool WhiteLineAligned { get; private set; }
    public bool HoldingWhiteLine => whiteLine?.HasLineLock == true;
    public int? WhiteLineRadius => whiteLine?.Radius;

    public static bool IsEnabled(FishingOptions options) =>
        options.EarlyFishAfterBite && options.AutoPatrol && options.AutoFind && options.Cast && options.Reel;

    public bool IsFor(CapturedFrame frame) => target == (frame.Window, frame.ProcessId);

    public bool ShouldPrepareView(bool? fishFound, bool canMove) =>
        fishFound == false && canMove && !trackingFish && !hasPreparedView;

    public void MarkViewPrepared() => ViewPrepared = hasPreparedView = true;

    public void MarkAlignmentTurn() => ViewPrepared = false;

    public bool IsAligned(TimeSpan now) => alignedSince is { } since && now - since >= dwell;

    public int ObserveFish(bool? fishFound, FishingPoint? fish, TimeSpan now)
    {
        WhiteLineAligned = false;
        if (fishFound is null)
        {
            alignedSince = lostSince = null;
            return 0;
        }

        if (fishFound == true && fish is { } located)
        {
            trackingFish = true;
            whiteLine = null;
            lostSince = null;
            lastFishSeen = now;
            var (side, inRange, offset) = FishingCycle.GetCastAlignment(options, located.X);
            if (inRange)
            {
                if (side != alignedSide)
                    alignedSince = null;
                alignedSide = side;
                alignedSince ??= now;
                return 0;
            }

            alignedSince = null;
            return (int)offset;
        }

        alignedSince = null;
        if (trackingFish)
        {
            lostSince ??= now;
            if (now - lostSince.Value >= FishLossGrace)
                trackingFish = false;
        }
        return 0;
    }

    public int ObserveWhiteLine(bool? fishFound, WhiteLineSample? line, TimeSpan now, bool scanned = true)
    {
        WhiteLineAligned = false;
        if (!scanned || fishFound != false || !ShouldScanWhiteLine)
        {
            whiteLine?.InterruptLossObservation();
            return 0;
        }

        whiteLine ??= new(options.WhiteLine ?? new());
        var decision = whiteLine.Update(line, now, safeMode: false, turnAmount: options.LineTurn,
            requireResumeWindow: true, searchOnFirstMiss: true);
        WhiteLineAligned = decision.Keys != MovementKeys.None && CanEnterOnWhiteLine(line);
        if (WhiteLineAligned)
            ViewPrepared = true;
        return !decision.Turn ? 0 : decision.TurnLeft ? -decision.TurnAmount : decision.TurnAmount;
    }

    public bool CanEnterOnWhiteLine(WhiteLineSample? line) =>
        ShouldScanWhiteLine && whiteLine is not null && line is { } sample && whiteLine.IsInResumeWindow(sample);

    public WhiteLinePatrol? TakeWhiteLinePatrol()
    {
        if (whiteLine is not { HasLineLock: true } patrol)
            return null;

        whiteLine = null;
        // The patrol loop uses a different elapsed clock.
        patrol.InterruptLossObservation();
        return patrol;
    }

    public PostBiteDestination DestinationAtTab(TimeSpan now) =>
        lastFishSeen is not { } seen || now - seen >= FishLossGrace ? PostBiteDestination.Search :
        IsAligned(now) ? PostBiteDestination.Advance : PostBiteDestination.Align;
}
