using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Desktop.Session;

internal enum PostBiteDestination { Original, Wait, Search, Advance }

internal sealed class PostBiteSearch((nint Window, uint ProcessId) target, FishingOptions options,
    TimeSpan biteDetectedAt)
{
    private static readonly TimeSpan FishLossGrace = TimeSpan.FromSeconds(1);
    private readonly TimeSpan fishScanStartsAt = biteDetectedAt + TimeSpan.FromMilliseconds(750);
    private readonly TimeSpan dwell = TimeSpan.FromSeconds(options.RangeDwell);
    private readonly TimeSpan settleLimit = TimeSpan.FromSeconds(options.RangeDwell + 5);
    private TimeSpan? lastObservationAt;
    private TimeSpan? alignedSince;
    private TimeSpan? lostSince;
    private TimeSpan? settledAt;
    private bool trackingFish;
    private bool hasPreparedView;
    private WhiteLinePatrol? whiteLine;

    public bool ViewPrepared { get; private set; }
    public bool ReelSettled => settledAt.HasValue;
    public bool UsesWhiteLine => options.PatrolMethod == PatrolMethod.WhiteLine;
    public bool ShouldScanWhiteLine => UsesWhiteLine && hasPreparedView && !trackingFish;
    public bool WhiteLineAligned { get; private set; }
    public bool HoldingWhiteLine { get; private set; }
    public int? WhiteLineRadius => whiteLine?.Radius;

    public static bool IsEnabled(FishingOptions options) =>
        options.EarlyFishAfterBite && options.AutoPatrol && options.AutoFind && options.Cast && options.Reel;

    public bool IsFor(CapturedFrame frame) => target == (frame.Window, frame.ProcessId);

    public bool ShouldDeferFishScan(TimeSpan now) => now < fishScanStartsAt;

    public bool ShouldPrepareView(bool? fishFound, bool canMove) =>
        fishFound == false && canMove && !trackingFish && !hasPreparedView;

    public void MarkViewPrepared() => ViewPrepared = hasPreparedView = true;

    public void MarkAlignmentTurn() => ViewPrepared = false;

    public bool IsAligned(TimeSpan now) => alignedSince is { } since && now - since >= dwell;

    public bool HasExpired(TimeSpan now) => settledAt is { } settled && now - settled >= settleLimit;

    public int ObserveFish(bool? fishFound, FishingPoint? fish, TimeSpan now)
    {
        WhiteLineAligned = false;
        if (fishFound is null)
        {
            alignedSince = lostSince = null;
            return 0;
        }

        var moveSeconds = lastObservationAt is { } last
            ? Math.Clamp((now - last).TotalSeconds, .01, .2)
            : .033;
        lastObservationAt = now;
        if (fishFound == true && fish is { } located)
        {
            trackingFish = true;
            whiteLine = null;
            HoldingWhiteLine = false;
            lostSince = null;
            if (FishingCycle.IsInCastRange(options, located.X))
            {
                alignedSince ??= now;
                return 0;
            }

            alignedSince = null;
            var turnLimit = Math.Max(0, options.Find.TurnSpeed) * moveSeconds;
            return (int)Math.Clamp(FishingCycle.CastRangeOffset(options, located.X), -turnLimit, turnLimit);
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
            requireResumeWindow: true);
        WhiteLineAligned = decision.Keys != MovementKeys.None;
        if (WhiteLineAligned)
        {
            HoldingWhiteLine = ViewPrepared = true;
        }
        else if (decision.Turn || decision.Stop)
        {
            HoldingWhiteLine = false;
        }
        return !decision.Turn ? 0 : decision.TurnLeft ? -decision.TurnAmount : decision.TurnAmount;
    }

    public bool SettleReel(bool tabVisible, FishingTransitionReason? reason, TimeSpan now)
    {
        if (tabVisible && reason is FishingTransitionReason.ToolVisible or FishingTransitionReason.NewCatch)
            settledAt = now;
        return ReelSettled;
    }

    public PostBiteDestination Decide(bool? fishFound, bool tabVisible, bool canAdvance, TimeSpan now,
        bool fishScanDeferred = false)
    {
        if (!ReelSettled)
            return PostBiteDestination.Wait;
        if (HasExpired(now))
            return PostBiteDestination.Original;
        if (fishScanDeferred)
            return PostBiteDestination.Wait;
        if (tabVisible && !trackingFish && fishFound == false)
            return !UsesWhiteLine || WhiteLineAligned ? PostBiteDestination.Search : PostBiteDestination.Wait;
        if (tabVisible && fishFound == true && canAdvance && IsAligned(now))
            return PostBiteDestination.Advance;
        return trackingFish || fishFound.HasValue || ShouldScanWhiteLine
            ? PostBiteDestination.Wait : PostBiteDestination.Original;
    }
}
