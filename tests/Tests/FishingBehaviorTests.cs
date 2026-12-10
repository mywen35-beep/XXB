using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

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
        Assert.That(StaminaScanTiming.Default.MonitoringInterval, Is.EqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(StaminaScanTiming.Default.ScanWindow, Is.EqualTo(TimeSpan.FromSeconds(2)));
        Assert.That(StaminaScanTiming.Default.ScanInterval, Is.EqualTo(TimeSpan.FromMilliseconds(500)));
    }

    [Test]
    public void StaminaDetectionHandlesScaledFramesUsingTheConfiguredRoi()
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
        Cv2.Ellipse(image, center, size, 0, 0, 360, new Scalar(0, 165, 255, 255),
            Math.Max(2, (int)Math.Round(4d * width / WindowRegion.ReferenceWidth)));

        Assert.That(FishingVision.DetectStamina(CreateFrame(image, 1), options), Is.True);

        using var blank = new Mat(height, width, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        Assert.That(FishingVision.DetectStamina(CreateFrame(blank, 2), options), Is.False);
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
        new(sequence, 1, 1, ReadOnlyMemory<byte>.Empty, (nint)42, 7);
}
