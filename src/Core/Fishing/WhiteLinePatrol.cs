namespace XXB.Core.Fishing;

public sealed record WhiteLineOptions(int FeetX = 960, int FeetY = 680, int InnerRadius = 150,
    int OuterRadius = 500, int RadiusGrowth = 240, int FeetGap = 45, int Arc = 135, int MinimumPoints = 25,
    int MaximumHalfWidth = 80, int TopComponents = 3, int MinimumRadialSpan = 0, int ResumeFrom = 90, int ResumeTo = 150,
    bool InnerRing = false, int DPulseMilliseconds = 300, int DPulseIntervalMilliseconds = 5000,
    int ArcStart = 45)
{
    /// <summary>扇区起点归一化到 0–360（0=右、90=下、180=左、270=上）。</summary>
    public int SectorStart => ((ArcStart % 360) + 360) % 360;

    /// <summary>扇区终点（不含起点本身），跨 360 时自动回绕。</summary>
    public int ArcEnd => (SectorStart + Arc) % 360;

    /// <summary>扇区是否覆盖脚点上方（角度 &gt; 180），决定要不要采上半屏。</summary>
    public bool CoversFront => SectorStart + Arc > 180;
}

[Flags]
public enum MovementKeys { None = 0, Forward = 1, Left = 2, Back = 4, Right = 8 }

public readonly record struct PatrolDecision(MovementKeys Keys, bool Turn = false, bool Stop = false,
    bool TurnLeft = false);
public readonly record struct WhiteLineSample(double Angle, bool WithinInitialRadius);

public sealed class WhiteLinePatrol(WhiteLineOptions options)
{
    private TimeSpan? lostSince;
    private int growth;
    private bool searching;
    private int totalTurn;
    public int Radius => options.OuterRadius + growth;

    public PatrolDecision Update(WhiteLineSample? sample, TimeSpan now, bool safeMode, int turnAmount)
    {
        if (sample is { } line)
        {
            // 恢复窗口的两条生效规则：
            // 1) 窄扇区（Arc ≤ 180）照旧生效；
            // 2) 扇区放宽到前方后默认不再卡恢复（否则 90–150 的旧窗口会把前方的线判成"没对准"
            //    一直转圈），除非用户主动把窗口上沿挪到 180 以上（说明明确要按方向筛）。
            if (searching && ResumeWindowApplies &&
                (line.Angle < options.ResumeFrom || line.Angle > options.ResumeTo) && totalTurn < 12000)
                return Turn(turnAmount);
            lostSince = null;
            searching = false;
            totalTurn = 0;
            if (line.WithinInitialRadius)
                growth = 0;
            return new(((int)Math.Round(line.Angle / 45) % 8) switch
            {
                3 => MovementKeys.Left | MovementKeys.Back,
                4 => MovementKeys.Left,
                5 => MovementKeys.Left | MovementKeys.Forward,
                6 => MovementKeys.Forward,
                7 => MovementKeys.Right | MovementKeys.Forward,
                _ => MovementKeys.Back
            });
        }

        var lostFor = now - (lostSince ??= now);
        if (!safeMode && lostFor >= TimeSpan.FromSeconds(7))
            return new(MovementKeys.None, Stop: true);
        // 丢线不再按时间逐步扩半径：直接拉到最大搜索范围，省掉那段"慢慢扫"的等待。
        growth = options.RadiusGrowth;
        if (lostFor >= TimeSpan.FromMilliseconds(400))
        {
            searching = true;
            return Turn(turnAmount);
        }
        return new(MovementKeys.None);
    }

    private bool ResumeWindowApplies =>
        !options.CoversFront || options.ResumeFrom > 180 || options.ResumeTo > 180;

    private PatrolDecision Turn(int amount)
    {
        totalTurn += Math.Abs(amount);
        // 内圈寻路找不到线时向左转，外圈保持向右；其余逻辑完全一致。
        return new(MovementKeys.None, Turn: true, TurnLeft: options.InnerRing);
    }
}
