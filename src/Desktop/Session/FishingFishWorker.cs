using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Core.Runtime;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal readonly record struct FishInference(FishingDetections Detections, bool Scanned, string? ModelError = null);

internal sealed record FishFrameResult(CapturedFrame Frame, FishInference Inference);

internal sealed record PostBiteLineFrame(CapturedFrame Frame, WhiteLineSample? Line, bool Blocked);

internal sealed class PostBiteFishScan(CapturedFrame biteFrame, long detectedAt, FishingDetectionRequest request)
{
    private static readonly long DelayTicks = Stopwatch.Frequency * 500 / 1000;
    private int whiteLineRadius = int.MinValue;
    private FishingDetectionSnapshot? latest;
    private PostBiteLineFrame? latestLine;
    private Task<FishInference>? pendingFish;

    public long DetectedAt { get; } = detectedAt;
    public long StartsAt { get; } = detectedAt + DelayTicks;
    public FishingDetectionRequest Request { get; } = request;
    public TaskCompletionSource<FishFrameResult?> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int? WhiteLineRadius
    {
        get
        {
            var radius = Volatile.Read(ref whiteLineRadius);
            return radius == int.MinValue ? null : radius;
        }
        set => Volatile.Write(ref whiteLineRadius, value ?? int.MinValue);
    }

    public FishingDetectionSnapshot? Latest => Volatile.Read(ref latest);
    public void Publish(FishingDetectionSnapshot snapshot) => Volatile.Write(ref latest, snapshot);
    public PostBiteLineFrame? LatestLine => Volatile.Read(ref latestLine);
    public void PublishLine(PostBiteLineFrame result) => Volatile.Write(ref latestLine, result);
    public bool FishHitPending => Volatile.Read(ref pendingFish) is { IsCompletedSuccessfully: true } pending &&
        pending.Result is { Scanned: true, Detections.Fish: not null };
    public void TrackFish(Task<FishInference> task) => Volatile.Write(ref pendingFish, task);

    public bool Matches(CapturedFrame frame) => (frame.Window, frame.ProcessId) == (biteFrame.Window, biteFrame.ProcessId);

    public bool CanScan(CapturedFrame frame, long now) => now >= StartsAt &&
        frame.Sequence > biteFrame.Sequence && frame.CapturedAtTimestamp >= StartsAt && Matches(frame);
}

internal readonly record struct PostBiteFishTiming(long FrameSequence, TimeSpan Started, TimeSpan Finished, bool Scanned);

internal sealed class FishingFishWorker : IDisposable
{
    private sealed record FrameWork(CapturedFrame Frame, FishingDetectionRequest Request)
    {
        public TaskCompletionSource<FishInference> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object gate = new();
    private readonly SharedCapture capture;
    private readonly Func<CapturedFrame, FishingDetectionRequest, FishInference> infer;
    private readonly Action<PostBiteFishTiming>? logTiming;
    private readonly IDisposable? modelOwner;
    private readonly Thread worker;
    private readonly CancellationTokenRegistration cancellationRegistration;
    private FrameWork? frameWork;
    private PostBiteFishScan? earlyScan;
    private bool stopping;

    public FishingFishWorker(SharedCapture capture, WorkingSession.YoloRoute model, CancellationToken cancellationToken,
        Action<PostBiteFishTiming> logTiming)
        : this(capture, (frame, request) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return InferWithModel(model, frame, request);
        }, cancellationToken, logTiming, model)
    {
    }

    public FishingFishWorker(SharedCapture capture, Func<CapturedFrame, FishingDetectionRequest, FishInference> infer,
        CancellationToken cancellationToken, Action<PostBiteFishTiming>? logTiming = null, IDisposable? modelOwner = null)
    {
        this.capture = capture;
        this.infer = infer;
        this.logTiming = logTiming;
        this.modelOwner = modelOwner;
        cancellationRegistration = cancellationToken.Register(Stop);
        worker = new Thread(Run) { IsBackground = true, Name = "XXB fishing fish inference" };
        worker.Start();
    }

    public Task<FishInference> DetectAsync(CapturedFrame frame, FishingDetectionRequest request)
    {
        lock (gate)
        {
            if (stopping)
                return Task.FromCanceled<FishInference>(new CancellationToken(true));
            if (frameWork is not null)
                throw new InvalidOperationException("The fishing detector already submitted a frame.");

            frameWork = new(frame, request);
            Monitor.Pulse(gate);
            return frameWork.Completion.Task;
        }
    }

    public PostBiteFishScan? EarlyScan
    {
        get { lock (gate) return earlyScan; }
    }

    public void BeginPostBite(CapturedFrame biteFrame, long detectedAt, FishingDetectionRequest request)
        => BeginPostBite(new(biteFrame, detectedAt, request));

    public void BeginPostBite(PostBiteFishScan scan)
    {
        lock (gate)
        {
            if (stopping)
                return;
            earlyScan?.Completion.TrySetResult(null);
            earlyScan = scan;
            Monitor.Pulse(gate);
        }
    }

    public void EndPostBite()
    {
        lock (gate)
        {
            earlyScan?.Completion.TrySetResult(null);
            earlyScan = null;
            Monitor.Pulse(gate);
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                FrameWork? work;
                PostBiteFishScan? scan = null;
                CapturedFrame? earlyFrame = null;
                lock (gate)
                {
                    if (stopping)
                        return;
                    work = frameWork;
                    if (earlyScan is { } pending && !pending.Completion.Task.IsCompleted)
                    {
                        var now = Stopwatch.GetTimestamp();
                        if (capture.Latest.Frame is { } frame && pending.CanScan(frame, now))
                        {
                            scan = pending;
                            earlyFrame = frame;
                        }
                        else if (work is null)
                        {
                            var untilStart = Stopwatch.GetElapsedTime(now, pending.StartsAt);
                            Monitor.Wait(gate, untilStart > TimeSpan.Zero
                                ? Math.Max(1, (int)Math.Ceiling(untilStart.TotalMilliseconds)) : 8);
                            continue;
                        }
                    }
                    if (scan is null && work is null)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    if (scan is null)
                        frameWork = null;
                }

                if (scan is not null && earlyFrame is not null)
                    RunEarly(scan, earlyFrame);
                else if (work is not null)
                    RunFrame(work);
            }
        }
        finally
        {
            modelOwner?.Dispose();
        }
    }

    private void RunEarly(PostBiteFishScan scan, CapturedFrame frame)
    {
        if (scan.Completion.Task.IsCompleted)
            return;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var result = infer(frame, scan.Request);
            var finished = Stopwatch.GetTimestamp();
            if (scan.Completion.TrySetResult(new(frame, result)))
                logTiming?.Invoke(new(frame.Sequence, Stopwatch.GetElapsedTime(scan.DetectedAt, started),
                    Stopwatch.GetElapsedTime(scan.DetectedAt, finished), result.Scanned));
        }
        catch (Exception error)
        {
            scan.Completion.TrySetException(error);
        }
    }

    private void RunFrame(FrameWork work)
    {
        try { work.Completion.TrySetResult(infer(work.Frame, work.Request)); }
        catch (Exception error) { work.Completion.TrySetException(error); }
    }

    private static FishInference InferWithModel(WorkingSession.YoloRoute route, CapturedFrame frame,
        FishingDetectionRequest request)
    {
        string? modelError = null;
        if (request.FishModel is { } requested && route.Poll(requested) is { } error)
        {
            if (route.Current is null)
                throw new InvalidOperationException($"找鱼检测初始化失败：{error.Message}", error);
            modelError = $"找鱼检测切换失败，已保留原会话：{error.Message}";
        }

        if (route.Model is not { } model)
            return new(default, false, modelError);

        var detections = model.DetectDetailed(frame, request.FishThreshold, request.FloatThreshold,
            request.AlternateFloatThreshold, request.ShowPreview, request.SearchRegion,
            request.OverlapThreshold, request.IncludeFishCandidates);
        return new(detections, CaptureCoordinateMapper.TryGetClientArea(frame, out _), modelError);
    }

    private void Stop()
    {
        lock (gate)
        {
            stopping = true;
            frameWork?.Completion.TrySetCanceled();
            frameWork = null;
            earlyScan?.Completion.TrySetResult(null);
            earlyScan = null;
            Monitor.PulseAll(gate);
        }
    }

    public void Dispose()
    {
        Stop();
        cancellationRegistration.Dispose();
        worker.Join(TimeSpan.FromSeconds(2));
    }
}
