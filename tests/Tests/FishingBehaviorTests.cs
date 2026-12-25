using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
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
