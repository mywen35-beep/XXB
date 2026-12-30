using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed class FishingFrameWorker<TResult> : IDisposable
{
    private sealed record Work(CapturedFrame Frame, FishingDetectionRequest Request)
    {
        public TaskCompletionSource<TResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object gate = new();
    private readonly Func<CapturedFrame, FishingDetectionRequest, TResult> infer;
    private readonly IDisposable? modelOwner;
    private readonly Thread worker;
    private readonly CancellationTokenRegistration cancellation;
    private Work? pending;
    private bool stopping;

    public FishingFrameWorker(string name, Func<CapturedFrame, FishingDetectionRequest, TResult> infer,
        CancellationToken cancellationToken, IDisposable? modelOwner = null)
    {
        this.infer = infer;
        this.modelOwner = modelOwner;
        cancellation = cancellationToken.Register(Stop);
        worker = new Thread(Run) { IsBackground = true, Name = name };
        worker.Start();
    }

    public Task<TResult> DetectAsync(CapturedFrame frame, FishingDetectionRequest request)
    {
        lock (gate)
        {
            if (stopping)
                return Task.FromCanceled<TResult>(new CancellationToken(true));

            pending?.Completion.TrySetCanceled();
            pending = new(frame, request);
            Monitor.Pulse(gate);
            return pending.Completion.Task;
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                Work work;
                lock (gate)
                {
                    while (!stopping && pending is null)
                        Monitor.Wait(gate);
                    if (stopping)
                        return;
                    work = pending!;
                    pending = null;
                }
                try { work.Completion.SetResult(infer(work.Frame, work.Request)); }
                catch (Exception error) { work.Completion.SetException(error); }
            }
        }
        finally
        {
            modelOwner?.Dispose();
        }
    }

    private void Stop()
    {
        lock (gate)
        {
            stopping = true;
            pending?.Completion.TrySetCanceled();
            pending = null;
            Monitor.Pulse(gate);
        }
    }

    public void Dispose()
    {
        Stop();
        cancellation.Dispose();
        worker.Join(TimeSpan.FromSeconds(2));
    }
}
