using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNeighbor(string Name, bool Chat = false,
    bool Gift = false, bool Special = false, Guid? GiftTemplateRef = null, FriendlyDailyGiftPage? GiftPage = null)
{
    public bool HasImplementedStep => Chat || Gift;
    internal string? SpecialLabel => Name switch
    {
        "热贝尔" => "好运猜石",
        "哈佩诺" => "交通问答",
        "绵朵莉" => "玩偶兑换",
        "萨飞里" => "探险",
        "多杰郎" => "买帽子",
        "蛮蛮" => "对决",
        _ => null
    };
}

internal enum FriendlyDailyGiftPage { Consumables = 1, PlantingMaterials = 2, Creatures = 3 }
internal enum FriendlyDailyImage { Heart, Dialogue, Gift, GiftListClose, NavigationSpace }
internal enum FriendlyDailyAction { Interact, Space, Click, Scroll, Escape, Map, DragLeft, DragRight, ClickAtCursor }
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
    public TimeSpan OpenDialogue { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan OpenGiftList { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan FinishDialogue { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan InputWait { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(180);
    public TimeSpan PromptRepeat { get; init; } = TimeSpan.FromMilliseconds(450);
    public TimeSpan AdvanceSpaceInterval { get; init; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan GiftPageClickInterval { get; init; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan GiftPageSettle { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan GiftConfirmation { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan GiftFallbackConfirmation { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan FramePoll { get; init; } = TimeSpan.FromMilliseconds(25);
}

internal sealed class FriendlyDailyWorker(IFriendlyDailyGame game, Action<string> phase, Action<string> log,
    FriendlyDailyTiming? timing = null, Action<string>? neighborCompleted = null,
    FriendlyDailyWaypointAlignment? waypoint = null,
    Func<string, CancellationToken, Task<long>>? selectWaypoint = null,
    FriendlyDailyRunReport? runReport = null) : IDisposable
{
    private readonly FriendlyDailyTiming timing = timing ?? new();
    private readonly SemaphoreSlim inputGate = new(1);
    private long notBefore;
    private int preludeClickPending;
    private long waypointNotBefore = long.MaxValue;

    private sealed class FrameCursor
    {
        public long Sequence { get; set; }
        public long ContentTime { get; set; }
    }

    public async Task<string> RunAsync(IReadOnlyList<FriendlyDailyNeighbor> neighbors, CancellationToken ct,
        bool navigate = false, IReadOnlyDictionary<string, FriendlyDailyChecks>? review = null,
        FriendlyDailyNavigationOptions? navigation = null)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var neighbor in neighbors.Where(row => row.Special))
            if (neighbor.SpecialLabel is { } label)
                log($"{neighbor.Name}：已跳过尚未实现的「{label}」");

        var enabled = neighbors.Where(row => row.HasImplementedStep).ToArray();
        var remaining = new List<FriendlyDailyNeighbor>();
        foreach (var neighbor in enabled)
        {
            var checkedSteps = review?.GetValueOrDefault(neighbor.Name) ?? default;
            var pendingSteps = neighbor with
            {
                Chat = neighbor.Chat && !checkedSteps.Chat,
                Gift = neighbor.Gift && !checkedSteps.Gift
            };
            if (pendingSteps.HasImplementedStep)
                remaining.Add(pendingSteps);
            else
                neighborCompleted?.Invoke(neighbor.Name);
        }
        var runWaypoint = navigate && waypoint is not null && selectWaypoint is not null;
        if (runWaypoint && remaining.Count > 0)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tracking = Task.Run(() => waypoint!.RunAsync(navigation ?? new(), stop.Token,
                () => Volatile.Read(ref waypointNotBefore),
                inputGate, log), stop.Token);
            var spacePrompts = Task.Run(() => WatchNavigationSpaceAsync(stop.Token), stop.Token);
            var interactions = RunQueueAsync(stop.Token);
            try
            {
                await await Task.WhenAny(tracking, spacePrompts, interactions);
            }
            finally
            {
                await stop.CancelAsync();
                try { await Task.WhenAll(tracking, spacePrompts, interactions); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        else
            await RunQueueAsync(ct);
        ct.ThrowIfCancellationRequested();

        var skipped = neighbors.Count - enabled.Length;
        var summary = $"已处理 {enabled.Length} 位友邻";
        if (enabled.Length > remaining.Count)
            summary += $"（核查已完成 {enabled.Length - remaining.Count} 位）";
        return skipped > 0 ? $"{summary}，跳过 {skipped} 位" : summary;

        async Task RunQueueAsync(CancellationToken token)
        {
            if (navigate)
            {
                foreach (var neighbor in remaining)
                {
                    token.ThrowIfCancellationRequested();
                    if (runWaypoint)
                    {
                        await PauseWaypointAsync(token);
                        var readyAt = await selectWaypoint!(neighbor.Name, token);
                        Volatile.Write(ref notBefore, readyAt);
                        Volatile.Write(ref waypointNotBefore, readyAt);
                        phase($"{neighbor.Name}：寻路 · 等待友邻提示");
                        await WaitForInteractionAsync(name => name == neighbor.Name, new(), token);
                    }
                    await RunNeighborAsync(neighbor, fromPrompt: runWaypoint,
                        chatVerified: review?.GetValueOrDefault(neighbor.Name).Chat == true, token);
                }
            }
            else
            {
                var pending = remaining.ToDictionary(row => row.Name, StringComparer.Ordinal);
                var cursor = new FrameCursor();
                while (pending.Count > 0)
                {
                    phase($"等待友邻提示（剩余 {pending.Count} 位）");
                    var neighbor = pending[await WaitForInteractionAsync(pending.ContainsKey, cursor, token)];
                    await RunNeighborAsync(neighbor, fromPrompt: true,
                        chatVerified: review?.GetValueOrDefault(neighbor.Name).Chat == true, token);
                    pending.Remove(neighbor.Name);
                }
            }
        }
    }

    private async Task WatchNavigationSpaceAsync(CancellationToken ct)
    {
        var cursor = new FrameCursor();
        var activeSince = long.MaxValue;
        var pressed = false;
        var misses = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var readyAt = Volatile.Read(ref waypointNotBefore);
            if (readyAt != long.MaxValue && game.LatestFrame is { } frame &&
                frame.Sequence > cursor.Sequence && frame.CapturedContentTimestamp > cursor.ContentTime &&
                IsCurrent(frame, readyAt))
            {
                cursor.Sequence = frame.Sequence;
                cursor.ContentTime = frame.CapturedContentTimestamp;
                if (activeSince != readyAt)
                {
                    activeSince = readyAt;
                    pressed = false;
                    misses = 0;
                }

                var visible = game.Find(frame, FriendlyDailyImage.NavigationSpace, string.Empty, ct) is not null;
                if (IsCurrent(frame, readyAt))
                {
                    if (visible)
                    {
                        misses = 0;
                        if (!pressed && await TryPressAsync(frame, readyAt))
                        {
                            pressed = true;
                            log("寻路：识别到空格提示，已按空格");
                        }
                    }
                    else if (pressed && ++misses >= 2)
                        pressed = false;
                }
            }
            await Task.Delay(timing.FramePoll, ct);
        }

        bool IsCurrent(CapturedFrame frame, long readyAt) =>
            frame.CapturedContentTimestamp >= readyAt &&
            Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) < FriendlyDailyWaypointAlignment.FrameLifetime &&
            Volatile.Read(ref waypointNotBefore) == readyAt;

        async Task<bool> TryPressAsync(CapturedFrame frame, long readyAt)
        {
            await inputGate.WaitAsync(ct);
            try
            {
                return IsCurrent(frame, readyAt) &&
                       await game.ActAsync(frame, FriendlyDailyAction.Space, default, ct);
            }
            finally { inputGate.Release(); }
        }
    }

    private async Task<string> WaitForInteractionAsync(Func<string, bool> acceptsName, FrameCursor cursor,
        CancellationToken ct)
    {
        while (true)
        {
            var frame = await NextFrameAsync(cursor, ct);
            var prompt = First(game.ReadText(frame, prompt: true, ct).Where(text => acceptsName(text.Text)));
            if (prompt is { } found && await TryActAsync(frame, FriendlyDailyAction.Interact, default, ct))
                return found.Text;
        }
    }

    private async Task RunNeighborAsync(FriendlyDailyNeighbor neighbor, bool fromPrompt, bool chatVerified,
        CancellationToken ct)
    {
        var name = neighbor.Name;
        if (neighbor.Chat)
        {
            await PreludeAsync(name, "闲聊", Timeout.InfiniteTimeSpan, timing.PromptRepeat,
                alreadyInteracted: fromPrompt, ct);
            await ChooseMenuAsync(name, gift: false, ct);
            await DialogueAsync(name, "闲聊", ct);
            runReport?.RecordChat(name);
            log($"{name}：闲聊完成");
        }
        if (neighbor.Gift)
        {
            await PreludeAsync(name, "送礼", timing.GiftPreludeTimeout, timing.AdvanceSpaceInterval,
                alreadyInteracted: fromPrompt && !neighbor.Chat, ct);
            if (await ChooseMenuAsync(name, gift: true, ct, chatVerified))
            {
                var pagePoint = neighbor.GiftPage switch
                {
                    FriendlyDailyGiftPage.Consumables => new FriendlyDailyPoint(1838, 332),
                    FriendlyDailyGiftPage.PlantingMaterials => new FriendlyDailyPoint(1838, 400),
                    FriendlyDailyGiftPage.Creatures => new FriendlyDailyPoint(1838, 500),
                    _ => throw new InvalidOperationException($"{name}：请先选择礼物页数")
                };
                await WaitForGiftListAsync(name, ct);
                phase($"{name}：选择礼物分类");
                await PerformNextAsync(name, FriendlyDailyAction.Click, pagePoint, ct);
                await PerformNextAsync(name, FriendlyDailyAction.Click, pagePoint, ct,
                    earliestContentTime: After(timing.GiftPageClickInterval));
                var pageReadyAt = After(timing.GiftPageSettle);
                await Task.Delay(timing.GiftPageSettle, ct);
                await SelectGiftAsync(name, pageReadyAt, ct);
                await PerformNextAsync(name, FriendlyDailyAction.Click, new(1140, 700), ct);
                await PerformNextAsync(name, FriendlyDailyAction.Space, default, ct);
                await DialogueAsync(name, "送礼", ct);
                runReport?.RecordGift(name, completed: true);
                log($"{name}：送礼完成");
            }
            else
            {
                runReport?.RecordGift(name, completed: false);
                if (chatVerified)
                    log($"{name}：已送过礼，核查已确认闲聊完成，不重复闲聊");
                else
                {
                    await DialogueAsync(name, "闲聊兜底", ct);
                    runReport?.RecordChat(name, fallback: true);
                    log($"{name}：已送过礼，改为闲聊");
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        neighborCompleted?.Invoke(name);
    }

    private Task PreludeAsync(string name, string step, TimeSpan timeout, TimeSpan spaceInterval,
        bool alreadyInteracted, CancellationToken ct) =>
        WithinAsync(timeout, $"{name}：{step}前置对话超时", async token =>
        {
            phase($"{name}：{step} · 等待友邻提示");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var opened = alreadyInteracted ? 1 : 0;
            var prompt = Task.Run(async () =>
            {
                var cursor = new FrameCursor();
                var interacted = alreadyInteracted;
                var nextTapAt = alreadyInteracted ? After(timing.PromptRepeat) : 0L;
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
                        nextTapAt = After(found ? timing.PromptRepeat : spaceInterval);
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

    private Task<bool> ChooseMenuAsync(string name, bool gift, CancellationToken ct, bool chatVerified = false) =>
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
                    if (Stopwatch.GetTimestamp() >= nextSpaceAt &&
                        await TryActAsync(frame, FriendlyDailyAction.Space, default, token))
                        nextSpaceAt = After(timing.AdvanceSpaceInterval);
                    continue;
                }
                chatVisibleSince ??= frame.CapturedContentTimestamp;
                if (gift && Stopwatch.GetElapsedTime(chatVisibleSince.Value, frame.CapturedContentTimestamp) <
                    timing.GiftFallbackConfirmation)
                    continue;
                var action = gift && chatVerified ? FriendlyDailyAction.Escape : FriendlyDailyAction.Click;
                if (await TryActAsync(frame, action, chat.Center, token))
                    return false;
            }
        }, ct);

    private async Task DialogueAsync(string name, string step, CancellationToken ct)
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
                else if (Stopwatch.GetTimestamp() >= nextSpaceAt &&
                         await TryActAsync(frame, FriendlyDailyAction.Space, default, token))
                    nextSpaceAt = After(timing.AdvanceSpaceInterval);
                frame = await NextFrameAsync(cursor, token);
                if (!game.Find(frame, FriendlyDailyImage.Dialogue, name, token).HasValue)
                    return true;
            }
        }, ct);
    }

    private Task WaitForGiftListAsync(string name, CancellationToken ct) =>
        WithinAsync(timing.OpenGiftList, $"{name}：礼物列表未打开", async token =>
        {
            phase($"{name}：打开礼物列表");
            var cursor = new FrameCursor();
            var nextSpaceAt = 0L;
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token);
                if (game.Find(frame, FriendlyDailyImage.GiftListClose, name, token).HasValue)
                    return true;
                if (Stopwatch.GetTimestamp() >= nextSpaceAt &&
                    await TryActAsync(frame, FriendlyDailyAction.Space, default, token))
                    nextSpaceAt = After(timing.AdvanceSpaceInterval);
            }
        }, ct);

    private Task SelectGiftAsync(string name, long pageReadyAt, CancellationToken ct) =>
        WithinAsync(timing.GiftSearch, $"{name}：未找到礼物（含确认超时）", async token =>
        {
            phase($"{name}：查找礼物");
            var cursor = new FrameCursor();
            long? visibleSince = null;
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token,
                    onMissing: () => visibleSince = null, earliestContentTime: pageReadyAt);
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

    private Task PerformNextAsync(string name, FriendlyDailyAction action, FriendlyDailyPoint point,
        CancellationToken ct, long earliestContentTime = 0) =>
        WithinAsync(timing.InputWait, $"{name}：无法在目标窗口执行送礼操作", async token =>
        {
            var cursor = new FrameCursor();
            while (true)
            {
                var frame = await NextFrameAsync(cursor, token, earliestContentTime: earliestContentTime);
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
                (action == FriendlyDailyAction.Interact && waypoint?.StopForward() == false))
                return false;
            // Pause the two navigation loops before F starts opening the dialogue.
            var resumeAt = action == FriendlyDailyAction.Interact
                ? Interlocked.Exchange(ref waypointNotBefore, long.MaxValue) : long.MaxValue;
            if (!await game.ActAsync(frame, action, point, ct))
            {
                if (resumeAt != long.MaxValue)
                    Volatile.Write(ref waypointNotBefore, resumeAt);
                return false;
            }
            Volatile.Write(ref notBefore, After(timing.Settle));
            return true;
        }
        finally { inputGate.Release(); }
    }

    private async Task PauseWaypointAsync(CancellationToken ct)
    {
        await inputGate.WaitAsync(ct);
        try
        {
            Volatile.Write(ref waypointNotBefore, long.MaxValue);
            if (waypoint?.StopForward() == false)
                throw new InvalidOperationException("友邻寻路：无法松开 W 或 Shift，已停止切换追踪点。");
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
