using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNavigationOptions(int MouseSpeed = 3000, int InitialDown = 200)
{
    internal FriendlyDailyNavigationOptions Normalize() =>
        new(Math.Clamp(MouseSpeed, 100, 3000), Math.Clamp(InitialDown, 0, 1200));
}

internal sealed class FriendlyDailyWaypointSteering(int maxSpeed)
{
    private const double CenterX = WindowRegion.ReferenceWidth / 2d;
    private const double CenterTolerance = 50;
    private const double WalkTolerance = 500;
    private const double TopBandBottom = 220;
    private const double BehindDirectionDeadZone = 10;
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
                behindDirection = offset < -BehindDirectionDeadZone ? -1 : 1;
            return behindDirection * maxSpeed;
        }

        // In front, the marker moves opposite to the mouse, so steer toward its current X.
        behindDirection = 0;
        var horizontalDistance = Math.Abs(offset);
        // The rear half still blocks walking even if the downward tolerance reaches it.
        CanWalk = point.Y <= Math.Min(SplitY, TopBandBottom + WalkTolerance) && horizontalDistance <= WalkTolerance;
        if (horizontalDistance <= CenterTolerance)
        {
            centeredFrames = point.Y <= TopBandBottom + CenterTolerance ? centeredFrames + 1 : 0;
            return 0;
        }

        centeredFrames = 0;
        return maxSpeed * Math.Clamp(offset / 200, -1, 1);
    }
}

internal enum FriendlyDailyWaypointKey { Shift, Forward, Right, Left }

internal sealed class FriendlyDailyWaypointAlignment(Func<CapturedFrame?> latest,
    Func<CapturedFrame, int, int, CancellationToken, bool> tryMove,
    Func<FriendlyDailyWaypointKey, CapturedFrame?, bool>? setKey = null,
    TimeProvider? timeProvider = null, Func<bool>? chooseLeftSidestep = null,
    Func<bool>? chooseForwardPause = null)
{
    private const int StepMilliseconds = 8;
    private const int InitialDownReferenceSpeed = 900;
    private const int FallbackMaxTravel = 64;
    private const int SidestepDelaySeconds = 10;
    private const int SidestepHoldSeconds = 3;
    private const int SidestepRestSeconds = 2;
    private const int SidestepsBeforeForwardPause = 5;
    internal static readonly TimeSpan FrameLifetime = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan ShiftTapDuration = TimeSpan.FromMilliseconds(35);
    private static readonly TimeSpan StartShiftDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(15);
    private readonly object forwardGate = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Func<bool> chooseLeft = chooseLeftSidestep ?? (static () => Random.Shared.Next(2) == 0);
    private readonly Func<bool> pauseForward = chooseForwardPause ?? (static () => Random.Shared.Next(2) == 0);
    private long? forwardStartedAt;
    private long sidestepReadyAt;
    private long? sidestepReleaseAt;
    private int sidestepCount;
    private bool forwardHeld;
    private bool forwardPausedForSidestep;
    private FriendlyDailyWaypointKey? sidestepHeldKey;
    private bool releasePending;
    private bool shiftReleasePending;

    internal bool StopWalking()
    {
        lock (forwardGate)
        {
            sidestepReleaseAt = null;
            sidestepCount = 0;
            forwardPausedForSidestep = false;
            ReleaseSidestep();
            if (forwardHeld && setKey!(FriendlyDailyWaypointKey.Forward, null))
                forwardHeld = false;
            if (shiftReleasePending && setKey!(FriendlyDailyWaypointKey.Shift, null))
                shiftReleasePending = false;
            forwardStartedAt = null;
            releasePending = forwardHeld || sidestepHeldKey.HasValue || shiftReleasePending;
            return !releasePending;
        }
    }

    internal void OnNavigationJump()
    {
        lock (forwardGate)
        {
            sidestepReadyAt = SidestepDeadline(SidestepDelaySeconds);
            sidestepReleaseAt = null;
            sidestepCount = 0;
            ReleaseSidestep();
        }
    }

    // Called under forwardGate. A null release deadline requests an immediate release/retry.
    private void UpdateSidestep(CapturedFrame frame)
    {
        var now = clock.GetTimestamp();
        if (sidestepHeldKey.HasValue)
        {
            if (sidestepReleaseAt is { } deadline && now < deadline)
                return;
            if (ReleaseSidestep() && sidestepReleaseAt.HasValue)
            {
                sidestepReleaseAt = null;
                sidestepReadyAt = SidestepDeadline(SidestepRestSeconds);
            }
        }
        else if (forwardHeld && now >= sidestepReadyAt)
        {
            var key = chooseLeft() ? FriendlyDailyWaypointKey.Left : FriendlyDailyWaypointKey.Right;
            if (setKey!(key, frame))
            {
                sidestepHeldKey = key;
                sidestepReleaseAt = SidestepDeadline(SidestepHoldSeconds);
                if (sidestepCount < SidestepsBeforeForwardPause)
                    sidestepCount++;
                else if (pauseForward() && setKey(FriendlyDailyWaypointKey.Forward, null))
                {
                    forwardHeld = false;
                    forwardPausedForSidestep = true;
                    forwardStartedAt = null;
                }
            }
        }
    }

    private bool ReleaseSidestep()
    {
        if (sidestepHeldKey is { } key && setKey!(key, null))
            sidestepHeldKey = null;
        return !sidestepHeldKey.HasValue;
    }

    private long SidestepDeadline(int seconds) => clock.GetTimestamp() + seconds * clock.TimestampFrequency;

    private async Task<bool> TapShiftAsync(CapturedFrame frame, CancellationToken ct)
    {
        if (setKey is null)
            return false;
        ct.ThrowIfCancellationRequested();
        lock (forwardGate)
        {
            if (shiftReleasePending || !setKey(FriendlyDailyWaypointKey.Shift, frame))
                return false;
        }

        var released = false;
        try { await Task.Delay(ShiftTapDuration, ct); }
        finally
        {
            lock (forwardGate)
            {
                released = setKey(FriendlyDailyWaypointKey.Shift, null) ||
                           setKey(FriendlyDailyWaypointKey.Shift, null);
                shiftReleasePending = !released;
            }
        }
        return released;
    }

    private async Task<bool> AdvanceForwardAsync(CapturedFrame frame, Action<string>? log, CancellationToken ct)
    {
        if (setKey is null)
            return true;
        lock (forwardGate)
        {
            if (releasePending || shiftReleasePending)
                return false;
            if (!forwardHeld && !forwardPausedForSidestep)
            {
                if (!setKey(FriendlyDailyWaypointKey.Forward, frame))
                    return false;
                forwardHeld = true;
                forwardStartedAt = Stopwatch.GetTimestamp();
                sidestepReadyAt = SidestepDeadline(SidestepDelaySeconds);
                return true;
            }
            UpdateSidestep(frame);
            if (forwardPausedForSidestep)
            {
                if (!sidestepHeldKey.HasValue && setKey(FriendlyDailyWaypointKey.Forward, frame))
                {
                    forwardHeld = true;
                    forwardPausedForSidestep = false;
                }
                return true;
            }
            if (forwardStartedAt is not { } started || Stopwatch.GetElapsedTime(started) < StartShiftDelay)
                return true;
        }
        if (await TapShiftAsync(frame, ct))
        {
            lock (forwardGate)
                forwardStartedAt = null;
            log?.Invoke("寻路：已按住 W，起步短按 Shift");
        }
        return true;
    }

    public async Task RunAsync(FriendlyDailyNavigationOptions options, CancellationToken ct,
        Func<long>? waypointReadyAt = null, SemaphoreSlim? inputGate = null, Action<string>? log = null)
    {
        ct.ThrowIfCancellationRequested();
        options = options.Normalize();
        using var motion = new MouseMotionController(StepMilliseconds);
        var steering = new FriendlyDailyWaypointSteering(options.MouseSpeed);
        var timestamp = Stopwatch.GetTimestamp();
        var sequence = long.MinValue;
        (FriendlyDailyPoint Point, long Time)? lastFallback = null;
        var distance = options.InitialDown;
        var dropSteps = distance == 0 ? 0 : (int)Math.Ceiling(
            Math.Max(180, distance * 2) * (double)InitialDownReferenceSpeed / (options.MouseSpeed * StepMilliseconds));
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
                            StopWalking();
                        else
                            await TryAdvanceForwardAsync(frame, readyAt);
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
            for (var attempt = 0; !StopWalking(); attempt++)
            {
                if (attempt == 2)
                {
                    log?.Invoke("寻路：未能松开导航按键，请手动按一下 W、D 和 Shift");
                    break;
                }
                await Task.Delay(StepMilliseconds);
            }
        }

        void StopMotion()
        {
            StopWalking();
            motion.StopImmediate();
        }

        long ReadWaypoint() => waypointReadyAt?.Invoke() ?? long.MinValue;

        bool CanSend(CapturedFrame frame, long readyAt) =>
            !ct.IsCancellationRequested && ReadWaypoint() == readyAt &&
            Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) < FrameLifetime;

        async Task TryAdvanceForwardAsync(CapturedFrame frame, long readyAt)
        {
            if (ct.IsCancellationRequested || (inputGate is not null && !inputGate.Wait(0)))
                return;
            try
            {
                if (CanSend(frame, readyAt) && !await AdvanceForwardAsync(frame, log, ct))
                    StopWalking();
            }
            finally { inputGate?.Release(); }
        }

        bool TrySend(CapturedFrame frame, long readyAt, Func<bool> send)
        {
            if (ct.IsCancellationRequested || (inputGate is not null && !inputGate.Wait(0)))
                return false;
            try
            {
                return CanSend(frame, readyAt) && send();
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
