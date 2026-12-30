using System.Collections.Concurrent;
using System.Diagnostics;
using NUnit.Framework;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

namespace XXB.Tests;

[TestFixture]
public sealed class FriendlyDailyWaypointTests
{
    [TestCase(40, 1920, 1080)]
    [TestCase(44, 1920, 1080)]
    [TestCase(44, 1280, 720)]
    [TestCase(40, 2560, 1440)]
    public void DetectsTheBrightCenterAcrossBreathingSizesAndClientOffsets(int diameter, int width, int height)
    {
        var frame = MakeFrame(width, height, (960, 124, diameter, true), (1550, 900, 42, false));
        var hit = FriendlyDailyWaypointVision.Find(frame);
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.FromCenter, Is.False);
        Assert.That(hit.Value.Center.X, Is.EqualTo(960).Within(1.5));
        Assert.That(hit.Value.Center.Y, Is.EqualTo(124).Within(1.5));
    }

    [TestCase(40, 1920, 1080)]
    [TestCase(44, 1280, 720)]
    [TestCase(38, 960, 540)]
    [TestCase(48, 2560, 1440)]
    [TestCase(44, 3840, 2160)]
    public void DetectsTheCenterWhenTheCyanRingMergesWithTheBackground(int diameter, int width, int height)
    {
        var hit = FriendlyDailyWaypointVision.Find(MakeMergedFrame(width, height, (990, 126, diameter, true)));
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.FromCenter, Is.True);
        Assert.That(hit.Value.Center.X, Is.EqualTo(990).Within(1.5));
        Assert.That(hit.Value.Center.Y, Is.EqualTo(126).Within(1.5));
    }

    [Test]
    public void RejectsAmbiguousFallbackCentersAndMergedRingsWithoutADarkInterior()
    {
        Assert.That(FriendlyDailyWaypointVision.Find(MakeMergedFrame(960, 540,
            (990, 126, 42, true), (810, 340, 42, true))), Is.Null);
        var frame = MakeMergedFrame(960, 540, (990, 126, 42, false));
        var bytes = frame.Bgra.ToArray();
        for (var y = 73; y <= 75; y++)
        for (var x = 501; x <= 503; x++)
        {
            var i = (y * frame.Width + x) * 4;
            (bytes[i], bytes[i + 1], bytes[i + 2]) = (218, 226, 228);
        }
        Assert.That(FriendlyDailyWaypointVision.Find(frame with { Bgra = bytes }), Is.Null);
    }

    [Test]
    public void RejectsUnrelatedCyanOutOfBoundsAndAmbiguousWaypoints()
    {
        Assert.That(FriendlyDailyWaypointVision.Find(MakeFrame(1920, 1080,
            (1700, 120, 42, true), (960, 124, 42, false))), Is.Null);
        Assert.That(FriendlyDailyWaypointVision.Find(MakeFrame(1920, 1080,
            (960, 124, 42, true), (800, 240, 42, true))), Is.Null);
    }

    [TestCase(650, -900)]
    [TestCase(940, -900)]
    [TestCase(960, 900)]
    [TestCase(1270, 900)]
    public void LowerHalfChoosesAndHoldsOneDirectionUntilTheUpperHalf(int x, int speed)
    {
        var steering = new FriendlyDailyWaypointSteering(900);
        Assert.That(steering.Update(new(x, 800)), Is.EqualTo(speed));
        Assert.That(steering.Update(new(speed < 0 ? 1300 : 600, 530)), Is.EqualTo(speed));
        Assert.That(steering.Update(null), Is.Zero);
        Assert.That(steering.Update(new(speed < 0 ? 1300 : 600, 590)), Is.EqualTo(speed));
        Assert.That(steering.Update(new(1020, 510)), Is.EqualTo(270));
    }

    [Test]
    public void UpperHalfSlowsTowardCenterAndRequiresFourFreshTopCenterHits()
    {
        var steering = new FriendlyDailyWaypointSteering(900);
        Assert.That(steering.Update(new(720, 270)), Is.EqualTo(-900));
        Assert.That(steering.Update(new(1020, 270)), Is.EqualTo(270));
        for (var i = 0; i < 6; i++)
            Assert.That(steering.Update(new(960, 380)), Is.Zero);
        Assert.That(steering.IsAligned, Is.False);
        for (var i = 0; i < 3; i++)
            Assert.That(steering.Update(new(962, 124)), Is.Zero);
        Assert.That(steering.IsAligned, Is.False);
        steering.Update(null);
        steering.Update(new(962, 124));
        Assert.That(steering.IsAligned, Is.False);
        for (var i = 0; i < 3; i++)
            steering.Update(new(962, 124));
        Assert.That(steering.IsAligned, Is.True);
    }

    [TestCase(910, 270, 0, true)]
    [TestCase(1010, 270, 0, true)]
    [TestCase(909, 270, -1, false)]
    [TestCase(1011, 270, 1, false)]
    [TestCase(960, 271, 0, false)]
    public void AlignmentAllowsFiftyPixelsOfHorizontalAndDownwardOffset(int x, int y, int turn, bool aligned)
    {
        var steering = new FriendlyDailyWaypointSteering(900);
        for (var i = 0; i < 4; i++)
            Assert.That(Math.Sign(steering.Update(new(x, y))), Is.EqualTo(turn));
        Assert.That(steering.IsAligned, Is.EqualTo(aligned));
    }

    [Test]
    public void NavigationParametersAreClamped()
    {
        Assert.That(new FriendlyDailyNavigationOptions().MouseSpeed, Is.EqualTo(3000));
        Assert.That(new FriendlyDailyNavigationOptions(0, -5).Normalize(),
            Is.EqualTo(new FriendlyDailyNavigationOptions(100, 0)));
        Assert.That(new FriendlyDailyNavigationOptions(9999, 9999).Normalize(),
            Is.EqualTo(new FriendlyDailyNavigationOptions(3000, 1200)));
    }

    [TestCase(460, 535, true)]
    [TestCase(1460, 535, true)]
    [TestCase(459, 124, false)]
    [TestCase(1461, 124, false)]
    [TestCase(960, 535, true)]
    [TestCase(960, 536, false)]
    [TestCase(960, 720, false)]
    public void WalksOnlyWithinFiveHundredPixelsWithTheWaypointInFront(int x, int y, bool walks)
    {
        var steering = new FriendlyDailyWaypointSteering(900);
        steering.Update(new(x, y));
        Assert.That(steering.CanWalk, Is.EqualTo(walks));
    }

    [Test]
    public void StopsWalkingAtTheSplitEvenWhileTheSteeringDirectionUsesHysteresis()
    {
        var steering = new FriendlyDailyWaypointSteering(900);
        Assert.That(steering.Update(new(1060, 535)), Is.EqualTo(450));
        Assert.That(steering.CanWalk, Is.True);
        Assert.That(steering.Update(new(1060, 536)), Is.EqualTo(450));
        Assert.That(steering.CanWalk, Is.False);
        Assert.That(steering.Update(new(1060, 548)), Is.EqualTo(900));
        Assert.That(steering.CanWalk, Is.False);
    }

    [Test]
    public async Task ReleasesForwardOnDriftMissingFrameAndCancellation()
    {
        var center = MakeFrame(960, 540, (960, 124, 42, true));
        var offset = MakeFrame(960, 540, (1500, 124, 42, true));
        var empty = MakeFrame(960, 540);
        CapturedFrame? template = center;
        var pressed = 0;
        var released = 0;
        long sequence = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => Volatile.Read(ref template) is { } frame
                ? frame with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() } : null,
            (_, _, _, _) => true,
            (key, frame) =>
            {
                if (key != FriendlyDailyWaypointKey.Forward)
                    return true;
                if (frame is null)
                    Interlocked.Increment(ref released);
                else
                    Interlocked.Increment(ref pressed);
                return true;
            });
        var tracking = alignment.RunAsync(new(900, 0), stop.Token);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref pressed) == 1, stop.Token);
            Volatile.Write(ref template, offset);
            await WaitUntilAsync(() => Volatile.Read(ref released) == 1, stop.Token);
            Volatile.Write(ref template, center);
            await WaitUntilAsync(() => Volatile.Read(ref pressed) == 2, stop.Token);
            Volatile.Write(ref template, empty);
            await WaitUntilAsync(() => Volatile.Read(ref released) == 2, stop.Token);
            Volatile.Write(ref template, center);
            await WaitUntilAsync(() => Volatile.Read(ref pressed) == 3, stop.Token);
            Volatile.Write(ref template, null);
            await WaitUntilAsync(() => Volatile.Read(ref released) == 3, stop.Token);
            Volatile.Write(ref template, center);
            await WaitUntilAsync(() => Volatile.Read(ref pressed) == 4, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Assert.That(released, Is.EqualTo(4));
    }

    [Test]
    public async Task TapsShiftThreeHundredMillisecondsAfterPressingForward()
    {
        var marker = MakeFrame(960, 540, (1080, 124, 42, true));
        long sequence = 0;
        var walking = 0;
        var steeredWhileWalking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new ConcurrentQueue<(FriendlyDailyWaypointKey Key, bool Down, long Time)>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => marker with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
            (_, x, _, _) =>
            {
                if (x > 0 && Volatile.Read(ref walking) == 1)
                    steeredWhileWalking.TrySetResult();
                return true;
            },
            (key, frame) =>
            {
                keys.Enqueue((key, frame is not null, Stopwatch.GetTimestamp()));
                if (key == FriendlyDailyWaypointKey.Forward)
                    Volatile.Write(ref walking, frame is null ? 0 : 1);
                return true;
            });
        var tracking = alignment.RunAsync(new(900, 0), ct.Token);
        try
        {
            await steeredWhileWalking.Task.WaitAsync(ct.Token);
            await WaitUntilAsync(() => keys.Count >= 3, ct.Token);
        }
        finally
        {
            await ct.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        var sent = keys.ToArray();
        Assert.That(sent.Select(entry => (entry.Key, entry.Down)), Is.EqualTo(new[]
        {
            (FriendlyDailyWaypointKey.Forward, true), (FriendlyDailyWaypointKey.Shift, true),
            (FriendlyDailyWaypointKey.Shift, false), (FriendlyDailyWaypointKey.Forward, false)
        }));
        Assert.That(Stopwatch.GetElapsedTime(sent[0].Time, sent[1].Time),
            Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FallbackNeedsTwoDistinctNearbyFramesBeforeSendingInput(bool jumps)
    {
        var first = MakeMergedFrame(960, 540, (1020, 124, 42, true));
        var next = MakeMergedFrame(960, 540, (jumps ? 1130 : 1024, 124, 44, true));
        var firstRead = 0L;
        var reads = 0;
        var moves = new ConcurrentQueue<long>();
        var presses = new ConcurrentQueue<(FriendlyDailyWaypointKey Key, long Sequence)>();
        var walking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var alignment = new FriendlyDailyWaypointAlignment(
            () =>
            {
                if (++reads <= 4)
                {
                    if (firstRead == 0)
                        firstRead = Stopwatch.GetTimestamp();
                    return first with { Sequence = 1, CapturedContentTimestamp = firstRead };
                }
                return next with { Sequence = reads - 3, CapturedContentTimestamp = Stopwatch.GetTimestamp() };
            },
            (frame, _, _, _) =>
            {
                moves.Enqueue(frame.Sequence);
                return true;
            },
            (key, frame) =>
            {
                if (frame is not null)
                {
                    presses.Enqueue((key, frame.Sequence));
                    if (key == FriendlyDailyWaypointKey.Forward)
                        walking.TrySetResult();
                }
                return true;
            });
        var tracking = alignment.RunAsync(new(900, 0), ct.Token);
        try
        {
            await walking.Task.WaitAsync(ct.Token);
            await WaitUntilAsync(() => !moves.IsEmpty, ct.Token);
        }
        finally
        {
            await ct.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var confirmedAt = jumps ? 3 : 2;
        Assert.That(presses.ToArray()[0], Is.EqualTo((FriendlyDailyWaypointKey.Forward, (long)confirmedAt)));
        Assert.That(moves, Is.Not.Empty);
        Assert.That(moves, Is.All.GreaterThanOrEqualTo((long)confirmedAt));
    }

    [TestCase("drift")]
    [TestCase("rear half")]
    [TestCase("lost marker")]
    [TestCase("lost focus")]
    [TestCase("cancel")]
    [TestCase("cancel during shift")]
    public async Task StopsForwardAndDoesNotLeaveShiftHeldWhenInterrupted(string interruption)
    {
        CapturedFrame? template = MakeFrame(960, 540, (960, 124, 42, true));
        var replacement = interruption switch
        {
            "drift" => MakeFrame(960, 540, (1500, 124, 42, true)),
            "rear half" => MakeFrame(960, 540, (960, 600, 42, true)),
            "lost marker" => MakeFrame(960, 540),
            _ => null
        };
        var keys = new ConcurrentQueue<(FriendlyDailyWaypointKey Key, bool Down)>();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => template is { } frame
                ? frame with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() } : null,
            (_, _, _, _) => true,
            (key, frame) =>
            {
                keys.Enqueue((key, frame is not null));
                if (frame is null && key == FriendlyDailyWaypointKey.Forward)
                    released.TrySetResult();
                else if (frame is not null && key == FriendlyDailyWaypointKey.Forward)
                {
                    if (interruption == "cancel")
                        ct.Cancel();
                    else if (interruption != "cancel during shift")
                        template = replacement;
                }
                else if (frame is not null && key == FriendlyDailyWaypointKey.Shift &&
                    interruption == "cancel during shift")
                    ct.Cancel();
                return true;
            });
        var tracking = alignment.RunAsync(new(900, 0), ct.Token);
        try
        {
            await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!ct.IsCancellationRequested)
                await Task.Delay(150, ct.Token);
        }
        finally
        {
            await ct.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var expected = new List<(FriendlyDailyWaypointKey, bool)> { (FriendlyDailyWaypointKey.Forward, true) };
        if (interruption == "cancel during shift")
            expected.AddRange([(FriendlyDailyWaypointKey.Shift, true), (FriendlyDailyWaypointKey.Shift, false)]);
        expected.Add((FriendlyDailyWaypointKey.Forward, false));
        Assert.That(keys, Is.EqualTo(expected));
    }

    [TestCase(900, 48, 6)]
    [TestCase(1800, 25, 12)]
    [TestCase(3000, 15, 20)]
    public async Task InitialDownSendsTheExactDistanceInSmoothStepsAtTheConfiguredSpeed(int speed, int steps, int maxStep)
    {
        const int distance = 200;
        var template = MakeFrame(960, 540, (960, 124, 42, true));
        long sequence = 0;
        var moves = new List<(int X, int Y)>();
        var centered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => template with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
            (_, x, y, _) =>
            {
                if (!rejected && moves.Sum(move => move.Y) >= 25)
                {
                    rejected = true;
                    return false;
                }
                moves.Add((x, y));
                return true;
            });

        var tracking = alignment.RunAsync(new(speed, distance), timeout.Token, log: message =>
        {
            if (message.Contains("已对准", StringComparison.Ordinal))
                centered.TrySetResult();
        });
        try
        {
            await centered.Task.WaitAsync(timeout.Token);
            Assert.That(tracking.IsCompleted, Is.False);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
        Assert.That(rejected, Is.True);
        Assert.That(moves, Has.Count.EqualTo(steps));
        Assert.That(moves.Sum(move => move.Y), Is.EqualTo(distance));
        Assert.That(moves.All(move => move.X == 0 && move.Y > 0 && move.Y <= maxStep), Is.True);
        Assert.That(moves[steps / 2].Y, Is.GreaterThan(Math.Max(moves[0].Y, moves[^1].Y)));
    }

    [Test]
    public void CancellingTheInitialDownStopsBeforeTheRemainingDisplacement()
    {
        var template = MakeFrame(960, 540, (960, 124, 42, true));
        long sequence = 0;
        var count = 0;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => template with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
            (_, _, _, _) =>
            {
                count++;
                cancel.Cancel();
                return true;
            });

        Assert.CatchAsync<OperationCanceledException>(() => alignment.RunAsync(new(900, 120), cancel.Token));
        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public async Task TrackingWaitsForTheWaypointBeforeLoweringAndDoesNotLowerAgainAfterLoss()
    {
        var centered = MakeFrame(960, 540, (960, 124, 42, true));
        var offset = MakeFrame(960, 540, (1250, 124, 42, true));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var foundCenter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CapturedFrame? template = null;
        long sequence = 0;
        var moves = 0;
        var dropped = 0;
        var alignment = new FriendlyDailyWaypointAlignment(
            () => Volatile.Read(ref template) is { } frame
                ? frame with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() }
                : null,
            (_, x, y, _) =>
            {
                if (x != 0)
                    Interlocked.Increment(ref moves);
                Interlocked.Add(ref dropped, y);
                return true;
            });
        var tracking = alignment.RunAsync(new(900, 40), stop.Token, log: message =>
        {
            if (message.Contains("已对准", StringComparison.Ordinal))
                foundCenter.TrySetResult();
        });
        try
        {
            Volatile.Write(ref template, MakeFrame(960, 540));
            await Task.Delay(TimeSpan.FromSeconds(11), stop.Token);
            Assert.That(tracking.IsCompleted, Is.False);
            Assert.That(moves, Is.Zero);
            Assert.That(Volatile.Read(ref dropped), Is.Zero);
            Volatile.Write(ref template, centered);
            await foundCenter.Task.WaitAsync(stop.Token);
            Assert.That(moves, Is.Zero);
            Assert.That(Volatile.Read(ref dropped), Is.EqualTo(40));

            Volatile.Write(ref template, offset);
            await WaitUntilAsync(() => Volatile.Read(ref moves) >= 3, stop.Token);
            Volatile.Write(ref template, null);
            await Task.Delay(250, stop.Token);
            var stoppedAt = Volatile.Read(ref moves);
            await Task.Delay(100, stop.Token);
            Assert.That(Volatile.Read(ref moves), Is.EqualTo(stoppedAt));
            Volatile.Write(ref template, offset);
            await WaitUntilAsync(() => Volatile.Read(ref moves) > stoppedAt, stop.Token);
            Assert.That(Volatile.Read(ref dropped), Is.EqualTo(40));
        }
        finally
        {
            await stop.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(15, token);
    }

    internal static CapturedFrame MakeFrame(int width, int height,
        params (int X, int Y, int Diameter, bool HasCenter)[] markers)
    {
        const int left = 7;
        const int top = 11;
        var stride = width + 19;
        var frameHeight = height + 21;
        var data = new byte[stride * frameHeight * 4];
        Array.Fill(data, (byte)205);
        var scale = width / 1920d;
        foreach (var (refX, refY, diameter, center) in markers)
        {
            var cx = (int)Math.Round(refX * scale) + left;
            var cy = (int)Math.Round(refY * scale) + top;
            var radius = diameter * scale / 2;
            var r = (int)Math.Ceiling(radius);
            for (var y = cy - r; y <= cy + r; y++)
            for (var x = cx - r; x <= cx + r; x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                var t = (dx * dx + dy * dy) / (radius * radius);
                if (t > 1)
                    continue;
                var i = (y * stride + x) * 4;
                if (center && t <= .035)
                    (data[i], data[i + 1], data[i + 2]) = (218, 226, 228);
                else if (center && t <= .33)
                    (data[i], data[i + 1], data[i + 2]) = (63, 67, 69);
                else
                    (data[i], data[i + 1], data[i + 2]) = (222, 225, 107);
            }
        }
        return new CapturedFrame(1, stride, frameHeight, data)
        {
            ClientAreaInFrame = new FrameBounds(left, top, width, height)
        };
    }

    private static CapturedFrame MakeMergedFrame(int width, int height,
        params (int X, int Y, int Diameter, bool HasCenter)[] markers)
    {
        var frame = MakeFrame(width, height, markers);
        var area = frame.ClientAreaInFrame!.Value;
        var scale = width / 1920d;
        var data = frame.Bgra.ToArray();
        foreach (var (refX, refY, diameter, _) in markers)
        {
            var cx = (int)Math.Round(refX * scale) + area.X;
            var cy = (int)Math.Round(refY * scale) + area.Y;
            var radius = diameter * scale / 2;
            var top = cy - (int)Math.Ceiling(radius * .6);
            var bottom = cy + (int)Math.Ceiling(radius * .6);
            var edge = cx - (int)Math.Ceiling(radius * .7);
            for (var y = top; y <= bottom; y++)
            for (var x = cx - (int)(100 * scale); x <= edge; x++)
            {
                var i = (y * frame.Width + x) * 4;
                (data[i], data[i + 1], data[i + 2]) = (222, 225, 107);
            }
        }
        return frame with { Bgra = data };
    }
}
