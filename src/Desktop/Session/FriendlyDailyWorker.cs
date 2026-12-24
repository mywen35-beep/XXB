using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNeighbor(string Name, bool Navigate = false, bool Chat = false,
    bool Gift = false, bool Special = false, Guid? GiftTemplateRef = null)
{
    public bool HasImplementedStep => Chat || Gift;
}

internal enum FriendlyDailyImage { Heart, Dialogue, Gift }
internal enum FriendlyDailyAction { Interact, Space, Click, Scroll }
internal readonly record struct FriendlyDailyPoint(double X, double Y);
internal readonly record struct FriendlyDailyText(string Text, int Y, FriendlyDailyPoint Center);

internal interface IFriendlyDailyGame
{
    CapturedFrame? LatestFrame { get; }
    IReadOnlyList<FriendlyDailyText> ReadText(CapturedFrame frame, bool prompt, CancellationToken ct);
    FriendlyDailyPoint? Find(CapturedFrame frame, FriendlyDailyImage image, string neighbor,
        CancellationToken ct);
    Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct);
}

internal sealed record FriendlyDailyTiming
{
    public TimeSpan GiftPreludeTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan PreludeHeartDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan GiftSearch { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OpenDialogue { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan FinishDialogue { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan InputWait { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(180);
    public TimeSpan PromptRepeat { get; init; } = TimeSpan.FromMilliseconds(450);
    public TimeSpan ChatSpaceInterval { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan SpaceInterval { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan GiftConfirmation { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan GiftFallbackConfirmation { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan FramePoll { get; init; } = TimeSpan.FromMilliseconds(25);
}

internal sealed class FriendlyDailyWorker(IFriendlyDailyGame game, Action<string> phase, Action<string> log,
    FriendlyDailyTiming? timing = null) : IDisposable
{
    private readonly FriendlyDailyTiming timing = timing ?? new();
    private readonly SemaphoreSlim inputGate = new(1);
    private long notBefore;
    private int preludeClickPending;

    private sealed class FrameCursor
    {
        public long Sequence { get; set; }
        public long ContentTime { get; set; }
    }

    public async Task<string> RunAsync(IReadOnlyList<FriendlyDailyNeighbor> neighbors, CancellationToken ct)
    {
        var completed = 0;
        var skipped = 0;
        foreach (var neighbor in neighbors)
        {
            ct.ThrowIfCancellationRequested();
            var name = neighbor.Name;
            if (neighbor.Navigate || neighbor.Special)
                log($"{name}：已跳过尚未实现的{(neighbor.Navigate ? "「寻路」" : "")}{(neighbor.Special ? "「特殊」" : "")}");
            if (!neighbor.HasImplementedStep)
            {
                skipped++;
                continue;
            }
            if (neighbor.Chat)
            {
                await PreludeAsync(name, "闲聊", Timeout.InfiniteTimeSpan, ct);
                await ChooseMenuAsync(name, gift: false, ct);
                await DialogueAsync(name, "闲聊", ct, advanceWithSpace: true);
                log($"{name}：闲聊完成");
            }
            if (neighbor.Gift)
            {
                await PreludeAsync(name, "送礼", timing.GiftPreludeTimeout, ct);
                if (await ChooseMenuAsync(name, gift: true, ct))
                {
                    phase($"{name}：打开礼物列表");
                    for (var index = 0; index < 5; index++)
                    {
                        if (index > 0)
                            await Task.Delay(timing.SpaceInterval, ct);
                        await PerformNextAsync(name, FriendlyDailyAction.Space, default, ct);
                    }
                    await SelectGiftAsync(name, ct);
                    await PerformNextAsync(name, FriendlyDailyAction.Click, new(1140, 700), ct);
                    await PerformNextAsync(name, FriendlyDailyAction.Space, default, ct);
                    await DialogueAsync(name, "送礼", ct);
                    log($"{name}：送礼完成");
                }
                else
                {
                    await DialogueAsync(name, "闲聊兜底", ct);
                    log($"{name}：已送过礼，改为闲聊");
                }
            }
            completed++;
        }
        return skipped > 0 ? $"已处理 {completed} 位友邻，跳过 {skipped} 位" : $"已处理 {completed} 位友邻";
    }

    private Task PreludeAsync(string name, string step, TimeSpan timeout, CancellationToken ct) =>
        WithinAsync(timeout, $"{name}：{step}前置对话超时", async token =>
        {
            phase($"{name}：{step} · 等待友邻提示");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var opened = 0;
            var prompt = Task.Run(async () =>
            {
                var cursor = new FrameCursor();
                var interacted = false;
                var nextTapAt = 0L;
                while (true)
                {
                    var frame = await NextFrameAsync(cursor, stop.Token);
                    var found = game.ReadText(frame, prompt: true, stop.Token).Any(text => text.Text == name);
                    if (!found)
                        interacted = false;
                    if (Stopwatch.GetTimestamp() < nextTapAt || (found && interacted) ||
                        Volatile.Read(ref preludeClickPending) != 0)
                        continue;

                    var action = found ? FriendlyDailyAction.Interact : FriendlyDailyAction.Space;
                    if (await TryActAsync(frame, action, default, stop.Token, secondary: true))
                    {
                        if (found)
                        {
                            interacted = true;
                            Volatile.Write(ref opened, 1);
                        }
                        nextTapAt = After(timing.PromptRepeat);
                    }
                }
            }, CancellationToken.None);
            var primary = Task.Run(async () =>
            {
                var cursor = new FrameCursor();
                while (true)
                {
                    var frame = await NextFrameAsync(cursor, stop.Token);
                    if (Volatile.Read(ref opened) == 0 ||
                        game.ReadText(frame, prompt: false, stop.Token).Count == 0)
                        continue;
                    // Empty OCR must not block the space taps that advance the prelude.
                    Volatile.Write(ref preludeClickPending, 1);
                    try
                    {
                        frame = await NextFrameAsync(cursor, stop.Token, earliestContentTime: After(timing.PreludeHeartDelay));
                        phase($"{name}：{step} · 查找心瓶");
                        var heart = game.Find(frame, FriendlyDailyImage.Heart, name, stop.Token);
                        var point = heart is { } hit ? hit with { X = hit.X + 150 }
                            : First(game.ReadText(frame, prompt: false, stop.Token))?.Center;
                        if (point is { } click && await TryActAsync(frame, FriendlyDailyAction.Click, click, stop.Token) &&
                            heart.HasValue)
                        {
                            log($"{name}：{step}前置匹配到心瓶，已点击右侧（{click.X:0.##}, {click.Y:0.##}）");
                            stop.Cancel();
                            return;
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref preludeClickPending, 0);
                    }
                }
            }, CancellationToken.None);
            try
            {
                if (await Task.WhenAny(primary, prompt) == prompt && !stop.IsCancellationRequested)
                    await prompt;
                await primary;
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                await stop.CancelAsync();
                try { await Task.WhenAll(primary, prompt); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
            return true;
        }, ct);

    private Task<bool> ChooseMenuAsync(string name, bool gift, CancellationToken ct) =>
        WithinAsync(timing.OpenDialogue, $"{name}：未找到互动菜单的「聊」{(gift ? "或「礼」" : "")}", async token =>
        {
            phase($"{name}：搜索{(gift ? "送礼" : "闲聊")}选项");
            var cursor = new FrameCursor();
            long? chatVisibleSince = null;
            var nextSpaceAt = 0L;
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token, onMissing: () => chatVisibleSince = null);
                var text = game.ReadText(frame, prompt: false, token);
                var giftOption = gift ? First(text.Where(item => item.Text.Contains('礼'))) : null;
                if (giftOption is { } selected)
                {
                    chatVisibleSince = null;
                    if (await TryActAsync(frame, FriendlyDailyAction.Click, selected.Center, token))
                        return true;
                    continue;
                }
                if (First(text.Where(item => item.Text.Contains('聊'))) is not { } chat)
                {
                    chatVisibleSince = null;
                    if (!gift && Stopwatch.GetTimestamp() >= nextSpaceAt &&
                        await TryActAsync(frame, FriendlyDailyAction.Space, default, token))
                        nextSpaceAt = After(timing.ChatSpaceInterval);
                    continue;
                }
                chatVisibleSince ??= frame.CapturedContentTimestamp;
                if ((!gift || Stopwatch.GetElapsedTime(chatVisibleSince.Value, frame.CapturedContentTimestamp)
                              >= timing.GiftFallbackConfirmation) &&
                    await TryActAsync(frame, FriendlyDailyAction.Click, chat.Center, token))
                    return false;
            }
        }, ct);

    private async Task DialogueAsync(string name, string step, CancellationToken ct, bool advanceWithSpace = false)
    {
        phase($"{name}：等待{step}对话");
        var cursor = new FrameCursor();
        var first = await WithinAsync(timing.OpenDialogue, $"{name}：{step}对话未打开", async token =>
        {
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token);
                if (game.Find(frame, FriendlyDailyImage.Dialogue, name, token).HasValue)
                    return frame;
            }
        }, ct);
        phase($"{name}：推进{step}对话");
        await WithinAsync(timing.FinishDialogue, $"{name}：{step}对话未结束", async token =>
        {
            var frame = first;
            var nextSpaceAt = 0L;
            while (true)
            {
                if (First(game.ReadText(frame, prompt: false, token)) is { } text)
                    await TryActAsync(frame, FriendlyDailyAction.Click, text.Center, token);
                else if (advanceWithSpace && Stopwatch.GetTimestamp() >= nextSpaceAt &&
                         await TryActAsync(frame, FriendlyDailyAction.Space, default, token))
                    nextSpaceAt = After(timing.ChatSpaceInterval);
                frame = await NextFrameAsync(cursor, token);
                if (!game.Find(frame, FriendlyDailyImage.Dialogue, name, token).HasValue)
                    return true;
            }
        }, ct);
    }

    private Task SelectGiftAsync(string name, CancellationToken ct) =>
        WithinAsync(timing.GiftSearch, $"{name}：未找到礼物（含确认超时）", async token =>
        {
            phase($"{name}：查找礼物");
            var cursor = new FrameCursor();
            long? visibleSince = null;
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token,
                    onMissing: () => visibleSince = null);
                if (game.Find(frame, FriendlyDailyImage.Gift, name, token) is not { } point)
                {
                    visibleSince = null;
                    await TryActAsync(frame, FriendlyDailyAction.Scroll, new(1767, 557), token);
                    continue;
                }
                visibleSince ??= frame.CapturedContentTimestamp;
                if (Stopwatch.GetElapsedTime(visibleSince.Value, frame.CapturedContentTimestamp) >= timing.GiftConfirmation &&
                    await TryActAsync(frame, FriendlyDailyAction.Click, point, token))
                    return true;
            }
        }, ct);

    private Task PerformNextAsync(string name, FriendlyDailyAction action, FriendlyDailyPoint point, CancellationToken ct) =>
        WithinAsync(timing.InputWait, $"{name}：无法在目标窗口执行送礼操作", async token =>
        {
            var cursor = new FrameCursor();
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token);
                if (await TryActAsync(frame, action, point, token))
                    return true;
            }
        }, ct);

    private async Task<CapturedFrame> NextFrameAsync(FrameCursor cursor, CancellationToken ct, Action? onMissing = null,
        long earliestContentTime = 0)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (game.LatestFrame is not { } frame)
                onMissing?.Invoke();
            else if (frame.Sequence > cursor.Sequence && frame.CapturedContentTimestamp > cursor.ContentTime &&
                     frame.CapturedContentTimestamp >= Math.Max(earliestContentTime, Volatile.Read(ref notBefore)))
            {
                cursor.Sequence = frame.Sequence;
                cursor.ContentTime = frame.CapturedContentTimestamp;
                return frame;
            }
            await Task.Delay(timing.FramePoll, ct);
        }
    }

    private async Task<bool> TryActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct, bool secondary = false)
    {
        await inputGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if ((secondary && Volatile.Read(ref preludeClickPending) != 0) ||
                frame.CapturedContentTimestamp < Volatile.Read(ref notBefore) ||
                !await game.ActAsync(frame, action, point, ct))
                return false;
            Volatile.Write(ref notBefore, After(timing.Settle));
            return true;
        }
        finally { inputGate.Release(); }
    }

    private static long After(TimeSpan time) =>
        Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);

    private static FriendlyDailyText? First(IEnumerable<FriendlyDailyText> text) =>
        text.OrderBy(item => item.Y).Select(item => (FriendlyDailyText?)item).FirstOrDefault();

    private static async Task<T> WithinAsync<T>(TimeSpan timeout, string message,
        Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var result = await run(limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new TimeoutException(message);
        }
    }

    public void Dispose() => inputGate.Dispose();
}
