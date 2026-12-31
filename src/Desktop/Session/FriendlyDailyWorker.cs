using System.Diagnostics;
using System.Threading.Channels;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyNeighbor(string Name, bool Chat = false,
    bool Gift = false, bool Special = false, Guid? GiftTemplateRef = null, FriendlyDailyGiftPage? GiftPage = null,
    int ChatCount = 1, FriendlyDailyExpeditionScreenshots ExpeditionScreenshots = default)
{
    internal const string KnowledgeQuizNeighbor = "墨尔斯";
    internal static IReadOnlyList<string> Names { get; } =
        Array.AsReadOnly<string>([.. HouseFamilyAutomationCatalog.FamilyNames, KnowledgeQuizNeighbor]);

    public bool HasImplementedStep => (SupportsChatAndGift && (Chat || Gift)) || (Special && SupportsSpecial);
    internal bool IsDollExchange => Name == "绵朵莉";
    internal bool IsStoneGuess => Name == "热贝尔";
    internal bool IsTrafficQuiz => Name == "哈佩诺";
    internal bool IsExpedition => Name == "萨飞里";
    internal bool IsHatPurchase => Name == "多杰郎";
    internal bool IsKnowledgeQuiz => Name == KnowledgeQuizNeighbor;
    internal bool SupportsChatAndGift => !IsKnowledgeQuiz;
    internal bool SupportsSpecial => IsDollExchange || IsStoneGuess || IsTrafficQuiz || IsExpedition || IsHatPurchase
        || IsKnowledgeQuiz;
    internal bool RepeatsChat => SupportsChatAndGift && Chat && ChatCount > 1;
    internal string? SpecialLabel => Name switch
    {
        "热贝尔" => "好运猜石",
        "哈佩诺" => "交通问答",
        "绵朵莉" => "玩偶兑换",
        "萨飞里" => "探险",
        "多杰郎" => "买帽子",
        KnowledgeQuizNeighbor => "知识问答",
        "蛮蛮" => "切磋",
        _ => null
    };
}

internal readonly record struct FriendlyDailyExpeditionScreenshots(Guid? First, Guid? Second, Guid? Third)
{
    internal const int Count = 3;

    internal static string GetLabel(int slot) => slot switch
    {
        1 => "补给1",
        2 => "补给2",
        3 => "物资",
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal Guid? Get(int slot) => slot switch
    {
        1 => First,
        2 => Second,
        3 => Third,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal FriendlyDailyExpeditionScreenshots With(int slot, Guid? id) => slot switch
    {
        1 => this with { First = id },
        2 => this with { Second = id },
        3 => this with { Third = id },
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal FriendlyDailyExpeditionScreenshots Keep(Func<int, Guid?, bool> predicate) => new(
        predicate(1, First) ? First : null,
        predicate(2, Second) ? Second : null,
        predicate(3, Third) ? Third : null);
}

internal enum FriendlyDailyGiftPage { Consumables = 1, PlantingMaterials = 2, Creatures = 3 }
internal enum FriendlyDailyImage
{
    Heart, Dialogue, Gift, GiftListClose, NavigationSpace, DollExchangeClose, DollCardMissing, StoneMissing, StoneResult
}
internal enum FriendlyDailyAction { Interact, Space, Click, Scroll, Escape, Map, DragLeft, DragRight, ClickAtCursor }
internal enum FriendlyDailyPreludeRoute { Interact, ResumeWaypoint, ResetWaypoint }
internal readonly record struct FriendlyDailyPoint(double X, double Y);
internal readonly record struct FriendlyDailyText(string Text, int Y, FriendlyDailyPoint Center);

internal interface IFriendlyDailyGame
{
    CapturedFrame? LatestFrame { get; }
    IReadOnlyList<FriendlyDailyText> ReadText(CapturedFrame frame, bool prompt, CancellationToken ct);
    IReadOnlyList<FriendlyDailyText> ReadTrafficQuizAnswers(CapturedFrame frame, CancellationToken ct);
    bool HasKnowledgeQuizQuestion(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyPoint? FindStoneRevealText(CapturedFrame frame, CancellationToken ct);
    FriendlyDailyPoint? Find(CapturedFrame frame, FriendlyDailyImage image, string neighbor,
        CancellationToken ct);
    FriendlyDailyPoint? FindExpeditionScreenshot(CapturedFrame frame, int slot, CancellationToken ct);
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
    public TimeSpan HouseEntryRetry { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan PromptRepeat { get; init; } = TimeSpan.FromMilliseconds(450);
    public TimeSpan AdvanceSpaceInterval { get; init; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan GiftPageClickInterval { get; init; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan GiftPageSettle { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan GiftConfirmation { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan GiftFallbackConfirmation { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan SpecialResourceCheck { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan SpecialClickInterval { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan TrafficQuizConfirmDelay { get; init; } = TimeSpan.FromMilliseconds(700);
    public TimeSpan KnowledgeQuizAnswerInterval { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan ExpeditionScreenshotSearch { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ExpeditionScreenshotConfirmation { get; init; } = TimeSpan.FromMilliseconds(500);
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
    private enum MenuChoice { Chat, Gift, DollExchange, StoneGuess, TrafficQuiz, Expedition, HatPurchase, KnowledgeQuiz }

    private static readonly string[] TrafficQuizKeywords =
        ["氛围灯", "代驾", "车顶", "拍下来", "挤", "砸向", "决斗", "工作中", "哈佩诺", "暴力", "撞开"];
    private static readonly FriendlyDailyPoint[] KnowledgeQuizAnswers = [new(1540, 600), new(1540, 700), new(1540, 810)];

    private readonly FriendlyDailyTiming timing = timing ?? new();
    private readonly SemaphoreSlim inputGate = new(1);
    private long notBefore;
    private long waypointNotBefore = long.MaxValue;
    private long selectedWaypointAt = long.MaxValue;
    private KeyWindow? keyWindow;

    private sealed class FrameCursor
    {
        public long Sequence { get; set; }
        public long ContentTime { get; set; }
    }

    private sealed record KeyFrame(CapturedFrame Frame, bool SpaceVisible, bool SamePrompt)
    {
        public TaskCompletionSource<FriendlyDailyAction?> Decision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Sent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> SendAsync(FriendlyDailyAction action, CancellationToken ct)
        {
            Decision.SetResult(action);
            return Sent.Task.WaitAsync(ct);
        }
    }

    private sealed class KeyWindow(string name, CancellationToken token, TimeSpan interval,
        Func<string, bool>? acceptsName, bool prelude, bool confirmGift, bool watchHouseEntry,
        bool watchPromptReturn) : IDisposable
    {
        public readonly string Name = name;
        public readonly CancellationToken Token = token;
        public readonly TimeSpan Interval = interval;
        public readonly Func<string, bool>? AcceptsName = acceptsName;
        public readonly bool Prelude = prelude;
        public readonly bool ConfirmGift = confirmGift;
        public readonly bool WatchHouseEntry = watchHouseEntry;
        public readonly bool WatchPromptReturn = watchPromptReturn;
        public readonly Channel<KeyFrame> Frames = Channel.CreateUnbounded<KeyFrame>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        public readonly TaskCompletionSource<string> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long LastFrameGap;
        public bool PromptReturned { get; private set; }
        private KeyFrame? previous;
        private bool promptCleared;

        public async ValueTask<KeyFrame> NextAsync(CancellationToken ct)
        {
            previous?.Decision.TrySetResult(null);
            previous = await Frames.Reader.ReadAsync(ct);
            if (WatchPromptReturn)
            {
                // The menu can leave the original interaction prompt visible for a few frames.
                PromptReturned |= previous.SamePrompt && promptCleared;
                promptCleared |= !previous.SamePrompt;
            }
            return previous;
        }

        public void Dispose() => Closed.TrySetResult();
    }

    public async Task<string> RunAsync(IReadOnlyList<FriendlyDailyNeighbor> neighbors, CancellationToken ct,
        bool navigate = false, IReadOnlyDictionary<string, FriendlyDailyChecks>? review = null,
        FriendlyDailyNavigationOptions? navigation = null)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var neighbor in neighbors.Where(row => row.Special && !row.SupportsSpecial))
            if (neighbor.SpecialLabel is { } label)
                log($"{neighbor.Name}：已跳过尚未实现的「{label}」");

        var enabled = neighbors.Where(row => row.HasImplementedStep).ToArray();
        var remaining = new List<FriendlyDailyNeighbor>();
        foreach (var neighbor in enabled)
        {
            var checkedSteps = review?.GetValueOrDefault(neighbor.Name) ?? default;
            var pendingSteps = neighbor with
            {
                Chat = neighbor.SupportsChatAndGift && neighbor.Chat && (neighbor.RepeatsChat || !checkedSteps.Chat),
                Gift = neighbor.SupportsChatAndGift && neighbor.Gift && !checkedSteps.Gift
            };
            if (pendingSteps.HasImplementedStep)
                remaining.Add(pendingSteps);
            else
                neighborCompleted?.Invoke(neighbor.Name);
        }
        selectedWaypointAt = long.MaxValue;
        var runWaypoint = navigate && waypoint is not null && selectWaypoint is not null;
        if (remaining.Count > 0)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = new List<Task> { Task.Run(() => WatchInteractionKeysAsync(stop.Token), stop.Token) };
            if (runWaypoint)
            {
                tasks.Add(Task.Run(() => waypoint!.RunAsync(navigation ?? new(), stop.Token,
                    () => Volatile.Read(ref waypointNotBefore), inputGate, log), stop.Token));
                tasks.Add(Task.Run(() => WatchNavigationSpaceAsync(stop.Token), stop.Token));
            }
            tasks.Add(RunQueueAsync(stop.Token));
            try
            {
                await await Task.WhenAny(tasks);
            }
            finally
            {
                await stop.CancelAsync();
                try { await Task.WhenAll(tasks); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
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
                        phase(houseVisit ? HouseSearchPhase(neighbor.Name) : $"{neighbor.Name}：寻路 · 等待友邻提示");
                        await WaitForInteractionAsync(name => name == neighbor.Name, token,
                            houseEntryFor: houseVisit ? neighbor.Name : null);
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
                while (pending.Count > 0)
                {
                    phase($"等待友邻提示（剩余 {pending.Count} 位）");
                    var neighbor = pending[await WaitForInteractionAsync(pending.ContainsKey, token)];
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
                log("寻路：识别到空格提示，已按空格");
                return true;
            }
            finally { inputGate.Release(); }
        }
    }

    private KeyWindow BeginKeys(string name, CancellationToken ct, TimeSpan? interval = null,
        Func<string, bool>? acceptsName = null, bool prelude = false, bool confirmGift = false,
        bool watchHouseEntry = false, bool watchPromptReturn = false)
    {
        var window = new KeyWindow(name, ct, interval ?? timing.AdvanceSpaceInterval, acceptsName,
            prelude, confirmGift, watchHouseEntry, watchPromptReturn);
        Volatile.Write(ref keyWindow, window);
        return window;
    }

    private async Task WatchInteractionKeysAsync(CancellationToken ct)
    {
        var cursor = new FrameCursor();
        KeyWindow? active = null;
        var nextTapAt = 0L;
        var nextHouseEntryAt = 0L;
        var waitingAfterEntry = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var window = Volatile.Read(ref keyWindow);
            if (window is not null && !window.Closed.Task.IsCompleted && !window.Token.IsCancellationRequested &&
                !window.Finished.Task.IsCompleted)
            {
                if (window != active)
                {
                    active = window;
                    nextTapAt = 0;
                    nextHouseEntryAt = 0;
                    waitingAfterEntry = false;
                }
                if (game.LatestFrame is not { } frame)
                    Volatile.Write(ref window.LastFrameGap, Stopwatch.GetTimestamp());
                else if (frame.Sequence > cursor.Sequence && frame.CapturedContentTimestamp > cursor.ContentTime &&
                    frame.CapturedContentTimestamp >= Volatile.Read(ref notBefore))
                {
                    cursor.Sequence = frame.Sequence;
                    cursor.ContentTime = frame.CapturedContentTimestamp;
                    try
                    {
                        await ProcessFrameAsync(window, frame);
                    }
                    catch (OperationCanceledException) when (window.Token.IsCancellationRequested) { }
                }
            }
            await Task.Delay(timing.FramePoll, ct);
        }

        async Task ProcessFrameAsync(KeyWindow window, CapturedFrame frame)
        {
            var token = window.Token;
            if (window.ConfirmGift)
            {
                if (await TryActAsync(frame, FriendlyDailyAction.Space, default, token, window: window))
                    window.Finished.TrySetResult(window.Name);
                return;
            }

            var waiting = window.AcceptsName;
            var texts = waiting is not null || window.Prelude || window.WatchPromptReturn
                ? game.ReadText(frame, prompt: true, token) : [];
            var doorPrompt = window.WatchHouseEntry
                ? First(texts.Where(text => text.Text.Contains('进') || text.Text.Contains("出门", StringComparison.Ordinal)))
                : null;
            if (doorPrompt is { } door)
            {
                if (frame.CapturedContentTimestamp >= nextHouseEntryAt)
                {
                    var sentEntry = await TryActAsync(frame, FriendlyDailyAction.Interact, default, token, window: window);
                    nextHouseEntryAt = After(timing.HouseEntryRetry);
                    if (sentEntry)
                    {
                        if (!waitingAfterEntry)
                            phase($"{window.Name}：寻路 · 等待门口提示消失");
                        waitingAfterEntry = true;
                        log($"{window.Name}：识别到「{door.Text}」，已发送门口交互按键");
                    }
                }
                return;
            }

            var prompt = First(texts.Where(text => waiting?.Invoke(text.Text) ?? text.Text == window.Name));
            if (waiting is not null && prompt is { } found)
            {
                if (await TryActAsync(frame, FriendlyDailyAction.Interact, default, token, window: window))
                    window.Finished.TrySetResult(found.Text);
                return;
            }

            if (waitingAfterEntry)
            {
                waitingAfterEntry = false;
                // Keep the original selection so resuming does not repeat the initial camera drop.
                Volatile.Write(ref waypointNotBefore, selectedWaypointAt);
                phase(HouseSearchPhase(window.Name));
            }

            var marker = game.Find(frame, FriendlyDailyImage.Dialogue, window.Name, token).HasValue;
            var canTap = marker && frame.CapturedContentTimestamp >= nextTapAt;
            if (waiting is not null)
            {
                if (canTap && await TryActAsync(frame, FriendlyDailyAction.Space, default, token, window: window))
                    nextTapAt = After(window.Interval);
                return;
            }

            // Let the main flow resolve higher-priority clicks against this same captured frame.
            var scan = new KeyFrame(frame, marker, prompt.HasValue);
            window.Frames.Writer.TryWrite(scan);
            if (await Task.WhenAny(scan.Decision.Task, window.Closed.Task).WaitAsync(ct) != scan.Decision.Task)
                return;
            var action = await scan.Decision.Task;
            var sent = (action == FriendlyDailyAction.Space && canTap ||
                        action == FriendlyDailyAction.Interact && prompt.HasValue) &&
                await TryActAsync(frame, action!.Value, default, token, settle: !window.Prelude ||
                    action == FriendlyDailyAction.Interact, window: window);
            if (sent && action == FriendlyDailyAction.Space)
                nextTapAt = After(window.Interval);
            scan.Sent.TrySetResult(sent);
        }
    }

    private static string HouseSearchPhase(string name) => $"{name}：寻路 · 等待门口或友邻提示";

    private async Task<string> WaitForInteractionAsync(Func<string, bool> acceptsName, CancellationToken ct,
        TimeSpan? interval = null, string? houseEntryFor = null)
    {
        using var keys = BeginKeys(houseEntryFor ?? string.Empty, ct, interval, acceptsName,
            watchHouseEntry: houseEntryFor is not null);
        return await keys.Finished.Task.WaitAsync(ct);
    }

    private async Task RunNeighborAsync(FriendlyDailyNeighbor neighbor, bool fromPrompt, bool chatVerified,
        CancellationToken ct)
    {
        var name = neighbor.Name;
        if (neighbor.Chat)
        {
            var chatClicks = 0;
            while (chatClicks < neighbor.ChatCount)
            {
                ct.ThrowIfCancellationRequested();
                await PreludeAsync(name, ChatStep(), Timeout.InfiniteTimeSpan, timing.PromptRepeat,
                    alreadyInteracted: fromPrompt && chatClicks == 0, ct);
                await ChooseMenuAsync(name, MenuChoice.Chat, ct, onChatClicked: () =>
                {
                    chatClicks++;
                    runReport?.RecordChatClicks(name, chatClicks);
                    if (neighbor.RepeatsChat)
                        log($"{name}：已点击「聊」（{chatClicks}/{neighbor.ChatCount}）");
                });
                var step = ChatStep();
                await DialogueAsync(name, step, ct);
                log($"{name}：{step}完成");
            }
            runReport?.RecordChat(name);

            string ChatStep() => neighbor.RepeatsChat ? $"闲聊（{chatClicks}/{neighbor.ChatCount}）" : "闲聊";
        }
        if (neighbor.Gift)
        {
            var skipFallbackChat = chatVerified || neighbor.RepeatsChat;
            await PreludeAsync(name, "送礼", timing.GiftPreludeTimeout, timing.AdvanceSpaceInterval,
                alreadyInteracted: fromPrompt && !neighbor.Chat, ct);
            if (await ChooseMenuAsync(name, MenuChoice.Gift, ct, skipFallbackChat))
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
                await WithinAsync(timing.InputWait, $"{name}：无法在目标窗口执行送礼操作", async token =>
                {
                    using var keys = BeginKeys(name, token, confirmGift: true);
                    return await keys.Finished.Task.WaitAsync(token);
                }, ct);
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
        if (neighbor.Special && neighbor.SupportsSpecial)
        {
            var step = neighbor.SpecialLabel!;
            var stoneGuess = neighbor.IsStoneGuess;
            var choice = neighbor.IsExpedition ? MenuChoice.Expedition :
                neighbor.IsTrafficQuiz ? MenuChoice.TrafficQuiz :
                neighbor.IsHatPurchase ? MenuChoice.HatPurchase :
                neighbor.IsKnowledgeQuiz ? MenuChoice.KnowledgeQuiz :
                stoneGuess ? MenuChoice.StoneGuess : MenuChoice.DollExchange;
            var alreadyInteracted = fromPrompt && !neighbor.Chat && !neighbor.Gift;
            if (!neighbor.IsKnowledgeQuiz)
                await PreludeAsync(name, step, Timeout.InfiniteTimeSpan, timing.PromptRepeat, alreadyInteracted, ct);
            else if (!alreadyInteracted)
                await WaitForInteractionAsync(found => found == name, ct);
            FriendlyDailySpecialOutcome outcome;
            int? failedScreenshot = null;
            if (await ChooseMenuAsync(name, choice, ct))
            {
                if (choice == MenuChoice.TrafficQuiz)
                {
                    await SelectTrafficQuizAnswerAsync(name, step, ct);
                    await DialogueAsync(name, step, ct);
                    outcome = FriendlyDailySpecialOutcome.Completed;
                }
                else if (choice == MenuChoice.Expedition)
                {
                    failedScreenshot = await RunExpeditionAsync(name, step, ct);
                    await DialogueAsync(name, step, ct);
                    outcome = failedScreenshot.HasValue ? FriendlyDailySpecialOutcome.ExpeditionScreenshotTimeout :
                        FriendlyDailySpecialOutcome.Completed;
                }
                else if (choice == MenuChoice.HatPurchase)
                {
                    await DialogueAsync(name, step, ct);
                    outcome = FriendlyDailySpecialOutcome.Completed;
                }
                else if (choice == MenuChoice.KnowledgeQuiz)
                {
                    await RunKnowledgeQuizAsync(name, step, ct);
                    outcome = FriendlyDailySpecialOutcome.Completed;
                }
                else
                {
                    outcome = await RunSpecialActivityAsync(name, step, stoneGuess, ct);
                    if (!stoneGuess && outcome == FriendlyDailySpecialOutcome.Completed)
                        await DialogueAsync(name, step, ct);
                }
            }
            else if (choice == MenuChoice.KnowledgeQuiz)
            {
                await DialogueAsync(name, "兜底", ct);
                outcome = FriendlyDailySpecialOutcome.FallbackBottomOption;
            }
            else
            {
                await DialogueAsync(name, "闲聊兜底", ct);
                runReport?.RecordChat(name, fallback: true);
                outcome = FriendlyDailySpecialOutcome.FallbackChat;
            }
            runReport?.RecordSpecial(name, outcome, failedScreenshot);
            log($"{name}：{step} · {FriendlyDailyRunReport.SpecialStatus(outcome, neighbor, failedScreenshot)}");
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
                await WaitForInteractionAsync(found => found == name, token, spaceInterval);
                alreadyInteracted = true;
            }
        }, ct);

        async Task<FriendlyDailyPreludeRoute> RunAttemptAsync(bool interactedAtStart, CancellationToken token)
        {
            if (!interactedAtStart)
            {
                phase($"{name}：{step} · 等待友邻提示");
                await WaitForInteractionAsync(found => found == name, token, spaceInterval);
            }

            phase($"{name}：{step} · 推进前置对话");
            using var keys = BeginKeys(name, token, spaceInterval, prelude: true);
            var readRoute = selectedWaypointAt == long.MaxValue ? null : readPreludeRoute;
            long? blankSince = null;
            long? bodyHeartCheckAt = null;
            var nextRouteCheckAt = 0L;
            var sawTextSinceInteract = false;
            var promptMisses = 0;
            var promptRearmed = false;
            var reinteracted = false;
            var reportedRejectedRetry = false;
            while (true)
            {
                var scan = await keys.NextAsync(token);
                var frame = scan.Frame;
                var capturedAt = frame.CapturedContentTimestamp;
                var samePrompt = scan.SamePrompt;
                // Do not treat the prompt left over from F or a single missed OCR read as a new visit.
                if (samePrompt)
                    promptMisses = 0;
                else if (!promptRearmed && ++promptMisses >= 2)
                    promptRearmed = true;

                var mayReopen = samePrompt && promptRearmed;
                var choice = mayReopen ? null : ReadPreludeChoice(frame, token);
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
                        var route = readRoute(frame, token);
                        if (route != FriendlyDailyPreludeRoute.Interact)
                        {
                            if (await CanRecoverAsync(frame, token))
                                return route;
                            continue;
                        }
                    }
                }
                var checkBody = bodyHeartCheckAt is { } readyAt && capturedAt >= readyAt;
                if (!mayReopen && !checkBlank && !checkBody)
                {
                    if (choice is null && scan.SpaceVisible)
                        await scan.SendAsync(FriendlyDailyAction.Space, token);
                    continue;
                }
                if (checkBody)
                    bodyHeartCheckAt = null;

                phase($"{name}：{step} · 查找心瓶");
                var heart = game.Find(frame, FriendlyDailyImage.Heart, name, token);
                if (heart is { } hit)
                {
                    var click = hit with { X = hit.X + 150 };
                    if (await TryActAsync(frame, FriendlyDailyAction.Click, click, token))
                    {
                        log($"{name}：{step}前置匹配到心瓶，已点击右侧（{click.X:0.##}, {click.Y:0.##}）");
                        return FriendlyDailyPreludeRoute.Interact;
                    }
                }
                else if (mayReopen)
                {
                    if (await scan.SendAsync(FriendlyDailyAction.Interact, token))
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
                    await TryActAsync(frame, FriendlyDailyAction.Click, option.Center, token);
                else if (checkBlank && !samePrompt && reinteracted && readRoute is not null &&
                    readRoute(frame, token) is var route && route != FriendlyDailyPreludeRoute.Interact)
                {
                    if (await CanRecoverAsync(frame, token))
                        return route;
                }
                else if (choice is null && scan.SpaceVisible)
                    await scan.SendAsync(FriendlyDailyAction.Space, token);
            }
        }

        FriendlyDailyText? ReadPreludeChoice(CapturedFrame frame, CancellationToken token) =>
            First(game.ReadText(frame, prompt: false, token)
                .Where(text => !FriendlyDailyGame.IsPromptNameEcho(text, name)));
    }

    private async Task<bool> CanRecoverAsync(CapturedFrame frame, CancellationToken ct)
    {
        await inputGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return frame.CapturedContentTimestamp >= Volatile.Read(ref notBefore) &&
                Stopwatch.GetElapsedTime(frame.CapturedContentTimestamp) < FriendlyDailyWaypointAlignment.FrameLifetime;
        }
        finally { inputGate.Release(); }
    }

    private Task<bool> ChooseMenuAsync(string name, MenuChoice choice, CancellationToken ct,
        bool skipFallbackChat = false, Action? onChatClicked = null)
    {
        var (step, options) = choice switch
        {
            MenuChoice.Gift => ("送礼", "「聊」或「礼」"),
            MenuChoice.DollExchange => ("玩偶兑换", "「聊」、「换」或「玩偶」"),
            MenuChoice.StoneGuess => ("好运猜石", "「聊」、「石」或「好运」"),
            MenuChoice.TrafficQuiz => ("交通问答", "「聊」、「交通」或「问答」"),
            MenuChoice.Expedition => ("探险", "「聊」或「探」"),
            MenuChoice.HatPurchase => ("买帽子", "「聊」、「买」或「帽子」"),
            MenuChoice.KnowledgeQuiz => ("知识问答", "「知识」、「问答」或最下方选项"),
            _ => ("闲聊", "「聊」")
        };
        return WithinAsync(timing.OpenDialogue, $"{name}：未找到互动菜单的{options}", async token =>
        {
            phase($"{name}：搜索{step}选项");
            using var keys = BeginKeys(name, token);
            var useBottomOption = choice == MenuChoice.KnowledgeQuiz;
            string? lastBottomOption = null;
            long? fallbackVisibleSince = null;
            while (true)
            {
                var scan = await keys.NextAsync(token);
                var frame = scan.Frame;
                if (Volatile.Read(ref keys.LastFrameGap) > fallbackVisibleSince)
                    fallbackVisibleSince = null;
                var text = game.ReadText(frame, prompt: false, token);
                var preferred = choice switch
                {
                    MenuChoice.Gift => First(text.Where(item => item.Text.Contains('礼'))),
                    MenuChoice.DollExchange => First(text.Where(item => item.Text.Contains('换') ||
                        item.Text.Contains("玩偶", StringComparison.Ordinal))),
                    MenuChoice.StoneGuess => First(text.Where(item => item.Text.Contains('石') ||
                        item.Text.Contains("好运", StringComparison.Ordinal))),
                    MenuChoice.TrafficQuiz => First(text.Where(item => item.Text.Contains("交通", StringComparison.Ordinal) ||
                        item.Text.Contains("问答", StringComparison.Ordinal))),
                    MenuChoice.Expedition => First(text.Where(item => item.Text.Contains('探'))),
                    MenuChoice.HatPurchase => First(text.Where(item => item.Text.Contains('买') ||
                        item.Text.Contains("帽子", StringComparison.Ordinal))),
                    MenuChoice.KnowledgeQuiz => First(text.Where(item => item.Text.Contains("知识", StringComparison.Ordinal) ||
                        item.Text.Contains("问答", StringComparison.Ordinal))),
                    _ => null
                };
                if (preferred is { } selected)
                {
                    fallbackVisibleSince = null;
                    if (await TryActAsync(frame, FriendlyDailyAction.Click, selected.Center, token))
                        return true;
                    continue;
                }
                FriendlyDailyText? fallback;
                if (useBottomOption)
                {
                    var candidates = text.Where(item => !FriendlyDailyGame.IsPromptNameEcho(item, name)).ToArray();
                    // A single text line with the space marker can still be the prelude.
                    fallback = candidates.Length == 0 || (candidates.Length == 1 && scan.SpaceVisible)
                        ? null : candidates.MaxBy(item => item.Y);
                    if (lastBottomOption != fallback?.Text)
                        fallbackVisibleSince = null;
                    lastBottomOption = fallback?.Text;
                }
                else
                    fallback = First(text.Where(item => item.Text.Contains('聊')));
                if (fallback is not { } selectedFallback)
                {
                    fallbackVisibleSince = null;
                    if (scan.SpaceVisible)
                        await scan.SendAsync(FriendlyDailyAction.Space, token);
                    continue;
                }
                fallbackVisibleSince ??= frame.CapturedContentTimestamp;
                if (choice != MenuChoice.Chat && Stopwatch.GetElapsedTime(fallbackVisibleSince.Value, frame.CapturedContentTimestamp) <
                    timing.GiftFallbackConfirmation)
                    continue;
                var action = choice == MenuChoice.Gift && skipFallbackChat ? FriendlyDailyAction.Escape : FriendlyDailyAction.Click;
                if (await TryActAsync(frame, action, selectedFallback.Center, token))
                {
                    if (choice == MenuChoice.Chat)
                        onChatClicked?.Invoke();
                    return false;
                }
            }
        }, ct);
    }

    private async Task RunKnowledgeQuizAsync(string name, string step, CancellationToken ct)
    {
        const int clicksPerAnswer = 3;
        using var keys = BeginKeys(name, ct, watchPromptReturn: true);
        var earliestAnswer = 0L;
        for (var i = 0; i < KnowledgeQuizAnswers.Length; i++)
        {
            phase($"{name}：{step} · 尝试 {(char)('A' + i)} 答案");
            var answerClicks = 0;
            while (true)
            {
                var scan = await keys.NextAsync(ct);
                if (keys.PromptReturned)
                    return;
                var frame = scan.Frame;
                if (answerClicks == 0 &&
                    (frame.CapturedContentTimestamp < earliestAnswer || !game.HasKnowledgeQuizQuestion(frame, ct)))
                {
                    await AdvanceDialogueFrameAsync(scan, ct, IsKnowledgeQuizDialogueOption);
                    continue;
                }
                if (await TryActAsync(frame, FriendlyDailyAction.Click, KnowledgeQuizAnswers[i], ct,
                        settle: answerClicks == clicksPerAnswer - 1) && ++answerClicks == clicksPerAnswer)
                {
                    earliestAnswer = After(timing.KnowledgeQuizAnswerInterval);
                    break;
                }
            }
        }

        phase($"{name}：{step} · 等待友邻提示返回");
        await WithinAsync(timing.FinishDialogue, $"{name}：{step}后未再次识别到友邻提示", async token =>
        {
            while (true)
            {
                var scan = await keys.NextAsync(token);
                if (keys.PromptReturned)
                    return true;
                await AdvanceDialogueFrameAsync(scan, token, IsKnowledgeQuizDialogueOption);
            }
        }, ct);
    }

    private static bool IsKnowledgeQuizDialogueOption(FriendlyDailyText text) =>
        !FriendlyDailyGame.KnowledgeQuizQuestionArea.Contains(text.Center.X, text.Center.Y) ||
        !FriendlyDailyGame.MatchesKnowledgeQuizQuestion(text.Text);

    private async Task SelectTrafficQuizAnswerAsync(string name, string step, CancellationToken ct)
    {
        phase($"{name}：搜索{step}答案");
        using var keys = BeginKeys(name, ct);
        while (true)
        {
            var scan = await keys.NextAsync(ct);
            var answers = game.ReadTrafficQuizAnswers(scan.Frame, ct)
                .Where(item => TrafficQuizKeywords.Any(keyword => item.Text.Contains(keyword, StringComparison.Ordinal)))
                .ToArray();
            if (answers.Length > 0)
            {
                var answer = answers[Random.Shared.Next(answers.Length)];
                if (await TryActAsync(scan.Frame, FriendlyDailyAction.Click, answer.Center, ct))
                    break;
            }
            else if (scan.SpaceVisible)
                await scan.SendAsync(FriendlyDailyAction.Space, ct);
        }

        await ClickAfterIntervalAsync(name, step, keys, new(1560, 830), timing.TrafficQuizConfirmDelay, ct);
    }

    private async Task<FriendlyDailySpecialOutcome> RunSpecialActivityAsync(string name, string step,
        bool stoneGuess, CancellationToken ct)
    {
        var resource = stoneGuess ? "石头" : "兑换卡";
        var missingImage = stoneGuess ? FriendlyDailyImage.StoneMissing : FriendlyDailyImage.DollCardMissing;
        phase($"{name}：等待{step}界面");
        using var keys = BeginKeys(name, ct, watchPromptReturn: stoneGuess);
        long? observationStarted = null;
        long? previousHit = null;
        var hitInWindow = false;
        var rechecking = false;
        FriendlyDailySpecialOutcome? closeOutcome = null;
        while (true)
        {
            var scan = await keys.NextAsync(ct);
            if (keys.PromptReturned)
                return FriendlyDailySpecialOutcome.Completed;
            var frame = scan.Frame;
            var capturedAt = frame.CapturedContentTimestamp;
            var close = game.Find(frame, FriendlyDailyImage.DollExchangeClose, name, ct);
            if (close is null || Volatile.Read(ref keys.LastFrameGap) > observationStarted)
            {
                observationStarted = null;
                previousHit = null;
                hitInWindow = false;
            }
            if (close is { } closePoint)
            {
                if (closeOutcome is null)
                {
                    if (observationStarted is null)
                    {
                        phase($"{name}：检查{resource}");
                        observationStarted = capturedAt;
                    }
                    if (game.Find(frame, missingImage, name, ct).HasValue)
                    {
                        hitInWindow = true;
                        if (previousHit is { } hit &&
                            Stopwatch.GetElapsedTime(hit, capturedAt) <= timing.SpecialResourceCheck)
                            closeOutcome = FriendlyDailySpecialOutcome.NotEnoughResources;
                        previousHit = capturedAt;
                    }
                    if (closeOutcome is null &&
                        Stopwatch.GetElapsedTime(observationStarted.Value, capturedAt) >= timing.SpecialResourceCheck)
                    {
                        if (!hitInWindow)
                        {
                            if (await TryActAsync(frame, FriendlyDailyAction.Click, new(150, 250), ct))
                                break;
                        }
                        else if (rechecking)
                            closeOutcome = FriendlyDailySpecialOutcome.Unconfirmed;
                        else
                        {
                            phase($"{name}：复查{resource}");
                            rechecking = true;
                            observationStarted = capturedAt;
                            hitInWindow = false;
                        }
                    }
                }
                if (closeOutcome is { } outcome &&
                    await TryActAsync(frame, FriendlyDailyAction.Click, closePoint, ct))
                    return outcome;
            }
            if (stoneGuess)
                await AdvanceDialogueFrameAsync(scan, ct);
            else if (scan.SpaceVisible)
                await scan.SendAsync(FriendlyDailyAction.Space, ct);
        }

        if (stoneGuess)
        {
            phase($"{name}：猜石开石");
            await ClickAfterIntervalAsync(name, step, keys, new(770, 615), timing.SpecialClickInterval, ct,
                advanceDialogue: true);
            if (!keys.PromptReturned)
                await OpenStoneResultAsync(name, step, keys, ct);
        }
        else
        {
            phase($"{name}：兑换玩偶");
            await ClickAfterIntervalAsync(name, step, keys, new(250, 250), timing.SpecialClickInterval, ct);
            await ClickAfterIntervalAsync(name, step, keys, new(1738, 1000), timing.SpecialClickInterval, ct);
        }
        return FriendlyDailySpecialOutcome.Completed;
    }

    private Task ClickAfterIntervalAsync(string name, string step, KeyWindow keys, FriendlyDailyPoint point,
        TimeSpan interval, CancellationToken ct, bool advanceDialogue = false)
    {
        var readyAt = After(interval);
        return WithinAsync(timing.InputWait, $"{name}：无法在目标窗口执行{step}", async token =>
        {
            while (true)
            {
                var scan = await keys.NextAsync(token);
                if (keys.PromptReturned || (scan.Frame.CapturedContentTimestamp >= readyAt &&
                    await TryActAsync(scan.Frame, FriendlyDailyAction.Click, point, token)))
                    return true;
                if (advanceDialogue)
                    await AdvanceDialogueFrameAsync(scan, token);
                else if (scan.SpaceVisible)
                    await scan.SendAsync(FriendlyDailyAction.Space, token);
            }
        }, ct);
    }

    private async Task OpenStoneResultAsync(string name, string step, KeyWindow keys, CancellationToken ct)
    {
        phase($"{name}：查找开石结果");
        var resultClicked = false;
        FriendlyDailyPoint? target = null;
        var clickingRevealText = false;
        var clicks = 0;
        while (true)
        {
            var scan = await keys.NextAsync(ct);
            if (keys.PromptReturned)
                return;

            if (target is null)
            {
                var result = resultClicked ? null : game.Find(scan.Frame, FriendlyDailyImage.StoneResult, name, ct);
                var text = game.FindStoneRevealText(scan.Frame, ct);
                target = text ?? result;
                clickingRevealText = text.HasValue;
            }
            if (target is { } point &&
                await TryActAsync(scan.Frame, FriendlyDailyAction.Click, point, ct))
            {
                if (++clicks < 3)
                    continue;
                if (clickingRevealText)
                    break;

                resultClicked = true;
                target = null;
                clicks = 0;
                phase($"{name}：等待开石文字");
                continue;
            }
            if (clicks == 0)
                target = null;
            await AdvanceDialogueFrameAsync(scan, ct);
        }

        phase($"{name}：推进{step}对话 · 等待友邻提示返回");
        await WithinAsync(timing.FinishDialogue, $"{name}：{step}后未再次识别到友邻提示", async token =>
        {
            while (true)
            {
                var scan = await keys.NextAsync(token);
                if (keys.PromptReturned)
                    return true;
                await AdvanceDialogueFrameAsync(scan, token);
            }
        }, ct);
    }

    private async Task DialogueAsync(string name, string step, CancellationToken ct)
    {
        phase($"{name}：等待{step}对话");
        using var keys = BeginKeys(name, ct);
        var scan = await WithinAsync(timing.OpenDialogue, $"{name}：{step}对话未打开", async token =>
        {
            while (true)
            {
                var current = await keys.NextAsync(token);
                if (current.SpaceVisible)
                    return current;
            }
        }, ct);
        await AdvanceDialogueAsync(name, step, keys, scan, ct);
    }

    private Task AdvanceDialogueAsync(string name, string step, KeyWindow keys, KeyFrame scan, CancellationToken ct)
    {
        phase($"{name}：推进{step}对话");
        return WithinAsync(timing.FinishDialogue, $"{name}：{step}对话未结束", async token =>
        {
            while (scan.SpaceVisible)
            {
                await AdvanceDialogueFrameAsync(scan, token);
                scan = await keys.NextAsync(token);
            }
            return true;
        }, ct);
    }

    private async Task AdvanceDialogueFrameAsync(KeyFrame scan, CancellationToken ct,
        Func<FriendlyDailyText, bool>? isDialogueOption = null)
    {
        if (!scan.SpaceVisible)
            return;

        var options = game.ReadText(scan.Frame, prompt: false, ct);
        if (First(isDialogueOption is null ? options : options.Where(isDialogueOption)) is { } text)
            await TryActAsync(scan.Frame, FriendlyDailyAction.Click, text.Center, ct);
        else
            await scan.SendAsync(FriendlyDailyAction.Space, ct);
    }

    private async Task<int?> RunExpeditionAsync(string name, string step, CancellationToken ct)
    {
        using var keys = BeginKeys(name, ct);
        phase($"{name}：等待探险界面");
        while (true)
        {
            var scan = await keys.NextAsync(ct);
            if (game.Find(scan.Frame, FriendlyDailyImage.DollExchangeClose, name, ct).HasValue)
                break;
            if (scan.SpaceVisible)
                await scan.SendAsync(FriendlyDailyAction.Space, ct);
        }

        var earliestSearch = 0L;
        for (var slot = 1; slot <= FriendlyDailyExpeditionScreenshots.Count; slot++)
        {
            var label = FriendlyDailyExpeditionScreenshots.GetLabel(slot);
            phase($"{name}：查找{label}截图");
            if (!await SelectExpeditionScreenshotAsync(keys, slot, earliestSearch, ct))
            {
                phase($"{name}：{label}截图未确认 · 关闭探险界面");
                await WithinAsync(timing.InputWait, $"{name}：无法关闭探险界面", async token =>
                {
                    while (true)
                    {
                        var scan = await keys.NextAsync(token);
                        if (game.Find(scan.Frame, FriendlyDailyImage.DollExchangeClose, name, token) is { } close &&
                            await TryActAsync(scan.Frame, FriendlyDailyAction.Click, close, token))
                            return true;
                    }
                }, ct);
                return slot;
            }
            await ClickAfterIntervalAsync(name, step, keys, new(780, 610), timing.SpecialClickInterval, ct);
            await ClickAfterIntervalAsync(name, step, keys, new(1140, 825), timing.SpecialClickInterval, ct);
            if (slot < FriendlyDailyExpeditionScreenshots.Count)
            {
                earliestSearch = After(timing.SpecialClickInterval);
                await Task.Delay(timing.SpecialClickInterval, ct);
            }
        }

        phase($"{name}：提交探险设置");
        await ClickAfterIntervalAsync(name, step, keys, new(1700, 980), timing.SpecialClickInterval, ct);
        return null;
    }

    private async Task<bool> SelectExpeditionScreenshotAsync(KeyWindow keys, int slot, long earliestSearch,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timing.ExpeditionScreenshotSearch);
        var token = limit.Token;
        long? visibleSince = null;
        try
        {
            while (true)
            {
                var frame = (await keys.NextAsync(token)).Frame;
                if (frame.CapturedContentTimestamp < earliestSearch)
                    continue;
                if (Volatile.Read(ref keys.LastFrameGap) > visibleSince)
                    visibleSince = null;
                if (game.FindExpeditionScreenshot(frame, slot, token) is not { } point)
                {
                    visibleSince = null;
                    await TryActAsync(frame, FriendlyDailyAction.Scroll, new(300, 540), token);
                    continue;
                }
                visibleSince ??= frame.CapturedContentTimestamp;
                if (Stopwatch.GetElapsedTime(visibleSince.Value, frame.CapturedContentTimestamp) >=
                    timing.ExpeditionScreenshotConfirmation &&
                    await TryActAsync(frame, FriendlyDailyAction.Click, point, token))
                    return true;
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private Task WaitForGiftListAsync(string name, CancellationToken ct) =>
        WithinAsync(timing.OpenGiftList, $"{name}：礼物列表未打开", async token =>
        {
            phase($"{name}：打开礼物列表");
            using var keys = BeginKeys(name, token);
            while (true)
            {
                var scan = await keys.NextAsync(token);
                var frame = scan.Frame;
                if (game.Find(frame, FriendlyDailyImage.GiftListClose, name, token).HasValue)
                    return true;
                if (scan.SpaceVisible)
                    await scan.SendAsync(FriendlyDailyAction.Space, token);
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
        CancellationToken ct, bool settle = true, KeyWindow? window = null)
    {
        await inputGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if ((window is not null && (window.Closed.Task.IsCompleted || !ReferenceEquals(window, Volatile.Read(ref keyWindow)))) ||
                frame.CapturedContentTimestamp < Volatile.Read(ref notBefore) ||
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
