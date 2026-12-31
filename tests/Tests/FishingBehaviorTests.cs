using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using Microsoft.ML.OnnxRuntime.Tensors;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Core.Runtime;
using XXB.Desktop.Session;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

[TestFixture]
public sealed class FishingBehaviorTests
{
    [TestCase(32, 32, 0, MovementKeys.Left)]
    [TestCase(68, 68, 0, MovementKeys.Right)]
    [TestCase(45, 32, 1, MovementKeys.Left)]
    [TestCase(55, 68, -1, MovementKeys.Right)]
    public void AlignmentTurnsDirectlyToTheNearestCastRangeAndStepsOnce(
        int entryPercent, int alignedPercent, int turnSign, MovementKeys side)
    {
        var cycle = new FishingCycle(new() { ForwardMilliseconds = 275 });
        cycle.AlignAfterBite(TimeSpan.Zero);
        var entry = new FishingFrame(new(entryPercent * 19.2, 400, 0), null, false, false, false);
        var aligned = entry with { Fish = new(alignedPercent * 19.2, 400, 0) };
        if (turnSign != 0)
        {
            var turn = cycle.Tick(entry, TimeSpan.FromMilliseconds(200)).Single();
            Assert.That(turn.Kind, Is.EqualTo(ActionKind.Move));
            Assert.That(Math.Sign(turn.X), Is.EqualTo(turnSign));
        }

        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(400)), Is.EqualTo(new[]
        {
            new FishingAction(ActionKind.AdjustPosition) { Keys = MovementKeys.Forward | side, HoldMilliseconds = 275 }
        }));
        var shifted = aligned with { Fish = new(960, 400, 0) };
        Assert.That(cycle.Tick(shifted, TimeSpan.FromMilliseconds(800)).Single().Kind, Is.EqualTo(ActionKind.Move),
            "the movement can push the fish out of range, so correct the view before casting");
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(1000)), Is.Empty,
            "a fresh frame in range starts the dwell timer without a second step");
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(1149)), Is.Empty);
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(1150)).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
    }

    [Test]
    public void CastRetryUsesApproachDurationWithTheDiagonalKeys()
    {
        var cycle = new FishingCycle(new()
        {
            RangeDwell = 0, ForwardMilliseconds = 250, ApproachForwardMilliseconds = 700, CastRetryLimit = 1
        });
        cycle.AlignAfterBite(TimeSpan.Zero);
        var aligned = new FishingFrame(new(1300, 400, 0), null, false, false, false);
        var expected = new FishingAction(ActionKind.AdjustPosition)
        {
            Keys = MovementKeys.Forward | MovementKeys.Right, HoldMilliseconds = 250
        };
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(100)).Single(), Is.EqualTo(expected));
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(500)).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(1500)).Single().Kind, Is.EqualTo(ActionKind.ReleaseLeft));
        Assert.That(cycle.LastTransition?.Reason, Is.EqualTo(FishingTransitionReason.ApproachNeeded));
        Assert.That(cycle.Tick(aligned, TimeSpan.FromMilliseconds(1600)).Single(),
            Is.EqualTo(expected with { HoldMilliseconds = 700 }));
    }

    [Test]
    public void PostBiteWhiteLineUsesPatrolTurnSpeedForTheFirstAndFollowingFrames()
    {
        Assert.That(WorkingSession.PatrolTurnSpeed(-12, 2, null), Is.EqualTo(-400).Within(.01));
        Assert.That(WorkingSession.PatrolTurnSpeed(12, 2, TimeSpan.FromMilliseconds(66)),
            Is.EqualTo(200).Within(.01));
        Assert.That(WorkingSession.PatrolTurnSpeed(12, 2, TimeSpan.FromMilliseconds(2)),
            Is.EqualTo(825).Within(.01));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PostBiteWhiteLineMouseStepsStopOnAlignmentOrExpiredDetection(bool stopImmediately)
    {
        using var motion = new MouseMotionController(8, new InputActionGate());
        var stepCount = 0;
        var wrongDirection = 0;
        var lifetime = TimeSpan.FromMilliseconds(400);
        motion.SetGuardedTargetSpeed(-900, lifetime, step =>
        {
            if (step >= 0)
                Interlocked.Increment(ref wrongDirection);
            Interlocked.Increment(ref stepCount);
            return true;
        });

        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref stepCount) >= 2, TimeSpan.FromSeconds(2)),
            Is.True, "one speed update should produce multiple mouse steps");
        Assert.That(Volatile.Read(ref wrongDirection), Is.Zero);
        if (stopImmediately)
            motion.StopImmediate();
        else
            Thread.Sleep(lifetime);
        var stoppedAt = Volatile.Read(ref stepCount);
        Thread.Sleep(60);
        Assert.That(Volatile.Read(ref stepCount), Is.EqualTo(stoppedAt));
    }

    [Test]
    public void PostBiteWhiteLineMouseTurnDoesNotResumeAfterAnInputRejection()
    {
        using var motion = new MouseMotionController(8, new InputActionGate());
        var attempts = 0;
        motion.SetGuardedTargetSpeed(900, TimeSpan.FromSeconds(2), _ =>
        {
            Interlocked.Increment(ref attempts);
            return false;
        });

        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref attempts) > 0, TimeSpan.FromSeconds(2)), Is.True);
        Thread.Sleep(60);
        Assert.That(Volatile.Read(ref attempts), Is.EqualTo(1));
    }

    [Test]
    public void PostBiteMouseBrakesThroughShortGapsAndStopsOnExpiry()
    {
        using var motion = new MouseMotionController(8, new InputActionGate());
        var counts = 0;
        motion.SetGuardedTargetSpeed(1000, TimeSpan.FromMilliseconds(850), x =>
        {
            Interlocked.Add(ref counts, x);
            return true;
        }, brakeAfter: TimeSpan.FromMilliseconds(400));
        Thread.Sleep(250);
        var beforeOldDeadline = Volatile.Read(ref counts);
        Thread.Sleep(100);
        var steady = Volatile.Read(ref counts) - beforeOldDeadline;
        Assert.That(steady, Is.Positive, "movement survives the former 200 ms expiry");
        Thread.Sleep(250);
        var atBrake = Volatile.Read(ref counts);
        Thread.Sleep(100);
        var braking = Volatile.Read(ref counts) - atBrake;
        Assert.That(braking, Is.InRange(1, steady - 1), "movement tapers as the result ages");
        Assert.That(SpinWait.SpinUntil(() => motion.IsStopped, 2000), Is.True);
        var stopped = Volatile.Read(ref counts);
        Thread.Sleep(50);
        Assert.That(Volatile.Read(ref counts), Is.EqualTo(stopped));
    }

    [Test]
    public void PostBiteFishCorrectionIsSplitIntoStepsAndNeverExceedsItsBudget()
    {
        using var motion = new MouseMotionController(8, new InputActionGate());
        var counts = 0;
        var steps = 0;
        motion.SetGuardedTargetSpeed(1200, TimeSpan.FromSeconds(1), x =>
        {
            Interlocked.Add(ref counts, x);
            Interlocked.Increment(ref steps);
            return true;
        }, travelLimit: 100);
        Assert.That(SpinWait.SpinUntil(() => motion.IsStopped, 1500), Is.True);
        Assert.That(steps, Is.GreaterThan(2));
        Assert.That(counts, Is.EqualTo(100));
    }

    [Test]
    public void PostBiteSearchIsOptInAndRespectsTheAvailableFishingSteps()
    {
        var legacy = JsonSerializer.Deserialize<FishingOptions>("{}")!;
        Assert.That(PostBiteSearch.IsEnabled(legacy), Is.False);
        var enabled = legacy with { EarlyFishAfterBite = true };
        Assert.That(PostBiteSearch.IsEnabled(enabled), Is.True);
        Assert.That(PostBiteSearch.IsEnabled(enabled with { AutoPatrol = false }), Is.False);
        Assert.That(PostBiteSearch.IsEnabled(enabled with { AutoFind = false }), Is.False);
        Assert.That(PostBiteSearch.IsEnabled(enabled with { Cast = false }), Is.False);
        Assert.That(PostBiteSearch.IsEnabled(enabled with { Reel = false }), Is.False);
    }

    [Test]
    public void PostBiteSearchCanSelectAFishAtTheBiteMarkerAndWaitForTab()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = 0 });
        var biteMarker = new FishingPoint(500, 450, 0);
        var tensor = new DenseTensor<float>(new[] { 1, 3, 6 });
        AddBox(0, (int)biteMarker.X, .98f, 0);
        AddBox(1, 690, .90f, 0);
        AddBox(2, 500, .91f, 1);
        var frame = new CapturedFrame(1, 1920, 1080, default);

        var detections = YoloModel.DecodeFish(frame, tensor, 1, 0, 0, .5f, null, null, includeBoxes: true,
            searchRegion: WindowRegion.Full, overlapThreshold: 45, includeFishCandidates: true);
        Assert.That(detections.Fish, Is.EqualTo(biteMarker));
        Assert.That(detections.Float, Is.EqualTo(new FishingPoint(500, 450, 1)));
        Assert.That(detections.FishCandidates!.Count, Is.EqualTo(2));
        var now = TimeSpan.FromSeconds(1);
        Assert.That(search.ObserveFish(true, detections.Fish, now), Is.Zero);
        Assert.That(search.DestinationAtTab(now), Is.EqualTo(PostBiteDestination.Advance));

        void AddBox(int index, int x, float score, int label)
        {
            tensor[0, index, 0] = x - 20;
            tensor[0, index, 1] = 430;
            tensor[0, index, 2] = x + 20;
            tensor[0, index, 3] = 470;
            tensor[0, index, 4] = score;
            tensor[0, index, 5] = label;
        }
    }

    [Test]
    public void PostBiteFishWorkerAcceptsTheFirstNewFrameFromTheSameTarget()
    {
        var biteFrame = new CapturedFrame(1, 1, 1, default, Window: 10, ProcessId: 20);
        const long detectedAt = 10;
        var scan = new PostBiteFishScan(biteFrame, detectedAt, new());
        var frame = biteFrame with { Sequence = 2, CapturedAtTimestamp = detectedAt };
        Assert.That(scan.CanScan(frame, detectedAt - 1), Is.False);
        Assert.That(scan.CanScan(frame, detectedAt), Is.True);
        Assert.That(scan.CanScan(frame with { CapturedAtTimestamp = detectedAt - 1 }, detectedAt), Is.False);
        Assert.That(scan.CanScan(frame with { Window = 11 }, detectedAt), Is.False);
        Assert.That(scan.CanScan(frame with { ProcessId = 21 }, detectedAt), Is.False);
        Assert.That(scan.CanScan(frame with { Sequence = biteFrame.Sequence }, detectedAt), Is.False);
    }

    [Test]
    public void PostBiteFishWorkerStartsWithoutAnotherReelRequestAndKeepsTheExactFrame()
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancellation = new CancellationTokenSource();
        using var releaseNext = new ManualResetEventSlim();
        var timing = new TaskCompletionSource<PostBiteFishTiming>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstThread = 0;
        var calls = 0;
        var eligibleAt = long.MaxValue;
        using var fish = new FishingFishWorker((frame, request) =>
        {
            if (frame.CapturedAtTimestamp < Volatile.Read(ref eligibleAt))
                return new(default, true);
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstThread = Environment.CurrentManagedThreadId;
                Assert.That(request.SearchRegion, Is.EqualTo(WindowRegion.Full));
            }
            else if (!releaseNext.Wait(TimeSpan.FromSeconds(4)))
                throw new TimeoutException("Test did not release the next fish inference.");
            else
                Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(firstThread));

            return new(new FishingDetections(new FishingPoint(frame.Sequence, 0, 0), null, null), true);
        }, cancellation.Token, value => timing.TrySetResult(value));
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), false, cancellation.Token);
        capture.Start(new WindowIdentity("target", "test.exe", ""));
        detector.Submit(new FishingDetectionRequest { Stage = FishingStage.Bite });
        Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
        var bite = detector.Latest!.Frame;
        var detectedAt = Stopwatch.GetTimestamp();

        try
        {
            var scan = new PostBiteFishScan(bite, detectedAt, new() { DetectFish = true, SearchRegion = WindowRegion.Full });
            Volatile.Write(ref eligibleAt, detectedAt);
            fish.BeginPostBite(scan);
            var timed = timing.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            Assert.That(timed.Started, Is.GreaterThanOrEqualTo(timed.FrameCaptured));
            Assert.That(timed.Finished, Is.GreaterThanOrEqualTo(timed.Started));
            Assert.That(timed.Scanned, Is.True);
            Assert.That(firstThread, Is.Not.EqualTo(Environment.CurrentManagedThreadId));
            Assert.That(SpinWait.SpinUntil(() => fish.EarlyScan?.Latest?.PostBiteFishFound == true, 2000), Is.True);
            var snapshot = fish.EarlyScan!.Latest!;
            Assert.That(snapshot.Stage, Is.EqualTo(FishingStage.Reel),
                "the detector advances without a new request from the main loop");
            Assert.That(snapshot.FrameSequence, Is.EqualTo(timed.FrameSequence));
            Assert.That(snapshot.Frame.Sequence, Is.EqualTo(snapshot.FrameSequence));
            Assert.That(snapshot.Observation.Fish?.X, Is.EqualTo(snapshot.FrameSequence));
            Assert.That(snapshot.PostBiteFishFound, Is.True);
            Assert.That(snapshot.PostBiteFishScanDeferred, Is.False);
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref calls) >= 2, 2000), Is.True);
        }
        finally
        {
            releaseNext.Set();
            cancellation.Cancel();
        }
    }

    [Test]
    public void PostBiteTimingKeepsTheFirstObservedFrameWhileAnOlderInferenceIsPending()
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var olderJob = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTiming = new TaskCompletionSource<PostBiteFishTiming>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        using var fish = new FishingFishWorker((frame, _) =>
        {
            if (olderJob.TrySetResult(frame.Sequence) && !release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test did not release the older inference.");
            return new(default, true);
        }, cancel.Token, timing =>
        {
            Interlocked.Increment(ref reports);
            firstTiming.TrySetResult(timing);
        });
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), false, cancel.Token);
        try
        {
            detector.Submit(new() { Stage = FishingStage.Bite, BackgroundInference = true, DetectFish = true });
            capture.Start(new WindowIdentity("target", "test.exe", ""));
            var olderFrame = olderJob.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
            var scan = new PostBiteFishScan(detector.Latest!.Frame, Stopwatch.GetTimestamp(), new());
            fish.BeginPostBite(scan);
            Assert.That(SpinWait.SpinUntil(() => detector.Latest is { } snapshot &&
                ReferenceEquals(snapshot.PostBiteScan, scan) && snapshot.Frame.CapturedAtTimestamp >= scan.DetectedAt,
                2000), Is.True);
            var lastSeenBeforeRelease = detector.Latest!.FrameSequence;
            Assert.That(firstTiming.Task.IsCompleted, Is.False);

            release.Set();
            var timed = firstTiming.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Multiple(() =>
            {
                Assert.That(timed.PendingFrameSequence, Is.EqualTo(olderFrame));
                Assert.That(timed.FirstFrameSequence, Is.InRange(olderFrame + 1, lastSeenBeforeRelease));
                Assert.That(timed.FrameSequence, Is.GreaterThan(lastSeenBeforeRelease));
                Assert.That(timed.FirstFrameCaptured, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
                Assert.That(timed.FirstFrameSeen, Is.GreaterThanOrEqualTo(timed.FirstFrameCaptured));
                Assert.That(timed.FrameCaptured, Is.GreaterThan(timed.FirstFrameCaptured));
                Assert.That(timed.Submitted, Is.GreaterThanOrEqualTo(timed.FrameCaptured));
                Assert.That(timed.Submitted, Is.GreaterThanOrEqualTo(timed.FirstFrameSeen));
                Assert.That(timed.Started, Is.GreaterThanOrEqualTo(timed.Submitted));
                Assert.That(timed.Finished, Is.GreaterThanOrEqualTo(timed.Started));
            });
            Assert.That(SpinWait.SpinUntil(() => scan.Latest?.FrameSequence > timed.FrameSequence, 2000), Is.True);
            detector.Dispose();
            Assert.That(reports, Is.EqualTo(1));
        }
        finally
        {
            release.Set();
            cancel.Cancel();
        }
    }

    [TestCase(864, 1)]
    [TestCase(1056, -1)]
    [TestCase(null, 0)]
    public void PostBiteViewMovesOnItsOwnWithoutAnotherMainLoopRequest(int? fishX, int turnSign)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var fish = new FishingFishWorker((_, _) => new(
            new FishingDetections(fishX is { } x ? new FishingPoint(x, 0, 0) : null, null, null), true), cancel.Token);
        var options = new FishingOptions();
        using var detector = new FishingDetectionLoop(capture, fish, null, null, options.WhiteLine, new(), false, cancel.Token);
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        var movement = new TaskCompletionSource<(int X, int Y, int Thread)>();
        using var camera = new PostBiteViewWorker(options, fish, motion, gate, () => capture.Latest.Frame,
            _ => true, () => true, (_, x, y) =>
            {
                movement.TrySetResult((x, y, Environment.CurrentManagedThreadId));
                return true;
            },
            8, cancel.Token, () => { });
        capture.Start(new WindowIdentity("target", "test.exe", ""));
        var request = new FishingDetectionRequest { Stage = FishingStage.Bite, BackgroundInference = true, DetectFish = true };
        detector.Submit(request);
        Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
        var bite = detector.Latest!.Frame;
        Assert.That(detector.Latest!.Detections.Fish, Is.Null);
        Assert.That(movement.Task.IsCompleted, Is.False);
        var detectedAt = Stopwatch.GetTimestamp();
        var mainThread = Environment.CurrentManagedThreadId;
        camera.Begin(bite, detectedAt, request with { DetectFish = true, SearchRegion = WindowRegion.Full });
        var moved = movement.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        var scan = fish.EarlyScan!;
        Assert.That(scan.Latest!.Frame.CapturedAtTimestamp, Is.GreaterThanOrEqualTo(detectedAt));
        Assert.That(moved.Thread, Is.Not.EqualTo(mainThread));
        if (fishX.HasValue)
            Assert.That((Math.Sign(moved.X), moved.Y), Is.EqualTo((turnSign, 0)));
        else
        {
            Assert.That((moved.X, moved.Y), Is.EqualTo((0, PostBiteViewWorker.PatrolViewDown(options))));
            Assert.That(SpinWait.SpinUntil(() => fish.EarlyScan?.WhiteLineRadius == options.WhiteLine.OuterRadius, 2000),
                Is.True, "the camera requests white-line detection after lowering the view");
        }
    }

    [Test]
    public void PostBiteWhiteLineKeepsSteeringAndStopsAtAlignmentWhileFishInferenceIsBlocked()
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var fishStarted = new ManualResetEventSlim();
        using var releaseFish = new ManualResetEventSlim();
        var fishFrame = 0L;
        var calls = 0;
        using var fish = new FishingFishWorker((frame, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                Volatile.Write(ref fishFrame, frame.Sequence);
                fishStarted.Set();
                if (!releaseFish.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Test did not release fish inference.");
            }
            return new(default, true);
        }, cancel.Token);
        var options = new FishingOptions();
        var angle = 132;
        var turns = 0;
        using var detector = new FishingDetectionLoop(capture, fish, null, null, options.WhiteLine, new(), false,
            cancel.Token, (_, _) => new WhiteLineSample(Volatile.Read(ref angle), true));
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        using var camera = new PostBiteViewWorker(options, fish, motion, gate, () => capture.Latest.Frame,
            _ => true, () => true, (_, x, _) =>
            {
                if (x < 0) Interlocked.Increment(ref turns);
                return true;
            }, 8, cancel.Token, () => { });
        capture.Start(new WindowIdentity("target", "test.exe", ""));
        var request = new FishingDetectionRequest { Stage = FishingStage.Bite };
        detector.Submit(request);
        Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
        camera.Begin(detector.Latest!.Frame, Stopwatch.GetTimestamp() - Stopwatch.Frequency,
            request with { DetectFish = true });
        try
        {
            Assert.That(fishStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);
            var scan = fish.EarlyScan!;
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref turns) >= 2, 2000), Is.True);
            Assert.That(scan.LatestLine?.Frame.Sequence, Is.GreaterThan(fishFrame));
            Assert.That(detector.Latest!.FrameSequence, Is.GreaterThanOrEqualTo(fishFrame),
                "control snapshots must continue while fish inference is blocked");
            Volatile.Write(ref angle, 150);
            Assert.That(SpinWait.SpinUntil(() => scan.LatestLine is { Line.Angle: 150 } && motion.IsStopped, 2000), Is.True);
            Assert.That(scan.Latest!.FrameSequence, Is.LessThan(fishFrame));
            var stopped = Volatile.Read(ref turns);
            Thread.Sleep(60);
            Assert.That(Volatile.Read(ref turns), Is.EqualTo(stopped));
        }
        finally
        {
            releaseFish.Set();
            cancel.Cancel();
        }
    }

    [TestCase(null, false)]
    [TestCase(null, true)]
    [TestCase(960d, false)]
    [TestCase(576d, false)]
    [TestCase(1344d, false)]
    public void PostBiteViewHandsOffOnTheFirstEffectiveTab(double? fishX, bool lockLine)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var fish = new FishingFishWorker((_, _) => new(default, true), CancellationToken.None);
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        var bite = new CapturedFrame(1, 1, 1, default, 10, 20);
        var turns = 0;
        var options = new FishingOptions { RangeDwell = 0, WhiteLine = new(ResumeFrom: 137, ResumeTo: 150) };
        using var camera = new PostBiteViewWorker(options, fish, motion, gate, () => bite, _ => true,
            () => true, (_, x, _) =>
            {
                if (x != 0) Interlocked.Increment(ref turns);
                return true;
            }, 8, CancellationToken.None, () => { });
        camera.Begin(bite, Stopwatch.GetTimestamp(), new());
        Assert.That(SpinWait.SpinUntil(() => fish.EarlyScan is not null, 2000), Is.True);
        var scan = fish.EarlyScan!;
        PublishPostBiteFrame(scan, bite, 2, FishingStage.Reel, tool: false);
        Assert.That(SpinWait.SpinUntil(() => scan.WhiteLineRadius == options.WhiteLine.OuterRadius, 2000), Is.True);
        PublishPostBiteFrame(scan, bite, 3, FishingStage.Reel, tool: false, line: new(132, true));
        Assert.That(SpinWait.SpinUntil(() => scan.WhiteLineRadius > options.WhiteLine.OuterRadius, 2000), Is.True);
        Thread.Sleep(420);
        PublishPostBiteFrame(scan, bite, 4, FishingStage.Reel, tool: false, line: new(132, true));
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref turns) >= 2, 2000), Is.True);
        if (lockLine)
        {
            PublishPostBiteFrame(scan, bite, 5, FishingStage.Reel, tool: false, line: new(144, false));
            Assert.That(SpinWait.SpinUntil(() => camera.Phase == "等待 Tab 恢复" && motion.IsStopped, 2000), Is.True);
        }
        var cycle = new FishingCycle(options);
        cycle.Tick(new(null, null, Bite: true, Tool: false, RedLine: false), TimeSpan.Zero);
        var tab = PublishPostBiteFrame(scan, bite, 6, FishingStage.Reel, tool: true,
            line: lockLine ? null : new(132, true), fishX: fishX, publish: false);
        cycle.Tick(tab.Observation, TimeSpan.FromMilliseconds(500));
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Reel), "an early Tab is not a reel transition");
        Assert.That(camera.Active, Is.True);
        var actions = cycle.Tick(tab.Observation, TimeSpan.FromSeconds(2));
        Assert.That(actions, Is.EqualTo(new[] { new FishingAction(ActionKind.ReleaseLeft, ReelOnly: true) }));

        var (result, prepared, patrol) = camera.FinishReel(tab, cycle.LastTransition?.Reason);
        Assert.That(result, Is.EqualTo(fishX switch
        {
            null => PostBiteDestination.Search,
            576d or 1344d => PostBiteDestination.Advance,
            _ => PostBiteDestination.Align
        }));
        Assert.That(motion.IsStopped && !camera.Active && fish.EarlyScan is null, Is.True);
        if (lockLine)
        {
            Assert.That(prepared, Is.True);
            Assert.That(patrol, Is.Not.Null);
            Assert.That(patrol!.HasLineLock, Is.True);
            Assert.That(patrol.Radius, Is.EqualTo(options.WhiteLine.OuterRadius + options.WhiteLine.RadiusGrowth));
            Assert.That(patrol.Update(null, TimeSpan.Zero, false, options.LineTurn).Turn, Is.False,
                "the first formal patrol miss must not restart the camera");
            var follow = patrol.Update(new(144, false), TimeSpan.FromMilliseconds(50), false, options.LineTurn);
            Assert.That(follow.Keys, Is.Not.EqualTo(MovementKeys.None));
            Assert.That(follow.Turn, Is.False);
        }
        else
            Assert.That(patrol, Is.Null);

        if (result is PostBiteDestination.Align or PostBiteDestination.Advance)
        {
            cycle.AlignAfterBite(TimeSpan.FromSeconds(2), result == PostBiteDestination.Advance ? 200 : null);
            Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align), "do not repeat the normal Search confirmation window");
            if (result == PostBiteDestination.Advance)
            {
                var side = fishX == 576 ? MovementKeys.Left : MovementKeys.Right;
                var fishFrame = tab.Observation with { Tool = false };
                Assert.That(cycle.Tick(fishFrame, TimeSpan.FromMilliseconds(2033)).Single(), Is.EqualTo(
                    new FishingAction(ActionKind.AdjustPosition) { Keys = MovementKeys.Forward | side, HoldMilliseconds = 200 }));
                var shifted = fishFrame with { Fish = new(960, 450, 0) };
                Assert.That(cycle.Tick(shifted, TimeSpan.FromMilliseconds(2350)).Single().Kind, Is.EqualTo(ActionKind.Move));
                Assert.That(cycle.Tick(fishFrame, TimeSpan.FromMilliseconds(2400)).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
            }
        }
        var priorTurns = Volatile.Read(ref turns);
        var late = PublishPostBiteFrame(scan, bite, 7, FishingStage.Reel, tool: true, fishX: 960);
        Thread.Sleep(60);
        Assert.That(Volatile.Read(ref turns), Is.EqualTo(priorTurns));
        Assert.That(camera.FinishReel(late, FishingTransitionReason.ToolVisible).Destination,
            Is.EqualTo(PostBiteDestination.Original));
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public void PostBiteViewRejectsLateFishOrAnUnconfirmedReelEnd(bool tool, bool timedOut)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var fish = new FishingFishWorker((_, _) => new(default, true), CancellationToken.None);
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        var bite = new CapturedFrame(1, 1, 1, default, 10, 20);
        using var camera = new PostBiteViewWorker(new() { RangeDwell = 0 }, fish, motion, gate, () => bite,
            _ => true, () => true, (_, _, _) => true, 8, CancellationToken.None, () => { });
        camera.Begin(bite, Stopwatch.GetTimestamp(), new());
        Assert.That(SpinWait.SpinUntil(() => fish.EarlyScan is not null, 2000), Is.True);
        var scan = fish.EarlyScan!;
        var tab = PublishPostBiteFrame(scan, bite, 2, FishingStage.Reel, tool, publish: false);
        PublishPostBiteFrame(scan, bite, 3, FishingStage.Reel, tool: false, fishX: 576);
        Assert.That(SpinWait.SpinUntil(() => camera.Phase == "等待 Tab 恢复", 500), Is.True);

        var result = camera.FinishReel(tab, timedOut ? FishingTransitionReason.ReelTimeout : FishingTransitionReason.ToolVisible);
        Assert.That(result.Destination, Is.EqualTo(tool && !timedOut ? PostBiteDestination.Search : PostBiteDestination.Original));
        Assert.That(motion.IsStopped && !camera.Active && fish.EarlyScan is null, Is.True);
    }

    [TestCase("focus")]
    [TestCase("target")]
    [TestCase("cancel")]
    [TestCase("dialog")]
    public void PostBiteViewDropsItsRoundWhenInputIsNoLongerSafe(string cause)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var fish = new FishingFishWorker((_, _) => new(default, true), cancel.Token);
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        var bite = new CapturedFrame(1, 1, 1, default, 10, 20);
        var live = bite;
        var foreground = true;
        var turns = 0;
        using var camera = new PostBiteViewWorker(new(), fish, motion, gate, () => Volatile.Read(ref live),
            _ => Volatile.Read(ref foreground), () => true, (_, x, _) =>
            {
                if (x < 0) Interlocked.Increment(ref turns);
                return true;
            }, 8, cancel.Token, () => { });
        camera.Begin(bite, Stopwatch.GetTimestamp(), new());
        Assert.That(SpinWait.SpinUntil(() => fish.EarlyScan is not null, 2000), Is.True);
        var scan = fish.EarlyScan!;
        PublishPostBiteFrame(scan, bite, 2, FishingStage.Reel, tool: false);
        Assert.That(SpinWait.SpinUntil(() => scan.WhiteLineRadius is not null, 2000), Is.True);
        var initialRadius = scan.WhiteLineRadius;
        PublishPostBiteFrame(scan, bite, 3, FishingStage.Reel, tool: false, line: new(132, true));
        Assert.That(SpinWait.SpinUntil(() => scan.WhiteLineRadius > initialRadius, 2000), Is.True);
        Thread.Sleep(420);
        PublishPostBiteFrame(scan, bite, 4, FishingStage.Reel, tool: false, line: new(132, true));
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref turns) >= 2, 2000), Is.True);
        if (cause == "dialog")
        {
            Assert.That(camera.ClickWithoutTurning(() =>
            {
                Assert.That(motion.IsStopped, Is.True);
                var duringClick = PublishPostBiteFrame(scan, bite, 5, FishingStage.Reel, tool: false, fishX: 960);
                Volatile.Write(ref live, duringClick.Frame);
                return true;
            }), Is.True);
            var afterClick = Volatile.Read(ref turns);
            Thread.Sleep(60);
            Assert.That(camera.Active && motion.IsStopped, Is.True);
            Assert.That(Volatile.Read(ref turns), Is.EqualTo(afterClick));
            return;
        }
        if (cause == "focus")
            Volatile.Write(ref foreground, false);
        else if (cause == "target")
            Volatile.Write(ref live, bite with { Window = 11 });
        else
            cancel.Cancel();
        Assert.That(SpinWait.SpinUntil(() => !camera.Active && motion.IsStopped && fish.EarlyScan is null, 2000), Is.True);
        var stoppedAt = Volatile.Read(ref turns);
        var tab = PublishPostBiteFrame(scan, bite, 5, FishingStage.Reel, tool: true, fishX: 576);
        Assert.That(camera.FinishReel(tab, FishingTransitionReason.ToolVisible).Destination,
            Is.EqualTo(PostBiteDestination.Original));
        Thread.Sleep(60);
        Assert.That(Volatile.Read(ref turns), Is.EqualTo(stoppedAt));
    }

    private static FishingDetectionSnapshot PublishPostBiteFrame(PostBiteFishScan scan, CapturedFrame bite,
        long sequence, FishingStage stage, bool tool, WhiteLineSample? line = null, double? fishX = null,
        bool publish = true)
    {
        var now = Stopwatch.GetTimestamp();
        var frame = bite with { Sequence = sequence, CapturedAtTimestamp = now };
        FishingPoint? fish = fishX is { } x ? new FishingPoint(x, 0, 0) : null;
        var snapshot = new FishingDetectionSnapshot(sequence, now, TimeSpan.Zero, frame,
            new FishingDetections(fish, null, null), line, null, new FishingFrame(fish, null, false, tool, false),
            null, null, true, null, null, TimeSpan.Zero, null, TimeSpan.Zero, null)
        {
            Stage = stage,
            PostBiteScan = scan,
            PostBiteFishFound = fish.HasValue,
            PostBiteWhiteLineScanned = line.HasValue
        };
        if (publish)
            scan.Publish(snapshot);
        return snapshot;
    }

    [Test]
    public void PostBiteFishWorkerDropsCanceledInferenceAndUsesTheSameThreadForNormalFrames()
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancellation = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var timings = 0;
        var earlyThread = 0;
        var ordinaryThread = 0;
        using var fish = new FishingFishWorker((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                earlyThread = Environment.CurrentManagedThreadId;
                started.Set();
                if (!release.Wait(TimeSpan.FromSeconds(4)))
                    throw new TimeoutException("Test did not release the canceled fish inference.");
            }
            else
                ordinaryThread = Environment.CurrentManagedThreadId;
            return new(default, true);
        }, cancellation.Token, _ => Interlocked.Increment(ref timings));
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), false, cancellation.Token);
        capture.Start(new WindowIdentity("target", "test.exe", ""));
        detector.Submit(new() { Stage = FishingStage.Bite });
        Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
        var frame = detector.Latest!.Frame;

        try
        {
            fish.BeginPostBite(new(frame, Stopwatch.GetTimestamp() - Stopwatch.Frequency, new()));
            var canceledWhileRunning = fish.EarlyScan!;
            Assert.That(started.Wait(TimeSpan.FromSeconds(2)), Is.True);
            fish.EndPostBite();
            detector.Submit(new() { Stage = FishingStage.Search });
            release.Set();

            Assert.That(fish.DetectAsync(frame, new()).WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter().GetResult().Scanned, Is.True);
            Assert.That(canceledWhileRunning.Latest, Is.Null);
            Assert.That(ordinaryThread, Is.EqualTo(earlyThread));
            Assert.That(timings, Is.Zero, "a canceled early inference must not publish or log a result");
        }
        finally
        {
            release.Set();
        }
    }

    [Test]
    public void BackgroundTabKeepsTheLastAlignmentEvenWhenTheNextFishInferenceIsBlocked()
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        using var nextFishStarted = new ManualResetEventSlim();
        var calls = 0;
        var tabVisible = 0;
        using var fish = new FishingFishWorker((_, _) =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                nextFishStarted.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Test did not release the next fish inference.");
                return new(default, true);
            }
            return new(new FishingDetections(new(576, 0, 0), null, null), true);
        }, cancel.Token);
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), false, cancel.Token,
            observeCues: (_, stage) => new(null, null, false,
                stage == FishingStage.Reel && Volatile.Read(ref tabVisible) == 1, false));
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        using var camera = new PostBiteViewWorker(new() { RangeDwell = 0 }, fish, motion, gate, () => capture.Latest.Frame,
            _ => true, () => true, (_, _, _) => true, 8, cancel.Token, () => { });
        try
        {
            capture.Start(new WindowIdentity("target", "test.exe", ""));
            detector.Submit(new() { Stage = FishingStage.Bite });
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Stage == FishingStage.Bite, 2000), Is.True);
            camera.Begin(detector.Latest!.Frame, Stopwatch.GetTimestamp() - Stopwatch.Frequency, new(),
                () => TimeSpan.FromSeconds(2));
            Assert.That(SpinWait.SpinUntil(() => camera.Phase == "等待 Tab 恢复", 2000), Is.True);
            Assert.That(nextFishStarted.Wait(100), Is.True);
            Volatile.Write(ref tabVisible, 1);
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Observation.Tool == true, 200), Is.True);
            var tab = detector.Latest!;
            Assert.That(tab.PostBiteFishFound, Is.Null);
            Assert.That(camera.FinishReel(tab, FishingTransitionReason.ToolVisible).Destination,
                Is.EqualTo(PostBiteDestination.Advance));
        }
        finally
        {
            release.Set();
            cancel.Cancel();
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task EnteringBiteDetachesInFlightDragInferenceOnlyWithTheOptionEnabled(bool enabled)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fish = new FishingFishWorker((_, request) =>
        {
            if (request.Stage == FishingStage.Drag)
            {
                started.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Test did not release drag inference.");
            }
            return new(default, true);
        }, cancel.Token);
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), false, cancel.Token,
            observeCues: (_, stage) => new(null, null, stage == FishingStage.Bite, false, false),
            allowBackgroundInference: enabled);
        try
        {
            detector.Submit(new() { Stage = FishingStage.Drag, DetectFish = true });
            capture.Start(new WindowIdentity("target", "test.exe", ""));
            Assert.That(started.Wait(2000), Is.True);
            detector.Submit(new() { Stage = FishingStage.Bite, DetectFish = true, BackgroundInference = enabled });
            var snapshot = await detector.WaitAsync(-1, TimeSpan.FromMilliseconds(500), cancel.Token);
            if (enabled)
                Assert.That(snapshot?.Observation.Bite, Is.True);
            else
            {
                Assert.That(snapshot, Is.Null);
                release.Set();
                snapshot = await detector.WaitAsync(-1, TimeSpan.FromSeconds(2), cancel.Token);
                if (snapshot?.Stage == FishingStage.Drag)
                    snapshot = await detector.WaitAsync(snapshot.FrameSequence, TimeSpan.FromSeconds(2), cancel.Token);
                Assert.That(snapshot?.Observation.Bite, Is.True);
            }
        }
        finally
        {
            release.Set();
            cancel.Cancel();
        }
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void BackgroundModelsDoNotBlockBiteOrTheFirstEffectiveTab(bool blockFish, bool useCoast)
    {
        using var capture = new SharedCapture(new PostBiteTestCapture());
        using var cancel = new CancellationTokenSource();
        using var fishStarted = new ManualResetEventSlim();
        using var patrolStarted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cues = 0;
        var moves = 0;
        var lineCalls = 0;
        var coastCalls = 0;
        void WaitForRelease()
        {
            if (!release.Wait(TimeSpan.FromSeconds(6)))
                throw new TimeoutException("Test did not release background inference.");
        }
        using var fish = new FishingFishWorker((_, _) =>
        {
            fishStarted.Set();
            if (blockFish) WaitForRelease();
            return new(new FishingDetections(new(576, 0, 0), null, null), true);
        }, cancel.Token);
        using var detector = new FishingDetectionLoop(capture, fish, null, null, new(), new(), useCoast, cancel.Token,
            findWhiteLine: (_, _) =>
            {
                Interlocked.Increment(ref lineCalls);
                patrolStarted.Set();
                if (!blockFish) WaitForRelease();
                return new(132, true);
            },
            findCoastline: _ =>
            {
                Interlocked.Increment(ref coastCalls);
                patrolStarted.Set();
                if (!blockFish) WaitForRelease();
                return null;
            },
            observeCues: (_, stage) => new(null, null, Volatile.Read(ref cues) == 1 && stage == FishingStage.Bite,
                Volatile.Read(ref cues) == 2 && stage == FishingStage.Reel, false));
        var gate = new InputActionGate();
        using var motion = new MouseMotionController(8, gate);
        using var camera = new PostBiteViewWorker(new(), fish, motion, gate, () => capture.Latest.Frame,
            _ => true, () => true, (_, _, _) => { Interlocked.Increment(ref moves); return true; },
            8, cancel.Token, () => { });
        try
        {
            capture.Start(new WindowIdentity("target", "test.exe", ""));
            var request = new FishingDetectionRequest
            {
                Stage = FishingStage.Bite, BackgroundInference = true, DetectFish = true,
                DetectLine = !useCoast, DetectCoast = useCoast
            };
            detector.Submit(request);
            Assert.That(fishStarted.Wait(1500) && patrolStarted.Wait(1500), Is.True);
            Assert.That(useCoast ? lineCalls : coastCalls, Is.Zero);
            Assert.That(detector.Latest!.Detections.Fish, Is.Null);
            Assert.That(Volatile.Read(ref moves), Is.Zero);

            Volatile.Write(ref cues, 1);
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Observation.Bite == true, 600), Is.True);
            var bite = detector.Latest!;
            camera.Begin(bite.Frame, bite.CapturedAt, request, () => TimeSpan.FromSeconds(2));
            var scan = fish.EarlyScan!;
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.PostBiteScan == scan, 600), Is.True);
            Volatile.Write(ref cues, 2);
            Assert.That(SpinWait.SpinUntil(() => detector.Latest?.Observation.Tool == true, 600), Is.True);
            var tab = detector.Latest!;
            Assert.That(scan.Tab, Is.SameAs(tab));
            Assert.That(scan.Latest, Is.Null);
            Assert.That(camera.FinishReel(tab, FishingTransitionReason.ToolVisible).Destination,
                Is.EqualTo(PostBiteDestination.Search));
            release.Set();
            Assert.That(camera.Active, Is.False);
            Assert.That(Volatile.Read(ref moves), Is.Zero);
            Assert.That(scan.Latest, Is.Null);
        }
        finally
        {
            release.Set();
            cancel.Cancel();
        }
    }

    private sealed class PostBiteTestCapture : IWindowCapture
    {
        private readonly byte[] pixels = new byte[4];

        public IReadOnlyList<WindowIdentity> ListWindows() => [];

        public CaptureResult Capture(WindowIdentity target) => new(new CapturedFrame(0, 1, 1, pixels, 10, 20), null);
    }

    [Test]
    public void PostBiteSearchHandsOffToPatrolWhenTabBeatsTheFirstFishScan()
    {
        var biteAt = TimeSpan.FromSeconds(4);
        var options = new FishingOptions { RangeDwell = 0 };
        var cycle = new FishingCycle(options);
        var actions = cycle.Tick(new(null, null, Bite: true, Tool: false, RedLine: false), biteAt);
        Assert.That(actions, Is.EqualTo(new[] { new FishingAction(ActionKind.PressLeft, ReelOnly: true) }));
        var search = new PostBiteSearch((0, 0), options);
        var earlyTab = biteAt + TimeSpan.FromMilliseconds(400);
        actions = cycle.Tick(new(null, null, Bite: false, Tool: true, RedLine: false, NewCatch: true), earlyTab);
        Assert.That(actions, Is.EqualTo(new[] { new FishingAction(ActionKind.ReleaseLeft, ReelOnly: true) }));
        Assert.That(cycle.LastTransition?.Reason, Is.EqualTo(FishingTransitionReason.NewCatch));
        Assert.That(search.ShouldPrepareView(null, canMove: true), Is.False);
        Assert.That(search.DestinationAtTab(earlyTab), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.TakeWhiteLinePatrol(), Is.Null);
    }

    [Test]
    public void PostBiteSearchTurnsForWhiteLineUsingTheConfiguredWindow()
    {
        var options = new FishingOptions { WhiteLine = new(ResumeFrom: 140, ResumeTo: 154) };
        var search = new PostBiteSearch((0, 0), options);
        var now = TimeSpan.FromSeconds(1);
        Assert.That(search.ObserveWhiteLine(null, null, now), Is.Zero);
        search.ObserveFish(false, null, now);
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, null, now), Is.Negative,
            "an initial miss starts sweeping immediately");
        Assert.That(search.WhiteLineRadius, Is.EqualTo(options.WhiteLine.OuterRadius + options.WhiteLine.RadiusGrowth));
        now += TimeSpan.FromMilliseconds(400);
        Assert.That(search.ObserveWhiteLine(false, new(155, true), now), Is.Negative,
            "use the configured window rather than the default");
        Assert.That(search.DestinationAtTab(now), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.TakeWhiteLinePatrol(), Is.Null);

        var next = now + TimeSpan.FromMilliseconds(33);
        search.ObserveFish(false, null, next);
        Assert.That(search.ObserveWhiteLine(false, new(154, true), next), Is.Zero);
        Assert.That(search.WhiteLineAligned, Is.True);
        search.ObserveFish(false, null, next);
        Assert.That(search.HoldingWhiteLine, Is.True, "a no-fish result should not clear the camera hold");
        Assert.That(search.ObserveWhiteLine(false, new(140, true), next), Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PostBiteSearchUsesPatrolTimingDirectionAndDecay(bool innerRing)
    {
        var lineOptions = new WhiteLineOptions(InnerRing: innerRing, TurnDecayPercent: 60);
        var options = new FishingOptions { WhiteLine = lineOptions, LineTurn = 500 };
        var search = new PostBiteSearch((0, 0), options);
        var patrol = new WhiteLinePatrol(lineOptions);
        search.MarkViewPrepared();

        var samples = new (int Milliseconds, WhiteLineSample? Line)[]
        {
            (0, null), (399, null), (400, null), (433, new(166, true)),
            (466, null), (499, new(150, true)), (532, null), (931, null), (932, null)
        };
        foreach (var (milliseconds, line) in samples)
        {
            var now = TimeSpan.FromMilliseconds(milliseconds);
            var decision = patrol.Update(line, now, false, options.LineTurn,
                requireResumeWindow: true, searchOnFirstMiss: true);
            var expectedTurn = !decision.Turn ? 0 : decision.TurnLeft ? -decision.TurnAmount : decision.TurnAmount;
            Assert.That(search.ObserveWhiteLine(false, line, now), Is.EqualTo(expectedTurn),
                $"camera turn at {milliseconds} ms");
            Assert.That(search.WhiteLineRadius, Is.EqualTo(patrol.Radius), $"search radius at {milliseconds} ms");
        }
    }

    [Test]
    public void PostBiteSearchKeepsCameraStillThroughBriefWhiteLineMissesWithoutEnteringPatrol()
    {
        var options = new FishingOptions();
        var search = new PostBiteSearch((0, 0), options);
        search.MarkViewPrepared();
        Assert.That(Scan(0, new(165, true)), Is.Zero);

        Assert.That(Scan(33, null), Is.Zero);
        Assert.That(Scan(66, new(169, true)), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);
        Assert.That(search.WhiteLineAligned, Is.False);
        Assert.That(search.WhiteLineRadius, Is.EqualTo(options.WhiteLine.OuterRadius + options.WhiteLine.RadiusGrowth));

        Assert.That(Scan(99, null, scanned: false), Is.Zero);
        Assert.That(Scan(500, null), Is.Zero, "a skipped scan interrupts the observed loss");
        Assert.That(Scan(533, new(133, true)), Is.Zero);
        Assert.That(Scan(930, null), Is.Zero, "a valid sample resets the loss timer");
        Assert.That(Scan(963, new(150, true)), Is.Zero);

        int Scan(int milliseconds, WhiteLineSample? line, bool scanned = true) =>
            search.ObserveWhiteLine(false, line, At(milliseconds), scanned);
        static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    }

    [TestCase(130)]
    [TestCase(168)]
    public void PostBiteSearchHoldsThroughSustainedEdgeJitterAndHandsOffTheLock(int angle)
    {
        var search = new PostBiteSearch((0, 0), new());
        var edge = new WhiteLineSample(angle, true);
        search.MarkViewPrepared();

        Scan(0, edge);
        Assert.That(search.HoldingWhiteLine, Is.False, "the margin only applies after acquiring a strict lock");

        Scan(100, new(150, true));
        Scan(200, edge);
        Scan(500, null);
        Scan(700, edge);
        Scan(1100, edge);
        Assert.That(search.HoldingWhiteLine, Is.True);
        Assert.That(search.CanEnterOnWhiteLine(edge), Is.False);
        Assert.That(search.DestinationAtTab(TimeSpan.FromMilliseconds(1100)), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.TakeWhiteLinePatrol()?.HasLineLock, Is.True);

        void Scan(int milliseconds, WhiteLineSample? line) =>
            Assert.That(search.ObserveWhiteLine(false, line, TimeSpan.FromMilliseconds(milliseconds)), Is.Zero);
    }

    [Test]
    public void PostBiteSearchResumesTurningAfter400MillisecondsWithoutAnAlignedWhiteLine()
    {
        var search = new PostBiteSearch((0, 0), new());
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, new(150, true), TimeSpan.Zero), Is.Zero);
        Assert.That(search.ObserveWhiteLine(false, null, TimeSpan.FromMilliseconds(100)), Is.Zero);
        Assert.That(search.ObserveWhiteLine(false, new(129, true), TimeSpan.FromMilliseconds(499)), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);

        var resumeAt = TimeSpan.FromMilliseconds(500);
        Assert.That(search.ObserveWhiteLine(false, new(129, true), resumeAt), Is.Negative);
        Assert.That(search.HoldingWhiteLine, Is.False);

        var alignedAgainAt = TimeSpan.FromMilliseconds(533);
        Assert.That(search.ObserveWhiteLine(false, new(150, true), alignedAgainAt), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);
    }

    [Test]
    public void PostBiteSearchGivesFishPriorityWhileHoldingWhiteLineForTab()
    {
        var options = new FishingOptions { RangeDwell = 0 };
        var search = new PostBiteSearch((0, 0), options);
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, new(150, true), TimeSpan.Zero), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);

        var next = TimeSpan.FromMilliseconds(33);
        search.ObserveFish(true, new(65 * 19.2, 450, 0), next);
        Assert.That(search.HoldingWhiteLine, Is.False);
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.DestinationAtTab(next), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchGivesFishFoundWhileTurningForWhiteLinePriority()
    {
        var options = new FishingOptions { WhiteLine = new(InnerRing: false), RangeDwell = 0 };
        var search = new PostBiteSearch((0, 0), options);
        var now = TimeSpan.FromSeconds(1);
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, new(120, true), now), Is.Zero);
        now += TimeSpan.FromMilliseconds(400);
        Assert.That(search.ObserveWhiteLine(false, new(120, true), now), Is.Positive);
        search.ObserveFish(true, new(65 * 19.2, 450, 0), now);
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.ObserveWhiteLine(true, new(150, true), now), Is.Zero);
        Assert.That(search.WhiteLineAligned, Is.False);
        Assert.That(search.DestinationAtTab(now), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchAlignsFishFoundDuringThePatrolViewMoveBeforeAdvancing()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = .2 });
        var fish = new FishingPoint(65 * 19.2, 450, 0);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();

        Assert.That(search.ObserveFish(true, fish, TimeSpan.Zero), Is.Zero);
        Assert.That(search.ShouldPrepareView(true, canMove: true), Is.False);
        var alignedAt = TimeSpan.FromMilliseconds(200);
        search.ObserveFish(true, fish, alignedAt);
        Assert.That(search.IsAligned(alignedAt), Is.True);
        Assert.That(search.DestinationAtTab(alignedAt), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchResumesAlignmentWhenTabAppearsOnTheFirstFishFrame()
    {
        var options = new FishingOptions { RightEnd = 70, RangeDwell = .3 };
        var search = new PostBiteSearch((0, 0), options);
        var outside = new FishingPoint(75 * 19.2, 450, 0);
        var inside = new FishingPoint(70 * 19.2, 450, 0);
        Assert.That(search.ObserveFish(true, outside, TimeSpan.Zero), Is.Positive);
        Assert.That(search.DestinationAtTab(TimeSpan.Zero), Is.EqualTo(PostBiteDestination.Align));

        search.ObserveFish(true, inside, TimeSpan.FromMilliseconds(50));
        search.ObserveFish(true, outside, TimeSpan.FromMilliseconds(200));
        search.ObserveFish(true, inside, TimeSpan.FromMilliseconds(250));
        var almostAligned = TimeSpan.FromMilliseconds(549);
        search.ObserveFish(true, inside, almostAligned);
        Assert.That(search.DestinationAtTab(almostAligned), Is.EqualTo(PostBiteDestination.Align));
        var aligned = TimeSpan.FromMilliseconds(550);
        search.ObserveFish(true, inside, aligned);
        Assert.That(search.DestinationAtTab(aligned), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchRestartsAlignmentDwellWhenTheFishChangesSides()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = .15 });
        search.ObserveFish(true, new(576, 450, 0), TimeSpan.Zero);
        var changedAt = TimeSpan.FromMilliseconds(200);
        search.ObserveFish(true, new(1344, 450, 0), changedAt);
        Assert.That(search.DestinationAtTab(changedAt), Is.EqualTo(PostBiteDestination.Align));
        Assert.That(search.DestinationAtTab(changedAt + TimeSpan.FromMilliseconds(150)), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchPreparesCoastPatrolOnlyOnceAndFallsBackOnSustainedFishLoss()
    {
        var search = new PostBiteSearch((0, 0),
            new() { PatrolMethod = PatrolMethod.Coastline });
        Assert.That(search.ShouldPrepareView(null, canMove: true), Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: false), Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.False);
        Assert.That(search.DestinationAtTab(TimeSpan.Zero), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.ViewPrepared, Is.True);

        Assert.That(search.ObserveFish(true, new(1600, 450, 0), TimeSpan.FromMilliseconds(100)), Is.Positive);
        search.MarkAlignmentTurn();
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(200));
        Assert.That(search.DestinationAtTab(TimeSpan.FromMilliseconds(200)), Is.EqualTo(PostBiteDestination.Align));
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(1200));
        Assert.That(search.DestinationAtTab(TimeSpan.FromMilliseconds(1200)), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.ViewPrepared, Is.False, "patrol should re-prepare after an alignment turn");
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.False);
    }

    [Test]
    public void PostBiteSearchStartsWhiteLinePreparationAfter300MillisecondsOfFishMisses()
    {
        var search = new PostBiteSearch((0, 0), new());
        var fish = new FishingPoint(960, 450, 0);
        search.ObserveFish(true, fish, TimeSpan.Zero);
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(10));
        search.ObserveFish(true, fish, TimeSpan.FromMilliseconds(200));
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(210));
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(509));
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.False);
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(510));
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();
        Assert.That(search.ShouldScanWhiteLine, Is.True);
    }

    [Test]
    public void PostBiteSearchDoesNotAdvanceOnMissingOrStaleFishSamples()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = 0 });
        var fish = new FishingPoint(70 * 19.2, 450, 0);
        search.ObserveFish(true, fish, TimeSpan.Zero);
        var missedAt = TimeSpan.FromMilliseconds(100);
        search.ObserveFish(null, null, missedAt);
        Assert.That(search.DestinationAtTab(TimeSpan.FromMilliseconds(299)), Is.EqualTo(PostBiteDestination.Align));
        Assert.That(search.DestinationAtTab(TimeSpan.FromMilliseconds(300)), Is.EqualTo(PostBiteDestination.Search));
    }

    [Test]
    public void PreviewMarkersDefaultToNoneAndSavedSelectionIsRetained()
    {
        var session = new PreviewSession();
        Assert.That(session.PreviewPreferences.Markers, Is.EqualTo(PreviewMarker.None));

        var saved = new PreviewPreferences(Markers: PreviewMarker.OcrRegion);
        session.SavePreviewPreferences(saved);
        Assert.That(session.PreviewPreferences, Is.EqualTo(saved));
    }

    [Test]
    public void FootprintClaimScheduleDefersAnAppointmentMissedAtStartup()
    {
        var appointment = new TimeOnly(5, 30);
        Assert.That(FootprintClaimSchedule.NextOccurrence(
            new DateTime(2026, 12, 19, 5, 29, 59), appointment),
            Is.EqualTo(new DateTime(2026, 12, 19, 5, 30, 0)));
        Assert.That(FootprintClaimSchedule.NextOccurrence(
            new DateTime(2026, 12, 19, 5, 30, 0), appointment),
            Is.EqualTo(new DateTime(2026, 12, 19, 5, 30, 0)));
        Assert.That(FootprintClaimSchedule.NextOccurrence(
            new DateTime(2026, 12, 19, 5, 30, 1), appointment),
            Is.EqualTo(new DateTime(2026, 12, 20, 5, 30, 0)));
        Assert.That(new FishingOptions().FootprintClaimTime, Is.EqualTo(appointment));
    }

    [Test]
    public async Task FootprintClaimSequenceRetriesDailySearchAndUsesTheConfiguredOrder()
    {
        var hits = new FootprintClaimPoint?[] { null, new(501, 62) };
        var hitIndex = 0;
        var events = new List<string>();

        Task<FootprintClaimPoint?> FindDaily(CancellationToken _)
        {
            events.Add("find");
            return Task.FromResult(hits[hitIndex++]);
        }

        Task<bool> TapL(CancellationToken _)
        {
            events.Add("L");
            return Task.FromResult(true);
        }

        bool Click(double x, double y)
        {
            events.Add($"click:{x:0},{y:0}");
            return true;
        }

        Task Delay(TimeSpan duration, CancellationToken _)
        {
            events.Add($"wait:{duration.TotalMilliseconds:0}");
            return Task.CompletedTask;
        }

        await WorkingSession.ExecuteFootprintClaimSequenceAsync(
            FindDaily, TapL, Click, Delay, CancellationToken.None);

        Assert.That(events, Is.EqualTo(new[]
        {
            "find", "L", "wait:1000", "find", "click:501,62", "wait:5000",
            "click:1630,780", "wait:100", "click:1630,780", "wait:1000", "L"
        }));
    }

    [Test]
    public void StaminaTabConfirmationEndsWhenTabAppearsOrTwoSecondsExpire()
    {
        var refillFinishedAt = Stopwatch.GetTimestamp();
        var oneSecondLater = refillFinishedAt + Stopwatch.Frequency;
        var twoSecondsLater = refillFinishedAt + Stopwatch.Frequency * 2;

        Assert.That(WorkingSession.ShouldHandleMissingNavigationTab(
            0, confirmedForStaminaAt: 0, now: refillFinishedAt), Is.True);
        Assert.That(WorkingSession.ShouldHandleMissingNavigationTab(
            WorkingSession.StaminaRefillInProgress, confirmedForStaminaAt: 0, now: refillFinishedAt), Is.False);
        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            WorkingSession.StaminaRefillInProgress, confirmedForStaminaAt: 0, now: refillFinishedAt), Is.False);
        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            refillFinishedAt, confirmedForStaminaAt: 0, now: oneSecondLater), Is.True);
        Assert.That(WorkingSession.ShouldHandleMissingNavigationTab(
            refillFinishedAt, confirmedForStaminaAt: 0, now: oneSecondLater), Is.False);
        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            refillFinishedAt, confirmedForStaminaAt: refillFinishedAt, now: oneSecondLater), Is.False);
        Assert.That(WorkingSession.ShouldHandleMissingNavigationTab(
            refillFinishedAt, confirmedForStaminaAt: 0, now: twoSecondsLater), Is.True);
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public void MonthCardClicks200MillisecondsAfterSuccessfulEscape(bool escapeSent, bool clickSent)
    {
        var events = new List<string>();
        var result = MonthCardWorker.PressEscapeAndClick(
            () =>
            {
                events.Add("escape");
                return escapeSent;
            },
            duration => events.Add($"wait:{duration}"),
            (x, y) =>
            {
                events.Add($"click:{x:0},{y:0}");
                return clickSent;
            });

        Assert.That(result, Is.EqualTo(escapeSent && clickSent));
        Assert.That(events, Is.EqualTo(escapeSent
            ? new[] { "escape", "wait:200", "click:1800,800" }
            : new[] { "escape" }));
    }

    [Test]
    public void MonthCardTabRecoveryEndsAsSoonAsTabAppears()
    {
        var checks = 0;
        var escapes = 0;
        var waits = 0;

        var result = MonthCardWorker.RecoverToolTab(
            () => ++checks == 3,
            () =>
            {
                escapes++;
                return true;
            },
            () => waits++);

        Assert.That(result, Is.EqualTo(new MonthCardWorker.ToolTabRecoveryResult(
            Completed: true, TabFound: true, EscapeCount: 2)));
        Assert.That(checks, Is.EqualTo(3));
        Assert.That(escapes, Is.EqualTo(2));
        Assert.That(waits, Is.EqualTo(2));
    }

    [Test]
    public void MonthCardTabRecoveryStopsAfterFiveEscapesWhenTabNeverAppears()
    {
        var checks = 0;
        var escapes = 0;
        var waits = 0;

        var result = MonthCardWorker.RecoverToolTab(
            () =>
            {
                checks++;
                return false;
            },
            () =>
            {
                escapes++;
                return true;
            },
            () => waits++);

        Assert.That(result, Is.EqualTo(new MonthCardWorker.ToolTabRecoveryResult(
            Completed: true, TabFound: false, EscapeCount: 5)));
        Assert.That(checks, Is.EqualTo(6));
        Assert.That(escapes, Is.EqualTo(5));
        Assert.That(waits, Is.EqualTo(5));
    }

    [Test]
    public void MonthCardTabRecoveryStopsIfAnEscapeCannotBeSent()
    {
        var checks = 0;
        var waits = 0;

        var result = MonthCardWorker.RecoverToolTab(
            () =>
            {
                checks++;
                return false;
            },
            () => false,
            () => waits++);

        Assert.That(result, Is.EqualTo(new MonthCardWorker.ToolTabRecoveryResult(
            Completed: false, TabFound: false, EscapeCount: 0)));
        Assert.That(checks, Is.EqualTo(1));
        Assert.That(waits, Is.Zero);
    }

    [Test]
    public async Task InputActionGateSerializesThePauseAndAllowsReleases()
    {
        var inputStarted = new ManualResetEventSlim();
        var allowInputToFinish = new ManualResetEventSlim();
        var events = new List<string>();
        var gate = new InputActionGate();

        var inFlight = Task.Run(() => gate.TryRun(() =>
        {
            events.Add("input-start");
            inputStarted.Set();
            allowInputToFinish.Wait();
            events.Add("input-end");
        }));
        Assert.That(inputStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);

        var pauseStarted = new ManualResetEventSlim();
        var pause = Task.Run(() =>
        {
            pauseStarted.Set();
            gate.Pause(() => gate.TryRun(() => events.Add("released"), allowWhenPaused: true));
        });
        Assert.That(pauseStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);
        allowInputToFinish.Set();
        await Task.WhenAll(inFlight, pause);

        Assert.That(gate.IsPaused, Is.True);
        Assert.That(gate.TryRun(() => events.Add("blocked")), Is.False);
        Assert.That(gate.TryRun(() => events.Add("keyup"), allowWhenPaused: true), Is.True);
        gate.Resume();
        Assert.That(gate.TryRun(() => events.Add("resumed")), Is.True);
        Assert.That(events, Is.EqualTo(new[] { "input-start", "input-end", "released", "keyup", "resumed" }));
        inputStarted.Dispose();
        allowInputToFinish.Dispose();
        pauseStarted.Dispose();
    }

    [Test]
    public void BackgroundReelSkipsForegroundWaitRegardlessOfOtherStepSettings()
    {
        Assert.That(WorkingSession.ShouldWaitForFishingWindow(
            safeMode: false, isForeground: false, backgroundReel: true), Is.False);
        Assert.That(WorkingSession.ShouldWaitForFishingWindow(
            safeMode: false, isForeground: false, backgroundReel: false), Is.True);
        Assert.That(WorkingSession.ShouldWaitForFishingWindow(
            safeMode: false, isForeground: true, backgroundReel: false), Is.False);
        Assert.That(WorkingSession.ShouldWaitForFishingWindow(
            safeMode: true, isForeground: false, backgroundReel: false), Is.False);
    }

    [Test]
    public void StaminaWorkerFollowsStaminaModulesAndStaminaOption()
    {
        Assert.That(WorkingSession.ShouldRunStaminaWorker(staminaModuleRunning: false, staminaEnabled: true), Is.False);
        Assert.That(WorkingSession.ShouldRunStaminaWorker(staminaModuleRunning: true, staminaEnabled: false), Is.False);
        Assert.That(WorkingSession.ShouldRunStaminaWorker(staminaModuleRunning: true, staminaEnabled: true), Is.True);

        Assert.That(WorkingSession.ShouldCapture(false, 0, false), Is.False);
        Assert.That(WorkingSession.ShouldCapture(false, 1, false), Is.True);
        Assert.That(StaminaScanTiming.Default.MonitoringInterval, Is.EqualTo(TimeSpan.FromSeconds(1)));
        Assert.That(StaminaScanTiming.Default.ScanWindow, Is.EqualTo(TimeSpan.FromSeconds(1)));
        Assert.That(StaminaScanTiming.Default.ScanInterval, Is.EqualTo(TimeSpan.FromMilliseconds(100)));
    }

    [Test]
    public void StaminaHsvOcrHandlesScaledFramesUsingTheConfiguredRoi()
    {
        const int width = 1600;
        const int height = 900;
        var options = new StaminaVisionOptions();
        var region = options.Region.Normalize();
        using var image = new Mat(height, width, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var center = new Point(
            (int)Math.Round((region.X + region.Width / 2d) * width / WindowRegion.ReferenceWidth),
            (int)Math.Round((region.Y + region.Height / 2d) * height / WindowRegion.ReferenceHeight));
        var size = new Size(
            Math.Max(1, (int)Math.Round(8d * width / WindowRegion.ReferenceWidth)),
            Math.Max(1, (int)Math.Round(12d * height / WindowRegion.ReferenceHeight)));
        Cv2.Ellipse(image, center, size, 0, 0, 360, new Scalar(0, 150, 255, 255),
            Math.Max(2, (int)Math.Round(4d * width / WindowRegion.ReferenceWidth)));

        using var ocr = new HsvOcr(_ => "0");
        var results = ocr.Recognize(
            CreateFrame(image, 1), options.Region, StaminaDepletionRules.FishingHsvOptions);
        Assert.That(results.Select(result => result.Text), Is.EqualTo(new[] { "0" }));

        using var blank = new Mat(height, width, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        Assert.That(ocr.Recognize(
            CreateFrame(blank, 2), options.Region, StaminaDepletionRules.FishingHsvOptions), Is.Empty);
    }

    [Test]
    public async Task StaminaWorkerAutonomouslyDetectsAndRefillsOnItsDedicatedThread()
    {
        var sequence = 0L;
        var callerThread = Environment.CurrentManagedThreadId;
        var detectorThread = 0;
        var detectorUsedThreadPool = true;
        var refillThread = 0;
        var detectedFrames = 0;
        var refillCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new StaminaScanWorker(
            () => CreateWorkerFrame(Interlocked.Increment(ref sequence)),
            () => new StaminaVisionOptions(),
            () => false,
            (_, safeMode) =>
            {
                refillThread = Environment.CurrentManagedThreadId;
                refillCompleted.TrySetResult(!safeMode);
                return !safeMode;
            },
            (_, _) =>
            {
                detectorThread = Environment.CurrentManagedThreadId;
                detectorUsedThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                Interlocked.Increment(ref detectedFrames);
                return true;
            },
            timing: new StaminaScanTiming(
                TimeSpan.FromMilliseconds(200),
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(1)));

        var result = await refillCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(result, Is.True);
        Assert.That(detectorThread, Is.Not.EqualTo(callerThread));
        Assert.That(detectorUsedThreadPool, Is.False);
        Assert.That(refillThread, Is.EqualTo(detectorThread));
        Assert.That(detectedFrames, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task StaminaWorkerRunsRepeatedScansAtItsConfiguredCadence()
    {
        var sequence = 0L;
        using var detectorStarted = new ManualResetEventSlim();
        var detections = 0;
        var firstDetection = 0L;
        var laterDetection = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new StaminaScanWorker(
            () => CreateWorkerFrame(Interlocked.Increment(ref sequence)),
            () => new StaminaVisionOptions(),
            () => false,
            detectStamina: (_, _) =>
            {
                var count = Interlocked.Increment(ref detections);
                var timestamp = Stopwatch.GetTimestamp();
                if (count == 1)
                    firstDetection = timestamp;
                if (count == 10)
                    laterDetection.TrySetResult(timestamp);
                detectorStarted.Set();
                return false;
            },
            timing: new StaminaScanTiming(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(40),
                TimeSpan.FromMilliseconds(5),
                TimeSpan.FromMilliseconds(1)));

        Assert.That(detectorStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);
        var secondCycle = await laterDetection.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(Stopwatch.GetElapsedTime(firstDetection, secondCycle),
            Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(80)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StaminaWorkerNotifiesKeyPressBeforePostKeyDelayOnlyOnSuccess(bool keyAccepted)
    {
        var sequence = 0L;
        var sentAt = 0L;
        var notifiedAt = 0L;
        var postKeyDelay = TimeSpan.FromMilliseconds(150);
        var observed = new TaskCompletionSource<(bool Completed, long FinishedAt)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new StaminaScanWorker(
            () => CreateWorkerFrame(Interlocked.Increment(ref sequence)),
            () => new StaminaVisionOptions(),
            () => false,
            pressStamina: (_, _) =>
            {
                sentAt = Stopwatch.GetTimestamp();
                return keyAccepted;
            },
            detectStamina: (_, _) => true,
            onDetected: completed => observed.TrySetResult((completed, Stopwatch.GetTimestamp())),
            timing: new StaminaScanTiming(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(120),
                TimeSpan.FromMilliseconds(10), TimeSpan.Zero) { RefillPostKeyDelay = postKeyDelay },
            onRefillKeyPressed: () => notifiedAt = Stopwatch.GetTimestamp());

        var result = await observed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(result.Completed, Is.EqualTo(keyAccepted));
        if (keyAccepted)
        {
            Assert.That(notifiedAt, Is.GreaterThanOrEqualTo(sentAt));
            Assert.That(Stopwatch.GetElapsedTime(notifiedAt, result.FinishedAt), Is.GreaterThanOrEqualTo(postKeyDelay));
        }
        else
        {
            Assert.That(notifiedAt, Is.Zero);
        }
    }

    [Test]
    public async Task StaminaWorkerWaitsForMonitoringIntervalAfterRefill()
    {
        var sequence = 0L;
        var refillFinishedAt = 0L;
        var monitoringInterval = TimeSpan.FromMilliseconds(250);
        var nextDetection = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new StaminaScanWorker(
            () => CreateWorkerFrame(Interlocked.Increment(ref sequence)),
            () => new StaminaVisionOptions(),
            () => false,
            pressStamina: (_, _) => true,
            detectStamina: (_, _) =>
            {
                var finishedAt = Interlocked.Read(ref refillFinishedAt);
                if (finishedAt != 0)
                    nextDetection.TrySetResult(Stopwatch.GetElapsedTime(finishedAt));
                return true;
            },
            onDetected: completed =>
            {
                if (completed)
                    Interlocked.CompareExchange(ref refillFinishedAt, Stopwatch.GetTimestamp(), 0);
            },
            timing: new StaminaScanTiming(
                monitoringInterval,
                TimeSpan.FromMilliseconds(80),
                TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(1)));

        var elapsed = await nextDetection.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.That(elapsed, Is.GreaterThanOrEqualTo(monitoringInterval));
    }

    [Test]
    public async Task StaminaWorkerRequiresTwoHitsFromTheSameTargetWindow()
    {
        var sequence = 0L;
        var refillCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new StaminaScanWorker(
            () =>
            {
                var next = Interlocked.Increment(ref sequence);
                var identity = next % 2 == 0 ? 43 : 42;
                return new CapturedFrame(next, 1, 1, ReadOnlyMemory<byte>.Empty, (nint)identity, (uint)identity);
            },
            () => new StaminaVisionOptions(),
            () => false,
            (_, _) =>
            {
                refillCalled.TrySetResult(true);
                return true;
            },
            (_, _) =>
            {
                return true;
            },
            timing: new StaminaScanTiming(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(40),
                TimeSpan.FromMilliseconds(5),
                TimeSpan.FromMilliseconds(1)));

        await Task.Delay(TimeSpan.FromMilliseconds(250));
        Assert.That(refillCalled.Task.IsCompleted, Is.False);
    }

    [Test]
    public void DisposingStaminaWorkerCancelsScanningAndWaitsForThreadExit()
    {
        var sequence = 0L;
        using var detectorStarted = new ManualResetEventSlim();
        var worker = new StaminaScanWorker(
            () => CreateWorkerFrame(Interlocked.Increment(ref sequence)),
            () => new StaminaVisionOptions(),
            () => false,
            detectStamina: (_, _) =>
            {
                detectorStarted.Set();
                return false;
            },
            timing: new StaminaScanTiming(
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromMilliseconds(5),
                TimeSpan.FromMilliseconds(1)));

        Assert.That(detectorStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);
        worker.Dispose();

        Assert.That(worker.IsThreadAlive, Is.False);
    }

    [TestCase(0.7)]
    [TestCase(1.0)]
    [TestCase(1.5)]
    public void BiteSearchMatchesAtConfiguredScaleBoundaries(double scale)
    {
        using var template = CreateTemplate();
        Assert.That(Cv2.ImEncode(".png", template, out var encoded), Is.True);
        using var search = new FishingImageSearch(encoded, new(Similarity: 99), useAlpha: false);
        using var frame = CreateSearchFrame(template, scale);

        var hit = search.Find(frame, new WindowRegion(270, 190, 300, 220));

        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.X, Is.EqualTo(240));
        Assert.That(hit.Value.Y, Is.EqualTo(200));
        Assert.That(hit.Value.Width, Is.EqualTo((int)Math.Round(template.Width * scale)));
        Assert.That(hit.Value.Height, Is.EqualTo((int)Math.Round(template.Height * scale)));
    }

    [TestCase(0.65)]
    [TestCase(1.55)]
    public void BiteSearchRejectsScalesOutsideConfiguredRange(double scale)
    {
        using var template = CreateTemplate();
        Assert.That(Cv2.ImEncode(".png", template, out var encoded), Is.True);
        using var search = new FishingImageSearch(encoded, new(Similarity: 99), useAlpha: false);
        using var frame = CreateSearchFrame(template, scale);

        Assert.That(search.Find(frame, new WindowRegion(270, 190, 300, 220)), Is.Null);
    }

    private static Mat CreateTemplate()
    {
        var template = new Mat(16, 32, MatType.CV_8UC3);
        var rows = template.Rows;
        var cols = template.Cols;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
            template.Set(y, x, new Vec3b((byte)(x * 7 + y), (byte)(y * 13 + x * 2), (byte)(x * 3 + y * 5)));
        return template;
    }

    private static Mat CreateSearchFrame(Mat template, double scale)
    {
        const int width = 1600;
        const int height = 1000;
        var frame = new Mat(height, width, MatType.CV_8UC3, new Scalar(17, 31, 49));
        var targetWidth = (int)Math.Round(template.Width * scale);
        var targetHeight = (int)Math.Round(template.Height * scale);
        using var resized = new Mat();
        Cv2.Resize(template, resized, new Size(targetWidth, targetHeight), 0, 0,
            scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        using var target = new Mat(frame, new Rect(240, 200, targetWidth, targetHeight));
        resized.CopyTo(target);
        return frame;
    }

    private static CapturedFrame CreateFrame(Mat image, long sequence)
    {
        var pixels = new byte[checked(image.Width * image.Height * 4)];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        return new CapturedFrame(sequence, image.Width, image.Height, pixels);
    }

    private static CapturedFrame CreateWorkerFrame(long sequence) =>
        new(sequence, 1, 1, new byte[4], (nint)42, 7);
}
