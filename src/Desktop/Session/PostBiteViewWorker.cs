using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed class PostBiteViewWorker : IDisposable
{
    private enum TurnKind { None, Fish, WhiteLine }

    private sealed class Round(CapturedFrame bite, PostBiteFishScan scan, FishingOptions options)
    {
        public PostBiteFishScan Scan { get; } = scan;
        public PostBiteSearch Search { get; } = new((bite.Window, bite.ProcessId), options);
        public long LastSequence = bite.Sequence;
        public long LastLineSequence = bite.Sequence;
        public TimeSpan? LastTurnAt;
        public TurnKind Turning;
        public int TurnDirection;
        public PostBiteLineFrame? RestartedLine;
        public string Phase = "等待咬钩后找鱼";
    }

    private static readonly TimeSpan MaximumFrameAge = TimeSpan.FromSeconds(1);
    private readonly object gate = new();
    private readonly FishingOptions options;
    private readonly FishingFishWorker fish;
    private readonly MouseMotionController motion;
    private readonly InputActionGate inputGate;
    private readonly Func<CapturedFrame?> liveFrame;
    private readonly Func<CapturedFrame, bool> canAct;
    private readonly Func<bool> canTurn;
    private readonly Func<CapturedFrame, int, int, bool> move;
    private readonly Action viewPrepared;
    private readonly Action<WhiteLineSample?>? whiteLineRestarted;
    private readonly CancellationToken cancellationToken;
    private readonly TimeSpan brakeAfter;
    private static readonly TimeSpan MaximumTurnLifetime = TimeSpan.FromMilliseconds(850);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Thread worker;
    private Round? round;
    private Exception? failure;
    private bool disposed;

    public PostBiteViewWorker(FishingOptions options, FishingFishWorker fish, MouseMotionController motion,
        InputActionGate inputGate, Func<CapturedFrame?> liveFrame, Func<CapturedFrame, bool> canAct,
        Func<bool> canTurn, Func<CapturedFrame, int, int, bool> move, int mouseStepMilliseconds,
        CancellationToken cancellationToken, Action viewPrepared, Action<WhiteLineSample?>? whiteLineRestarted = null)
    {
        this.options = options;
        this.fish = fish;
        this.motion = motion;
        this.inputGate = inputGate;
        this.liveFrame = liveFrame;
        this.canAct = canAct;
        this.canTurn = canTurn;
        this.move = move;
        this.viewPrepared = viewPrepared;
        this.whiteLineRestarted = whiteLineRestarted;
        this.cancellationToken = cancellationToken;
        brakeAfter = TimeSpan.FromMilliseconds(Math.Max(400, 2 * Math.Clamp(mouseStepMilliseconds, 2, 200)));
        worker = new Thread(Run) { IsBackground = true, Name = "XXB post-bite view" };
        worker.Start();
    }

    public bool Active { get { lock (gate) return round is not null; } }
    public string Phase { get { lock (gate) return round?.Phase ?? "等待咬钩后找鱼"; } }
    public Exception? Failure => Volatile.Read(ref failure);

    public void Begin(CapturedFrame bite, long detectedAt, FishingDetectionRequest request,
        Func<TimeSpan>? reelElapsed = null)
    {
        lock (gate)
        {
            CancelRound();
            if (disposed || cancellationToken.IsCancellationRequested)
                return;
            round = new(bite, new(bite, detectedAt, request, reelElapsed), options);
            fish.BeginPostBite(round.Scan);
            Monitor.Pulse(gate);
        }
    }

    public (PostBiteDestination Destination, bool ViewPrepared, WhiteLinePatrol? Patrol) FinishReel(
        FishingDetectionSnapshot snapshot, FishingTransitionReason? reason)
    {
        lock (gate)
        {
            if (round is not { } active)
                return default;

            StopTurn(active);
            if (!snapshot.Observation.Tool ||
                reason is not (FishingTransitionReason.ToolVisible or FishingTransitionReason.NewCatch) ||
                !active.Search.IsFor(snapshot.Frame) || !IsFresh(snapshot) || ActiveFrame(active) is null ||
                snapshot.Observation.LowStamina || !canTurn())
            {
                CancelRound();
                return default;
            }

            var search = active.Search;
            var now = clock.Elapsed;
            var sameScan = ReferenceEquals(active.Scan, snapshot.PostBiteScan);
            if (sameScan && ReferenceEquals(active.Scan.Tab, snapshot))
                now -= Stopwatch.GetElapsedTime(snapshot.CapturedAt);
            if (sameScan && active.Scan.Latest is { } evidence && evidence.FrameSequence > active.LastSequence &&
                evidence.FrameSequence < snapshot.FrameSequence && evidence.PostBiteFishFound.HasValue &&
                IsFresh(evidence) && !snapshot.Observation.NewCatch)
                search.ObserveFish(evidence.PostBiteFishFound, evidence.Detections.Fish, now);
            // A template-only Tab frame does not invalidate a previously aligned fish.
            if (active.LastSequence <= snapshot.FrameSequence && sameScan && snapshot.PostBiteFishFound.HasValue)
                search.ObserveFish(snapshot.PostBiteFishFound, snapshot.Detections.Fish, now);
            var destination = active.LastSequence <= snapshot.FrameSequence
                ? search.DestinationAtTab(now)
                : sameScan && snapshot.PostBiteFishFound == true ? PostBiteDestination.Align : PostBiteDestination.Search;
            if (destination == PostBiteDestination.Search && sameScan && snapshot.PostBiteWhiteLineScanned &&
                !snapshot.Observation.NewCatch && active.LastLineSequence < snapshot.FrameSequence)
                search.ObserveWhiteLine(false, snapshot.Direction, now);
            var patrol = destination == PostBiteDestination.Search ? search.TakeWhiteLinePatrol() : null;
            var handoff = (destination, search.ViewPrepared, patrol);
            CancelRound();
            return handoff;
        }
    }

    public bool Owns(FishingDetectionSnapshot snapshot)
    {
        lock (gate) return round is { } active && ReferenceEquals(active.Scan, snapshot.PostBiteScan);
    }

    public bool ClickWithoutTurning(Func<bool> click)
    {
        lock (gate)
        {
            var active = round;
            if (active is not null)
                StopTurn(active);
            var clicked = click();
            if (active is not null)
            {
                active.LastSequence = Math.Max(active.LastSequence, liveFrame()?.Sequence ?? 0);
                active.LastLineSequence = Math.Max(active.LastLineSequence, active.LastSequence);
            }
            return clicked;
        }
    }

    public void Cancel()
    {
        lock (gate) CancelRound();
    }

    private void CancelRound()
    {
        if (round is not { } active)
            return;
        round = null;
        StopTurn(active);
        fish.EndPostBite();
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                var prepared = false;
                PostBiteLineFrame? restartedLine = null;
                lock (gate)
                {
                    if (disposed || cancellationToken.IsCancellationRequested)
                        return;
                    if (round is not { } active)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    if (ActiveFrame(active) is null)
                    {
                        CancelRound();
                        continue;
                    }
                    if (active.Scan.Tab is not null)
                    {
                        StopTurn(active);
                        active.Phase = "等待收线交接";
                        Monitor.Wait(gate, 8);
                        continue;
                    }
                    if (!canTurn())
                    {
                        StopTurn(active);
                        active.Search.ObserveFish(null, null, clock.Elapsed);
                        active.LastSequence = Math.Max(active.LastSequence, active.Scan.Latest?.FrameSequence ?? 0);
                        active.LastLineSequence = Math.Max(active.LastLineSequence, active.Scan.LatestLine?.Frame.Sequence ?? 0);
                    }
                    else
                    {
                        if (active.Scan.Latest is { } snapshot && snapshot.FrameSequence > active.LastSequence)
                        {
                            active.LastSequence = snapshot.FrameSequence;
                            if (IsFresh(snapshot))
                                prepared = Observe(active, snapshot);
                        }
                        ObserveLatestLine(active);
                        restartedLine = active.RestartedLine;
                        active.RestartedLine = null;
                    }
                    Monitor.Wait(gate, 8);
                }
                if (prepared)
                    viewPrepared();
                if (restartedLine is not null)
                    whiteLineRestarted?.Invoke(restartedLine.Line);
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref failure, error);
        }
        finally
        {
            Cancel();
        }
    }

    private bool Observe(Round active, FishingDetectionSnapshot snapshot)
    {
        var search = active.Search;
        var now = clock.Elapsed;
        var found = snapshot.PostBiteFishFound;
        var observed = snapshot.Observation;
        var allowTurn = !observed.NewCatch && !IsBlocked(active, snapshot.Frame.Sequence);
        var turn = search.ObserveFish(allowTurn ? found : null, snapshot.Detections.Fish, now);
        if (!allowTurn)
            StopTurn(active);

        var prepared = false;
        if (allowTurn && found == true)
        {
            var correction = (int)Math.Clamp(turn * options.MouseScaleX, -1000, 1000);
            var speed = Math.CopySign(Math.Min(Math.Abs(options.MouseScaleX) * Math.Max(0, options.Find.TurnSpeed),
                Math.Abs(correction) / .12), correction);
            if (correction != 0 && speed != 0)
            {
                if (DriveTurn(active, TurnKind.Fish, speed, snapshot.Frame, Math.Abs(correction)))
                    search.MarkAlignmentTurn();
            }
            else
                StopTurn(active);
        }
        else if (allowTurn && found == false && active.Turning == TurnKind.Fish)
            StopTurn(active);

        if (search.ShouldPrepareView(found, allowTurn &&
                     (options.PatrolMethod == PatrolMethod.WhiteLine || snapshot.Stage == FishingStage.Reel && !observed.Tool)) &&
                 TryMove(active, 0, PatrolViewDown(options)))
        {
            search.MarkViewPrepared();
            active.LastLineSequence = Math.Max(active.LastLineSequence, liveFrame()?.Sequence ?? 0);
            prepared = true;
        }
        UpdateLineRadius(active);
        if (allowTurn && found == false)
        {
            if (active.Scan.LatestLine is { } line && line.Frame.Sequence >= snapshot.FrameSequence)
                ObserveLine(active, line);
            else if (!prepared && snapshot.PostBiteWhiteLineScanned)
                ObserveLine(active, new(snapshot.Frame, snapshot.Direction, Blocked: false));
        }
        active.Phase = snapshot.PostBiteFishScanDeferred ? "等待咬钩后找鱼" :
            search.IsAligned(now) || search.HoldingWhiteLine ? "等待 Tab 恢复" :
            search.ShouldScanWhiteLine ? "咬钩后寻找白线" : "咬钩后调整视角";
        return prepared;
    }

    private void ObserveLatestLine(Round active)
    {
        if (active.Scan.LatestLine is { } line)
            ObserveLine(active, line);
    }

    private void ObserveLine(Round active, PostBiteLineFrame line)
    {
        if (line.Frame.Sequence <= active.LastLineSequence ||
            Stopwatch.GetElapsedTime(line.Frame.CapturedAtTimestamp) >= MaximumFrameAge)
            return;
        active.LastLineSequence = line.Frame.Sequence;
        if (line.Blocked)
        {
            StopTurn(active);
            active.Search.ObserveFish(null, null, clock.Elapsed);
            active.Search.ObserveWhiteLine(null, null, clock.Elapsed, scanned: false);
            return;
        }
        if (!active.Search.ShouldScanWhiteLine || active.Scan.FishHitPending)
            return;

        var now = clock.Elapsed;
        var wasHolding = active.Search.HoldingWhiteLine;
        var turn = active.Search.ObserveWhiteLine(false, line.Line, now);
        UpdateLineRadius(active);
        active.Phase = active.Search.HoldingWhiteLine ? "等待 Tab 恢复" : "咬钩后寻找白线";
        if (turn == 0)
            StopTurn(active);
        else
        {
            var interval = active.LastTurnAt is { } last && now - last < MaximumTurnLifetime ? now - last : (TimeSpan?)null;
            if (DriveTurn(active, TurnKind.WhiteLine,
                    WorkingSession.PatrolTurnSpeed(turn, options.MouseScaleX, interval), line.Frame) && wasHolding)
                active.RestartedLine = line;
        }
    }

    private void UpdateLineRadius(Round active) =>
        active.Scan.WhiteLineRadius = active.Search.ShouldScanWhiteLine
            ? active.Search.WhiteLineRadius ?? (options.WhiteLine ?? new()).OuterRadius : null;

    private static bool IsBlocked(Round active, long sequence) =>
        active.Scan.LatestLine is { Blocked: true } line && line.Frame.Sequence >= sequence;

    private bool DriveTurn(Round active, TurnKind kind, double speed, CapturedFrame frame, int? travel = null)
    {
        var lifetime = MaximumFrameAge - Stopwatch.GetElapsedTime(frame.CapturedAtTimestamp);
        if (lifetime <= TimeSpan.Zero || !double.IsFinite(speed) || speed == 0)
        {
            StopTurn(active);
            return false;
        }
        if (lifetime > MaximumTurnLifetime)
            lifetime = MaximumTurnLifetime;
        if (kind != active.Turning || Math.Sign(speed) != active.TurnDirection)
            StopTurn(active);
        active.Turning = kind;
        active.TurnDirection = Math.Sign(speed);
        active.LastTurnAt = clock.Elapsed;
        var hold = lifetime / 2 < brakeAfter ? lifetime / 2 : brakeAfter;
        motion.SetGuardedTargetSpeed(speed, lifetime, x => active.Scan.Tab is null && canTurn() && !IsBlocked(active, frame.Sequence) &&
            (kind != TurnKind.WhiteLine || !active.Scan.FishHitPending) &&
            ActiveFrame(active) is { } current && move(current, x, 0), hold, travel);
        return true;
    }

    internal static int PatrolViewDown(FishingOptions options) =>
        (int)Math.Clamp(FishingCycle.InitialDown * options.MouseScaleY * .5, -1000, 1000);

    private static bool IsFresh(FishingDetectionSnapshot snapshot) =>
        Stopwatch.GetElapsedTime(snapshot.Frame.CapturedAtTimestamp) < MaximumFrameAge;

    private CapturedFrame? ActiveFrame(Round active) =>
        !cancellationToken.IsCancellationRequested && !inputGate.IsPaused &&
        liveFrame() is { } current && active.Search.IsFor(current) && canAct(current) ? current : null;

    private bool TryMove(Round active, int x, int y) =>
        inputGate.TryRun(() => active.Scan.Tab is null && canTurn() && ActiveFrame(active) is { } current && move(current, x, y),
            out var moved) && moved;

    private void StopTurn(Round active)
    {
        if (active.Turning == TurnKind.None)
            return;
        active.Turning = TurnKind.None;
        active.LastTurnAt = null;
        motion.StopImmediate();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            CancelRound();
            Monitor.Pulse(gate);
        }
        worker.Join();
    }
}
