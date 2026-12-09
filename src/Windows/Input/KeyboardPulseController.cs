using System.Diagnostics;
using XXB.Core.Fishing;

namespace XXB.Windows.Input;

public enum VerticalPulseKind { None, Tap, Short, Hold }

/// <summary>
/// 一次键盘意图。Hold 是持续按住的横向键（D/A），Vertical 是纵向修正键（W/S），
/// Kind 决定 Vertical 怎么按：点按、短按或按住。
/// </summary>
public readonly record struct MovementIntent(
    MovementKeys Hold,
    MovementKeys Vertical,
    VerticalPulseKind Kind,
    int PulseMilliseconds,
    long FrameSequence,
    bool Enabled);

/// <summary>
/// 独立键盘线程：横向键常按，纵向修正按“脉冲”执行。
/// 脉冲结束后必须等到更新的帧序号才接受下一次纵向按键，避免拿旧画面连点。
/// </summary>
public sealed class KeyboardPulseController : IDisposable
{
    private const ushort ScanW = 0x11;
    private const ushort ScanA = 0x1E;
    private const ushort ScanS = 0x1F;
    private const ushort ScanD = 0x20;
    private const ushort ScanLeftShift = 0x2A;

    private enum PulseState { Idle, Pulsing, WaitingFrame }

    private readonly Thread worker;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly object gate = new();
    private MovementIntent intent = new(MovementKeys.None, MovementKeys.None, VerticalPulseKind.None, 0, -1, false);
    private MovementKeys applied = MovementKeys.None;
    private PulseState state = PulseState.Idle;
    private long pulseFrame = -1;
    private double pulseUntil;
    private double holdUntil;
    private bool sprintWanted;
    private bool sprintInjected;
    private bool disposed;

    public KeyboardPulseController()
    {
        worker = new Thread(Run) { IsBackground = true, Name = "XXB keyboard pulse" };
        worker.Start();
    }

    /// <summary>巡线线程每帧下发意图；横向键立即生效，纵向脉冲不被打断。</summary>
    public void Drive(MovementIntent next)
    {
        lock (gate) intent = next;
    }

    /// <summary>短时间按住一组键（用于找鱼/对准阶段的 150ms 前进）。</summary>
    public void HoldFor(MovementKeys keys, int milliseconds)
    {
        lock (gate)
        {
            intent = new MovementIntent(keys, MovementKeys.None, VerticalPulseKind.None, 0, -1, true);
            holdUntil = clock.Elapsed.TotalSeconds + Math.Max(30, milliseconds) / 1000.0;
            sprintWanted = false;
        }
    }

    /// <summary>
    /// 奔跑意图。物理状态用 GetAsyncKeyState 判定，已经按着就不重复注入；松开了立刻补按。
    /// 绕码头也照常按住，不再强制松开。
    /// </summary>
    public void SetSprint(bool wanted)
    {
        lock (gate) sprintWanted = wanted;
    }

    /// <summary>只松开纵向修正键，保留横向常按键。</summary>
    public void ReleaseVertical()
    {
        lock (gate)
        {
            intent = intent with { Vertical = MovementKeys.None, Kind = VerticalPulseKind.None };
            state = PulseState.Idle;
            ApplyKeys(intent.Hold);
        }
    }

    /// <summary>立即松开全部键（安全模式、失焦、结束）。</summary>
    public void StopAll()
    {
        lock (gate)
        {
            intent = intent with
            {
                Hold = MovementKeys.None,
                Vertical = MovementKeys.None,
                Kind = VerticalPulseKind.None,
                Enabled = false
            };
            holdUntil = 0;
            state = PulseState.Idle;
            ApplyKeys(MovementKeys.None);
            ReleaseSprint();
            sprintWanted = false;
        }
    }

    private void Run()
    {
        while (true)
        {
            Thread.Sleep(1);
            lock (gate)
            {
                if (disposed) return;
                var now = clock.Elapsed.TotalSeconds;
                if (holdUntil > 0 && now >= holdUntil)
                {
                    holdUntil = 0;
                    intent = intent with { Enabled = false, Hold = MovementKeys.None };
                }
                ApplyKeys(ComputeTarget(now));
                UpdateSprint();
            }
        }
    }

    private void UpdateSprint()
    {
        if (!sprintWanted)
        {
            ReleaseSprint();
            return;
        }

        // 物理键已经按着（用户自己按的或本线程注入的）就不重复注入。
        // 只要物理状态是松开的就立刻补按，不等重按间隔；
        // 奔跑期间必须持续按住，否则角色会掉回走路速度。
        if (FishingInput.IsLeftShiftHeld())
        {
            sprintInjected = true;
            return;
        }

        if (FishingInput.SendKey(ScanLeftShift, up: false))
            sprintInjected = true;
    }

    private void ReleaseSprint()
    {
        if (!sprintInjected)
            return;
        FishingInput.SendKey(ScanLeftShift, up: true);
        sprintInjected = false;
    }

    private MovementKeys ComputeTarget(double now)
    {
        if (!intent.Enabled)
        {
            state = PulseState.Idle;
            return MovementKeys.None;
        }

        var target = intent.Hold;
        switch (state)
        {
            case PulseState.Pulsing:
                if (now >= pulseUntil)
                    state = PulseState.WaitingFrame;
                else
                    target |= intent.Vertical;
                break;
            case PulseState.WaitingFrame:
                if (intent.FrameSequence > pulseFrame)
                    state = PulseState.Idle;
                break;
            default:
                if (intent.Vertical != MovementKeys.None && intent.Kind != VerticalPulseKind.None)
                {
                    if (intent.Kind == VerticalPulseKind.Hold)
                    {
                        target |= intent.Vertical;
                    }
                    else
                    {
                        target |= intent.Vertical;
                        state = PulseState.Pulsing;
                        pulseFrame = intent.FrameSequence;
                        pulseUntil = now + Math.Max(30, intent.PulseMilliseconds) / 1000.0;
                    }
                }
                break;
        }
        return target;
    }

    private void ApplyKeys(MovementKeys target)
    {
        if (target == applied) return;
        Update(MovementKeys.Forward, ScanW, target);
        Update(MovementKeys.Back, ScanS, target);
        Update(MovementKeys.Left, ScanA, target);
        Update(MovementKeys.Right, ScanD, target);
    }

    private void Update(MovementKeys key, ushort scan, MovementKeys target)
    {
        var down = (target & key) != 0;
        if (down == ((applied & key) != 0)) return;
        if (!FishingInput.SendKey(scan, up: !down)) return;
        applied = down ? applied | key : applied & ~key;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ApplyKeys(MovementKeys.None);
            ReleaseSprint();
        }
        worker.Join(500);
    }
}
