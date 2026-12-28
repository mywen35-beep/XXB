using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal readonly record struct FriendlyDailyChecks(bool Chat, bool Gift);
internal readonly record struct FriendlyDailyPortraitHit(FriendlyDailyPoint Point, double Score);
internal readonly record struct FriendlyDailyWaypointSelection(long ReadyAt, bool RequiresHouseEntry = false);

internal interface IFriendlyDailyReviewGame
{
    CapturedFrame? LatestFrame { get; }
    bool HasEscapeHint(CapturedFrame frame, CancellationToken ct);
    bool HasRightEscapeHint(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyPortraitHit? FindPortrait(CapturedFrame frame, string name, CancellationToken ct);
    string? ReadSelectedName(CapturedFrame frame, CancellationToken ct);
    string? ReadMapUnavailableHint(CapturedFrame frame, CancellationToken ct);
    bool HasHouseMarker(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyChecks ReadChecks(CapturedFrame frame, CancellationToken ct);
    Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct);
}

internal sealed record FriendlyDailyReviewTiming
{
    public TimeSpan EscapeRetry { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MapOpen { get; init; } = TimeSpan.FromMilliseconds(1000);
    public TimeSpan MapHintPoll { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan LocationResetSettle { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PortraitConfirmDelay { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan PortraitOpen { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan NameRetry { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan NameConfirmWindow { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DragSettle { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan CaptureTimeout { get; init; } = TimeSpan.FromSeconds(8);
}

internal sealed class FriendlyDailyReviewWorker(IFriendlyDailyReviewGame game, Action<string> phase,
    Action<string> log, FriendlyDailyReviewTiming? timing = null,
    Func<long, CancellationToken, Task>? resetLocation = null)
{
    private const int EscapeLimit = 5;
    private static readonly TimeSpan WaypointClickDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan WaypointRepeatDelay = TimeSpan.FromMilliseconds(800);
    private static readonly FriendlyDailyPoint WaypointButton = new(1700, 800);
    private readonly FriendlyDailyReviewTiming timing = timing ?? new();
    private long lastSequence = long.MinValue;
    private long lastContentTime;
    private long notBefore;
    private long? rejectedInputSince;

    public async Task<IReadOnlyDictionary<string, FriendlyDailyChecks>> RunAsync(
        IReadOnlyList<string> names, CancellationToken ct, Action<string, FriendlyDailyChecks>? reviewed = null)
    {
        phase("正在核查：准备打开地图");
        for (var presses = 0; ;)
        {
            var frame = await NextFrameAsync(ct);
            if (game.HasEscapeHint(frame, ct))
            {
                if (await TryActAsync(frame, FriendlyDailyAction.Map, default, ct))
                    break;
                continue;
            }
            if (presses == EscapeLimit)
                throw new InvalidOperationException("友邻核查：按 Esc 5 次后仍未找到左上角标记，已停止。");
            if (await TryActAsync(frame, FriendlyDailyAction.Escape, default, ct))
            {
                presses++;
                await SettleAsync(timing.EscapeRetry, ct);
            }
        }

        await PrepareMapAsync(ct);

        var results = new Dictionary<string, FriendlyDailyChecks>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            phase($"正在核查：第 {i + 1}/{names.Count} 位（{name}）");
            if (!await ClickPortraitAsync(name, ct))
                log($"{name}：未找到头像，未核查");
            else
            {
                await SettleAsync(timing.PortraitOpen, ct);
                if (await ReadConfirmedChecksAsync(name, ct) is { } checks)
                {
                    results.Add(name, checks);
                    reviewed?.Invoke(name, checks);
                    log($"{name}：核查闲聊{Status(checks.Chat)}，送礼{Status(checks.Gift)}");
                }
            }
        }

        phase("正在核查：关闭地图");
        await CloseMapAsync(ct);
        return results;

        static string Status(bool done) => done ? "已完成" : "未完成";
    }

    internal async Task<FriendlyDailyWaypointSelection> SetWaypointAsync(string name, CancellationToken ct)
    {
        for (var reset = false; ; reset = true)
        {
            phase($"{name}：设置追踪点");
            notBefore = Stopwatch.GetTimestamp();
            await OpenWaypointMapAsync(name, ct);
            var (mapFrame, unavailableHint) = await ConfirmWaypointMapAsync(name, ct);
            if (unavailableHint is null)
            {
                await ClickMapAtCursorAsync(mapFrame, ct);
                break;
            }

            if (reset)
                throw new InvalidOperationException($"{name}：位置重置后仍提示「该服务在当前区域不可用」，已停止寻路。");
            if (resetLocation is null)
                throw new InvalidOperationException($"{name}：该服务在当前区域不可用，未能重置位置。");
            log($"{name}：地图不可用（OCR：{unavailableHint}），开始家装传送，不选择家装头像");
            await ResetLocationAsync(name, mapFrame.Sequence, ct);
            phase($"{name}：位置重置完成");
            log($"{name}：位置重置完成，重新设置当前友邻的追踪点");
        }

        if (!await ClickPortraitAsync(name, ct))
        {
            await CloseMapAsync(ct);
            throw new InvalidOperationException($"{name}：未找到地图头像，未设置追踪点。");
        }
        await SettleAsync(WaypointClickDelay, ct);
        var portraitFrame = await NextFrameAsync(ct);
        var requiresHouseEntry = game.HasHouseMarker(portraitFrame, ct);
        if (requiresHouseEntry)
            log($"{name}：地图匹配到住家标记，寻路将先进入房屋");
        ct.ThrowIfCancellationRequested();
        if (!await TryActAsync(portraitFrame, FriendlyDailyAction.Click, WaypointButton, ct))
            await ActOnNextFrameAsync(FriendlyDailyAction.Click, WaypointButton, ct);
        await SettleAsync(WaypointRepeatDelay, ct);
        await ActOnNextFrameAsync(FriendlyDailyAction.Click, WaypointButton, ct);
        await SettleAsync(WaypointClickDelay, ct);
        var frame = await NextFrameAsync(ct);
        log($"{name}：已发送追踪点设置操作");
        return new(frame.CapturedContentTimestamp, requiresHouseEntry);
    }

    internal async Task ResetAfterHouseVisitAsync(string name, CancellationToken ct)
    {
        notBefore = Stopwatch.GetTimestamp();
        var frame = await NextFrameAsync(ct);
        log($"{name}：友邻任务已结束，开始家装传送重置位置，不选择家装头像");
        await ResetLocationAsync(name, frame.Sequence, ct);
        phase($"{name}：已确认左上角 Esc，等待 2 秒");
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        ct.ThrowIfCancellationRequested();
        phase($"{name}：位置重置完成");
        log($"{name}：位置重置完成");
    }

    private async Task ResetLocationAsync(string name, long afterSequence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (resetLocation is null)
            throw new InvalidOperationException($"{name}：未能重置位置，未配置家装传送。");

        phase($"{name}：家装传送重置位置");
        await resetLocation(afterSequence, ct);
        phase($"{name}：家装传送后等待左上角 Esc");
        await WaitForLocationResetAsync(name, ct);
    }

    private async Task OpenWaypointMapAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timing.CaptureTimeout);
        try
        {
            while (true)
            {
                var frame = await NextFrameAsync(timeout.Token);
                if (game.HasEscapeHint(frame, timeout.Token))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (await TryActAsync(frame, FriendlyDailyAction.Map, default, ct))
                        return;
                }
                await Task.Delay(25, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{name}：等待左上角 Esc 图标或打开地图超时，已停止设置追踪点。");
        }
    }

    private async Task PrepareMapAsync(CancellationToken ct)
    {
        await SettleAsync(timing.MapOpen, ct);
        await ClickMapAtCursorAsync(await NextFrameAsync(ct), ct);
    }

    private async Task<(CapturedFrame Frame, string? UnavailableHint)> ConfirmWaypointMapAsync(
        string name, CancellationToken ct)
    {
        var (frame, hint) = await WaitForWaypointMapAsync(ct);
        if (hint is not null || !game.HasRightEscapeHint(frame, ct))
            return (frame, hint);

        ct.ThrowIfCancellationRequested();
        if (!await TryActAsync(frame, FriendlyDailyAction.Map, default, ct))
            throw new InvalidOperationException($"{name}：未能补按 M 打开地图，已停止设置追踪点。");
        log($"{name}：开图后仍检测到右上角 Esc，已补按一次 M");

        (frame, hint) = await WaitForWaypointMapAsync(ct);
        if (hint is null && game.HasRightEscapeHint(frame, ct))
            throw new InvalidOperationException($"{name}：补按 M 后右上角 Esc 仍在，已停止设置追踪点。");
        return (frame, hint);
    }

    private async Task<(CapturedFrame Frame, string? UnavailableHint)> WaitForWaypointMapAsync(CancellationToken ct)
    {
        notBefore = Stopwatch.GetTimestamp();
        var readyAt = notBefore + (long)(timing.MapOpen.TotalSeconds * Stopwatch.Frequency);
        var pollTicks = (long)(timing.MapHintPoll.TotalSeconds * Stopwatch.Frequency);
        // Check the transient message before the normal map-open delay has elapsed.
        while (true)
        {
            var frame = await NextFrameAsync(ct);
            var hint = game.ReadMapUnavailableHint(frame, ct);
            if (hint is not null || frame.CapturedContentTimestamp >= readyAt)
                return (frame, hint);
            notBefore = Math.Min(readyAt, Stopwatch.GetTimestamp() + pollTicks);
        }
    }

    private async Task WaitForLocationResetAsync(string name, CancellationToken ct)
    {
        await SettleAsync(timing.LocationResetSettle, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timing.CaptureTimeout);
        try
        {
            while (!game.HasEscapeHint(await NextFrameAsync(timeout.Token), timeout.Token))
                await Task.Delay(25, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{name}：家装传送后未检测到游戏画面恢复（左上角 Esc 未出现），已停止寻路。");
        }
    }

    private async Task ClickMapAtCursorAsync(CapturedFrame mapFrame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var clicked = await game.ActAsync(mapFrame, FriendlyDailyAction.ClickAtCursor, default, ct);
        notBefore = Stopwatch.GetTimestamp();
        log(clicked
            ? "地图准备：已发送原地左键单击"
            : "地图准备：原地左键未发送，请确认鼠标位于前台游戏画面内且左键未按住");
    }

    private async Task<CapturedFrame> CloseMapAsync(CancellationToken ct)
    {
        await ActOnNextFrameAsync(FriendlyDailyAction.Map, default, ct);
        await SettleAsync(timing.DragSettle, ct);
        return await NextFrameAsync(ct);
    }

    private async Task ActOnNextFrameAsync(FriendlyDailyAction action, FriendlyDailyPoint point, CancellationToken ct)
    {
        while (!await TryActAsync(await NextFrameAsync(ct), action, point, ct))
            ct.ThrowIfCancellationRequested();
    }

    private async Task<bool> ClickPortraitAsync(string name, CancellationToken ct)
    {
        var loggedRejectedClick = false;
        for (var drags = 0; ;)
        {
            var frame = await NextFrameAsync(ct);
            var portrait = game.FindPortrait(frame, name, ct);
            if (portrait.HasValue)
            {
                await SettleAsync(timing.PortraitConfirmDelay, ct);
                frame = await NextFrameAsync(ct);
                portrait = game.FindPortrait(frame, name, ct);
                if (!portrait.HasValue)
                    log($"{name}：头像复核未命中，未点击");
            }

            if (portrait is { } hit)
            {
                var match = FormattableString.Invariant(
                    $"{name}：头像匹配 {hit.Score * 100:F1}%，参考坐标 ({hit.Point.X:0.##}, {hit.Point.Y:0.##})");
                if (!await TryActAsync(frame, FriendlyDailyAction.Click, hit.Point, ct))
                {
                    if (!loggedRejectedClick)
                        log($"{match}，未发送点击，将重新搜索");
                    loggedRejectedClick = true;
                    continue;
                }

                log($"{match}，已发送点击");
                return true;
            }
            if (drags == 2)
                return false;

            var drag = drags == 0 ? FriendlyDailyAction.DragLeft : FriendlyDailyAction.DragRight;
            if (await TryActAsync(frame, drag, default, ct))
            {
                drags++;
                await SettleAsync(timing.DragSettle, ct);
            }
        }
    }

    private async Task<FriendlyDailyChecks?> ReadConfirmedChecksAsync(string name, CancellationToken ct)
    {
        var frame = await NextFrameAsync(ct);
        var started = frame.CapturedContentTimestamp;
        string? observed = null;
        do
        {
            var actual = game.ReadSelectedName(frame, ct);
            if (string.Equals(actual, name, StringComparison.Ordinal))
                return game.ReadChecks(frame, ct);

            if (!string.IsNullOrEmpty(actual))
                observed = actual;
            if (Stopwatch.GetElapsedTime(started) + timing.NameRetry >= timing.NameConfirmWindow)
                break;

            await SettleAsync(timing.NameRetry, ct);
            frame = await NextFrameAsync(ct);
        }
        while (Stopwatch.GetElapsedTime(started, frame.CapturedContentTimestamp) <= timing.NameConfirmWindow);

        var detail = observed is null ? "未识别到右侧姓名" : $"右侧最后识别为「{observed}」";
        log($"{name}：{detail}，未核查");
        return null;
    }

    private async Task<bool> TryActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct)
    {
        if (await game.ActAsync(frame, action, point, ct))
        {
            rejectedInputSince = null;
            return true;
        }
        rejectedInputSince ??= Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(rejectedInputSince.Value) >= timing.CaptureTimeout)
            throw new InvalidOperationException("友邻核查：无法在目标窗口执行操作，请确认游戏窗口在前台且未被遮挡。");
        return false;
    }

    private async Task SettleAsync(TimeSpan delay, CancellationToken ct)
    {
        await Task.Delay(delay, ct);
        notBefore = Stopwatch.GetTimestamp();
    }

    private async Task<CapturedFrame> NextFrameAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (game.LatestFrame is { } frame && frame.Sequence > lastSequence &&
                frame.CapturedContentTimestamp > lastContentTime && frame.CapturedContentTimestamp >= notBefore &&
                Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) <= TimeSpan.FromSeconds(1))
            {
                lastSequence = frame.Sequence;
                lastContentTime = frame.CapturedContentTimestamp;
                return frame;
            }
            if (Stopwatch.GetElapsedTime(started) >= timing.CaptureTimeout)
                throw new InvalidOperationException("友邻核查：未取得新的游戏画面，请确认游戏窗口在前台。");
            await Task.Delay(25, ct);
        }
    }
}
