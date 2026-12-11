namespace XXB.Core.Fishing;

public sealed record WhiteLineOptions(int FeetX = 960, int FeetY = 680, int InnerRadius = 150,
    int OuterRadius = 500, int RadiusGrowth = 240, int FeetGap = 45, int Arc = 135, int MinimumPoints = 25,
    int MaximumHalfWidth = 80, int TopComponents = 3, int MinimumRadialSpan = 0, int ResumeFrom = 90, int ResumeTo = 150,
    bool InnerRing = false, int DPulseMilliseconds = 300, int DPulseIntervalMilliseconds = 1000);

[Flags]
public enum MovementKeys { None = 0, Forward = 1, Left = 2, Back = 4, Right = 8 }

public readonly record struct PatrolDecision(MovementKeys Keys, bool Turn = false, bool Stop = false,
    bool TurnLeft = false);
public readonly record struct WhiteLineSample(double Angle, bool WithinInitialRadius);

public sealed class WhiteLinePatrol(WhiteLineOptions options)
{
    private TimeSpan? lostSince;
    private TimeSpan nextGrowth;
    private int growth;
    private bool searching;
    private int totalTurn;
    public int Radius => options.OuterRadius + growth;

    public PatrolDecision Update(WhiteLineSample? sample, TimeSpan now, bool safeMode, int turnAmount)
    {
        if (sample is { } line)
        {
            if (searching && (line.Angle < options.ResumeFrom || line.Angle > options.ResumeTo) && totalTurn < 12000)
                return Turn(turnAmount);
            lostSince = null;
            searching = false;
            totalTurn = 0;
            if (line.WithinInitialRadius)
                growth = 0;
            return new((int)Math.Round(line.Angle / 45) switch
            {
                3 => MovementKeys.Left | MovementKeys.Back,
                4 => MovementKeys.Left,
                _ => MovementKeys.Back
            });
        }

        var lostFor = now - (lostSince ??= now);
        if (!safeMode && lostFor >= TimeSpan.FromSeconds(7))
            return new(MovementKeys.None, Stop: true);
        if (growth < options.RadiusGrowth)
        {
            if (now >= nextGrowth)
            {
                growth = Math.Min(growth + 60, options.RadiusGrowth);
                nextGrowth = now + TimeSpan.FromMilliseconds(250);
            }
        }
        else if (lostFor >= TimeSpan.FromSeconds(1))
        {
            searching = true;
            return Turn(turnAmount);
        }
        return new(MovementKeys.None);
    }

    private PatrolDecision Turn(int amount)
    {
        totalTurn += Math.Abs(amount);
        // 内圈寻路找不到线时向左转，外圈保持向右；其余逻辑完全一致。
        return new(MovementKeys.None, Turn: true, TurnLeft: options.InnerRing);
    }
}
