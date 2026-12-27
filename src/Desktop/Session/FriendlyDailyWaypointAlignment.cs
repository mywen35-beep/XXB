using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNavigationOptions(int MouseSpeed = 900, int InitialDown = 200)
{
    internal FriendlyDailyNavigationOptions Normalize() =>
        new(Math.Clamp(MouseSpeed, 100, 3000), Math.Clamp(InitialDown, 0, 1200));
}

internal sealed class FriendlyDailyWaypointSteering(int maxSpeed)
{
    private const double CenterX = WindowRegion.ReferenceWidth / 2d;
    private const double CenterTolerance = 10;
    private const double WalkTolerance = 200;
    private const double TopBandBottom = 220;
    private const double SplitHysteresis = 12;
    private static readonly double SplitY =
        (FriendlyDailyWaypointVision.SearchArea.Y + FriendlyDailyWaypointVision.SearchArea.Bottom) / 2d;
    private bool? behind;
    private int behindDirection;
    private int centeredFrames;

    public bool IsAligned => centeredFrames >= 4;
    public bool CanWalk { get; private set; }

    public double Update(FriendlyDailyPoint? hit)
    {
        CanWalk = false;
        if (hit is not { } point)
        {
            centeredFrames = 0;
            return 0;
        }

        var offset = point.X - CenterX;
        behind = behind switch
        {
            true => point.Y > SplitY - SplitHysteresis,
            false => point.Y > SplitY + SplitHysteresis,
            null => point.Y > SplitY
        };
        if (behind == true)
        {
            // Behind the player, the marker moves with the mouse. Keep turning toward the same side.
            centeredFrames = 0;
            if (behindDirection == 0)
                behindDirection = offset < -CenterTolerance ? -1 : 1;
            return behindDirection * maxSpeed;
        }

        // In front, the marker moves opposite to the mouse, so steer toward its current X.
        behindDirection = 0;
        CanWalk = point.Y <= SplitY && Math.Abs(offset) <= WalkTolerance;
        if (Math.Abs(offset) <= CenterTolerance)
        {
            centeredFrames = point.Y <= TopBandBottom ? centeredFrames + 1 : 0;
            return 0;
        }

        centeredFrames = 0;
        return maxSpeed * Math.Clamp(offset / 200, -1, 1);
    }
}

internal enum FriendlyDailyWaypointKey { Shift, Forward }

internal sealed class FriendlyDailyWaypointAlignment(Func<CapturedFrame?> latest,
    Func<CapturedFrame, int, int, CancellationToken, bool> tryMove,
    Func<FriendlyDailyWaypointKey, CapturedFrame?, bool>? setKey = null)
{
    private const int StepMilliseconds = 8;
    private const int FallbackMaxTravel = 64;
    internal static readonly TimeSpan FrameLifetime = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan ShiftLead = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(15);
    private readonly object forwardGate = new();
    private long? shiftPressedAt;
    private bool forwardHeld;
    private bool releasePending;

    internal bool StopForward()
    {
        lock (forwardGate)
        {
            if (forwardHeld && setKey!(FriendlyDailyWaypointKey.Forward, null))
                forwardHeld = false;
            if (shiftPressedAt.HasValue && setKey!(FriendlyDailyWaypointKey.Shift, null))
                shiftPressedAt = null;
            releasePending = forwardHeld || shiftPressedAt.HasValue;
            return !releasePending;
        }
    }

    private bool AdvanceForward(CapturedFrame frame)
    {
        if (setKey is null)
            return true;
        lock (forwardGate)
        {
            if (releasePending)
                return false;
            if (shiftPressedAt is not { } started)
            {
                if (!setKey(FriendlyDailyWaypointKey.Shift, frame))
                    return false;
                shiftPressedAt = Stopwatch.GetTimestamp();
                return true;
            }
            if (forwardHeld || Stopwatch.GetElapsedTime(started) < ShiftLead)
                return true;
            if (!setKey(FriendlyDailyWaypointKey.Forward, frame))
                return false;
            forwardHeld = true;
            return true;
        }
    }

    public async Task RunAsync(FriendlyDailyNavigationOptions options, CancellationToken ct,
        Func<long>? waypointReadyAt = null, SemaphoreSlim? inputGate = null, Action<string>? log = null)
    {
        ct.ThrowIfCancellationRequested();
        using var motion = new MouseMotionController(StepMilliseconds);
        var steering = new FriendlyDailyWaypointSteering(options.MouseSpeed);
        var timestamp = Stopwatch.GetTimestamp();
        var sequence = long.MinValue;
        (FriendlyDailyPoint Point, long Time)? lastFallback = null;
        var distance = options.InitialDown;
        var dropSteps = distance == 0 ? 0 : (Math.Max(180, distance * 2) + StepMilliseconds - 1) / StepMilliseconds;
        var activeWaypoint = long.MinValue;
        var dropStep = 0;
        var dropped = 0;
        var waypointConfirmed = false;
        var reportedAlignment = false;
        var wasAllowed = false;
        log?.Invoke("寻路：开始持续追踪");
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var readyAt = ReadWaypoint();
                if (readyAt != long.MaxValue && readyAt != activeWaypoint)
                {
                    activeWaypoint = readyAt;
                    dropStep = dropped = 0;
                    waypointConfirmed = reportedAlignment = wasAllowed = false;
                    lastFallback = null;
                    steering = new(options.MouseSpeed);
                    StopMotion();
                }

                if (readyAt == long.MaxValue || latest() is not { } frame ||
                    Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) >= FrameLifetime ||
                    frame.CapturedContentTimestamp < readyAt)
                {
                    lastFallback = null;
                    if (wasAllowed)
                    {
                        steering = new(options.MouseSpeed);
                        wasAllowed = false;
                    }
                    StopMotion();
                }
                else if (waypointConfirmed && dropStep < dropSteps)
                {
                    // Keep the unsent part of the initial drop if input is paused.
                    var part = (dropStep + 1) / (double)dropSteps;
                    var target = (int)Math.Round(distance * part * part * (3 - 2 * part));
                    if (frame.CapturedContentTimestamp >= timestamp &&
                        CaptureCoordinateMapper.TryGetClientArea(frame, out _) &&
                        (target == dropped || TrySend(frame, readyAt, () => tryMove(frame, 0, target - dropped, ct))))
                    {
                        dropped = target;
                        if (++dropStep == dropSteps)
                        {
                            timestamp = Stopwatch.GetTimestamp();
                            log?.Invoke($"寻路：初始下移已发送（{dropped}）");
                        }
                    }
                    await Task.Delay(StepMilliseconds, ct);
                    continue;
                }
                else if (frame.Sequence > sequence && frame.CapturedContentTimestamp > timestamp)
                {
                    wasAllowed = true;
                    sequence = frame.Sequence;
                    timestamp = frame.CapturedContentTimestamp;
                    var hit = FriendlyDailyWaypointVision.Find(frame);
                    if (Stopwatch.GetElapsedTime(timestamp) >= FrameLifetime)
                        hit = null;
                    var previousFallback = lastFallback;
                    lastFallback = hit is { FromCenter: true } fallback
                        ? (new(fallback.Center.X, fallback.Center.Y), timestamp) : null;
                    if (hit is not { } detected ||
                        (lastFallback is { } current && !ConfirmsFallback(current.Point, previousFallback, timestamp)))
                    {
                        steering.Update(null);
                        StopMotion();
                    }
                    else
                    {
                        var point = detected.Center;
                        if (!waypointConfirmed)
                        {
                            waypointConfirmed = true;
                            log?.Invoke($"寻路：识别到追踪点（{point.X:0}, {point.Y:0}）");
                            if (dropStep < dropSteps)
                            {
                                await Task.Delay(StepMilliseconds, ct);
                                continue;
                            }
                        }
                        var targetSpeed = steering.Update(new(point.X, point.Y));
                        motion.SetGuardedTargetSpeed(targetSpeed, FrameLifetime - Stopwatch.GetElapsedTime(timestamp),
                            dx => TrySend(frame, readyAt, () => tryMove(frame, dx, 0, ct)));
                        if (!steering.CanWalk)
                            StopForward();
                        else
                            TrySend(frame, readyAt, () => AdvanceForward(frame) || StopForward());
                        if (!reportedAlignment && steering.IsAligned && motion.IsStopped)
                        {
                            reportedAlignment = true;
                            log?.Invoke("寻路：已对准追踪点，继续监视");
                        }
                    }
                }
                await Task.Delay(Poll, ct);
            }
        }
        finally
        {
            motion.StopImmediate();
            for (var attempt = 0; !StopForward(); attempt++)
            {
                if (attempt == 2)
                {
                    log?.Invoke("寻路：未能松开 W 或 Shift，请手动按一下这两个键");
                    break;
                }
                await Task.Delay(StepMilliseconds);
            }
        }

        void StopMotion()
        {
            StopForward();
            motion.StopImmediate();
        }

        long ReadWaypoint() => waypointReadyAt?.Invoke() ?? long.MinValue;

        bool TrySend(CapturedFrame frame, long readyAt, Func<bool> send)
        {
            if (ct.IsCancellationRequested || (inputGate is not null && !inputGate.Wait(0)))
                return false;
            try
            {
                return !ct.IsCancellationRequested && ReadWaypoint() == readyAt &&
                       Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) < FrameLifetime && send();
            }
            finally { inputGate?.Release(); }
        }
    }

    private static bool ConfirmsFallback(FriendlyDailyPoint point,
        (FriendlyDailyPoint Point, long Time)? previous, long now)
    {
        if (previous is not { } prior || Stopwatch.GetElapsedTime(prior.Time, now) >= FrameLifetime)
            return false;
        var dx = point.X - prior.Point.X;
        var dy = point.Y - prior.Point.Y;
        return dx * dx + dy * dy <= FallbackMaxTravel * FallbackMaxTravel;
    }
}
