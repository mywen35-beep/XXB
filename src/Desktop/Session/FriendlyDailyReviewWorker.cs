using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal readonly record struct FriendlyDailyChecks(bool Chat, bool Gift);
internal readonly record struct FriendlyDailyPortraitHit(FriendlyDailyPoint Point, double Score);

internal interface IFriendlyDailyReviewGame
{
    CapturedFrame? LatestFrame { get; }
    bool HasEscapeHint(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyPortraitHit? FindPortrait(CapturedFrame frame, string name, CancellationToken ct);
    string? ReadSelectedName(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyChecks ReadChecks(CapturedFrame frame, CancellationToken ct);
    Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct);
}

internal sealed record FriendlyDailyReviewTiming
{
    public TimeSpan EscapeRetry { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MapOpen { get; init; } = TimeSpan.FromMilliseconds(1000);
    public TimeSpan PortraitConfirmDelay { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan PortraitOpen { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan NameRetry { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan NameConfirmWindow { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DragSettle { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan CaptureTimeout { get; init; } = TimeSpan.FromSeconds(8);
}

internal sealed class FriendlyDailyReviewWorker(IFriendlyDailyReviewGame game, Action<string> phase,
    Action<string> log, FriendlyDailyReviewTiming? timing = null)
{
    private const int EscapeLimit = 5;
    private readonly FriendlyDailyReviewTiming timing = timing ?? new();
    private long lastSequence = long.MinValue;
    private long lastContentTime;
    private long notBefore;
    private long? rejectedInputSince;

    public async Task<IReadOnlyDictionary<string, FriendlyDailyChecks>> RunAsync(
        IReadOnlyList<string> names, CancellationToken ct)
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

        await SettleAsync(timing.MapOpen, ct);
        var mapFrame = await NextFrameAsync(ct);
        var clicked = await game.ActAsync(mapFrame, FriendlyDailyAction.ClickAtCursor, default, ct);
        notBefore = Stopwatch.GetTimestamp();
        log(clicked
            ? "地图准备：已发送原地左键单击"
            : "地图准备：原地左键未发送，请确认鼠标位于前台游戏画面内且左键未按住");

        var results = new Dictionary<string, FriendlyDailyChecks>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            phase($"正在核查：第 {i + 1}/{names.Count} 位（{name}）");
            if (await CheckNeighborAsync(name, ct) is { } checks)
            {
                results.Add(name, checks);
                log($"{name}：核查闲聊{Status(checks.Chat)}，送礼{Status(checks.Gift)}");
            }
        }

        phase("正在核查：关闭地图");
        while (!await TryActAsync(await NextFrameAsync(ct), FriendlyDailyAction.Map, default, ct))
            ct.ThrowIfCancellationRequested();
        await SettleAsync(timing.DragSettle, ct);
        await NextFrameAsync(ct);
        return results;

        static string Status(bool done) => done ? "已完成" : "未完成";
    }

    private async Task<FriendlyDailyChecks?> CheckNeighborAsync(string name, CancellationToken ct)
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
                await SettleAsync(timing.PortraitOpen, ct);
                return await ReadConfirmedChecksAsync(name, ct);
            }
            if (drags == 2)
            {
                log($"{name}：未找到头像，未核查");
                return null;
            }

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
