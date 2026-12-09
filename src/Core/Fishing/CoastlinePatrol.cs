namespace XXB.Core.Fishing;

public enum PatrolMethod { WhiteLine, Coastline }
public enum CoastlineDirection { Left = 0, Right = 1, Auto = 2 }

public sealed record CoastlineOptions(string Model = "", int Confidence = 35, int MaskThreshold = 50,
    int TargetX = 50, int ShoreGap = 120, double DockBack = 1.5, double DockRight = 3, double DockForward = 3,
    double DockCooldown = 3, int DockConfirm = 3, int TurnSpeed = 1000, int MinimumTurnSpeed = 1500,
    bool AllowSeaOnlyNavigation = false, int MouseStepMilliseconds = 40)
{
    public CoastlineDirection Direction { get; init; } = CoastlineDirection.Right;
}

public readonly record struct CoastlineObservation(double? Heading, double? Gap, bool DockInLane,
    bool Footing, bool RightClear, bool BackClear, bool ForwardClear,
    bool BackRightClear = false, bool ForwardRightClear = false, CoastlineMotionState Motion = CoastlineMotionState.Unknown)
{
    public bool SeaOnlyFallback { get; init; }
    /// <summary>巡线带内没拟合到岸线、改由全屏拟合得到的定向（此时不转视角，只按方向键走）。</summary>
    public bool FullScreenFallback { get; init; }
    /// <summary>朝岸线的最短方向（屏幕坐标，y 向下为正）：(dx, dy)。</summary>
    public (double Dx, double Dy)? WalkDirection { get; init; }
    public (double Slope, double X, double Y)? SeaEdge { get; init; }
    public bool LeftDockInLane { get; init; }
    public bool LeftClear { get; init; }
    public bool BackLeftClear { get; init; }
    public bool ForwardLeftClear { get; init; }
    public bool AutoReverseSignal { get; init; }

    public static CoastlineObservation FromMasks(byte[] mask, int width, int height, int feetX, int feetY,
        bool allowSeaOnlyNavigation = false)
    {
        const int sea = 1, beach = 2, dock = 4;
        var yMin = Math.Max(0, feetY - height / 2);
        var yMax = Math.Min(height, feetY + height / 10);
        var points = Collect(feetX - width * 30 / 100, feetX + width * 36 / 100, yMin, yMax);
        double? heading = null, gap = null;
        (double Slope, double X, double Y)? shoreFit = null;
        (double Dx, double Dy)? walk = null;
        var seaOnlyFallback = false;
        var fullScreenFallback = false;
        if (Fit(points, width * .12) is { } fit)
        {
            var local = Fit(points.Where(point => point.X >= feetX - width * .14 && point.X <= feetX + width * .12).ToList(),
                width * .08) ?? fit;
            var y = local.Y + local.Slope * (feetX - local.X);
            if (y >= yMin && y < yMax)
            {
                shoreFit = local;
                gap = (feetY - y) * 1080 / height;
                heading = (feetX + local.Slope * height * .4) / width;
            }
        }
        // 巡线带内没结果时退到全屏：全屏拟合出岸线就沿最近方向走过去，不转视角。
        if (heading is null) ScanFullFrame();
        if (heading is null && allowSeaOnlyNavigation)
        {
            points.Clear();
            for (var x = Math.Max(0, feetX - width * 30 / 100); x < Math.Min(width, feetX + width * 36 / 100); x += Math.Max(2, width / 100))
            {
                var edgeY = -1;
                for (var y = yMax - 1; y >= yMin; y--)
                {
                    var value = mask[y * width + x];
                    if ((value & dock) != 0)
                        break;
                    if ((value & sea) != 0)
                    {
                        edgeY = y;
                        break;
                    }
                }
                if (edgeY >= yMin && edgeY + 1 < yMax &&
                    (mask[(edgeY + 1) * width + x] & (sea | dock)) == 0)
                    points.Add((x, edgeY + .5));
            }

            if (FitSeaEdge(points, width * .12, height * .04) is { } edgeFit)
            {
                var local = FitSeaEdge(points.Where(point => point.X >= feetX - width * .14 &&
                    point.X <= feetX + width * .12).ToList(), width * .08, height * .04) ?? edgeFit;
                var y = local.Y + local.Slope * (feetX - local.X);
                if (y >= yMin && y < yMax)
                {
                    shoreFit = local;
                    seaOnlyFallback = true;
                    gap = (feetY - y) * 1080 / height;
                    heading = (feetX + local.Slope * height * .4) / width;
                }
            }
        }
        if (heading is null && !allowSeaOnlyNavigation)
        {
            long xSum = 0;
            var count = 0;
            for (var y = yMin; y < feetY - height * .08; y++)
            for (var x = width / 20; x < width * 19 / 20; x++)
                if ((mask[y * width + x] & (sea | dock)) == sea)
                {
                    xSum += x;
                    count++;
                }
            if (count >= width * height * .02)
                heading = (double)xSum / count / width;
        }

        var footLeft = feetX - width * .035;
        var footRight = feetX + width * .035;
        var footBottom = feetY + height * .04;
        var footing = (seaOnlyFallback
            ? LandCoverage(footLeft, feetY, feetX - width * .015, footBottom) >= .9 ||
                LandCoverage(feetX + width * .015, feetY, footRight, footBottom) >= .9
            : Coverage(footLeft, feetY, feetX - width * .015, footBottom, beach) >= .55 ||
                Coverage(feetX + width * .015, feetY, footRight, footBottom, beach) >= .55) &&
            Coverage(footLeft, feetY, footRight, footBottom, dock) < .01;
        var dockInLane = HasDockInLane(1);
        return new(heading, gap, dockInLane, footing,
            Traverse(0, 1),
            Walkable(footLeft, feetY + height * .025, footRight, feetY + height * .09),
            Walkable(footLeft, feetY - height * .12, footRight, feetY - height * .04),
            Traverse(height * .07, 1),
            Traverse(-height * .08, 1))
        {
            SeaOnlyFallback = seaOnlyFallback,
            FullScreenFallback = fullScreenFallback,
            WalkDirection = walk,
            SeaEdge = seaOnlyFallback ? shoreFit : null,
            LeftDockInLane = HasDockInLane(-1),
            LeftClear = Traverse(0, -1),
            BackLeftClear = Traverse(height * .07, -1),
            ForwardLeftClear = Traverse(-height * .08, -1)
        };

        // 逐列取「海→滩」交界的中点：从区间底部往上找第一个海像素，再往下 14% 高度内找沙滩。
        List<(double X, double Y)> Collect(float x0, float x1, int y0, int y1)
        {
            var found = new List<(double X, double Y)>();
            var step = Math.Max(2, width / 100);
            var first = Math.Max(0, (int)Math.Ceiling(x0));
            var last = Math.Min(width, (int)Math.Ceiling(x1));
            for (var x = first; x < last; x += step)
            {
                for (var y = y1 - 1; y >= y0; y--)
                {
                    if (mask[y * width + x] != sea)
                        continue;
                    var limit = Math.Min(Math.Min(y1, height), y + height * 14 / 100);
                    for (var below = y + 1; below < limit; below++)
                        if (mask[below * width + x] == beach)
                        {
                            found.Add((x, (y + below) / 2d));
                            break;
                        }
                    break;
                }
            }
            return found;
        }

        // 全屏兜底：整幅图找岸线，成功则给出「朝岸线的最短方向」，由决策层只按键不走视角。
        void ScanFullFrame()
        {
            var wide = Collect(0, width, 0, height);
            if (Fit(wide, width * .12) is not { } wideFit)
                return;
            var local = Fit(wide.Where(point => point.X >= feetX - width * .14 && point.X <= feetX + width * .12).ToList(),
                width * .08) ?? wideFit;
            var y = local.Y + local.Slope * (feetX - local.X);
            if (y < 0 || y >= height)
                return;
            shoreFit = local;
            fullScreenFallback = true;
            gap = (feetY - y) * 1080 / height;
            heading = (feetX + local.Slope * height * .4) / width;
            // 拟合线的法向就是到岸线的最短方向；符号按「岸线在脚下点的上方还是下方」定。
            var sign = feetY >= y ? 1 : -1;
            walk = (sign * local.Slope, (double)-sign);
        }

        bool HasDockInLane(int side)
        {
            var firstX = feetX + side * width * 28 / 1920d;
            var lastX = feetX + side * width * 300 / 1920d;
            return Coverage(Math.Min(firstX, lastX), feetY - height * 100 / 1080d,
                Math.Max(firstX, lastX), feetY + height * 100 / 1080d, dock) >= .4;
        }

        bool Traverse(double vertical, int side)
        {
            var near = feetX + side * (int)(width * .035);
            var far = feetX + side * (int)(width * .12);
            var left = Math.Min(near, far);
            var right = Math.Max(near, far);
            var radius = Math.Max(2, height * .025);
            var distance = far - feetX;
            if (left < 0 || right > width || right - left < 3)
                return false;
            // Check every third of the swept path, including the space between the endpoints.
            for (var section = 0; section < 3; section++)
            {
                var area = 0;
                var sand = 0;
                var water = 0;
                var obstacles = 0;
                for (var x = left + (right - left) * section / 3; x < left + (right - left) * (section + 1) / 3; x++)
                {
                    var center = feetY + vertical * (x - feetX) / distance;
                    var first = (int)Math.Ceiling(center - radius);
                    var last = (int)Math.Floor(center + radius);
                    if (first < 0 || last >= height)
                        return false;
                    for (var y = first; y <= last; y++)
                    {
                        var value = mask[y * width + x];
                        area++;
                        if ((value & dock) != 0) obstacles++;
                        if (seaOnlyFallback)
                        {
                            if (IsLandwardPixel(x, y)) sand++;
                            else if ((value & sea) != 0) water++;
                        }
                        else
                        {
                            if ((value & beach) != 0) sand++;
                            else if ((value & sea) != 0) water++;
                        }
                    }
                }
                var minimumLand = seaOnlyFallback ? .9 : .55;
                if (area == 0 || sand < area * minimumLand || obstacles >= area * .01 || water >= area * .10)
                    return false;
            }
            return true;
        }

        bool Walkable(double x0, double y0, double x1, double y1) =>
            x0 >= 0 && y0 >= 0 && x1 <= width && y1 <= height &&
            (seaOnlyFallback ? LandCoverage(x0, y0, x1, y1) >= .9 : Coverage(x0, y0, x1, y1, beach) >= .55) &&
            Coverage(x0, y0, x1, y1, dock) < .01;

        double LandCoverage(double x0, double y0, double x1, double y1)
        {
            var left = Math.Clamp((int)x0, 0, width);
            var right = Math.Clamp((int)x1, 0, width);
            var top = Math.Clamp((int)y0, 0, height);
            var bottom = Math.Clamp((int)y1, 0, height);
            var area = (right - left) * (bottom - top);
            if (area <= 0)
                return 0;
            var land = 0;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                if (IsLandwardPixel(x, y))
                    land++;
            return (double)land / area;
        }

        bool IsLandwardPixel(int x, int y)
        {
            var edge = shoreFit!.Value;
            var edgeY = edge.Y + edge.Slope * (x - edge.X);
            var margin = Math.Max(2, height * .015);
            return y >= edgeY + margin && (mask[y * width + x] & (sea | dock)) == 0;
        }

        double Coverage(double x0, double y0, double x1, double y1, int bit)
        {
            var left = Math.Clamp((int)x0, 0, width);
            var right = Math.Clamp((int)x1, 0, width);
            var top = Math.Clamp((int)y0, 0, height);
            var bottom = Math.Clamp((int)y1, 0, height);
            var area = (right - left) * (bottom - top);
            if (area <= 0)
                return 0;
            var active = 0;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                if ((mask[y * width + x] & bit) != 0)
                    active++;
            return (double)active / area;
        }
    }

    private static (double Slope, double X, double Y)? Fit(List<(double X, double Y)> points, double minimumSpan)
    {
        if (points.Count < 6 || points[^1].X - points[0].X < minimumSpan)
            return null;
        var centerX = points.Average(point => point.X);
        var centerY = points.Average(point => point.Y);
        var denominator = points.Sum(point => Math.Pow(point.X - centerX, 2));
        var slope = points.Sum(point => (point.X - centerX) * (point.Y - centerY)) / denominator;
        return (slope, centerX, centerY);
    }

    private static (double Slope, double X, double Y)? FitSeaEdge(List<(double X, double Y)> points,
        double minimumSpan, double maximumResidual)
    {
        if (Fit(points, minimumSpan) is not { } initial)
            return null;
        var inliers = points.Where(point =>
            Math.Abs(point.Y - (initial.Y + initial.Slope * (point.X - initial.X))) <= maximumResidual).ToList();
        if (inliers.Count < Math.Max(6, Math.Ceiling(points.Count * .65)))
            return null;
        return Fit(inliers, minimumSpan);
    }
}

public readonly record struct CoastlineDecision(MovementKeys Keys, int Turn, string Phase, bool Stop = false,
    int HoldMilliseconds = 500)
{
    public bool DirectionChanged { get; init; }
    /// <summary>绕行码头流程（后退 / 侧移 / 前进 / 等待），这段不按 Shift 奔跑。</summary>
    public bool DockDetour { get; init; }
    /// <summary>
    /// 只有带横向按键（A/D）的贴岸巡路才奔跑。纯 W / 纯 S 是对准离岸距的修正动作，
    /// 跑了会冲过头，所以不按 Shift。
    /// </summary>
    public bool SprintAllowed => !DockDetour && !Stop &&
        (Keys & (MovementKeys.Left | MovementKeys.Right)) != MovementKeys.None;
}
public enum CoastlineMotionState { Unknown, Moving, Stuck }

public sealed class CoastlinePatrol(CoastlineOptions options)
{
    private static readonly TimeSpan AutoReverseWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AutoReverseCooldown = TimeSpan.FromSeconds(5);
    // 自动换向模式的绕码头节奏固定为 S 1.0s → A/D 2.0s → W 3.0s，三段走完立刻回到海岸巡线，不再等冷却。
    private static readonly TimeSpan AutoDockBack = TimeSpan.FromMilliseconds(1000);
    private static readonly TimeSpan AutoDockSide = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan AutoDockForward = TimeSpan.FromMilliseconds(3000);
    /// <summary>找不到海岸线时先原地小幅转向的时长。</summary>
    private static readonly TimeSpan CoastScanHold = TimeSpan.FromSeconds(4);
    /// <summary>原地找过之后左右扫描的时长；仍无海岸线才停止巡线。</summary>
    private static readonly TimeSpan CoastScanDuration = TimeSpan.FromSeconds(2);
    /// <summary>扫描时左右换向的周期（ms）。</summary>
    private const int CoastScanFlipMilliseconds = 500;
    /// <summary>扫描起始幅度（相对 TurnSpeed 的倍数）。</summary>
    private const double CoastScanStartRatio = .40;
    /// <summary>扫描幅度上限（相对 TurnSpeed 的倍数），随扫描进度线性增长到此值。</summary>
    private const double CoastScanMaxRatio = 2.0;
    /// <summary>一步移动指令的保持时长：这段时间内不再产生新的判断，走完再重新评估。</summary>
    private static readonly TimeSpan MovementStep = TimeSpan.FromMilliseconds(100);
    private readonly Queue<(TimeSpan Time, bool Hit)> autoReverseSamples = [];
    private TimeSpan? dockSince;
    private TimeSpan? unresolvedSince;
    private TimeSpan? previousUpdate;
    private TimeSpan autoReverseCooldownUntil;
    private string? unresolvedPhase;
    private CoastlineDirection activeDirection = options.Direction == CoastlineDirection.Auto
        ? CoastlineDirection.Left
        : options.Direction;
    private int dockHits;
    private int turnDirection = -1;
    private bool steering;
    private bool autoReverseLatched;
    private bool pendingAutoReverse;
    private double? heading;
    private MovementKeys latchedKeys;
    private string latchedPhase = "";
    /// <summary>锁住的这一步是"全屏兜底"产生的：锁定期内也不许转视角。</summary>
    private bool latchedNoTurn;
    private TimeSpan latchedUntil;

    // Pause navigation without discarding direction, signal history, or cooldown.
    public void ResetNavigation()
    {
        dockSince = null;
        unresolvedSince = null;
        previousUpdate = null;
        unresolvedPhase = null;
        dockHits = 0;
        turnDirection = -1;
        steering = false;
        heading = null;
        latchedKeys = MovementKeys.None;
        latchedNoTurn = false;
        latchedUntil = TimeSpan.Zero;
    }

    public CoastlineDecision Update(CoastlineObservation sample, TimeSpan now, bool safeMode, bool sprintHeld = false)
    {
        var interval = previousUpdate is { } previousTime ? (now - previousTime).TotalSeconds : .05;
        previousUpdate = now;

        if (safeMode)
            latchedKeys = MovementKeys.None;
        else if (latchedKeys != MovementKeys.None)
        {
            if (now < latchedUntil)
            {
                // 一步 WASD 没走完之前不做任何其它判断：码头、岸距修正、换向、停止都往后排，
                // 只保留转向修正，免得按住方向键期间被中途改键或刹停。
                // 全屏兜底那一步例外：整段都不许转视角。
                if (latchedNoTurn)
                    return new(latchedKeys, 0, latchedPhase);
                if (sample.Heading is { } seen)
                {
                    var heldTarget = TargetHeading();
                    return new(latchedKeys, Correction(Smooth(seen, heldTarget) - heldTarget), latchedPhase);
                }
                return new(latchedKeys, 0, latchedPhase);
            }
            latchedKeys = MovementKeys.None;
            latchedNoTurn = false;
        }

        var autoReverseTriggered = options.Direction == CoastlineDirection.Auto &&
            ObserveAutoReverseSignal(sample.AutoReverseSignal, now);
        if (autoReverseTriggered && now >= autoReverseCooldownUntil)
        {
            if (dockSince is not null)
                pendingAutoReverse = true;
            else
                return ReverseDirection(now);
        }
        if (pendingAutoReverse && dockSince is null && now >= autoReverseCooldownUntil)
        {
            pendingAutoReverse = false;
            return ReverseDirection(now);
        }

        var stuck = !safeMode && sample.Motion == CoastlineMotionState.Stuck;
        var direction = activeDirection == CoastlineDirection.Left ? -1 : 1;
        var sideKey = direction < 0 ? MovementKeys.Left : MovementKeys.Right;
        var sideLabel = direction < 0 ? "左移" : "右移";
        var dockInLane = direction < 0 ? sample.LeftDockInLane : sample.DockInLane;
        var sideClear = direction < 0 ? sample.LeftClear : sample.RightClear;
        var backSideClear = direction < 0 ? sample.BackLeftClear : sample.BackRightClear;
        var forwardSideClear = direction < 0 ? sample.ForwardLeftClear : sample.ForwardRightClear;
        if (dockSince is { } start)
        {
            if (stuck)
                return new(MovementKeys.None, 0, "绕行码头时人物卡住", Stop: true) { DockDetour = true };
            // 自动换向模式用固定节奏（S 1.0s → A/D 2.0s → W 3.0s，无冷却）；手动左/右巡线仍读界面上的码头动作参数。
            var autoDock = options.Direction == CoastlineDirection.Auto;
            var backSeconds = autoDock ? AutoDockBack.TotalSeconds : options.DockBack;
            var sideSeconds = autoDock ? AutoDockSide.TotalSeconds : options.DockRight;
            var forwardSeconds = autoDock ? AutoDockForward.TotalSeconds : options.DockForward;
            var cooldownSeconds = autoDock ? 0 : options.DockCooldown;
            var elapsed = (now - start).TotalSeconds;
            if (elapsed < backSeconds)
                return new(MovementKeys.Back, 0, "绕行码头：后退") { DockDetour = true };
            if (elapsed < backSeconds + sideSeconds)
                return new(sideKey, 0, $"绕行码头：{sideLabel}") { DockDetour = true };
            if (elapsed < backSeconds + sideSeconds + forwardSeconds)
                return new(MovementKeys.Forward, 0, "绕行码头：前进") { DockDetour = true };
            if (elapsed < backSeconds + sideSeconds + forwardSeconds + cooldownSeconds)
                return new(MovementKeys.None, 0, "绕行码头：等待") { DockDetour = true };
            dockSince = null;
            dockHits = 0;
            if (pendingAutoReverse)
            {
                pendingAutoReverse = false;
                return ReverseDirection(now);
            }
        }
        if (dockInLane)
        {
            if (++dockHits >= options.DockConfirm)
            {
                // 绕码头全程不允许奔跑：Shift 还按着就先松手，等物理状态确认为松开再开始后退。
                if (sprintHeld)
                    return new(MovementKeys.None, 0, "绕行码头：松开奔跑") { DockDetour = true };

                dockSince = now;
                unresolvedSince = null;
                return new(MovementKeys.Back, 0, "绕行码头：后退") { DockDetour = true };
            }
            return new(MovementKeys.None, 0, direction < 0 ? "确认左前方码头" : "确认右前方码头")
            {
                DockDetour = true
            };
        }
        dockHits = 0;
        if (sample.Heading is not { } observed)
        {
            heading = null;
            steering = false;
            return ScanForCoast();
        }
        // 看到海岸线就清零"找海岸"计时，避免短暂丢失后又立刻判失败。
        unresolvedSince = null;

        // TargetX 是“向右巡线”时的目标值。向左巡线时海岸线斜率符号相反，
        // 取补数（43 ↔ 57）才能让两个方向的贴海角度对称，否则一边贴海、一边爬岸。
        var target = TargetHeading();
        heading = Smooth(observed, target);
        var error = heading.Value - target;
        // 全屏兜底：巡线带内没岸线、但整幅图拟合到了 → 不转视角，按方向键朝岸线走过去。
        // 这一步的锁定期同样禁止转向，等岸线进入巡线带后自然回到正常纠偏。
        if (sample.FullScreenFallback)
        {
            var keys = sample.WalkDirection is { } walkVector
                ? DirectionKeys(walkVector.Dx, walkVector.Dy)
                : MovementKeys.Forward;
            HoldStep(keys, "全屏兜底：走向岸线", noTurn: true);
            return new(keys, 0, "全屏兜底：走向岸线");
        }
        var correction = Correction(error);
        if (Math.Abs(error) > (sample.Gap.HasValue ? .17 : .24))
            return Wait("调整面海方向", correction, 4);
        // 方向一确认就直接走位（原「连续 3 帧确认」已移除）：heading 已做 0.65 平滑并带死区，
        // 再多等两帧只会让收杆后的起步慢约 100ms。
        // 兜底：岸距超过目标岸距两倍时，忽略侧移组合与可走性筛选，只按 W 把人往岸边拉。
        if (sample.Gap is { } overGap && overGap > options.ShoreGap * 2)
        {
            HoldStep(MovementKeys.Forward, "岸距过远：只按前进");
            return new(MovementKeys.Forward, correction, "岸距过远：只按前进");
        }
        var distanceCorrection = sample.Gap switch
        {
            { } gap when gap < options.ShoreGap - 35 => MovementKeys.Back,
            { } gap when gap > options.ShoreGap + 35 => MovementKeys.Forward,
            _ => MovementKeys.None
        };
        var move = distanceCorrection switch
        {
            MovementKeys.Back when backSideClear => MovementKeys.Back | sideKey,
            MovementKeys.Forward when forwardSideClear => MovementKeys.Forward | sideKey,
            _ when sideClear => sideKey,
            _ when backSideClear => MovementKeys.Back | sideKey,
            _ when forwardSideClear && distanceCorrection != MovementKeys.Back => MovementKeys.Forward | sideKey,
            MovementKeys.Back when sample.BackClear => MovementKeys.Back,
            MovementKeys.Forward when sample.ForwardClear => MovementKeys.Forward,
            _ => MovementKeys.None
        };
        unresolvedSince = null;
        HoldStep(move, "沿海岸巡逻");
        return new(move, correction, "沿海岸巡逻");

        double TargetHeading() => (activeDirection == CoastlineDirection.Left
            ? 100 - options.TargetX
            : options.TargetX) / 100d;

        double Smooth(double observed, double targetHeading)
        {
            if (heading is { } previous && (previous - targetHeading) * (observed - targetHeading) < 0)
                heading = targetHeading;
            else
                heading = heading is { } last ? last + (observed - last) * .65 : observed;
            return heading.Value;
        }

        int Correction(double error)
        {
            var magnitude = Math.Abs(error);
            // 进入 0.07、退出 0.045：给截图/推理延迟留余量，避免过冲后在死区边缘反复反向。
            steering = magnitude > (steering && Math.Sign(error) == turnDirection ? .045 : .07);
            if (steering)
                turnDirection = Math.Sign(error);
            return steering ? Turn(Math.Pow(Math.Clamp((magnitude - .045) / (.24 - .045), 0, 1), 2)) : 0;
        }

        // 屏幕方向 → 方向键组合（y 向下为正）：0°=右、90°=前、±180°=左、-90°=后。
        static MovementKeys DirectionKeys(double dx, double dy)
        {
            if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
                return MovementKeys.Forward;
            var angle = Math.Atan2(-dy, dx) * 180 / Math.PI;
            var bucket = ((int)Math.Round(angle / 45) * 45 % 360 + 360) % 360;
            return bucket switch
            {
                0 => MovementKeys.Right,
                45 => MovementKeys.Forward | MovementKeys.Right,
                90 => MovementKeys.Forward,
                135 => MovementKeys.Forward | MovementKeys.Left,
                180 => MovementKeys.Left,
                225 => MovementKeys.Back | MovementKeys.Left,
                270 => MovementKeys.Back,
                _ => MovementKeys.Back | MovementKeys.Right
            };
        }

        // 只要真的按了方向键，就把这一步锁住，走完之前不重新判断。
        void HoldStep(MovementKeys keys, string phase, bool noTurn = false)
        {
            if (keys == MovementKeys.None)
                return;
            latchedKeys = keys;
            latchedPhase = phase;
            latchedNoTurn = noTurn;
            latchedUntil = now + MovementStep;
        }

        int Turn(double fraction, bool scan = false)
        {
            var speed = Math.Clamp(options.TurnSpeed, 200, 8000);
            // 旧配置里 MinimumTurnSpeed(1500) 往往大于 TurnSpeed(1000)，
            // 被 clamp 后下限等于上限，小偏差也会满速。这里改成按比例回落，
            // 保证“偏差小慢、偏差大快”真的生效。
            var minimum = options.MinimumTurnSpeed >= speed
                ? speed * .15
                : Math.Clamp(options.MinimumTurnSpeed, 200, speed);
            // 扫描要允许幅度超过 TurnSpeed（0.4~2.0 倍），所以保留原 max 语义；
            // 正常纠偏才按偏差在 floor~speed 之间插值。
            double velocity;
            if (scan)
            {
                velocity = Math.Max(minimum, speed * fraction);
            }
            else
            {
                var normalized = Math.Clamp(fraction, 0, 1);
                // fraction=0（误差刚进死区）必须归零，否则会以地板速度穿过目标角再反向，形成来回摆。
                // 前 12% 做淡入，避免刚出死区时从 0 阶跃到地板。
                var ramp = Math.Clamp(normalized / .12, 0, 1);
                velocity = (minimum + (speed - minimum) * normalized) * ramp;
            }
            return turnDirection * (int)Math.Round(velocity * Math.Clamp(interval, .02, .15));
        }

        CoastlineDecision Wait(string phase, int angle, double seconds)
        {
            if (unresolvedPhase != phase || unresolvedSince is null)
                unresolvedSince = now;
            unresolvedPhase = phase;
            return !safeMode && now - unresolvedSince.Value >= TimeSpan.FromSeconds(seconds)
                ? new(MovementKeys.None, 0, phase, Stop: true)
                : new(MovementKeys.None, angle, phase);
        }

        // 没有海岸线：先原地小幅找 CoastScanHold，再左右扫描 CoastScanDuration（幅度递增），仍无才停。
        CoastlineDecision ScanForCoast()
        {
            if (unresolvedPhase is not ("寻找海岸" or "扫描海岸") || unresolvedSince is null)
                unresolvedSince = now;
            var elapsed = now - unresolvedSince.Value;
            if (elapsed < CoastScanHold)
            {
                unresolvedPhase = "寻找海岸";
                return new(MovementKeys.None, Turn(CoastScanStartRatio, scan: true), "寻找海岸");
            }

            unresolvedPhase = "扫描海岸";
            var scanElapsed = elapsed - CoastScanHold;
            if (scanElapsed >= CoastScanDuration)
                return safeMode
                    ? new(MovementKeys.None, 0, "扫描海岸")
                    : new(MovementKeys.None, 0, "扫描海岸", Stop: true);

            // 每 CoastScanFlipMilliseconds 换一次方向，幅度从 CoastScanStartRatio 线性涨到 CoastScanMaxRatio。
            var progress = Math.Clamp(scanElapsed.TotalMilliseconds / CoastScanDuration.TotalMilliseconds, 0, 1);
            var flip = (long)(scanElapsed.TotalMilliseconds / CoastScanFlipMilliseconds);
            var direction = flip % 2 == 0 ? 1 : -1;
            return new(MovementKeys.None,
                direction * Turn(CoastScanStartRatio + (CoastScanMaxRatio - CoastScanStartRatio) * progress, scan: true),
                "扫描海岸");
        }
    }

    private bool ObserveAutoReverseSignal(bool hit, TimeSpan now)
    {
        autoReverseSamples.Enqueue((now, hit));
        while (autoReverseSamples.TryPeek(out var oldest) && now - oldest.Time > AutoReverseWindow)
            autoReverseSamples.Dequeue();

        var observations = autoReverseSamples.Count;
        var hits = autoReverseSamples.Count(sample => sample.Hit);
        var triggered = observations >= 5 && hits >= 3 && hits * 2 > observations;
        if (!triggered)
            autoReverseLatched = false;
        if (triggered && !autoReverseLatched)
        {
            autoReverseLatched = true;
            return true;
        }
        return false;
    }

    private CoastlineDecision ReverseDirection(TimeSpan now)
    {
        activeDirection = activeDirection == CoastlineDirection.Left
            ? CoastlineDirection.Right
            : CoastlineDirection.Left;
        autoReverseCooldownUntil = now + AutoReverseCooldown;
        heading = null;
        dockHits = 0;
        steering = false;
        unresolvedSince = null;
        unresolvedPhase = null;
        var label = activeDirection == CoastlineDirection.Left ? "向左" : "向右";
        return new(MovementKeys.None, 0, $"海岸巡路自动换向：{label}，重新确认海岸")
        {
            DirectionChanged = true
        };
    }
}
