using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using Microsoft.ML.OnnxRuntime.Tensors;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop.Session;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

[TestFixture]
public sealed class FishingBehaviorTests
{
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
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = 0 }, TimeSpan.Zero);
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
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, now), Is.True);
        Assert.That(search.Decide(true, false, true, now), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(true, true, true, now), Is.EqualTo(PostBiteDestination.Advance));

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
    public void PostBiteSearchDefersFishScanFor750MillisecondsWithoutDelayingReelSettlement()
    {
        var biteAt = TimeSpan.FromSeconds(4);
        var options = new FishingOptions { RangeDwell = 0 };
        var cycle = new FishingCycle(options);
        var actions = cycle.Tick(new(null, null, Bite: true, Tool: false, RedLine: false), biteAt);
        Assert.That(actions, Is.EqualTo(new[] { new FishingAction(ActionKind.PressLeft, ReelOnly: true) }));
        var search = new PostBiteSearch((0, 0), options, biteAt);
        Assert.That(search.ShouldDeferFishScan(biteAt + TimeSpan.FromMilliseconds(749)), Is.True);
        var scanAt = biteAt + TimeSpan.FromMilliseconds(750);
        Assert.That(search.ShouldDeferFishScan(scanAt), Is.False);

        var earlyTab = biteAt + TimeSpan.FromMilliseconds(400);
        actions = cycle.Tick(new(null, null, Bite: false, Tool: true, RedLine: false, NewCatch: true), earlyTab);
        Assert.That(actions, Is.EqualTo(new[] { new FishingAction(ActionKind.ReleaseLeft, ReelOnly: true) }));
        Assert.That(search.SettleReel(true, cycle.LastTransition?.Reason, earlyTab), Is.True);
        Assert.That(search.ShouldPrepareView(null, canMove: true), Is.False);
        Assert.That(search.Decide(null, true, true, earlyTab, fishScanDeferred: true),
            Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(null, true, true, scanAt, fishScanDeferred: true),
            Is.EqualTo(PostBiteDestination.Wait), "a delayed request may finish after the 750 ms boundary");
        Assert.That(search.ShouldScanWhiteLine, Is.False, "a valid miss and the view tilt must come first");
        Assert.That(search.Decide(false, true, true, scanAt), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();
        Assert.That(search.ShouldScanWhiteLine, Is.True);
        Assert.That(search.ObserveWhiteLine(false, new(150, true), scanAt), Is.Zero);
        Assert.That(search.Decide(false, true, true, scanAt), Is.EqualTo(PostBiteDestination.Search));
        search.ObserveFish(true, new(65 * 19.2, 450, 0), scanAt);
        Assert.That(search.Decide(true, true, true, scanAt), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchTurnsForWhiteLineUntilFreshTabAndAnInRangeSample()
    {
        var options = new FishingOptions { WhiteLine = new(ResumeFrom: 140, ResumeTo: 154) };
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
        var now = TimeSpan.FromSeconds(1);
        Assert.That(search.ObserveWhiteLine(null, null, now), Is.Zero);
        search.ObserveFish(false, null, now);
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, null, now), Is.Zero);
        Assert.That(search.WhiteLineRadius, Is.EqualTo(options.WhiteLine.OuterRadius + options.WhiteLine.RadiusGrowth));
        now += TimeSpan.FromMilliseconds(400);
        Assert.That(search.ObserveWhiteLine(false, new(155, true), now), Is.Negative,
            "use the configured window rather than the default");
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, now), Is.True);
        Assert.That(search.Decide(false, true, true, now), Is.EqualTo(PostBiteDestination.Wait));

        var next = now + TimeSpan.FromMilliseconds(33);
        search.ObserveFish(false, null, next);
        Assert.That(search.ObserveWhiteLine(false, new(154, true), next), Is.Zero);
        Assert.That(search.WhiteLineAligned, Is.True);
        Assert.That(search.Decide(false, false, true, next), Is.EqualTo(PostBiteDestination.Wait));
        search.ObserveFish(false, null, next);
        Assert.That(search.HoldingWhiteLine, Is.True, "a no-fish result should not clear the camera hold");
        Assert.That(search.Decide(false, true, true, next), Is.EqualTo(PostBiteDestination.Wait),
            "a frame that has not scanned the line cannot reuse earlier alignment");
        Assert.That(search.ObserveWhiteLine(false, new(140, true), next), Is.Zero);
        Assert.That(search.Decide(false, true, true, next), Is.EqualTo(PostBiteDestination.Search));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PostBiteSearchUsesPatrolTimingDirectionAndDecay(bool innerRing)
    {
        var lineOptions = new WhiteLineOptions(InnerRing: innerRing, TurnDecayPercent: 60);
        var options = new FishingOptions { WhiteLine = lineOptions, LineTurn = 500 };
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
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
            var decision = patrol.Update(line, now, false, options.LineTurn);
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
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
        search.MarkViewPrepared();
        search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero);
        Assert.That(Scan(0, new(165, true)), Is.Zero);

        Assert.That(Scan(33, null), Is.Zero);
        Assert.That(Scan(66, new(166, true)), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);
        Assert.That(search.WhiteLineAligned, Is.False);
        Assert.That(search.WhiteLineRadius, Is.EqualTo(options.WhiteLine.OuterRadius + options.WhiteLine.RadiusGrowth));
        Assert.That(search.Decide(false, true, true, At(66)), Is.EqualTo(PostBiteDestination.Wait));

        Assert.That(Scan(99, null, scanned: false), Is.Zero);
        Assert.That(Scan(500, null), Is.Zero, "a skipped scan interrupts the observed loss");
        Assert.That(Scan(533, new(133, true)), Is.Zero);
        Assert.That(search.Decide(false, false, true, At(533)), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(Scan(930, null), Is.Zero, "a valid sample resets the loss timer");
        Assert.That(Scan(963, new(150, true)), Is.Zero);
        Assert.That(search.Decide(false, true, true, At(963)), Is.EqualTo(PostBiteDestination.Search));

        int Scan(int milliseconds, WhiteLineSample? line, bool scanned = true) =>
            search.ObserveWhiteLine(false, line, At(milliseconds), scanned);
        static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    }

    [Test]
    public void PostBiteSearchResumesTurningAfter400MillisecondsWithoutAnAlignedWhiteLine()
    {
        var search = new PostBiteSearch((0, 0), new(), TimeSpan.Zero);
        search.MarkViewPrepared();
        search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero);
        Assert.That(search.ObserveWhiteLine(false, new(150, true), TimeSpan.Zero), Is.Zero);
        Assert.That(search.ObserveWhiteLine(false, null, TimeSpan.FromMilliseconds(100)), Is.Zero);
        Assert.That(search.ObserveWhiteLine(false, new(132, true), TimeSpan.FromMilliseconds(499)), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);

        var resumeAt = TimeSpan.FromMilliseconds(500);
        Assert.That(search.ObserveWhiteLine(false, new(132, true), resumeAt), Is.Negative);
        Assert.That(search.HoldingWhiteLine, Is.False);
        Assert.That(search.Decide(false, true, true, resumeAt), Is.EqualTo(PostBiteDestination.Wait));

        var alignedAgainAt = TimeSpan.FromMilliseconds(533);
        Assert.That(search.ObserveWhiteLine(false, new(150, true), alignedAgainAt), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);
        Assert.That(search.Decide(false, true, true, alignedAgainAt), Is.EqualTo(PostBiteDestination.Search));
    }

    [Test]
    public void PostBiteSearchGivesFishPriorityWhileHoldingWhiteLineForTab()
    {
        var options = new FishingOptions { RangeDwell = 0 };
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
        search.MarkViewPrepared();
        search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero);
        Assert.That(search.ObserveWhiteLine(false, new(150, true), TimeSpan.Zero), Is.Zero);
        Assert.That(search.HoldingWhiteLine, Is.True);

        var next = TimeSpan.FromMilliseconds(33);
        search.ObserveFish(true, new(65 * 19.2, 450, 0), next);
        Assert.That(search.HoldingWhiteLine, Is.False);
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.Decide(true, false, true, next), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(true, true, true, next), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchGivesFishFoundWhileTurningForWhiteLinePriority()
    {
        var options = new FishingOptions { WhiteLine = new(InnerRing: false), RangeDwell = 0 };
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
        var now = TimeSpan.FromSeconds(1);
        search.MarkViewPrepared();
        Assert.That(search.ObserveWhiteLine(false, new(120, true), now), Is.Zero);
        now += TimeSpan.FromMilliseconds(400);
        Assert.That(search.ObserveWhiteLine(false, new(120, true), now), Is.Positive);
        search.ObserveFish(true, new(65 * 19.2, 450, 0), now);
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.ObserveWhiteLine(true, new(150, true), now), Is.Zero);
        Assert.That(search.WhiteLineAligned, Is.False);
        Assert.That(search.Decide(true, true, true, now), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, now), Is.True);
        Assert.That(search.Decide(true, false, true, now), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(true, true, true, now), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchAlignsFishFoundDuringThePatrolViewMoveBeforeAdvancing()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = .2 }, TimeSpan.Zero);
        var fish = new FishingPoint(65 * 19.2, 450, 0);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();

        Assert.That(search.ObserveFish(true, fish, TimeSpan.Zero), Is.Zero);
        Assert.That(search.ShouldPrepareView(true, canMove: true), Is.False);
        var alignedAt = TimeSpan.FromMilliseconds(200);
        search.ObserveFish(true, fish, alignedAt);
        Assert.That(search.IsAligned(alignedAt), Is.True);
        Assert.That(search.Decide(true, true, true, alignedAt), Is.EqualTo(PostBiteDestination.Wait),
            "an aligned fish and a visible Tab may not interrupt reeling");
        Assert.That(search.SettleReel(true, FishingTransitionReason.NewCatch, alignedAt), Is.True);

        var freshFrame = alignedAt + TimeSpan.FromMilliseconds(33);
        search.ObserveFish(true, fish, freshFrame);
        Assert.That(search.Decide(true, false, true, freshFrame), Is.EqualTo(PostBiteDestination.Wait),
            "the settlement frame's Tab may not be reused");
        Assert.That(search.Decide(true, true, false, freshFrame), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(true, true, true, freshFrame), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchResumesAlignmentWhenTabAppearsOnTheFirstFishFrame()
    {
        var options = new FishingOptions { RightEnd = 70, RangeDwell = .3 };
        var search = new PostBiteSearch((0, 0), options, TimeSpan.Zero);
        var outside = new FishingPoint(75 * 19.2, 450, 0);
        var inside = new FishingPoint(70 * 19.2, 450, 0);
        Assert.That(search.ObserveFish(true, outside, TimeSpan.Zero), Is.Positive);
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero), Is.True);
        Assert.That(search.Decide(true, true, true, TimeSpan.Zero), Is.EqualTo(PostBiteDestination.Wait));

        search.ObserveFish(true, inside, TimeSpan.FromMilliseconds(50));
        search.ObserveFish(true, outside, TimeSpan.FromMilliseconds(200));
        search.ObserveFish(true, inside, TimeSpan.FromMilliseconds(250));
        var almostAligned = TimeSpan.FromMilliseconds(549);
        search.ObserveFish(true, inside, almostAligned);
        Assert.That(search.Decide(true, true, true, almostAligned), Is.EqualTo(PostBiteDestination.Wait));
        var aligned = TimeSpan.FromMilliseconds(550);
        search.ObserveFish(true, inside, aligned);
        Assert.That(search.Decide(true, true, true, aligned), Is.EqualTo(PostBiteDestination.Advance));
    }

    [Test]
    public void PostBiteSearchPreparesCoastPatrolOnlyOnceAndFallsBackOnSustainedFishLoss()
    {
        var search = new PostBiteSearch((0, 0),
            new() { PatrolMethod = PatrolMethod.Coastline }, TimeSpan.Zero);
        Assert.That(search.ShouldPrepareView(null, canMove: true), Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: false), Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.True);
        search.MarkViewPrepared();
        Assert.That(search.ShouldScanWhiteLine, Is.False);
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.False);
        Assert.That(search.SettleReel(true, FishingTransitionReason.ReelTimeout, TimeSpan.Zero), Is.False);
        Assert.That(search.SettleReel(false, FishingTransitionReason.ToolVisible, TimeSpan.Zero), Is.False);
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero), Is.True);
        Assert.That(search.Decide(false, true, true, TimeSpan.Zero), Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.Decide(null, true, true, TimeSpan.Zero), Is.EqualTo(PostBiteDestination.Original));
        Assert.That(search.ViewPrepared, Is.True);

        Assert.That(search.ObserveFish(true, new(1600, 450, 0), TimeSpan.FromMilliseconds(100)), Is.Positive);
        search.MarkAlignmentTurn();
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(200));
        Assert.That(search.Decide(false, true, true, TimeSpan.FromMilliseconds(200)),
            Is.EqualTo(PostBiteDestination.Wait));
        search.ObserveFish(false, null, TimeSpan.FromMilliseconds(1200));
        Assert.That(search.Decide(false, true, true, TimeSpan.FromMilliseconds(1200)),
            Is.EqualTo(PostBiteDestination.Search));
        Assert.That(search.ViewPrepared, Is.False, "patrol should re-prepare after an alignment turn");
        Assert.That(search.ShouldPrepareView(false, canMove: true), Is.False);
    }

    [Test]
    public void PostBiteSearchDoesNotAdvanceOnMissingSamplesOrWaitIndefinitely()
    {
        var search = new PostBiteSearch((0, 0), new() { RangeDwell = 2 }, TimeSpan.Zero);
        var fish = new FishingPoint(70 * 19.2, 450, 0);
        search.ObserveFish(true, fish, TimeSpan.Zero);
        Assert.That(search.SettleReel(true, FishingTransitionReason.ToolVisible, TimeSpan.Zero), Is.True);
        search.ObserveFish(null, null, TimeSpan.FromSeconds(2));
        Assert.That(search.Decide(null, true, true, TimeSpan.FromSeconds(2)), Is.EqualTo(PostBiteDestination.Wait));
        search.ObserveFish(true, fish, TimeSpan.FromSeconds(3));
        Assert.That(search.Decide(true, true, true, TimeSpan.FromSeconds(3)), Is.EqualTo(PostBiteDestination.Wait));
        Assert.That(search.Decide(true, false, true, TimeSpan.FromSeconds(7)), Is.EqualTo(PostBiteDestination.Original));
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
        var staminaDetectedAt = Stopwatch.GetTimestamp();
        var oneSecondLater = staminaDetectedAt + Stopwatch.Frequency;
        var twoSecondsLater = staminaDetectedAt + Stopwatch.Frequency * 2;

        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            staminaDetectedAt, confirmedForStaminaAt: 0, now: oneSecondLater), Is.True);
        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            staminaDetectedAt, confirmedForStaminaAt: staminaDetectedAt, now: oneSecondLater), Is.False);
        Assert.That(WorkingSession.IsStaminaTabConfirmationPending(
            staminaDetectedAt, confirmedForStaminaAt: 0, now: twoSecondsLater), Is.False);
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
            ? new[] { "escape", "wait:200", "click:1400,800" }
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
            (_, _) =>
            {
                Interlocked.Exchange(ref refillFinishedAt, Stopwatch.GetTimestamp());
                return true;
            },
            (_, _) =>
            {
                var finishedAt = Interlocked.Read(ref refillFinishedAt);
                if (finishedAt != 0)
                    nextDetection.TrySetResult(Stopwatch.GetElapsedTime(finishedAt));
                return true;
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
