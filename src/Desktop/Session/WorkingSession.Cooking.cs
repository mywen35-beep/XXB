using System.Diagnostics;
using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Cooking;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    public void SetCookingOptions(CookingOptions options)
    {
        if (!options.IsValid || options == CookingOptions ||
            CalibrationRunning || running.ContainsKey(ModuleId.Cooking))
            return;
        settings = settings with { Cooking = options };
        SaveSettings();
    }

    private async Task<bool> RunCookingAsync(CancellationToken cancellationToken)
    {
        var options = settings.Cooking is { IsValid: true } configured
            ? configured
            : new CookingOptions();
        var templatePath = Path.Combine(AppContext.BaseDirectory, "assets", "templates", "cooking_skip.png");
        using var vision = new CookingVision(templatePath, options);
        var clock = Stopwatch.StartNew();
        var noMatchSince = (TimeSpan?)null;
        var noMatchTimeout = TimeSpan.FromSeconds(options.NoMatchTimeoutSeconds);
        var nextActionAt = TimeSpan.Zero;
        long sequence = -1;
        var warnedInvalidGeometry = false;

        SetPhase(ModuleId.Cooking, "等待画面");
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var latest = capture.Latest;
                if (latest.Frame is not { } frame)
                {
                    noMatchSince = null;
                    input.ReleaseAll();
                    SetPhase(ModuleId.Cooking, latest.Reason ?? "等待截图");
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                if (frame.Sequence == sequence)
                {
                    await Task.Delay(10, cancellationToken);
                    continue;
                }

                sequence = frame.Sequence;
                if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea) ||
                    options.RequireSixteenByNine &&
                    !CaptureCoordinateMapper.IsSixteenByNine(clientArea))
                {
                    noMatchSince = null;
                    input.ReleaseAll();
                    if (!warnedInvalidGeometry)
                    {
                        warnedInvalidGeometry = true;
                        Log(LogLevel.Warning, "烹饪",
                            $"目标客户区不是可用的 16:9 画面：{clientArea.Width}x{clientArea.Height}");
                    }

                    SetPhase(ModuleId.Cooking, "等待 16:9 画面");
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                warnedInvalidGeometry = false;
                if (SafeMode)
                {
                    noMatchSince = null;
                    input.ReleaseAll();
                    SetPhase(ModuleId.Cooking, "安全模式暂停");
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                if (!FishingInput.IsForeground(frame))
                {
                    noMatchSince = null;
                    input.ReleaseAll();
                    SetPhase(ModuleId.Cooking, "等待目标窗口回到前台");
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                if (clock.Elapsed < nextActionAt)
                    continue;

                var hit = vision.Find(frame);
                if (hit is { } match)
                {
                    noMatchSince = null;
                    if (CaptureCoordinateMapper.TryMapFramePointToReference(
                            frame, match.CenterX, match.CenterY, out var centerX, out var centerY))
                    {
                        var targetX = centerX + options.MatchOffsetX;
                        if (!IsReferencePoint(targetX, centerY))
                        {
                            Log(LogLevel.Warning, "烹饪",
                                $"跳过模板命中点超出参考窗口：{targetX:F1},{centerY:F1}");
                            nextActionAt = clock.Elapsed + TimeSpan.FromMilliseconds(
                                options.MatchCooldownMilliseconds);
                            continue;
                        }

                        if (await ClickCookingPointAsync(frame, targetX, centerY, options, cancellationToken))
                        {
                            Log(LogLevel.Normal, "烹饪",
                                $"检测到跳过图，已点击 {options.ClickCount} 次（参考坐标 {targetX:F0},{centerY:F0}）");
                            SetPhase(ModuleId.Cooking, "已处理跳过提示");
                        }
                        else
                        {
                            SetPhase(ModuleId.Cooking, "等待目标窗口回到前台");
                        }

                        nextActionAt = clock.Elapsed + TimeSpan.FromMilliseconds(
                            options.MatchCooldownMilliseconds);
                        continue;
                    }
                }

                noMatchSince ??= clock.Elapsed;
                if (clock.Elapsed - noMatchSince.Value >= noMatchTimeout)
                {
                    SetPhase(ModuleId.Cooking,
                        $"连续 {options.NoMatchTimeoutSeconds} 秒未检测到跳过图，已结束");
                    return true;
                }

                if (input.ClickReferencePoint(frame, options.FallbackClickX, options.FallbackClickY,
                        SafeMode))
                {
                    SetPhase(ModuleId.Cooking,
                        $"点击固定位置 ({options.FallbackClickX},{options.FallbackClickY})");
                    nextActionAt = clock.Elapsed + TimeSpan.FromMilliseconds(
                        options.FallbackClickIntervalMilliseconds);
                }
                else
                {
                    input.ReleaseAll();
                    SetPhase(ModuleId.Cooking, "等待目标窗口回到前台");
                    nextActionAt = clock.Elapsed + TimeSpan.FromMilliseconds(100);
                }
            }
        }
        finally
        {
            input.ReleaseAll();
        }
    }

    private async Task<bool> ClickCookingPointAsync(CapturedFrame frame, double x, double y,
        CookingOptions options, CancellationToken cancellationToken)
    {
        for (var index = 0; index < options.ClickCount; index++)
        {
            if (!input.ClickReferencePoint(frame, x, y, SafeMode))
                return false;
            if (index + 1 < options.ClickCount)
                await Task.Delay(options.ClickIntervalMilliseconds, cancellationToken);
        }

        return true;
    }

    private static bool IsReferencePoint(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) &&
        x >= 0 && x < WindowRegion.ReferenceWidth &&
        y >= 0 && y < WindowRegion.ReferenceHeight;
}
