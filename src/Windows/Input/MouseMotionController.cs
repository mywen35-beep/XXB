using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XXB.Windows.Input;

/// <summary>
/// 独立鼠标运动线程：把决策层给出的目标速度平滑成 8ms 一步的相对移动。
/// 决策层只负责“转多快”，本类负责加速度限幅、小数余量与定时发送，
/// 避免 33ms 一帧一次性抛出大位移造成的阶梯感。
/// </summary>
public sealed class MouseMotionController : IDisposable
{
    /// <summary>发送周期（秒），由界面“鼠标发送周期”配置，默认 8ms ≈ 125Hz。</summary>
    private readonly double tickSeconds;

    /// <summary>速度变化率上限（计数/秒²），防止偏差突变时甩头。</summary>
    private const double AccelerationLimit = 12000;

    /// <summary>硬性速度上限（计数/秒），兜底防止异常偏差算出夸张速度。</summary>
    private const double MaxSpeed = 6000;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);

    private readonly Thread worker;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly object gate = new();
    private readonly InputActionGate? inputGate;
    private double targetSpeed;
    private TimeSpan targetExpiresAt = TimeSpan.MaxValue;
    private TimeSpan brakeAt = TimeSpan.MaxValue;
    private int? remainingTravel;
    private Func<int, bool>? trySendStep;
    private double currentSpeed;
    private double remainder;
    private long motionVersion;
    private bool disposed;

    public MouseMotionController(int tickMilliseconds = 8)
        : this(tickMilliseconds, null)
    {
    }

    internal MouseMotionController(int tickMilliseconds, InputActionGate? inputGate)
    {
        // 上限跟着界面走（界面可调到 200ms），下限仍钳 2ms 防止疯狂空转。
        tickSeconds = Math.Clamp(tickMilliseconds, 2, 200) / 1000.0;
        this.inputGate = inputGate;
        TimeBeginPeriod(1);
        worker = new Thread(Run) { IsBackground = true, Name = "XXB mouse motion" };
        worker.Start();
    }

    /// <summary>目标速度（鼠标计数/秒，正数向右）。决策层每帧更新即可。</summary>
    public void SetTargetSpeed(double countsPerSecond) =>
        SetTargetSpeed(countsPerSecond, TimeSpan.MaxValue, null, TimeSpan.MaxValue, null);

    internal void SetGuardedTargetSpeed(double countsPerSecond, TimeSpan lifetime, Func<int, bool> trySendStep,
        TimeSpan? brakeAfter = null, int? travelLimit = null)
    {
        var now = clock.Elapsed;
        SetTargetSpeed(countsPerSecond, now + lifetime, trySendStep,
            brakeAfter is { } delay ? now + delay : TimeSpan.MaxValue, travelLimit);
    }

    internal bool IsStopped
    {
        get { lock (gate) return targetSpeed == 0 && currentSpeed == 0; }
    }

    private void SetTargetSpeed(double countsPerSecond, TimeSpan expiresAt, Func<int, bool>? trySendStep,
        TimeSpan brakeAt, int? travelLimit)
    {
        lock (gate)
        {
            if ((this.trySendStep is null) != (trySendStep is null))
                ResetMotion();
            // A pending step must not spend the new target's displacement budget.
            if (remainingTravel.HasValue || travelLimit.HasValue)
                motionVersion++;
            targetSpeed = double.IsFinite(countsPerSecond)
                ? Math.Clamp(countsPerSecond, -MaxSpeed, MaxSpeed)
                : 0;
            targetExpiresAt = expiresAt;
            this.brakeAt = brakeAt;
            remainingTravel = travelLimit;
            this.trySendStep = trySendStep;
        }
    }

    /// <summary>立即停止并丢弃余量（安全模式、失焦、结束巡线）。</summary>
    public void StopImmediate()
    {
        lock (gate) ResetMotion();
    }

    private void ResetMotion()
    {
        targetSpeed = 0;
        currentSpeed = 0;
        remainder = 0;
        targetExpiresAt = TimeSpan.MaxValue;
        brakeAt = TimeSpan.MaxValue;
        remainingTravel = null;
        trySendStep = null;
        motionVersion++;
    }

    private void SendStep(int whole, long version)
    {
        lock (gate)
        {
            if (disposed || version != motionVersion)
                return;
            if (clock.Elapsed >= targetExpiresAt)
                ResetMotion();
            else if (trySendStep is { } guardedSend)
            {
                if (remainingTravel is { } budget)
                    whole = Math.Clamp(whole, -budget, budget);
                if (whole == 0 || !guardedSend(whole))
                    ResetMotion();
                else if (remainingTravel is { } available)
                {
                    remainingTravel = available - Math.Abs(whole);
                    if (remainingTravel == 0)
                        ResetMotion();
                }
            }
            else
                FishingInput.MoveRelativeMouse(whole, 0);
        }
    }

    private void Run()
    {
        var last = clock.Elapsed.TotalSeconds;
        while (true)
        {
            lock (gate) { if (disposed) return; }
            Thread.Sleep(1);

            var elapsed = clock.Elapsed;
            var now = elapsed.TotalSeconds;
            var dt = now - last;
            if (dt < tickSeconds) continue;
            last = now;

            int whole;
            long version;
            lock (gate)
            {
                if (elapsed >= targetExpiresAt)
                    ResetMotion();
                var speed = targetSpeed;
                if (elapsed >= brakeAt && brakeAt < targetExpiresAt)
                    speed *= (targetExpiresAt - elapsed) / (targetExpiresAt - brakeAt);
                if (remainingTravel is { } budget)
                    speed = Math.CopySign(Math.Min(Math.Abs(speed), Math.Sqrt(2 * AccelerationLimit * budget)), speed);
                var maxDelta = AccelerationLimit * dt;
                var delta = Math.Clamp(speed - currentSpeed, -maxDelta, maxDelta);
                currentSpeed += delta;
                if (targetSpeed == 0 && Math.Abs(currentSpeed) < 0.5) currentSpeed = 0;
                if (currentSpeed == 0)
                {
                    remainder = 0;
                    continue;
                }
                var step = currentSpeed * dt + remainder;
                whole = (int)step;
                remainder = step - whole;
                version = motionVersion;
            }

            if (whole != 0)
            {
                // The input gate may pause and clear motion before a previously computed step can send.
                if (inputGate is null)
                    SendStep(whole, version);
                else
                    inputGate.TryRun(() => SendStep(whole, version));
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        worker.Join(500);
        TimeEndPeriod(1);
    }
}
