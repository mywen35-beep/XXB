using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNeighbor(string Name, bool Chat = false,
    bool Gift = false, bool Special = false, Guid? GiftTemplateRef = null, FriendlyDailyGiftPage? GiftPage = null,
    int ChatCount = 1)
{
    public bool HasImplementedStep => Chat || Gift;
    internal bool RepeatsChat => Chat && ChatCount > 1;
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
internal enum FriendlyDailyPreludeRoute { Interact, ResumeWaypoint, ResetWaypoint }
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
    public TimeSpan PreludeHeartDelay { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan PreludeBlankConfirmation { get; init; } = TimeSpan.FromMilliseconds(500);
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
    Func<string, CancellationToken, Task<FriendlyDailyWaypointSelection>>? selectWaypoint = null,
    FriendlyDailyRunReport? runReport = null,
    Func<CapturedFrame, CancellationToken, FriendlyDailyPreludeRoute>? readPreludeRoute = null,
    Func<string, CancellationToken, Task>? resetAfterHouseVisit = null) : IDisposable
{
    private readonly FriendlyDailyTiming timing = timing ?? new();
    private readonly SemaphoreSlim inputGate = new(1);
    private long notBefore;
    private long waypointNotBefore = long.MaxValue;
    private long selectedWaypointAt = long.MaxValue;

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
                Chat = neighbor.Chat && (neighbor.RepeatsChat || !checkedSteps.Chat),
                Gift = neighbor.Gift && !checkedSteps.Gift
            };
            if (pendingSteps.HasImplementedStep)
                remaining.Add(pendingSteps);
            else
                neighborCompleted?.Invoke(neighbor.Name);
        }
        selectedWaypointAt = long.MaxValue;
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
                    var houseVisit = false;
                    if (runWaypoint)
                    {
                        houseVisit = await SelectWaypointAsync(neighbor.Name, token);
                        var cursor = new FrameCursor();
                        if (houseVisit)
                            await WaitForHouseEntryAsync(neighbor.Name, cursor, token);
                        phase($"{neighbor.Name}：寻路 · 等待友邻提示");
                        await WaitForInteractionAsync(name => name == neighbor.Name, cursor, token);
                    }
                    await RunNeighborAsync(neighbor, fromPrompt: runWaypoint,
                        chatVerified: review?.GetValueOrDefault(neighbor.Name).Chat == true, token);
                    if (houseVisit)
                    {
                        await PauseWaypointAsync(token);
                        await (resetAfterHouseVisit ?? throw new InvalidOperationException(
                            $"{neighbor.Name}：未配置住家任务后的位置重置。"))(neighbor.Name, token);
                    }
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
                            pressed = true;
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
                if (!IsCurrent(frame, readyAt) ||
                    !await game.ActAsync(frame, FriendlyDailyAction.Space, default, ct))
                    return false;

                waypoint!.OnNavigationJump();
                var tappedShift = await waypoint.TapShiftAsync(frame, ct);
                log(tappedShift ? "寻路：识别到空格提示，已按空格并短按 Shift"
                    : "寻路：识别到空格提示，已按空格，未能短按 Shift");
                return true;
            }
            finally { inputGate.Release(); }
        }
    }

    private async Task WaitForHouseEntryAsync(string name, FrameCursor cursor, CancellationToken ct)
    {
        phase($"{name}：寻路 · 等待进入房屋");
        await WaitForInteractionAsync(text => text.Contains("进入", StringComparison.Ordinal), cursor, ct);
        phase($"{name}：正在进入房屋");
        log($"{name}：识别到「进入」，已发送进门按键");
        await NextFrameAsync(new(), ct);
        // Keep the original selection so resuming does not repeat the initial camera drop.
        Volatile.Write(ref waypointNotBefore, selectedWaypointAt);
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
            for (var i = 0; i < neighbor.ChatCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var step = neighbor.RepeatsChat ? $"闲聊（{i + 1}/{neighbor.ChatCount}）" : "闲聊";
                await PreludeAsync(name, step, Timeout.InfiniteTimeSpan, timing.PromptRepeat,
                    alreadyInteracted: fromPrompt && i == 0, ct);
                await ChooseMenuAsync(name, gift: false, ct);
                await DialogueAsync(name, step, ct);
                log($"{name}：{step}完成");
            }
            runReport?.RecordChat(name);
        }
        if (neighbor.Gift)
        {
            var skipFallbackChat = chatVerified || neighbor.RepeatsChat;
            await PreludeAsync(name, "送礼", timing.GiftPreludeTimeout, timing.AdvanceSpaceInterval,
                alreadyInteracted: fromPrompt && !neighbor.Chat, ct);
            if (await ChooseMenuAsync(name, gift: true, ct, skipFallbackChat))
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
                if (neighbor.RepeatsChat)
                    log($"{name}：已送过礼，本次闲聊次数已完成，不重复闲聊");
                else if (chatVerified)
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
        bool alreadyInteracted, CancellationToken ct)
    {
        var sawPreludeText = false;
        return WithinAsync(timeout, $"{name}：{step}前置对话超时", async token =>
        {
            while (true)
            {
                var route = await RunAttemptAsync(alreadyInteracted, token);
                if (route == FriendlyDailyPreludeRoute.Interact)
                    return true;

                if (route == FriendlyDailyPreludeRoute.ResetWaypoint)
                {
                    log($"{name}：前置对话后追踪点消失，检测到右上角 Esc，重新设置追踪点");
                    await SelectWaypointAsync(name, token);
                }
                else
                {
                    log($"{name}：前置对话后仍有追踪点，继续沿原追踪点寻路");
                    Volatile.Write(ref waypointNotBefore, selectedWaypointAt);
                }

                phase($"{name}：{step} · 重新接近友邻");
                await WaitForInteractionAsync(found => found == name, new(), token);
                alreadyInteracted = true;
            }
        }, ct);

        async Task<FriendlyDailyPreludeRoute> RunAttemptAsync(bool interactedAtStart, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var firstSpace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var advance = Task.Run(async () =>
            {
                var cursor = new FrameCursor();
                var nextTapAt = 0L;
                if (!interactedAtStart)
                {
                    phase($"{name}：{step} · 等待友邻提示");
                    while (true)
                    {
                        var frame = await NextFrameAsync(cursor, stop.Token, earliestContentTime: nextTapAt);
                        var found = game.ReadText(frame, prompt: true, stop.Token).Any(text => text.Text == name);
                        var action = found ? FriendlyDailyAction.Interact : FriendlyDailyAction.Space;
                        if (!await TryActAsync(frame, action, default, stop.Token))
                            continue;
                        if (found)
                            break;
                        nextTapAt = After(spaceInterval);
                    }
                }

                phase($"{name}：{step} · 推进前置对话");
                nextTapAt = 0L;
                while (true)
                {
                    var frame = await NextFrameAsync(cursor, stop.Token, earliestContentTime: nextTapAt);
                    if (!await TryActAsync(frame, FriendlyDailyAction.Space, default, stop.Token, settle: false))
                        continue;
                    nextTapAt = After(spaceInterval);
                    if (!firstSpace.Task.IsCompleted)
                    {
                        log($"{name}：{step}前置按 F 后已发送首次空格，持续推进对话");
                        firstSpace.SetResult();
                    }
                }
            }, CancellationToken.None);
            var primary = Task.Run(async () =>
            {
                await firstSpace.Task.WaitAsync(stop.Token);
                var cursor = new FrameCursor();
                var readRoute = selectedWaypointAt == long.MaxValue ? null : readPreludeRoute;
                long? blankSince = null;
                long? bodyHeartCheckAt = null;
                var nextScanAt = 0L;
                var nextRouteCheckAt = 0L;
                var sawTextSinceInteract = false;
                var promptMisses = 0;
                var promptRearmed = false;
                var reinteracted = false;
                var reportedRejectedRetry = false;
                while (true)
                {
                    var frame = await NextFrameAsync(cursor, stop.Token, earliestContentTime: nextScanAt);
                    nextScanAt = After(timing.FramePoll);
                    var capturedAt = frame.CapturedContentTimestamp;
                    var samePrompt = game.ReadText(frame, prompt: true, stop.Token).Any(text => text.Text == name);
                    // Do not treat the prompt left over from F or a single missed OCR read as a new visit.
                    if (samePrompt)
                        promptMisses = 0;
                    else if (!promptRearmed && ++promptMisses >= 2)
                        promptRearmed = true;

                    var mayReopen = samePrompt && promptRearmed;
                    var choice = mayReopen ? null : ReadPreludeChoice(frame, stop.Token);
                    if (choice.HasValue)
                    {
                        sawPreludeText = true;
                        sawTextSinceInteract = true;
                        blankSince = null;
                        bodyHeartCheckAt ??= After(timing.PreludeHeartDelay);
                    }
                    else if (sawPreludeText)
                        blankSince ??= capturedAt;

                    var stableBlank = blankSince is { } blankAt &&
                        Stopwatch.GetElapsedTime(blankAt, capturedAt) >= timing.PreludeBlankConfirmation;
                    // Some transitions leave the name on screen even after the dialogue body closes.
                    mayReopen |= samePrompt && sawTextSinceInteract && stableBlank;
                    var checkBlank = stableBlank && capturedAt >= nextRouteCheckAt &&
                        (samePrompt || reinteracted || readRoute is not null);
                    if (checkBlank)
                    {
                        nextRouteCheckAt = After(timing.PreludeBlankConfirmation);
                        if (!samePrompt && !reinteracted && readRoute is not null)
                        {
                            var route = readRoute(frame, stop.Token);
                            if (route != FriendlyDailyPreludeRoute.Interact)
                            {
                                if (await StopForRecoveryAsync(frame))
                                    return route;
                                continue;
                            }
                        }
                    }
                    var checkBody = bodyHeartCheckAt is { } readyAt && capturedAt >= readyAt;
                    if (!mayReopen && !checkBlank && !checkBody)
                        continue;
                    if (checkBody)
                        bodyHeartCheckAt = null;

                    phase($"{name}：{step} · 查找心瓶");
                    var heart = game.Find(frame, FriendlyDailyImage.Heart, name, stop.Token);
                    if (heart is { } hit)
                    {
                        var click = hit with { X = hit.X + 150 };
                        if (await TryActAsync(frame, FriendlyDailyAction.Click, click, stop.Token, stopOnSuccess: stop))
                        {
                            log($"{name}：{step}前置匹配到心瓶，已点击右侧（{click.X:0.##}, {click.Y:0.##}）");
                            return FriendlyDailyPreludeRoute.Interact;
                        }
                    }
                    else if (mayReopen)
                    {
                        if (await TryActAsync(frame, FriendlyDailyAction.Interact, default, stop.Token))
                        {
                            reinteracted = true;
                            promptRearmed = false;
                            promptMisses = 0;
                            sawTextSinceInteract = false;
                            blankSince = null;
                            bodyHeartCheckAt = null;
                            reportedRejectedRetry = false;
                            phase($"{name}：{step} · 推进前置对话");
                            log($"{name}：{step}前置检测到同名友邻提示，已补按 F，继续推进对话");
                        }
                        else if (!reportedRejectedRetry)
                        {
                            log($"{name}：{step}检测到同名友邻提示，未能补按 F，将用新画面重试");
                            reportedRejectedRetry = true;
                        }
                    }
                    else if (checkBody && choice is { } option)
                    {
                        await TryActAsync(frame, FriendlyDailyAction.Click, option.Center, stop.Token);
                    }
                    else if (checkBlank && !samePrompt && reinteracted && readRoute is not null)
                    {
                        var route = readRoute(frame, stop.Token);
                        if (route != FriendlyDailyPreludeRoute.Interact && await StopForRecoveryAsync(frame))
                            return route;
                    }
                }
            }, CancellationToken.None);
            try
            {
                if (await Task.WhenAny(primary, advance) == advance && !stop.IsCancellationRequested)
                    await advance;
                var route = await primary;
                token.ThrowIfCancellationRequested();
                return route;
            }
            finally
            {
                await stop.CancelAsync();
                try { await Task.WhenAll(primary, advance); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }

            async Task<bool> StopForRecoveryAsync(CapturedFrame frame)
            {
                await inputGate.WaitAsync(stop.Token);
                try
                {
                    // A dialogue tap that won the input lock may already have changed the screen.
                    if (frame.CapturedContentTimestamp < Volatile.Read(ref notBefore) ||
                        Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) >= FriendlyDailyWaypointAlignment.FrameLifetime)
                        return false;
                    stop.Token.ThrowIfCancellationRequested();
                    stop.Cancel();
                    return true;
                }
                finally { inputGate.Release(); }
            }
        }

        FriendlyDailyText? ReadPreludeChoice(CapturedFrame frame, CancellationToken token) =>
            First(game.ReadText(frame, prompt: false, token)
                .Where(text => !FriendlyDailyGame.IsPromptNameEcho(text, name)));
    }

    private Task<bool> ChooseMenuAsync(string name, bool gift, CancellationToken ct, bool skipFallbackChat = false) =>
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
                var action = gift && skipFallbackChat ? FriendlyDailyAction.Escape : FriendlyDailyAction.Click;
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
        CancellationToken ct, bool settle = true, CancellationTokenSource? stopOnSuccess = null)
    {
        await inputGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (frame.CapturedContentTimestamp < Volatile.Read(ref notBefore) ||
                (action == FriendlyDailyAction.Interact && waypoint?.StopWalking() == false))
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
            // Repeated prelude taps invalidate older frames without stalling the visual loop.
            Volatile.Write(ref notBefore, After(settle ? timing.Settle : TimeSpan.Zero));
            stopOnSuccess?.Cancel();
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
            if (waypoint?.StopWalking() == false)
                throw new InvalidOperationException("友邻寻路：无法松开导航按键，已停止切换追踪点。");
        }
        finally { inputGate.Release(); }
    }

    private async Task<bool> SelectWaypointAsync(string name, CancellationToken ct)
    {
        await PauseWaypointAsync(ct);
        var selection = await selectWaypoint!(name, ct);
        selectedWaypointAt = selection.ReadyAt;
        Volatile.Write(ref notBefore, selectedWaypointAt);
        Volatile.Write(ref waypointNotBefore, selectedWaypointAt);
        return selection.RequiresHouseEntry;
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
