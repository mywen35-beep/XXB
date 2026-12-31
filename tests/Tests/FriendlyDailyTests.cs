using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Tests;
using XXB.Windows.Storage;

[TestFixture]
public sealed class FriendlyDailyTests
{
    private static readonly FriendlyDailyTiming Fast = new()
    {
        GiftPreludeTimeout = TimeSpan.FromSeconds(2),
        PreludeHeartDelay = TimeSpan.FromMilliseconds(20),
        PreludeBlankConfirmation = TimeSpan.FromMilliseconds(20),
        GiftSearch = TimeSpan.FromSeconds(2),
        OpenDialogue = TimeSpan.FromSeconds(2),
        OpenGiftList = TimeSpan.FromSeconds(3),
        FinishDialogue = TimeSpan.FromSeconds(2),
        InputWait = TimeSpan.FromSeconds(2),
        Settle = TimeSpan.Zero,
        PromptRepeat = TimeSpan.FromMilliseconds(10),
        GiftPageClickInterval = TimeSpan.FromMilliseconds(20),
        GiftPageSettle = TimeSpan.FromMilliseconds(20),
        GiftConfirmation = TimeSpan.FromMilliseconds(50),
        GiftFallbackConfirmation = TimeSpan.FromMilliseconds(20),
        FramePoll = TimeSpan.FromMilliseconds(2)
    };

    [Test]
    public async Task NeighborInteractSendsTwoShortFTapsWithoutAnotherPromptCheck()
    {
        var keys = new List<(ushort Scan, bool Up, long Time)>();
        var result = await FriendlyDailyGame.SendKeyTapsAsync(FriendlyDailyAction.Interact, () => true,
            (scan, up) =>
            {
                keys.Add((scan, up, Stopwatch.GetTimestamp()));
                return true;
            }, CancellationToken.None);

        Assert.That(result, Is.True);
        Assert.That(keys.Select(key => key.Scan), Is.All.EqualTo(0x21));
        Assert.That(keys.Select(key => key.Up), Is.EqualTo(new[] { false, true, false, true }));
        Assert.That(Stopwatch.GetElapsedTime(keys[1].Time, keys[2].Time),
            Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90)));
    }

    [TestCase(0x39, "Space")]
    [TestCase(0x01, "Escape")]
    [TestCase(0x32, "Map")]
    public async Task OtherNeighborKeysRemainSingleTaps(int scanCode, string action)
    {
        var keys = new List<(int Scan, bool Up)>();
        var result = await FriendlyDailyGame.SendKeyTapsAsync(Enum.Parse<FriendlyDailyAction>(action), () => true,
            (scan, up) =>
            {
                keys.Add((scan, up));
                return true;
            }, CancellationToken.None);

        Assert.That(result, Is.True);
        Assert.That(keys, Is.EqualTo(new[] { (scanCode, false), (scanCode, true) }));
    }

    [Test]
    public async Task NeighborInteractSkipsSecondTapWhenInputBecomesUnavailable()
    {
        var checks = 0;
        var keys = new List<bool>();
        var result = await FriendlyDailyGame.SendKeyTapsAsync(FriendlyDailyAction.Interact, () => ++checks == 1,
            (_, up) =>
            {
                keys.Add(up);
                return true;
            }, CancellationToken.None);

        Assert.That(result, Is.True);
        Assert.That(checks, Is.EqualTo(2));
        Assert.That(keys, Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void CancellingNeighborInteractReleasesFAndSkipsSecondTap()
    {
        using var ct = new CancellationTokenSource();
        var keys = new List<bool>();
        Assert.CatchAsync<OperationCanceledException>(() =>
            FriendlyDailyGame.SendKeyTapsAsync(FriendlyDailyAction.Interact, () => true, (_, up) =>
            {
                keys.Add(up);
                if (!up)
                    ct.Cancel();
                return true;
            }, ct.Token));

        Assert.That(keys, Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void DefaultTimingUsesEightSecondTimeoutsAndTwoHundredMillisecondSpaceIntervals()
    {
        var flow = new FriendlyDailyTiming();
        Assert.Multiple(() =>
        {
            Assert.That(flow.OpenDialogue, Is.EqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(flow.OpenGiftList, Is.EqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(flow.InputWait, Is.EqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(new FriendlyDailyReviewTiming().CaptureTimeout, Is.EqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(flow.AdvanceSpaceInterval, Is.EqualTo(TimeSpan.FromMilliseconds(200)));
            Assert.That(flow.PromptRepeat, Is.EqualTo(TimeSpan.FromMilliseconds(450)));
            Assert.That(flow.GiftPageSettle, Is.EqualTo(TimeSpan.FromMilliseconds(300)));
            Assert.That(flow.GiftFallbackConfirmation, Is.EqualTo(TimeSpan.FromMilliseconds(300)));
        });
    }

    [Test]
    public async Task ProcessesListInOrderAndRerunsPreludeForGiftFallback()
    {
        var game = new Game(["热贝尔", "热贝尔", "云果"])
        {
            PromptLeadIns = new Dictionary<int, string[]> { [0] = ["云果"] }
        };
        var logs = new ConcurrentQueue<string>();
        FriendlyDailyNeighbor[] neighbors =
        [
            new("热贝尔", Chat: true, Gift: true),
            new("蛮蛮", Special: true),
            new("云果", Chat: true)
        ];
        var report = new FriendlyDailyRunReport(neighbors);
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast,
            neighborCompleted: name => logs.Enqueue($"{name}：整位完成"), runReport: report);

        var summary = await worker.RunAsync(neighbors, CancellationToken.None, navigate: true);

        Assert.Multiple(() =>
        {
            Assert.That(summary, Is.EqualTo("已处理 2 位友邻，跳过 1 位"));
            Assert.That(logs.Where(message => message.Contains("尚未实现的")),
                Is.EqualTo(new[] { "蛮蛮：已跳过尚未实现的「切磋」" }));
            Assert.That(game.Inputs.Where(x => x.Action == FriendlyDailyAction.Interact).Select(x => x.Name),
                Is.EqualTo(new[] { "热贝尔", "热贝尔", "云果" }));
            Assert.That(game.Inputs.Where(x => x.At == Scene.Prelude && x.Action == FriendlyDailyAction.Click)
                .Select(x => x.Point), Is.EqualTo(Enumerable.Repeat(new FriendlyDailyPoint(1450, 180), 3)));
            Assert.That(game.Inputs.Count(x => x.At == Scene.Heart && x.Point == new FriendlyDailyPoint(1400, 500)), Is.EqualTo(3));
            Assert.That(logs.Where(message => message.Contains("心瓶")), Is.EqualTo(new[]
            {
                "热贝尔：闲聊前置匹配到心瓶，已点击右侧（1400, 500）",
                "热贝尔：送礼前置匹配到心瓶，已点击右侧（1400, 500）",
                "云果：闲聊前置匹配到心瓶，已点击右侧（1400, 500）"
            }));
            Assert.That(game.Inputs.Where(x => x.At == Scene.Menu).Select(x => (x.Action, x.Point)),
                Is.EqualTo(Enumerable.Repeat((FriendlyDailyAction.Click, new FriendlyDailyPoint(1420, 200)), 3)));
            Assert.That(game.Inputs.Any(x => x.At is Scene.Gift or Scene.Submit), Is.False);
            Assert.That(logs, Does.Contain("热贝尔：已送过礼，改为闲聊"));
            Assert.That(logs, Does.Not.Contain("热贝尔：送礼完成"));
            Assert.That(logs.Where(message => message.EndsWith("整位完成", StringComparison.Ordinal)),
                Is.EqualTo(new[] { "热贝尔：整位完成", "云果：整位完成" }));
            Assert.That(report.GetRows(), Is.EqualTo(new FriendlyDailyResultRow[]
            {
                new("热贝尔", "开启 · 本次完成", "开启 · 未见送礼选项", "好运猜石\n关闭 · 未执行"),
                new("蛮蛮", "关闭 · 未执行", "关闭 · 未执行", "切磋\n开启 · 未实现"),
                new("云果", "开启 · 本次完成", "关闭 · 未执行", "关闭 · 无专属")
            }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RunReportRetainsCompletedChatWhenGiftFailsOrRunIsCancelled(bool cancel)
    {
        var game = new Game(["热贝尔", "热贝尔"]) { GiftMenu = true };
        var report = new FriendlyDailyRunReport(
            [new("热贝尔", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)]);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, message =>
        {
            if (cancel && message == "热贝尔：闲聊完成")
                ct.Cancel();
        }, Fast with { GiftSearch = TimeSpan.FromMilliseconds(150) }, runReport: report);

        Task Run() => worker.RunAsync(report.Neighbors, ct.Token);
        if (cancel)
            Assert.CatchAsync<OperationCanceledException>(Run);
        else
            Assert.ThrowsAsync<TimeoutException>(Run);

        Assert.That(report.GetRows().Single(), Is.EqualTo(new FriendlyDailyResultRow(
            "热贝尔", "开启 · 本次完成", "开启 · 未完成", "好运猜石\n关闭 · 未执行")));
    }

    [Test]
    public async Task RunReportShowsFallbackChatWithoutCountingTheGiftAsCompleted()
    {
        var game = new Game(["热贝尔"]);
        var report = new FriendlyDailyRunReport([new("热贝尔", Gift: true)]);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, runReport: report);

        await worker.RunAsync(report.Neighbors, ct.Token);

        Assert.That(report.GetRows().Single(), Is.EqualTo(new FriendlyDailyResultRow(
            "热贝尔", "关闭 · 兜底完成", "开启 · 未见送礼选项", "好运猜石\n关闭 · 未执行")));
    }

    [Test]
    public async Task ManualModeUsesEncounterOrderAndFinishesBothStepsBeforeTakingAnotherNeighbor()
    {
        var game = new Game(["云果", "云果", "热贝尔"])
        {
            PromptLeadIns = new Dictionary<int, string[]>
            {
                [0] = ["", "绵朵莉", "伊佐奇"],
                [1] = ["热贝尔"],
                [2] = ["云果", "云果"]
            }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var logs = new ConcurrentQueue<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast,
            neighborCompleted: name => logs.Enqueue($"{name}：整位完成"));

        var summary = await worker.RunAsync([
            new("热贝尔", Chat: true),
            new("伊佐奇", Special: true),
            new("云果", Chat: true, Gift: true)
        ], ct.Token);

        Assert.That(summary, Is.EqualTo("已处理 2 位友邻，跳过 1 位"));
        Assert.That(game.Inputs.Where(input => input.Action == FriendlyDailyAction.Interact).Select(input => input.Name),
            Is.EqualTo(new[] { "云果", "云果", "热贝尔" }));
        Assert.That(logs.Where(message => message.Contains("闲聊完成") ||
                message.Contains("已送过礼") || message.Contains("整位完成")),
            Is.EqualTo(new[] { "云果：闲聊完成", "云果：已送过礼，改为闲聊", "云果：整位完成",
                "热贝尔：闲聊完成", "热贝尔：整位完成" }));
    }

    [Test]
    public async Task StartupReviewSkipsCompletedPeopleAndIndividualStepsButKeepsUnknownPeople()
    {
        var game = new Game(["云果", "鹤玉", "蛮蛮"]) { GiftMenu = true, GiftPresent = true, GiftInitiallyVisible = true };
        var completed = new List<string>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var report = new FriendlyDailyRunReport([
            new("热贝尔", Chat: true, Gift: true),
            new("多杰郎", Chat: true),
            new("云果", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables),
            new("鹤玉", Chat: true, Gift: true),
            new("蛮蛮", Chat: true)
        ]);
        var checks = new Dictionary<string, FriendlyDailyChecks>
        {
            ["热贝尔"] = new(true, true),
            ["多杰郎"] = new(true, false),
            ["云果"] = new(true, false),
            ["鹤玉"] = new(false, true)
        };
        foreach (var (name, check) in checks)
            report.RecordReview(name, check);
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);
        var summary = await worker.RunAsync(report.Neighbors, ct.Token, review: checks);

        Assert.That(summary, Does.Contain("核查已完成 2 位"));
        Assert.That(completed, Is.EqualTo(new[] { "热贝尔", "多杰郎", "云果", "鹤玉", "蛮蛮" }));
        Assert.That(game.Inputs.Where(x => x.Action == FriendlyDailyAction.Interact).Select(x => x.Name),
            Is.EqualTo(new[] { "云果", "鹤玉", "蛮蛮" }));
        Assert.That(game.Inputs.Where(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click)
            .Select(x => (x.Name, x.Point.Y)), Is.EqualTo(new[] { ("云果", 240d), ("鹤玉", 200d), ("蛮蛮", 200d) }));
        Assert.That(report.GetRows().Select(row => (row.Chat, row.Gift)), Is.EqualTo(new[]
        {
            ("开启 · 核查已完成", "开启 · 核查已完成"),
            ("开启 · 核查已完成", "关闭 · 未执行"),
            ("开启 · 核查已完成", "开启 · 本次完成"),
            ("开启 · 本次完成", "开启 · 核查已完成"),
            ("开启 · 本次完成", "关闭 · 未执行")
        }));
    }

    [Test]
    public async Task FullyReviewedQueueDoesNotSendInteractionInput()
    {
        var game = new Game([]);
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add,
            waypoint: new(() => throw new AssertionException("No pending route should be tracked."),
                (_, _, _, _) => false),
            selectWaypoint: (_, _) => throw new AssertionException("No pending route should be selected."));
        await worker.RunAsync([new("热贝尔", Chat: true, Gift: true)], CancellationToken.None,
            navigate: true, review: new Dictionary<string, FriendlyDailyChecks> { ["热贝尔"] = new(true, true) });
        Assert.That(completed, Is.EqualTo(new[] { "热贝尔" }));
        Assert.That(game.Inputs, Is.Empty);
    }

    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(false, false, false)]
    public async Task ConfiguredChatsRepeatBeforeGift(bool giftReviewed, bool giftAvailable, bool chatReviewed)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔", "热贝尔", "热贝尔"])
        {
            GiftMenu = giftAvailable, GiftPresent = true, GiftInitiallyVisible = true
        };
        var report = new FriendlyDailyRunReport([
            new("热贝尔", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables, ChatCount: 2),
            new("云果", ChatCount: 3)
        ]);
        var checks = new Dictionary<string, FriendlyDailyChecks> { ["热贝尔"] = new(chatReviewed, giftReviewed) };
        report.RecordReview("热贝尔", checks["热贝尔"]);
        Assert.That(report.GetRows()[0].Chat, Is.EqualTo("开启 · 未完成（已点击 0/2）"));
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);

        await worker.RunAsync(report.Neighbors, ct.Token, review: checks);

        var input = game.Inputs.ToArray();
        Assert.That(input.Where(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click),
            Has.Exactly(giftReviewed ? 2 : 3).Items);
        Assert.That(input.Where(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click)
            .Select(x => x.Point.Y), Is.EqualTo(giftAvailable ? new[] { 200d, 200d, 240d } : new[] { 200d, 200d }));
        Assert.That(input.Count(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Escape),
            Is.EqualTo(!giftReviewed && !giftAvailable ? 1 : 0));
        Assert.That(completed, Is.EqualTo(new[] { "热贝尔" }));
        Assert.That(report.GetRows()[0].Chat, Is.EqualTo("开启 · 本次完成（已点击 2/2）"));
        Assert.That(report.GetRows()[1].Chat, Is.EqualTo("关闭 · 未执行"));
    }

    [Test]
    public void CancellingBetweenChatsDoesNotCompleteTheStepOrStartGift()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔", "热贝尔"]);
        var report = new FriendlyDailyRunReport([new("热贝尔", Chat: true, Gift: true, ChatCount: 2)]);
        var checks = new Dictionary<string, FriendlyDailyChecks> { ["热贝尔"] = new(true, false) };
        report.RecordReview("热贝尔", checks["热贝尔"]);
        using var worker = new FriendlyDailyWorker(game, _ => { }, message =>
        {
            if (message == "热贝尔：闲聊（1/2）完成")
                ct.Cancel();
        }, Fast, _ => Assert.Fail("The neighbor is not complete."), runReport: report);

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync(report.Neighbors, ct.Token, review: checks));

        Assert.That(game.Inputs.Count(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click),
            Is.EqualTo(1));
        Assert.That(report.GetRows()[0], Is.EqualTo(new FriendlyDailyResultRow(
            "热贝尔", "开启 · 未完成（已点击 1/2）", "开启 · 未完成", "好运猜石\n关闭 · 未执行")));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ChatCountTracksAcceptedMenuClicksEvenWhenDialogueDoesNotFinish(bool acceptClick)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempts = 0;
        var game = new Game(["热贝尔"])
        {
            DialogueNeverOpens = true,
            SendChatMenuClick = () =>
            {
                attempts++;
                return acceptClick;
            }
        };
        var report = new FriendlyDailyRunReport([new("热贝尔", Chat: true, ChatCount: 2)]);
        var logs = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Add,
            Fast with { OpenDialogue = TimeSpan.FromMilliseconds(350) }, runReport: report);

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(report.Neighbors, ct.Token));

        var count = acceptClick ? 1 : 0;
        Assert.That(attempts, Is.Positive, "The menu was recognized and a click was attempted.");
        Assert.That(error!.Message, Does.Contain(acceptClick ? "对话未打开" : "未找到互动菜单"));
        Assert.That(report.GetRows().Single().Chat, Is.EqualTo($"开启 · 未完成（已点击 {count}/2）"));
        Assert.That(logs.Count(message => message.Contains("已点击「聊」", StringComparison.Ordinal)), Is.EqualTo(count));
    }

    [Test]
    public void SuccessfulChatClickIsCountedWhenCancellationCoincidesWithInput()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔"])
        {
            SendChatMenuClick = () =>
            {
                ct.Cancel();
                return true;
            }
        };
        var report = new FriendlyDailyRunReport([new("热贝尔", Chat: true, ChatCount: 2)]);
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, runReport: report);

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync(report.Neighbors, ct.Token));

        Assert.That(game.Inputs.Count(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click), Is.EqualTo(1));
        Assert.That(report.GetRows().Single().Chat, Is.EqualTo("开启 · 未完成（已点击 1/2）"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task NavigationRunsWhileWaitingButYieldsToBothInteractions(bool navigate)
    {
        var names = new[] { "热贝尔", "云果" };
        var offset = FriendlyDailyWaypointTests.MakeFrame(960, 540, (1250, 124, 42, true));
        var center = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        const int initialDown = 48;
        var cameraMoves = 0;
        var dropped = 0;
        var shiftHeld = 0;
        var shiftStarts = 0;
        var shiftStops = 0;
        var walking = 0;
        var walkingStarts = 0;
        var walkingStops = 0;
        var overlapped = false;
        var routing = new List<string>();
        var navigationScans = new ConcurrentQueue<Scene>();
        var game = new Game(names)
        {
            IsPromptVisible = index => !navigate || Volatile.Read(ref shiftStops) > index,
            IsNavigationSpaceVisible = frame =>
            {
                navigationScans.Enqueue((Scene)frame.Width);
                return false;
            },
            OnInput = () =>
            {
                if (Volatile.Read(ref walking) != 0 || Volatile.Read(ref shiftHeld) != 0)
                    overlapped = true;
            }
        };
        var logs = new ConcurrentQueue<string>();
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast,
            neighborCompleted: name => routing.Add($"done:{name}"),
            waypoint: new(
                () => (Volatile.Read(ref cameraMoves) < 3 ? offset : center) with
                    { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, x, y, _) =>
                {
                    var inputs = game.Inputs.ToArray();
                    if (inputs.Count(input => input.Action == FriendlyDailyAction.Interact) >
                        inputs.Count(input => input.At == Scene.Dialogue && input.Action == FriendlyDailyAction.Click))
                        overlapped = true;
                    if (y != 0)
                        Interlocked.Add(ref dropped, y);
                    if (x != 0)
                    {
                        if (Volatile.Read(ref dropped) != initialDown)
                            overlapped = true;
                        Interlocked.Increment(ref cameraMoves);
                    }
                    return true;
                },
                (key, frame) =>
                {
                    if (key == FriendlyDailyWaypointKey.Shift)
                    {
                        Volatile.Write(ref shiftHeld, frame is null ? 0 : 1);
                        if (frame is null)
                            Interlocked.Increment(ref shiftStops);
                        else
                        {
                            Assert.That(Volatile.Read(ref dropped), Is.EqualTo(initialDown));
                            Assert.That(Volatile.Read(ref walking), Is.EqualTo(1));
                            Interlocked.Increment(ref shiftStarts);
                        }
                        return true;
                    }
                    Volatile.Write(ref walking, frame is null ? 0 : 1);
                    if (frame is null)
                        Interlocked.Increment(ref walkingStops);
                    else
                        Interlocked.Increment(ref walkingStarts);
                    return true;
                }),
            selectWaypoint: async (name, token) =>
            {
                routing.Add($"select:{name}");
                Assert.That(Volatile.Read(ref walking), Is.Zero);
                Assert.That(Volatile.Read(ref shiftHeld), Is.Zero);
                Volatile.Write(ref cameraMoves, 0);
                Volatile.Write(ref dropped, 0);
                var scans = navigationScans.Count;
                await Task.Delay(100, token);
                Assert.That(Volatile.Read(ref cameraMoves), Is.Zero);
                Assert.That(Volatile.Read(ref dropped), Is.Zero);
                Assert.That(navigationScans.Count, Is.EqualTo(scans));
                return new(Stopwatch.GetTimestamp());
            });

        await worker.RunAsync([new("热贝尔", Chat: true), new("云果", Chat: true)], ct.Token, navigate,
            navigation: new(900, initialDown));

        Assert.That(cameraMoves, navigate ? Is.GreaterThanOrEqualTo(3) : Is.Zero);
        Assert.That(walkingStarts, Is.EqualTo(navigate ? 2 : 0));
        Assert.That(walkingStops, Is.EqualTo(walkingStarts));
        Assert.That(shiftStarts, Is.EqualTo(walkingStarts));
        Assert.That(shiftStops, Is.EqualTo(shiftStarts));
        Assert.That(walking, Is.Zero);
        Assert.That(routing, Is.EqualTo(navigate
            ? new[] { "select:热贝尔", "done:热贝尔", "select:云果", "done:云果" }
            : new[] { "done:热贝尔", "done:云果" }));
        Assert.That(overlapped, Is.False);
        Assert.That(navigationScans, navigate ? Is.Not.Empty : Is.Empty);
        Assert.That(navigationScans.All(scene => scene == Scene.Prompt), Is.True);
        Assert.That(logs.Count(x => x == "寻路：开始持续追踪"), Is.EqualTo(navigate ? 1 : 0));
        Assert.That(logs.Count(x => x == $"寻路：初始下移已发送（{initialDown}）"), Is.EqualTo(navigate ? 2 : 0));
        Assert.That(game.Inputs.Where(x => x.Action == FriendlyDailyAction.Interact).Select(x => x.Name),
            Is.EqualTo(names));
    }

    [TestCase(true, 1, "进入热贝尔的家")]
    [TestCase(true, 3, "进入热贝尔的家")]
    [TestCase(true, 1, "进")]
    [TestCase(true, 1, "出门")]
    [TestCase(false, 1, "进入")]
    [TestCase(false, 1, "进")]
    [TestCase(false, 1, "出门")]
    public async Task HouseMarkerControlsEntryAndResetsOnlyAfterAllTasks(
        bool house, int entryPressesRequired, string doorPrompt)
    {
        const string first = "热贝尔";
        const string second = "云果";
        const int initialDown = 36;
        var entryRetry = TimeSpan.FromMilliseconds(100);
        var center = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        var walking = 0;
        var walkingStarts = 0;
        var dropped = 0;
        var routing = new List<string>();
        var logs = new ConcurrentQueue<string>();
        var game = new Game([first, first, second])
        {
            HasHouseEntrance = house,
            HouseDoorPrompt = doorPrompt,
            HouseEntryPressesRequired = entryPressesRequired,
            IsIndoorNeighborVisible = () => Volatile.Read(ref walkingStarts) >= 2,
            IsPromptVisible = index => index switch
            {
                0 => Volatile.Read(ref walkingStarts) >= 1,
                2 => Volatile.Read(ref walkingStarts) >= (house ? 3 : 2),
                _ => true
            },
            PromptLeadIns = new Dictionary<int, string[]> { [0] = [doorPrompt], [2] = [doorPrompt] },
            GiftMenu = true, GiftPresent = true, GiftInitiallyVisible = true,
            OnInput = () => Assert.That(Volatile.Read(ref walking), Is.Zero)
        };
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast with { HouseEntryRetry = entryRetry },
            neighborCompleted: name => routing.Add($"done:{name}"),
            waypoint: new(() => center with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, _, dy, _) => { Interlocked.Add(ref dropped, dy); return true; },
                (key, frame) =>
                {
                    if (key == FriendlyDailyWaypointKey.Forward)
                    {
                        Volatile.Write(ref walking, frame is null ? 0 : 1);
                        if (frame is not null)
                            Interlocked.Increment(ref walkingStarts);
                    }
                    return true;
                }),
            selectWaypoint: (name, _) =>
            {
                routing.Add($"select:{name}");
                return Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp(), house && name == first));
            },
            resetAfterHouseVisit: (name, _) =>
            {
                routing.Add($"reset:{name}");
                Assert.That(Volatile.Read(ref walking), Is.Zero);
                Assert.That(game.Inputs.Count(input => input.Name == first &&
                    input.At == Scene.Dialogue && input.Action == FriendlyDailyAction.Click), Is.EqualTo(2));
                Assert.That(game.Inputs.Any(input => input.Name == second), Is.False);
                return Task.CompletedTask;
            });

        await worker.RunAsync([new(first, Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables),
            new(second, Chat: true)], ct.Token, navigate: true, navigation: new(900, initialDown));

        Assert.That(routing, Is.EqualTo(house
            ? new[] { $"select:{first}", $"done:{first}", $"reset:{first}", $"select:{second}", $"done:{second}" }
            : new[] { $"select:{first}", $"done:{first}", $"select:{second}", $"done:{second}" }));
        Assert.That(game.Inputs.Where(input => input.Action == FriendlyDailyAction.Interact).Select(input => input.Name),
            Is.EqualTo(Enumerable.Repeat(first, 2 + (house ? entryPressesRequired : 0)).Append(second)));
        var entryPresses = game.Inputs.Where(input => input.Action == FriendlyDailyAction.Interact)
            .Take(house ? entryPressesRequired : 0).ToArray();
        for (var i = 1; i < entryPresses.Length; i++)
            Assert.That(Stopwatch.GetElapsedTime(entryPresses[i - 1].Time, entryPresses[i].Time),
                Is.GreaterThanOrEqualTo(entryRetry));
        Assert.That(game.HouseEntryCount, Is.EqualTo(house ? 1 : 0));
        Assert.That(logs.Where(log => log.EndsWith("已发送门口交互按键", StringComparison.Ordinal)),
            Is.EqualTo(Enumerable.Repeat($"{first}：识别到「{doorPrompt}」，已发送门口交互按键",
                house ? entryPressesRequired : 0)));
        Assert.That(walkingStarts, Is.EqualTo(house ? 3 : 2));
        Assert.That(dropped, Is.EqualTo(2 * initialDown));
    }

    [Test]
    public void CancellingAtTheHouseEntranceDoesNotStartInteractionOrResetLocation()
    {
        const string name = "热贝尔";
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game([name]) { HasHouseEntrance = true, OnInput = ct.Cancel };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast,
            neighborCompleted: _ => Assert.Fail("The neighbor should still be pending."),
            waypoint: new(() => null, (_, _, _, _) => false),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp(), true)),
            resetAfterHouseVisit: (_, _) => throw new AssertionException("Cancelled visits must not reset location."));

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync([new(name, Chat: true)], ct.Token, navigate: true));

        Assert.That(game.HouseEntryCount, Is.EqualTo(1));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Interact }));
    }

    [Test]
    public async Task WalkingToAGiftOnlyNeighborDoesNotConsumeTheGiftPreludeTimeout()
    {
        var center = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        long walkStarted = 0;
        var navigationScans = new ConcurrentQueue<Scene>();
        var game = new Game(["热贝尔"])
        {
            GiftMenu = true, GiftPresent = true, GiftInitiallyVisible = true,
            IsNavigationSpaceVisible = frame =>
            {
                navigationScans.Enqueue((Scene)frame.Width);
                return false;
            },
            IsPromptVisible = _ =>
            {
                var started = Volatile.Read(ref walkStarted);
                return started != 0 && Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(650);
            }
        };
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { GiftPreludeTimeout = TimeSpan.FromMilliseconds(450) },
            waypoint: new(() => center with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, _, _, _) => true, (key, frame) =>
                {
                    if (key == FriendlyDailyWaypointKey.Forward && frame is not null)
                        Volatile.Write(ref walkStarted, Stopwatch.GetTimestamp());
                    return true;
                }),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp())));

        var result = await worker.RunAsync([new("热贝尔", Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)],
            ct.Token, navigate: true, navigation: new(900, 0));

        Assert.That(result, Is.EqualTo("已处理 1 位友邻"));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(navigationScans, Is.Not.Empty);
        Assert.That(navigationScans.All(scene => scene == Scene.Prompt), Is.True);
    }

    [TestCase(nameof(FriendlyDailyPreludeRoute.ResumeWaypoint), 1, 2)]
    [TestCase(nameof(FriendlyDailyPreludeRoute.ResetWaypoint), 2, 2)]
    [TestCase(nameof(FriendlyDailyPreludeRoute.Interact), 1, 1)]
    public async Task FinishedPreludeRoutesUsingTheCurrentScreen(string outcome, int selections, int interactions)
    {
        const string name = "热贝尔";
        const int initialDown = 42;
        var route = Enum.Parse<FriendlyDailyPreludeRoute>(outcome);
        var center = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        var walkingStarts = 0;
        var dropped = 0;
        var routedNames = new List<string>();
        var routeChecks = new ConcurrentQueue<Scene>();
        var game = new Game([name])
        {
            PauseAfterPrelude = true,
            ShowHeartAfterPrelude = route == FriendlyDailyPreludeRoute.Interact,
            HideHeartText = true,
            IsPromptVisible = _ => Volatile.Read(ref walkingStarts) >= 1,
            IsSecondPreludePromptVisible = () => Volatile.Read(ref walkingStarts) >= 2
        };
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast,
            waypoint: new(() => center with
                {
                    Sequence = ++sequence,
                    CapturedContentTimestamp = Stopwatch.GetTimestamp()
                },
                (_, _, y, _) => { Interlocked.Add(ref dropped, y); return true; },
                (key, frame) =>
                {
                    if (key == FriendlyDailyWaypointKey.Forward && frame is not null)
                        Interlocked.Increment(ref walkingStarts);
                    return true;
                }),
            selectWaypoint: (target, _) =>
            {
                routedNames.Add(target);
                return Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp()));
            },
            readPreludeRoute: (frame, _) =>
            {
                var scene = (Scene)frame.Width;
                routeChecks.Enqueue(scene);
                return scene == Scene.AfterPrelude ? route : FriendlyDailyPreludeRoute.Interact;
            });

        await worker.RunAsync([new(name, Chat: true)], ct.Token, navigate: true,
            navigation: new(900, initialDown));

        Assert.That(routedNames, Is.EqualTo(Enumerable.Repeat(name, selections)));
        Assert.That(walkingStarts, Is.EqualTo(interactions));
        Assert.That(dropped, Is.EqualTo(initialDown * selections));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Interact), Is.EqualTo(interactions));
        var afterLastF = game.Inputs.ToArray().Reverse()
            .TakeWhile(input => input.Action != FriendlyDailyAction.Interact).Reverse();
        Assert.That(afterLastF.First().Action, Is.EqualTo(FriendlyDailyAction.Click));
        Assert.That(routeChecks, Does.Contain(Scene.AfterPrelude));
        Assert.That(routeChecks.All(scene => scene is Scene.AfterPrelude or Scene.Heart), Is.True);
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Click &&
            input.At is Scene.Heart or Scene.AfterPrelude && input.Point == new FriendlyDailyPoint(1400, 500)),
            Is.EqualTo(1));
    }

    [Test]
    public async Task NavigationSpaceTapsOncePerAppearanceOnFreshFramesEvenWithoutAWaypoint()
    {
        var scans = new ConcurrentQueue<long>();
        var attempts = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ready = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;
        CapturedFrame published = new(1, (int)Scene.Prompt, 0, new byte[] { 1 })
        {
            CapturedContentTimestamp = ready + Stopwatch.Frequency
        };
        var game = new Game(["热贝尔"])
        {
            AdjustFrame = _ => Volatile.Read(ref published),
            IsPromptVisible = _ => false,
            IsNavigationSpaceVisible = frame =>
            {
                scans.Enqueue(frame.Sequence);
                return frame.Bgra.Span[0] != 0;
            },
            SendNavigationSpace = () => Interlocked.Increment(ref attempts) != 2
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast,
            waypoint: new(() => null, (_, _, _, _) => throw new AssertionException("No waypoint is visible."),
                (_, _) => throw new AssertionException("No waypoint key should be sent.")),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(ready)));

        var run = worker.RunAsync([new("热贝尔", Chat: true)], ct.Token, navigate: true);
        try
        {
            await Task.Delay(50, ct.Token);
            Assert.That(scans, Is.Empty, "A stale frame cannot start a press.");

            var first = await InspectFrameAsync(visible: true);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => game.Inputs.Count == 1, ct.Token);
            var repeated = first with { Sequence = first.Sequence + 1, Bgra = new byte[] { 0 } };
            Volatile.Write(ref published, repeated);
            await Task.Delay(35, ct.Token);
            Assert.That(scans, Is.EqualTo(new[] { first.Sequence }), "A repeated capture time is not a new frame.");

            await InspectFrameAsync(visible: false);
            await InspectFrameAsync(visible: true);
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(1), "One missed frame does not rearm the press.");

            await InspectFrameAsync(visible: false);
            await InspectFrameAsync(visible: false);
            await InspectFrameAsync(visible: true);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => Volatile.Read(ref attempts) == 2, ct.Token);
            Assert.That(game.Inputs.Count, Is.EqualTo(1), "The first retry was blocked.");
            await InspectFrameAsync(visible: true);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => game.Inputs.Count == 2, ct.Token);
            await InspectFrameAsync(visible: true);
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(3), "A persistent prompt does not keep tapping.");
        }
        finally
        {
            await ct.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        Assert.That(run.IsCanceled, Is.True);
        Assert.That(game.Inputs, Has.Count.EqualTo(2));
        Assert.That(game.Inputs.Select(input => input.Action), Is.All.EqualTo(FriendlyDailyAction.Space));

        async Task<CapturedFrame> InspectFrameAsync(bool visible)
        {
            var frame = published with
            {
                Sequence = published.Sequence + 1,
                CapturedContentTimestamp = Stopwatch.GetTimestamp(),
                Bgra = new byte[] { visible ? (byte)1 : (byte)0 }
            };
            Volatile.Write(ref published, frame);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => scans.Contains(frame.Sequence), ct.Token);
            return frame;
        }
    }

    [Test]
    public async Task JumpDoesNotTapShiftAgainOrReleaseForward()
    {
        var marker = FriendlyDailyWaypointTests.MakeFrame(960, 540, (1080, 124, 42, true));
        var keys = new ConcurrentQueue<string>();
        var finishedJump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var showJump = 0;
        var steeringMoves = 0;
        var movesAtJump = 0;
        long sequence = 0;
        var game = new Game(["热贝尔"])
        {
            IsPromptVisible = _ => false,
            IsNavigationSpaceVisible = _ => Volatile.Read(ref showJump) != 0,
            SendNavigationSpace = () =>
            {
                keys.Enqueue("Space");
                movesAtJump = Volatile.Read(ref steeringMoves);
                return true;
            }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, text =>
            {
                if (text == "寻路：识别到空格提示，已按空格")
                    finishedJump.TrySetResult();
            }, Fast,
            waypoint: new(
                () => marker with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, _, _, _) =>
                {
                    Interlocked.Increment(ref steeringMoves);
                    return true;
                },
                (key, frame) =>
                {
                    keys.Enqueue($"{key} {(frame is null ? "up" : "down")}");
                    if (key == FriendlyDailyWaypointKey.Shift && frame is null)
                        Volatile.Write(ref showJump, 1);
                    return true;
                }),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp())));

        var run = worker.RunAsync([new("热贝尔", Chat: true)], ct.Token, navigate: true, navigation: new(900, 0));
        try
        {
            await finishedJump.Task.WaitAsync(ct.Token);
            await Task.Delay(1650, ct.Token);
        }
        finally
        {
            await ct.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        Assert.That(keys, Is.EqualTo(new[]
        {
            "Forward down", "Shift down", "Shift up", "Space", "Forward up"
        }));
        Assert.That(steeringMoves, Is.GreaterThan(movesAtJump));
    }

    [Test]
    public async Task EnteringInteractionAfterJumpPausesNavigationPromptScanning()
    {
        var allowPrompt = 0;
        var jump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigationScans = new ConcurrentQueue<Scene>();
        var game = new Game(["热贝尔"])
        {
            IsPromptVisible = _ => Volatile.Read(ref allowPrompt) != 0,
            IsNavigationSpaceVisible = frame =>
            {
                navigationScans.Enqueue((Scene)frame.Width);
                return true;
            },
            PauseAfterPrelude = true,
            SendNavigationSpace = () => { jump.TrySetResult(); return true; }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, phase =>
        {
            if (phase.Contains("推进前置对话", StringComparison.Ordinal))
                interacted.TrySetResult();
        }, _ => { }, Fast,
            waypoint: new(() => null, (_, _, _, _) => true, (_, _) => true),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp())));

        var run = worker.RunAsync([new("热贝尔", Chat: true)], ct.Token, navigate: true);
        try
        {
            await jump.Task.WaitAsync(ct.Token);
            Volatile.Write(ref allowPrompt, 1);
            await interacted.Task.WaitAsync(ct.Token);
            Assert.That(game.Inputs.Any(input => input.Action == FriendlyDailyAction.Interact), Is.True);
        }
        finally
        {
            await ct.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        Assert.That(navigationScans, Is.Not.Empty.And.All.EqualTo(Scene.Prompt));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StuckRecoveryChoosesEachSidestepWhileWalkingAndOnlyASuccessfulJumpRestartsTheDelay(bool leftFirst)
    {
        var marker = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        var keys = new ConcurrentQueue<string>();
        var clock = new NavigationClock();
        var directions = new Queue<bool>([leftFirst, !leftFirst, !leftFirst]);
        var first = leftFirst ? "Left" : "Right";
        var second = leftFirst ? "Right" : "Left";
        var showJump = 0;
        var allowJump = 0;
        var rejectedJump = 0;
        var finishedJump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = 0;
        var game = new Game(["热贝尔"])
        {
            IsPromptVisible = _ => false,
            IsNavigationSpaceVisible = _ => Volatile.Read(ref showJump) != 0,
            SendNavigationSpace = () =>
            {
                if (Volatile.Read(ref allowJump) == 0)
                {
                    Interlocked.Increment(ref rejectedJump);
                    return false;
                }
                keys.Enqueue("Space");
                return true;
            }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var worker = new FriendlyDailyWorker(game, _ => { }, text =>
            {
                if (text == "寻路：识别到空格提示，已按空格")
                    finishedJump.TrySetResult();
            }, Fast,
            waypoint: new(
                () => marker with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, _, _, _) => true,
                (key, frame) =>
                {
                    keys.Enqueue($"{key} {(frame is null ? "up" : "down")}");
                    return true;
                }, clock, chooseLeftSidestep: directions.Dequeue),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp())));

        var run = worker.RunAsync([new("热贝尔", Chat: true)], ct.Token, navigate: true, navigation: new(900, 0));
        try
        {
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => clock.Reads >= 2, ct.Token);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => keys.Contains("Shift up"), ct.Token);
            await AdvanceToAsync(9999, downs: 0, ups: 0);
            await AdvanceToAsync(10000, downs: 1, ups: 0);
            await AdvanceToAsync(12999, downs: 1, ups: 0);
            await AdvanceToAsync(13000, downs: 1, ups: 1);
            await AdvanceToAsync(14999, downs: 1, ups: 1);
            await AdvanceToAsync(15000, downs: 2, ups: 1);

            Volatile.Write(ref showJump, 1);
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => Volatile.Read(ref rejectedJump) > 0, ct.Token);
            Assert.That(keys, Does.Not.Contain($"{second} up"));
            Volatile.Write(ref allowJump, 1);
            await finishedJump.Task.WaitAsync(ct.Token);
            Assert.That(keys, Does.Contain($"{second} up"));
            Assert.That(keys, Does.Not.Contain("Forward up"));

            await AdvanceToAsync(24999, downs: 2, ups: 2);
            await AdvanceToAsync(25000, downs: 3, ups: 2);
        }
        finally
        {
            await ct.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        Assert.That(keys, Is.EqualTo(new[]
        {
            "Forward down", "Shift down", "Shift up",
            $"{first} down", $"{first} up", $"{second} down", "Space", $"{second} up",
            $"{second} down", $"{second} up", "Forward up"
        }));

        async Task AdvanceToAsync(long timestamp, int downs, int ups)
        {
            clock.SetTimestamp(timestamp);
            var reads = clock.Reads;
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => clock.Reads >= reads + 3, ct.Token);
            Assert.That(keys.Count(key => key is "Left down" or "Right down"), Is.EqualTo(downs),
                $"Sidestep down at {timestamp}ms");
            Assert.That(keys.Count(key => key is "Left up" or "Right up"), Is.EqualTo(ups),
                $"Sidestep up at {timestamp}ms");
        }
    }

    [TestCase("jump")]
    [TestCase("pause")]
    [TestCase("cancel")]
    public async Task StuckRecoveryRandomlyPausesForwardOnlyAfterFiveSuccessfulSidesteps(string interruption)
    {
        var marker = FriendlyDailyWaypointTests.MakeFrame(960, 540, (960, 124, 42, true));
        var clock = new NavigationClock();
        var keys = new ConcurrentQueue<string>();
        var checkedKeys = 0;
        var startedSidesteps = 0;
        var pauseDraws = 0;
        var blockFifth = 1;
        var blockSidestepRelease = 0;
        var blockForwardRestore = 0;
        var readyAt = Stopwatch.GetTimestamp();
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var alignment = new FriendlyDailyWaypointAlignment(
            () => marker with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
            (_, _, _, _) => true,
            (key, frame) =>
            {
                var down = frame is not null;
                if (key is FriendlyDailyWaypointKey.Left or FriendlyDailyWaypointKey.Right)
                {
                    if (down && startedSidesteps == 4 && Volatile.Read(ref blockFifth) != 0 ||
                        !down && Volatile.Read(ref blockSidestepRelease) != 0)
                        return false;
                    if (down)
                        startedSidesteps++;
                }
                if (key == FriendlyDailyWaypointKey.Forward && down && Volatile.Read(ref blockForwardRestore) != 0)
                    return false;
                keys.Enqueue($"{key} {(down ? "down" : "up")}");
                return true;
            }, clock, chooseLeftSidestep: () => startedSidesteps % 2 == 0,
            chooseForwardPause: () => Interlocked.Increment(ref pauseDraws) != 2);
        var tracking = alignment.RunAsync(new(900, 0), ct.Token, () => Volatile.Read(ref readyAt));
        try
        {
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => keys.Count >= 3, ct.Token);
            AssertInputs("Forward down", "Shift down", "Shift up");
            for (var i = 0; i < 4; i++)
            {
                var direction = i % 2 == 0 ? "Left" : "Right";
                var start = 10000 + i * 5000;
                await AtTimeAsync(start, $"{direction} down");
                await AtTimeAsync(start + 3000, $"{direction} up");
            }

            await AtTimeAsync(30000);
            Volatile.Write(ref blockFifth, 0);
            await AtTimeAsync(30000, "Left down");
            await AtTimeAsync(33000, "Left up");
            Assert.That(Volatile.Read(ref pauseDraws), Is.Zero);

            await AtTimeAsync(35000, "Right down", "Forward up");
            await AtTimeAsync(37999);
            Volatile.Write(ref blockSidestepRelease, 1);
            Volatile.Write(ref blockForwardRestore, 1);
            await AtTimeAsync(38000);
            Volatile.Write(ref blockSidestepRelease, 0);
            await AtTimeAsync(38000, "Right up");
            Volatile.Write(ref blockForwardRestore, 0);
            await AtTimeAsync(38000, "Forward down");
            await AtTimeAsync(39999);
            await AtTimeAsync(40000, "Left down");
            await AtTimeAsync(43000, "Left up");
            await AtTimeAsync(45000, "Right down", "Forward up");
            Assert.That(Volatile.Read(ref pauseDraws), Is.EqualTo(3));

            if (interruption == "jump")
            {
                alignment.OnNavigationJump();
                await AtTimeAsync(45000, "Right up", "Forward down");
            }
            else if (interruption == "pause")
            {
                Volatile.Write(ref readyAt, long.MaxValue);
                await FriendlyDailyWaypointTests.WaitUntilAsync(() => keys.Count > checkedKeys, ct.Token);
                AssertInputs("Right up");
                Volatile.Write(ref readyAt, Stopwatch.GetTimestamp());
                await FriendlyDailyWaypointTests.WaitUntilAsync(() => keys.Count >= checkedKeys + 3, ct.Token);
                AssertInputs("Forward down", "Shift down", "Shift up");
            }
            if (interruption != "cancel")
            {
                await AtTimeAsync(54999);
                await AtTimeAsync(55000, "Left down");
                Assert.That(Volatile.Read(ref pauseDraws), Is.EqualTo(3));
            }
        }
        finally
        {
            await ct.CancelAsync();
            try { await tracking; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        AssertInputs(interruption == "cancel" ? ["Right up"] : ["Left up", "Forward up"]);

        async Task AtTimeAsync(long time, params string[] expected)
        {
            clock.SetTimestamp(time);
            var reads = clock.Reads;
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => clock.Reads >= reads + 3, ct.Token);
            AssertInputs(expected);
        }

        void AssertInputs(params string[] expected)
        {
            var snapshot = keys.ToArray();
            Assert.That(snapshot.Skip(checkedKeys), Is.EqualTo(expected));
            checkedKeys = snapshot.Length;
        }
    }

    private sealed class NavigationClock : TimeProvider
    {
        private long timestamp;
        private int reads;
        public override long TimestampFrequency => 1000;
        public int Reads => Volatile.Read(ref reads);

        public void SetTimestamp(long value) => Volatile.Write(ref timestamp, value);

        public override long GetTimestamp()
        {
            var now = Volatile.Read(ref timestamp);
            Interlocked.Increment(ref reads);
            return now;
        }
    }

    [Test]
    public async Task CancellingTheDailyWorkerJoinsThePendingWaypointTask()
    {
        var game = new Game(["热贝尔"]) { IsPromptVisible = _ => false };
        var marker = FriendlyDailyWaypointTests.MakeFrame(960, 540, (1250, 124, 42, true));
        var moves = 0;
        long sequence = 0;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast,
            waypoint: new(() => marker with { Sequence = ++sequence, CapturedContentTimestamp = Stopwatch.GetTimestamp() },
                (_, _, _, _) =>
                {
                    Interlocked.Increment(ref moves);
                    return true;
                }),
            selectWaypoint: (_, _) => Task.FromResult(new FriendlyDailyWaypointSelection(Stopwatch.GetTimestamp())));
        var run = worker.RunAsync([new("热贝尔", Chat: true)], ct.Token, navigate: true, navigation: new(900, 0));
        try
        {
            await FriendlyDailyWaypointTests.WaitUntilAsync(() => Volatile.Read(ref moves) >= 3, ct.Token);
        }
        finally
        {
            await ct.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Fail("The daily worker should observe cancellation.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var stoppedAt = Volatile.Read(ref moves);
        await Task.Delay(120);
        Assert.That(Volatile.Read(ref moves), Is.EqualTo(stoppedAt));
    }

    [Test]
    public async Task GiftFallbackDoesNotChatWhenStartupReviewAlreadyConfirmedChat()
    {
        var game = new Game(["热贝尔"]);
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await worker.RunAsync([new("热贝尔", Chat: true, Gift: true)], ct.Token,
            review: new Dictionary<string, FriendlyDailyChecks> { ["热贝尔"] = new(true, false) });
        Assert.That(game.Inputs.Where(input => input.At == Scene.Menu).Select(input => input.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Escape }));
        Assert.That(game.Inputs.Any(input => input.At == Scene.Dialogue), Is.False);
    }

    [Test]
    public void ManualModeWaitsForAnEligibleNameWithoutPressingAnyKeys()
    {
        var game = new Game(["热贝尔"]) { WrongPrompt = true };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);
        using var ct = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Assert.CatchAsync<OperationCanceledException>(() =>
            worker.RunAsync([new("热贝尔", Gift: true)], ct.Token));

        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public async Task GiftPreludeTapsSpaceBeforeTheSameNeighborReappearsAfterChat()
    {
        var game = new Game(["热贝尔", "热贝尔"])
        {
            ReopenSpacesRequired = 2, GiftMenu = true, GiftPresent = true
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)],
            CancellationToken.None);

        var inputs = game.Inputs.Where(x => x.At is Scene.Prompt or Scene.Reopen).ToArray();
        Assert.That(inputs.Select(x => (x.At, x.Action)), Is.EqualTo(new[]
        {
            (Scene.Prompt, FriendlyDailyAction.Interact),
            (Scene.Reopen, FriendlyDailyAction.Space),
            (Scene.Reopen, FriendlyDailyAction.Space),
            (Scene.Prompt, FriendlyDailyAction.Interact)
        }));
        Assert.That(Stopwatch.GetElapsedTime(inputs[1].Time, inputs[2].Time),
            Is.GreaterThanOrEqualTo(Fast.AdvanceSpaceInterval));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RepeatsSpaceAfterFWhileWaitingForPreludeText(bool nameStillVisible)
    {
        var game = new Game(["热贝尔"])
        {
            PreludeSpacesRequired = 3,
            KeepPreludePromptVisible = nameStillVisible
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        var summary = await worker.RunAsync([new("热贝尔", Chat: true)], ct.Token);
        var inputs = game.Inputs.ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(summary, Is.EqualTo("已处理 1 位友邻"));
            Assert.That(inputs[0].Action, Is.EqualTo(FriendlyDailyAction.Interact));
            Assert.That(inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
            Assert.That(inputs.Where(x => x.At == Scene.PreludeTransition).Select(x => x.Action),
                Is.EqualTo(Enumerable.Repeat(FriendlyDailyAction.Space, 3)));
            Assert.That(inputs.Count(x => x.At == Scene.Heart && x.Point == new FriendlyDailyPoint(1400, 500)),
                Is.EqualTo(1));
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task PreludeClicksVisibleChoicesAndHeartWithOrWithoutTheSpaceMarker(bool showMarker)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔"])
        {
            ShowDialogueMarker = scene => showMarker && scene is Scene.Prelude or Scene.Heart or Scene.Menu
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Chat: true)], ct.Token);

        var inputs = game.Inputs.ToArray();
        Assert.That(inputs.Select(input => input.Action), Does.Not.Contain(FriendlyDailyAction.Space));
        Assert.That(inputs.Single(input => input.At == Scene.Prelude).Point, Is.EqualTo(new FriendlyDailyPoint(1450, 180)));
        Assert.That(inputs.Single(input => input.At == Scene.Heart).Point, Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        Assert.That(inputs.Single(input => input.At == Scene.Menu).Action, Is.EqualTo(FriendlyDailyAction.Click));
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    public async Task ASecondPromptAfterThePreludeReopensOnlyIfTheHeartIsMissing(bool echoName, bool heartVisible,
        bool rejectFirstRetry)
    {
        const string name = "绵朵莉";
        var logs = new List<string>();
        var game = new Game([name])
        {
            PauseAfterPrelude = true,
            IsSecondPreludePromptVisible = () => true,
            KeepPreludePromptVisible = true,
            EchoSecondPreludePromptInDialogue = echoName,
            ShowHeartAfterPrelude = heartVisible,
            HideHeartText = echoName,
            RejectFirstPreludeRetry = rejectFirstRetry
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Add, Fast);

        await worker.RunAsync([new(name, Chat: true)], ct.Token);

        Assert.That(game.Inputs.Where(input => input.Action == FriendlyDailyAction.Interact).Select(input => input.At),
            Is.EqualTo(heartVisible ? new[] { Scene.Prompt } : new[] { Scene.Prompt, Scene.AfterPrelude }));
        Assert.That(game.Inputs.Where(input => input.At == Scene.AfterPrelude && input.Action == FriendlyDailyAction.Click)
                .Select(input => input.Point),
            Is.EqualTo(heartVisible ? new[] { new FriendlyDailyPoint(1400, 500) } : []));
        Assert.That(logs.Count(text => text.Contains("已补按 F")), Is.EqualTo(heartVisible ? 0 : 1));
        Assert.That(logs.Count(text => text.Contains("未能补按 F")), Is.GreaterThanOrEqualTo(rejectFirstRetry ? 1 : 0));
    }

    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(2, true)]
    public async Task ReturningPromptReopensWithoutRecognizedPreludeText(int returns, bool heartOnFinalReturn)
    {
        const string name = "绵朵莉";
        var game = new Game([name])
        {
            UnrecognizedPreludeReturns = returns,
            ShowHeartOnLastPromptReturn = heartOnFinalReturn
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        var summary = await worker.RunAsync([new(name, Chat: true)], ct.Token);
        var inputs = game.Inputs.ToArray();

        Assert.That(summary, Is.EqualTo("已处理 1 位友邻"));
        var retries = returns - (heartOnFinalReturn ? 1 : 0);
        Assert.That(inputs.Where(input => input.Action == FriendlyDailyAction.Interact).Select(input => input.At),
            Is.EqualTo(new[] { Scene.Prompt }.Concat(Enumerable.Repeat(Scene.ReturnedPreludePrompt, retries))));
        Assert.That(inputs.Count(input => input is { At: Scene.LingeringPreludePrompt, Action: FriendlyDailyAction.Space }),
            Is.EqualTo(3 * returns));
        Assert.That(inputs.Where(input => input.Point == new FriendlyDailyPoint(1400, 500)).Select(input => input.At),
            Is.EqualTo(new[] { heartOnFinalReturn ? Scene.ReturnedPreludePrompt : Scene.Heart }));
    }

    [Test]
    public void ADialogueNameEchoAloneCannotReopenTheNeighbor()
    {
        const string name = "绵朵莉";
        var game = new Game([name])
        {
            PauseAfterPrelude = true,
            EchoSecondPreludePromptInDialogue = true
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        Assert.That(Assert.ThrowsAsync<TimeoutException>(
            () => worker.RunAsync([new(name, Gift: true)], ct.Token))!.Message, Does.Contain("送礼前置对话超时"));
        Assert.That(game.Inputs.Where(input => input.Action == FriendlyDailyAction.Interact).Select(input => input.At),
            Is.EqualTo(new[] { Scene.Prompt }));
        Assert.That(game.Inputs.Any(input => input.At == Scene.AfterPrelude && input.Action == FriendlyDailyAction.Click),
            Is.False);
    }

    [Test]
    public async Task ChatPreludeWaitsForFreshFramesEvenPastTheGiftPreludeTimeout()
    {
        var delay = new FriendlyDailyTiming().PreludeHeartDelay;
        Assert.That(delay, Is.EqualTo(TimeSpan.FromMilliseconds(300)));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔"]);
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { GiftPreludeTimeout = TimeSpan.FromMilliseconds(250), PreludeHeartDelay = delay });

        var summary = await worker.RunAsync([new("热贝尔", Chat: true)], ct.Token);

        Assert.That(summary, Is.EqualTo("已处理 1 位友邻"));
        var searches = game.HeartSearches.ToArray();
        // A concurrent space tap can invalidate a click and require another search on the same screen.
        Assert.That(searches.Select(search => search.At).Distinct(), Is.EqualTo(new[] { Scene.Prelude, Scene.Heart }));
        Assert.That(searches.Select(search => search.FrameTime), Is.Ordered.Ascending);
        foreach (var search in searches)
            Assert.That(Stopwatch.GetElapsedTime(game.FirstPreludeText[search.At], search.FrameTime),
                Is.GreaterThanOrEqualTo(delay));
    }

    [Test]
    public async Task ChatSearchTapsSpaceUntilTheMenuOptionAppears()
    {
        var interval = new FriendlyDailyTiming().AdvanceSpaceInterval;
        var game = new Game(["热贝尔"]) { MenuSpacesRequired = 2 };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Chat: true)], CancellationToken.None);

        var menu = game.Inputs.Where(x => x.At == Scene.Menu).ToArray();
        Assert.That(menu.Select(x => x.Action), Is.EqualTo(new[]
        {
            FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click
        }));
        Assert.That(Stopwatch.GetElapsedTime(menu[0].Time, menu[1].Time), Is.GreaterThanOrEqualTo(interval));
        Assert.That(menu[^1].Point, Is.EqualTo(new FriendlyDailyPoint(1420, 200)));
    }

    [Test]
    public void ChatMenuStillTimesOutIfChatOptionNeverAppears()
    {
        var game = new Game(["热贝尔"]) { MenuSpacesRequired = int.MaxValue, HideMenuSpaceMarker = true };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { OpenDialogue = TimeSpan.FromMilliseconds(150) });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Chat: true)], ct.Token));

        Assert.That(error!.Message, Does.Contain("未找到互动菜单的「聊」"));
        Assert.That(game.Inputs.Any(input => input.At == Scene.Menu), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task GiftSearchTapsSpaceUntilGiftOrChatAppears(bool giftMenu)
    {
        var game = new Game(["热贝尔"]) { MenuSpacesRequired = 2, GiftMenu = giftMenu, GiftPresent = true };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)], CancellationToken.None);

        var menu = game.Inputs.Where(x => x.At == Scene.Menu).ToArray();
        Assert.That(menu.Select(x => x.Action), Is.EqualTo(new[]
        {
            FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click
        }));
        Assert.That(Stopwatch.GetElapsedTime(menu[0].Time, menu[1].Time),
            Is.GreaterThanOrEqualTo(Fast.AdvanceSpaceInterval));
        Assert.That(menu[^1].Point, Is.EqualTo(new FriendlyDailyPoint(1420, giftMenu ? 240 : 200)));
    }

    [Test]
    public async Task GiftAppearingAfterChatTakesPriorityOverFallback()
    {
        var game = new Game(["热贝尔"]) { GiftMenu = true, GiftMenuDelayFrames = 1, GiftPresent = true };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)], CancellationToken.None);

        Assert.That(game.Inputs.Where(x => x.At == Scene.Menu).Select(x => (x.Action, x.Point)),
            Is.EqualTo(new[] { (FriendlyDailyAction.Click, new FriendlyDailyPoint(1420, 240)) }));
    }

    [TestCase(1, 332, false, 2)]
    [TestCase(2, 400, false, 6)]
    [TestCase(3, 500, true, 0)]
    public async Task GiftWaitsForListThenSelectsPageTwiceAndSubmits(int page, int y, bool initiallyVisible,
        int spacesToOpen)
    {
        var game = new Game(["热贝尔"])
        {
            GiftMenu = true, GiftPresent = true, GiftInitiallyVisible = initiallyVisible,
            GiftListSpacesRequired = spacesToOpen
        };
        var defaults = new FriendlyDailyTiming();
        var logs = new ConcurrentQueue<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast with
        {
            GiftPageClickInterval = defaults.GiftPageClickInterval,
            GiftPageSettle = defaults.GiftPageSettle
        }, neighborCompleted: name => logs.Enqueue($"{name}：整位完成"));

        await worker.RunAsync([new("热贝尔", Gift: true, GiftPage: (FriendlyDailyGiftPage)page)], CancellationToken.None);

        var taps = game.Inputs.Where(x => x.At == Scene.GiftIntro).ToArray();
        var pageClicks = game.Inputs.Where(x => x.At == Scene.GiftPage).ToArray();
        var giftInputs = game.Inputs.Where(x => x.At == Scene.Gift).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(taps.Select(x => x.Action),
                Is.EqualTo(Enumerable.Repeat(FriendlyDailyAction.Space, spacesToOpen)));
            for (var index = 1; index < taps.Length; index++)
                Assert.That(Stopwatch.GetElapsedTime(taps[index - 1].Time, taps[index].Time),
                    Is.GreaterThanOrEqualTo(Fast.AdvanceSpaceInterval));
            Assert.That(pageClicks.Select(x => (x.Action, x.Point)),
                Is.EqualTo(Enumerable.Repeat((FriendlyDailyAction.Click, new FriendlyDailyPoint(1838, y)), 2)));
            Assert.That(game.GiftListMarkerSeenAt, Is.Positive);
            Assert.That(pageClicks[0].Time, Is.GreaterThanOrEqualTo(game.GiftListMarkerSeenAt));
            Assert.That(defaults.GiftPageClickInterval, Is.EqualTo(TimeSpan.FromMilliseconds(200)));
            Assert.That(Stopwatch.GetElapsedTime(pageClicks[0].Time, pageClicks[1].Time),
                Is.GreaterThanOrEqualTo(defaults.GiftPageClickInterval));
            Assert.That(defaults.GiftPageSettle, Is.EqualTo(TimeSpan.FromMilliseconds(300)));
            Assert.That(Stopwatch.GetElapsedTime(pageClicks[1].Time, game.FirstGiftSearchAt),
                Is.GreaterThanOrEqualTo(defaults.GiftPageSettle));
            Assert.That(giftInputs.Select(x => x.Action), Is.EqualTo(initiallyVisible
                ? new[] { FriendlyDailyAction.Click }
                : new[] { FriendlyDailyAction.Scroll, FriendlyDailyAction.Scroll, FriendlyDailyAction.Click }));
            Assert.That(giftInputs.Where(x => x.Action == FriendlyDailyAction.Scroll).Select(x => x.Point),
                Is.EqualTo(Enumerable.Repeat(new FriendlyDailyPoint(1767, 557), initiallyVisible ? 0 : 2)));
            Assert.That(giftInputs[^1].Point, Is.EqualTo(new FriendlyDailyPoint(1440, 250)));
            Assert.That(Stopwatch.GetElapsedTime(game.StableSince, giftInputs[^1].Time),
                Is.GreaterThanOrEqualTo(Fast.GiftConfirmation));
            Assert.That(game.Inputs.Where(x => x.At == Scene.Submit).Select(x => x.Point),
                Is.EqualTo(new[] { new FriendlyDailyPoint(1140, 700) }));
            Assert.That(game.Inputs.Count(x => x.At == Scene.Acknowledge && x.Action == FriendlyDailyAction.Space), Is.EqualTo(1));
            Assert.That(logs.TakeLast(2), Is.EqualTo(new[] { "热贝尔：送礼完成", "热贝尔：整位完成" }));
        });
    }

    [Test]
    public void GiftListTimeoutStopsBeforeSelectingCategoryOrSearchingForGift()
    {
        var game = new Game(["热贝尔"]) { GiftMenu = true, GiftPresent = true, GiftListSpacesRequired = int.MaxValue };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast with
        {
            OpenGiftList = TimeSpan.FromMilliseconds(350)
        });

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)],
                CancellationToken.None));

        Assert.That(error!.Message, Is.EqualTo("热贝尔：礼物列表未打开"));
        Assert.That(game.Inputs.Any(x => x.At == Scene.GiftIntro && x.Action == FriendlyDailyAction.Space), Is.True);
        Assert.That(game.Inputs.Any(x => x.At is Scene.GiftPage or Scene.Gift or Scene.Submit), Is.False);
        Assert.That(game.FirstGiftSearchAt, Is.Zero);
    }

    [Test]
    public void GiftListCloseTemplateMatchesOnlyInsideItsMappedRegion()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var search = FriendlyDailyGame.CreateGiftListCloseSearch(assets);
        using var marker = Cv2.ImRead(Path.Combine(assets, "gift-list-close.png"));
        Assert.That(marker.Empty(), Is.False);

        const int offsetX = 11;
        const int offsetY = 29;
        using var image = new Mat(1080 + offsetY, 1920 + offsetX, MatType.CV_8UC3, new Scalar(155, 125, 95));
        var frame = new CapturedFrame(1, image.Width, image.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(offsetX, offsetY, 1920, 1080)
        };
        using var outside = new Mat(image, new Rect(offsetX + 1750, offsetY + 25, marker.Width, marker.Height));
        marker.CopyTo(outside);
        Assert.That(search.Find(image, FriendlyDailyGame.GiftListArea, frame), Is.Null);

        const int markerX = 1818;
        const int markerY = 28;
        using var inside = new Mat(image, new Rect(offsetX + markerX, offsetY + markerY, marker.Width, marker.Height));
        marker.CopyTo(inside);
        var hit = search.Find(image, FriendlyDailyGame.GiftListArea, frame);
        Assert.That(hit.HasValue, Is.True);
        Assert.That(hit!.Value.X, Is.EqualTo(offsetX + markerX));
        Assert.That(hit.Value.Y, Is.EqualTo(offsetY + markerY));
    }

    [TestCase("换", 2)]
    [TestCase("玩偶", 2)]
    [TestCase("换玩偶", 0)]
    [TestCase("换玩偶", 1)]
    [TestCase(null, 0)]
    public async Task DollExchangeUsesSharedPreludeAndHandlesEachResult(string? menuText, int missingCardHits)
    {
        const string name = "绵朵莉";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        Assert.That(neighbors[0].HasImplementedStep, Is.True);
        var report = new FriendlyDailyRunReport(neighbors);
        var phases = new ConcurrentQueue<string>();
        var completed = new List<string>();
        var cardReads = 0;
        var duplicates = 0;
        long firstHitAt = 0;
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            DialogueSpacesRequired = 2,
            ShowDialogueMarker = scene => scene == Scene.DollExchange,
            AdjustFrame = frame =>
                missingCardHits == 1 && firstHitAt != 0 && frame.Width == (int)Scene.DollExchange &&
                ++duplicates <= 4 ? frame with { CapturedContentTimestamp = firstHitAt } : frame,
            IsDollCardMissing = frame =>
            {
                if (++cardReads == 1 && missingCardHits > 0)
                    firstHitAt = frame.CapturedContentTimestamp;
                return cardReads <= missingCardHits;
            }
        };
        using var worker = new FriendlyDailyWorker(game, phases.Enqueue, _ => { }, Fast, completed.Add,
            runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await worker.RunAsync(neighbors, stop.Token,
            review: new Dictionary<string, FriendlyDailyChecks> { [name] = new(true, true) });

        var inputs = game.Inputs.ToArray();
        var exchangeClicks = inputs.Where(x => x.At == Scene.DollExchange && x.Action == FriendlyDailyAction.Click).ToArray();
        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(inputs.Single(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        if (menuText is null)
        {
            Assert.That(report.GetRows().Single().Special, Does.Contain("已闲聊兜底"));
            Assert.That(inputs.Any(x => x.At == Scene.Dialogue && x.Action == FriendlyDailyAction.Click), Is.True);
            Assert.That(game.DollCardSearches, Is.Empty);
            Assert.That(exchangeClicks, Is.Empty);
            return;
        }

        Assert.That(inputs.Single(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1420, 260)));
        Assert.That(inputs.Any(x => x.At == Scene.DollIntro && x.Action == FriendlyDailyAction.Space), Is.True);
        Assert.That(game.DollCardSearches, Is.Not.Empty);
        if (missingCardHits == 2)
        {
            Assert.That(report.GetRows().Single().Special, Does.Contain("兑换卡不足"));
            Assert.That(exchangeClicks.Select(x => x.Point), Is.EqualTo(new[] { new FriendlyDailyPoint(1832, 35) }));
            Assert.That(inputs.Any(x => x.At == Scene.Dialogue), Is.False);
            return;
        }

        Assert.That(report.GetRows().Single().Special, Does.Contain("本次完成"));
        Assert.That(exchangeClicks.Select(x => x.Point), Is.EqualTo(new FriendlyDailyPoint[]
            { new(150, 250), new(250, 250), new(1738, 1000) }));
        Assert.That(Stopwatch.GetElapsedTime(game.DollCardSearches.First(), exchangeClicks[0].Time),
            Is.GreaterThanOrEqualTo(Fast.SpecialResourceCheck));
        for (var i = 1; i < exchangeClicks.Length; i++)
            Assert.That(Stopwatch.GetElapsedTime(exchangeClicks[i - 1].Time, exchangeClicks[i].Time),
                Is.GreaterThanOrEqualTo(Fast.SpecialClickInterval));
        Assert.That(inputs.Any(x => x is { At: Scene.DollExchange, Action: FriendlyDailyAction.Space } &&
            x.Time > exchangeClicks[0].Time && x.Time < exchangeClicks[2].Time), Is.True);
        Assert.That(inputs.Where(x => x.At == Scene.Dialogue && x.Time >= exchangeClicks[2].Time).Select(x => x.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click }));
        Assert.That(phases.Any(text => text.Contains("复查兑换卡")), Is.EqualTo(missingCardHits == 1));
    }

    [Test]
    public void DollExchangeDoesNotCompleteWhenTheFinalDialogueDoesNotOpen()
    {
        const string name = "绵朵莉";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var game = new Game([name]) { SpecialMenuText = "换玩偶", DialogueNeverOpens = true };
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));
        Assert.That(error!.Message, Is.EqualTo($"{name}：玩偶兑换对话未打开"));
        Assert.That(game.Inputs.Any(x => x is { At: Scene.DollExchange, Action: FriendlyDailyAction.Click } &&
            x.Point == new FriendlyDailyPoint(1738, 1000)), Is.True);
        Assert.That(completed, Is.Empty);
        Assert.That(report.GetRows().Single().Special, Does.Contain("未完成"));
    }

    [TestCase("好运", 2, false, false)]
    [TestCase("猜石", 0, false, false)]
    [TestCase("猜石", 0, false, true)]
    [TestCase("好运猜石", 0, true, false)]
    [TestCase("换玩偶", 0, false, false)]
    public async Task StoneGuessHandlesShortageNormalFlowAndChatFallback(
        string menuText, int missingStoneHits, bool textFirst, bool withDialogueChoices)
    {
        const string name = "热贝尔";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var logs = new ConcurrentQueue<string>();
        var completed = new List<string>();
        var missingReads = 0;
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            IsStoneMissing = () => ++missingReads <= missingStoneHits,
            ShowDialogueMarker = scene => scene is Scene.DollExchange or Scene.StoneReveal or Scene.Dialogue ||
                (withDialogueChoices && scene == Scene.StoneResult),
            ShowSpecialDialogueChoices = withDialogueChoices,
            StoneRevealBeforeResult = textFirst,
            RejectSecondStoneClickOnce = true,
            DialogueSpacesRequired = 2
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await worker.RunAsync(neighbors, stop.Token);

        var inputs = game.Inputs.ToArray();
        var menu = inputs.Single(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click);
        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(inputs.Single(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        Assert.That(game.DollCardSearches, Is.Empty);
        if (menuText == "换玩偶")
        {
            Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 200)));
            Assert.That(report.GetRows().Single().Special, Does.Contain("未见猜石选项，已闲聊兜底"));
            Assert.That(game.StoneMissingSearches, Is.Empty);
            Assert.That(game.StoneResultSearches, Is.Empty);
            Assert.That(game.StoneRevealSearches, Is.Empty);
            return;
        }

        Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 260)));
        var panel = inputs.Where(x => x.At == Scene.DollExchange && x.Action == FriendlyDailyAction.Click &&
            x.Point != Game.SpecialDialogueTop).ToArray();
        if (missingStoneHits > 0)
        {
            Assert.That(panel.Select(x => x.Point), Is.EqualTo(new[] { new FriendlyDailyPoint(1832, 35) }));
            Assert.That(report.GetRows().Single().Special, Does.Contain("石头不足"));
            Assert.That(logs, Does.Contain("热贝尔：好运猜石 · 石头不足"));
            Assert.That(game.StoneResultSearches, Is.Empty);
            Assert.That(game.StoneRevealSearches, Is.Empty);
            Assert.That(inputs.Any(x => x.At == Scene.Dialogue), Is.False);
            return;
        }

        Assert.That(panel.Select(x => x.Point), Is.EqualTo(new FriendlyDailyPoint[] { new(150, 250), new(770, 615) }));
        Assert.That(Stopwatch.GetElapsedTime(game.StoneMissingSearches.First(), panel[0].Time),
            Is.GreaterThanOrEqualTo(Fast.SpecialResourceCheck));
        Assert.That(Stopwatch.GetElapsedTime(panel[0].Time, panel[1].Time), Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300)));
        Assert.That(inputs.Any(x => x.At == Scene.DollExchange && x.Action == FriendlyDailyAction.Space &&
            x.Time > panel[0].Time && x.Time < panel[1].Time), Is.True);
        if (withDialogueChoices)
        {
            var choices = inputs.Where(x => x.Action == FriendlyDailyAction.Click && x.Point == Game.SpecialDialogueTop).ToArray();
            Assert.That(choices.Select(x => x.At), Is.EqualTo(new[]
                { Scene.DollIntro, Scene.DollExchange, Scene.DollExchange, Scene.StoneResult, Scene.StoneReveal }));
            Assert.That(choices[1].Time, Is.LessThan(panel[0].Time));
            Assert.That(choices[2].Time, Is.InRange(panel[0].Time, panel[1].Time));
        }
        Assert.That(game.StoneIntroPromptReads, Is.Positive);
        Assert.That(game.StoneFinishPromptReads, Is.EqualTo(3));
        Assert.That(game.StoneResultSearches, Has.Count.EqualTo(textFirst ? 1 : 3));
        Assert.That(game.StoneRevealSearches.Take(game.StoneResultSearches.Count), Is.EqualTo(game.StoneResultSearches));
        var stoneClicks = inputs.Where(x => x.At is Scene.StoneResult or Scene.StoneReveal &&
            x.Action == FriendlyDailyAction.Click && x.Point != Game.SpecialDialogueTop).Select(x => x.Point);
        var textClicks = Enumerable.Repeat(Game.StoneRevealPoint, 3);
        Assert.That(stoneClicks, Is.EqualTo(textFirst ? textClicks :
            Enumerable.Repeat(new FriendlyDailyPoint(930, 240), 3).Concat(textClicks)));
        if (!textFirst)
            Assert.That(inputs.Any(x => x.At == Scene.StoneReveal && x.Action == FriendlyDailyAction.Space), Is.True);
        Assert.That(inputs.Where(x => x.At == Scene.Dialogue).Select(x => (x.Action, x.Point)), Is.EqualTo(new[]
        {
            (FriendlyDailyAction.Space, default(FriendlyDailyPoint)),
            (FriendlyDailyAction.Space, default(FriendlyDailyPoint)),
            (FriendlyDailyAction.Click, new FriendlyDailyPoint(1450, 210))
        }));
        Assert.That(report.GetRows().Single().Special, Does.Contain("本次完成"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StoneGuessDoesNotCompleteWithoutANewInteractionPrompt(bool keepPromptVisible)
    {
        const string name = "热贝尔";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var game = new Game([name])
        {
            SpecialMenuText = "好运",
            ShowDialogueMarker = scene => scene == Scene.Dialogue,
            StoneRevealBeforeResult = true,
            KeepStonePromptVisible = keepPromptVisible,
            SuppressStonePromptReturn = true
        };
        var completed = new List<string>();
        var timing = Fast with { FinishDialogue = TimeSpan.FromMilliseconds(250) };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));

        Assert.That(error!.Message, Is.EqualTo("热贝尔：好运猜石后未再次识别到友邻提示"));
        Assert.That(game.Inputs.Any(x => x.At == Scene.Dialogue && x.Point == new FriendlyDailyPoint(1450, 210)), Is.True);
        Assert.That(game.StoneFinishPromptReads, Is.Positive);
        Assert.That(game.Inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(completed, Is.Empty);
        Assert.That(report.GetRows().Single().Special, Does.Contain("未完成"));
    }

    [Test]
    public async Task StoneGuessStopsWhenThePromptReturnsBeforeTheResultScreen()
    {
        const string name = "热贝尔";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var game = new Game([name])
        {
            SpecialMenuText = "好运",
            StonePromptReturnsAfterFirstClick = true
        };
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.RunAsync(neighbors, stop.Token);

        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(game.Inputs.Where(x => x.At == Scene.DollExchange && x.Action == FriendlyDailyAction.Click)
            .Select(x => x.Point), Is.EqualTo(new[] { new FriendlyDailyPoint(150, 250) }));
        Assert.That(game.Inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(game.StoneResultSearches, Is.Empty);
    }

    [Test]
    public void StoneRevealMatchesAnyCharacterInThePrompt()
    {
        Assert.That(FriendlyDailyGame.StoneRevealTextArea, Is.EqualTo(WindowRegion.FromEdges(760, 580, 1234, 720)));
        foreach (var ch in "热贝尔用独家手法敲开石料")
            Assert.That(FriendlyDailyGame.MatchesStoneRevealText(ch.ToString()), Is.True);
        Assert.That(FriendlyDailyGame.MatchesStoneRevealText("继续？"), Is.False);
    }

    [TestCase("交通", "往里挤")]
    [TestCase("交通", "来一场决斗")]
    [TestCase("交通", "我正在工作中")]
    [TestCase("交通", "问问哈佩诺")]
    [TestCase("交通", "不要使用暴力")]
    [TestCase("交通", "把它撞开")]
    [TestCase("问答", null)]
    [TestCase("换玩偶", null)]
    public async Task TrafficQuizUsesSharedPreludeAndSelectsOneMatchingAnswerOrFallsBack(string menuText, string? singleAnswer)
    {
        const string name = "哈佩诺";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        FriendlyDailyText other = new("无关答案", 460, new(1460, 460));
        FriendlyDailyText[] matches = singleAnswer is null
            ? [new("打开氛围灯", 500, new(1490, 500)), new("找代驾", 540, new(1490, 540)),
                new("放在车顶", 580, new(1490, 580)), new("拍下来", 620, new(1490, 620)),
                new("砸向前方", 660, new(1490, 660))]
            : [new(singleAnswer, 500, new(1490, 500))];
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            TrafficQuizAnswers = read => read <= 2 ? [other] : [other, .. matches],
            DialogueSpacesRequired = 2
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add,
            runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await worker.RunAsync(neighbors, stop.Token);

        var inputs = game.Inputs.ToArray();
        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(inputs.Single(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        var menu = inputs.Single(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click);
        var quizClicks = inputs.Where(x => x.At == Scene.TrafficQuiz && x.Action == FriendlyDailyAction.Click).ToArray();
        Assert.That(game.DollCardSearches, Is.Empty);
        Assert.That(game.StoneMissingSearches, Is.Empty);
        if (menuText == "换玩偶")
        {
            Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 200)));
            Assert.That(report.GetRows().Single().Special, Does.Contain("未见问答选项，已闲聊兜底"));
            Assert.That(game.TrafficQuizReads, Is.Zero);
            Assert.That(quizClicks, Is.Empty);
        }
        else
        {
            Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 260)));
            Assert.That(inputs.Any(x => x is { At: Scene.TrafficQuizIntro, Action: FriendlyDailyAction.Space }), Is.True);
            Assert.That(game.TrafficQuizReads, Is.EqualTo(3));
            Assert.That(quizClicks, Has.Length.EqualTo(2));
            Assert.That(matches.Select(x => x.Center), Does.Contain(quizClicks[0].Point));
            Assert.That(quizClicks[1].Point, Is.EqualTo(new FriendlyDailyPoint(1560, 830)));
            Assert.That(Stopwatch.GetElapsedTime(quizClicks[0].Time, quizClicks[1].Time),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(700)));
            Assert.That(report.GetRows().Single().Special, Does.Contain("本次完成"));
        }
        Assert.That(inputs.Where(x => x.At == Scene.Dialogue).Select(x => x.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click }));
    }

    [Test]
    public void TrafficQuizDoesNotCompleteWhenTheDialogueStaysOpen()
    {
        const string name = "哈佩诺";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var game = new Game([name])
        {
            SpecialMenuText = "交通问答",
            TrafficQuizAnswers = _ => [new("拍下来", 530, new(1490, 530))],
            DialogueNeverCloses = true
        };
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var timing = Fast with { TrafficQuizConfirmDelay = TimeSpan.Zero, FinishDialogue = TimeSpan.FromMilliseconds(150) };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));

        Assert.That(error!.Message, Is.EqualTo($"{name}：交通问答对话未结束"));
        Assert.That(game.Inputs.Any(x => x.At == Scene.TrafficQuiz && x.Point == new FriendlyDailyPoint(1560, 830)), Is.True);
        Assert.That(completed, Is.Empty);
        Assert.That(report.GetRows().Single().Special, Does.Contain("未完成"));
    }

    [TestCase("想买一顶", true)]
    [TestCase("看看帽子", true)]
    [TestCase("换玩偶", false)]
    public async Task HatPurchaseUsesSharedPreludeAndCompletesAfterDialogueOrFallsBack(string menuText, bool matches)
    {
        const string name = "多杰郎";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            SpecialMenuOpensDialogue = true,
            DialogueSpacesRequired = 2
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.RunAsync(neighbors, stop.Token);

        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(game.Inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(game.Inputs.Single(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        Assert.That(game.Inputs.Single(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1420, matches ? 260 : 200)));
        Assert.That(game.Inputs.Where(x => x.At == Scene.Dialogue).Select(x => x.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click }));
        Assert.That(report.GetRows().Single(), Is.EqualTo(new FriendlyDailyResultRow(name,
            matches ? "关闭 · 未执行" : "关闭 · 兜底完成", "关闭 · 未执行",
            matches ? "买帽子\n开启 · 本次完成" : "买帽子\n开启 · 未见买帽子选项，已闲聊兜底")));
    }

    [Test]
    public void HatPurchaseDoesNotCompleteWhenTheDialogueStaysOpen()
    {
        const string name = "多杰郎";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            SpecialMenuText = "买帽子",
            SpecialMenuOpensDialogue = true,
            DialogueNeverCloses = true
        };
        var timing = Fast with { FinishDialogue = TimeSpan.FromMilliseconds(150) };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));

        Assert.That(error!.Message, Is.EqualTo($"{name}：买帽子对话未结束"));
        Assert.That(game.Inputs.Any(x => x is { At: Scene.Dialogue, Action: FriendlyDailyAction.Click }), Is.True);
        Assert.That(completed, Is.Empty);
        Assert.That(report.GetRows().Single().Special, Is.EqualTo("买帽子\n开启 · 未完成"));
    }

    [TestCase("试试知识挑战", false, false)]
    [TestCase("参加问答", true, false)]
    [TestCase("参加问答", true, true)]
    public async Task KnowledgeQuizSkipsHeartAndTripleClicksEachAnswerWhileAdvancingDialogue(string menuText,
        bool withDialogueChoices, bool rejectSecondClick)
    {
        const string name = "墨尔斯";
        FriendlyDailyNeighbor[] neighbors = [new(name, Chat: true, Gift: true, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            ShowSpecialDialogueChoices = withDialogueChoices,
            RejectSecondKnowledgeQuizClickOnce = rejectSecondClick
        };
        var timing = Fast with
        {
            KnowledgeQuizAnswerInterval = TimeSpan.FromMilliseconds(90),
            AdvanceSpaceInterval = TimeSpan.FromMilliseconds(10)
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.RunAsync(neighbors, stop.Token);

        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(game.HeartSearches, Is.Empty);
        var inputs = game.Inputs.ToArray();
        Assert.That(inputs.Count(input => input.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(inputs.Any(input => input is { At: Scene.KnowledgeQuizIntro, Action: FriendlyDailyAction.Space }), Is.True);
        Assert.That(inputs.Single(input => input is { At: Scene.Menu, Action: FriendlyDailyAction.Click }).Point,
            Is.EqualTo(new FriendlyDailyPoint(1420, 260)));
        var clicks = inputs.Where(input => input is { At: Scene.KnowledgeQuiz, Action: FriendlyDailyAction.Click } &&
            input.Point != Game.SpecialDialogueTop).ToArray();
        FriendlyDailyPoint[] answerPoints = [new(1540, 600), new(1540, 700), new(1540, 810)];
        Assert.That(clicks.Select(input => input.Point),
            Is.EqualTo(answerPoints.SelectMany(point => Enumerable.Repeat(point, 3))));
        Assert.That(game.KnowledgeQuizClickRejected, Is.EqualTo(rejectSecondClick));
        var clickGroups = clicks.Chunk(3).ToArray();
        foreach (var group in clickGroups)
        {
            Assert.That(inputs.Where(input => input.Time >= group[0].Time && input.Time <= group[^1].Time),
                Is.EqualTo(group));
            Assert.That(game.KnowledgeQuizReads.Any(read => read.Time > group[0].Time && read.Time < group[^1].Time),
                Is.False);
        }
        var questions = game.KnowledgeQuizReads.Where(read => read.Visible).ToArray();
        Assert.That(questions.Select(read => read.Step), Is.EqualTo(new[] { 0, 1, 2 }));
        for (var i = 1; i < clickGroups.Length; i++)
        {
            var previousAnswerTime = clickGroups[i - 1][^1].Time;
            Assert.That(Stopwatch.GetElapsedTime(previousAnswerTime, questions[i].Time),
                Is.GreaterThanOrEqualTo(timing.KnowledgeQuizAnswerInterval));
            Assert.That(inputs.Any(input => (withDialogueChoices
                    ? input.Action == FriendlyDailyAction.Click && input.Point == Game.SpecialDialogueTop
                    : input.Action == FriendlyDailyAction.Space) &&
                input.Time > previousAnswerTime && input.Time < questions[i].Time), Is.True);
        }
        var dialogueClicks = inputs.Where(input => input.Point == Game.SpecialDialogueTop).ToArray();
        Assert.That(dialogueClicks.Select(input => input.At), Is.EqualTo(withDialogueChoices
            ? new[] { Scene.KnowledgeQuiz, Scene.KnowledgeQuiz, Scene.KnowledgeQuiz, Scene.KnowledgeQuizFinish }
            : Array.Empty<Scene>()));
        if (withDialogueChoices)
            Assert.That(dialogueClicks[0].Time, Is.LessThan(clicks[0].Time));
        Assert.That(inputs.Count(input => input is { At: Scene.KnowledgeQuizFinish, Action: FriendlyDailyAction.Space }),
            Is.EqualTo(withDialogueChoices ? 1 : 2));
        Assert.That(report.GetRows().Single(),
            Is.EqualTo(new FriendlyDailyResultRow(name, "不适用", "不适用", "知识问答\n开启 · 本次完成")));
    }

    [TestCase(0)]
    [TestCase(1)]
    public async Task KnowledgeQuizCompletesOnReturningPromptBeforeAllAnswers(int answersBeforeReturn)
    {
        const string name = "墨尔斯";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            SpecialMenuText = "知识问答",
            KnowledgeQuizPromptReturnsAfterAnswers = answersBeforeReturn
        };
        var timing = Fast with { KnowledgeQuizAnswerInterval = TimeSpan.Zero };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.RunAsync(neighbors, stop.Token);

        Assert.That(game.Inputs.Where(input => input.At == Scene.KnowledgeQuiz).Select(input => input.Action),
            Is.EqualTo(Enumerable.Repeat(new[]
                { FriendlyDailyAction.Space, FriendlyDailyAction.Click, FriendlyDailyAction.Click, FriendlyDailyAction.Click },
                answersBeforeReturn).SelectMany(actions => actions).Append(FriendlyDailyAction.Space)));
        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(report.GetRows().Single().Special, Is.EqualTo("知识问答\n开启 · 本次完成"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void KnowledgeQuizRequiresReturningPromptAfterAllAnswers(bool keepOldPrompt)
    {
        const string name = "墨尔斯";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            SpecialMenuText = "知识问答",
            SuppressKnowledgeQuizPromptReturn = true,
            KeepKnowledgeQuizPromptVisible = keepOldPrompt
        };
        var timing = Fast with { KnowledgeQuizAnswerInterval = TimeSpan.Zero, FinishDialogue = TimeSpan.FromMilliseconds(200) };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));

        Assert.That(error!.Message, Does.Contain("未再次识别到友邻提示"));
        Assert.That(game.Inputs.Count(input => input is { At: Scene.KnowledgeQuiz, Action: FriendlyDailyAction.Click }),
            Is.EqualTo(9));
        Assert.That(completed, Is.Empty);
        Assert.That(report.GetRows().Single().Special, Is.EqualTo("知识问答\n开启 · 未完成"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task KnowledgeQuizWithoutMatchingMenuChoosesTheLowestOptionAndWaitsForDialogue(bool hasSpaceMarker)
    {
        const string name = "墨尔斯";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var game = new Game([name])
        {
            DialogueSpacesRequired = 2,
            ShowDialogueMarker = scene => hasSpaceMarker && scene == Scene.Menu
        };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.RunAsync(neighbors, stop.Token);

        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(game.HeartSearches, Is.Empty);
        Assert.That(game.KnowledgeQuizReads, Is.Empty);
        Assert.That(game.Inputs.Single(input => input is { At: Scene.Menu, Action: FriendlyDailyAction.Click }).Point,
            Is.EqualTo(new FriendlyDailyPoint(1510, 340)));
        Assert.That(game.Inputs.Any(input => input is { At: Scene.Menu, Action: FriendlyDailyAction.Space }), Is.False);
        Assert.That(game.Inputs.Where(input => input.At == Scene.Dialogue).Select(input => input.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click }));
        Assert.That(report.GetRows().Single(), Is.EqualTo(new FriendlyDailyResultRow(name, "不适用", "不适用",
            "知识问答\n开启 · 未见知识问答，已选择最下方选项")));
    }

    [Test]
    public void KnowledgeQuizQuestionMatchesAnySingleGlyphButNotPunctuation()
    {
        Assert.That(FriendlyDailyGame.KnowledgeQuizQuestionArea, Is.EqualTo(WindowRegion.FromEdges(1460, 200, 1630, 250)));
        Assert.That(new FriendlyDailyTiming().KnowledgeQuizAnswerInterval, Is.EqualTo(TimeSpan.FromSeconds(4)));
        foreach (var text in new[] { "猜", "它", "是", "谁" })
            Assert.That(FriendlyDailyGame.MatchesKnowledgeQuizQuestion(text), Is.True);
        Assert.That(FriendlyDailyGame.MatchesKnowledgeQuizQuestion("问答？"), Is.False);
    }

    [TestCase("探")]
    [TestCase("制定探险计划")]
    [TestCase("问答")]
    public async Task ExpeditionUsesSharedPreludeAndConfirmsEachScreenshotBeforeSubmitting(string menuText)
    {
        const string name = "萨飞里";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var visits = new int[3];
        var game = new Game([name])
        {
            SpecialMenuText = menuText,
            IsExpeditionScreenshotVisible = slot => ++visits[slot - 1] != 2,
            DialogueSpacesRequired = 2
        };
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        await worker.RunAsync(neighbors, stop.Token);

        var inputs = game.Inputs.ToArray();
        Assert.That(inputs.Count(x => x.Action == FriendlyDailyAction.Interact), Is.EqualTo(1));
        Assert.That(inputs.Single(x => x.At == Scene.Heart && x.Action == FriendlyDailyAction.Click).Point,
            Is.EqualTo(new FriendlyDailyPoint(1400, 500)));
        Assert.That(completed, Is.EqualTo(new[] { name }));
        Assert.That(inputs.Where(x => x.At == Scene.Dialogue).Select(x => x.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click }));
        var menu = inputs.Single(x => x.At == Scene.Menu);
        if (menuText == "问答")
        {
            Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 200)));
            Assert.That(game.ExpeditionSearches, Is.Empty);
            Assert.That(report.GetRows().Single().Special, Does.Contain("未见探险选项，已闲聊兜底"));
            return;
        }

        Assert.That(menu.Point, Is.EqualTo(new FriendlyDailyPoint(1420, 260)));
        Assert.That(inputs.Any(x => x is { At: Scene.ExpeditionIntro, Action: FriendlyDailyAction.Space }), Is.True);
        var expedition = inputs.Where(x => x.At == Scene.Expedition).ToArray();
        var clicks = expedition.Where(x => x.Action == FriendlyDailyAction.Click).ToArray();
        Assert.That(clicks.Select(x => x.Point), Is.EqualTo(Enumerable.Range(1, 3).SelectMany(slot =>
            new FriendlyDailyPoint[] { Game.ExpeditionPoint(slot), new(780, 610), new(1140, 825) }).Append(new(1700, 980))));
        Assert.That(expedition.Where(x => x.Action == FriendlyDailyAction.Scroll).Select(x => x.Point),
            Is.EqualTo(Enumerable.Repeat(new FriendlyDailyPoint(300, 540), 3)));
        for (var i = 1; i < clicks.Length; i++)
            Assert.That(Stopwatch.GetElapsedTime(clicks[i - 1].Time, clicks[i].Time),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300)));
        foreach (var slot in Enumerable.Range(1, 3))
        {
            var reads = game.ExpeditionSearches.Where(x => x.Slot == slot).ToArray();
            Assert.That(reads.Take(3).Select(x => x.Visible), Is.EqualTo(new[] { true, false, true }));
            Assert.That(Stopwatch.GetElapsedTime(reads[2].FrameTime, clicks[(slot - 1) * 3].Time),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500)));
            if (slot > 1)
                Assert.That(Stopwatch.GetElapsedTime(clicks[(slot - 1) * 3 - 1].Time, reads[0].FrameTime),
                    Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300)));
        }
        Assert.That(report.GetRows().Single().Special, Does.Contain("本次完成"));
    }

    [TestCase(1, false, "补给1")]
    [TestCase(2, false, "补给2")]
    [TestCase(3, false, "物资")]
    [TestCase(2, true, "补给2")]
    [TestCase(0, true, null)]
    public async Task ExpeditionTimeoutClosesCurrentPanelAndWaitsForDialogue(int missingSlot, bool dialogueStaysOpen,
        string? missingLabel)
    {
        const string name = "萨飞里";
        FriendlyDailyNeighbor[] neighbors = [new(name, Special: true)];
        var game = new Game([name])
        {
            SpecialMenuText = "探险",
            IsExpeditionScreenshotVisible = slot => slot != missingSlot,
            DialogueNeverCloses = dialogueStaysOpen
        };
        var timing = Fast with
        {
            ExpeditionScreenshotSearch = TimeSpan.FromMilliseconds(220),
            ExpeditionScreenshotConfirmation = TimeSpan.Zero,
            SpecialClickInterval = TimeSpan.Zero,
            FinishDialogue = TimeSpan.FromMilliseconds(230)
        };
        var report = new FriendlyDailyRunReport(neighbors);
        var completed = new List<string>();
        var phases = new List<string>();
        using var worker = new FriendlyDailyWorker(game, phases.Add, _ => { }, timing, completed.Add, runReport: report);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        if (dialogueStaysOpen)
        {
            var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunAsync(neighbors, stop.Token));
            Assert.That(error!.Message, Is.EqualTo($"{name}：探险对话未结束"));
            Assert.That(completed, Is.Empty);
            Assert.That(report.GetRows().Single().Special, Does.Contain("未完成"));
        }
        else
        {
            await worker.RunAsync(neighbors, stop.Token);
            Assert.That(completed, Is.EqualTo(new[] { name }));
            Assert.That(report.GetRows().Single().Special, Does.Contain($"探险失败：{missingLabel}截图搜索确认超时"));
        }

        if (missingLabel is not null)
        {
            Assert.That(phases, Does.Contain($"{name}：查找{missingLabel}截图"));
            Assert.That(phases, Does.Contain($"{name}：{missingLabel}截图未确认 · 关闭探险界面"));
        }
        var inputs = game.Inputs.ToArray();
        var clicks = inputs.Where(x => x.At == Scene.Expedition && x.Action == FriendlyDailyAction.Click).ToArray();
        var successfulSlots = missingSlot == 0 ? 3 : missingSlot - 1;
        Assert.That(clicks, Has.Length.EqualTo(successfulSlots * 3 + 1));
        Assert.That(clicks[^1].Point, Is.EqualTo(missingSlot == 0 ? new FriendlyDailyPoint(1700, 980) : new(1842, 45)));
        Assert.That(inputs.Any(x => x.At == Scene.Dialogue && x.Time > clicks[^1].Time), Is.True);
        Assert.That(game.ExpeditionSearches.Select(x => x.Slot).Distinct(),
            Is.EqualTo(Enumerable.Range(1, Math.Max(successfulSlots, missingSlot))));
        if (missingSlot != 0)
            Assert.That(inputs.Any(x => x is { At: Scene.Expedition, Action: FriendlyDailyAction.Scroll } &&
                x.Point == new FriendlyDailyPoint(300, 540)), Is.True);
    }

    [Test]
    public void ExpeditionScreenshotSearchUsesTheMappedLeftRegion()
    {
        using var marker = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily", "心瓶.png"));
        Assert.That(marker.Empty(), Is.False);
        Cv2.ImEncode(".png", marker, out var png);
        using var search = FriendlyDailyGame.CreateScreenshotSearch(png);
        const int offsetX = 10;
        const int offsetY = 20;
        using var image = new Mat(1080 + offsetY, 1920 + offsetX, MatType.CV_8UC3, new Scalar(155, 125, 95));
        var frame = new CapturedFrame(1, image.Width, image.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(offsetX, offsetY, 1920, 1080)
        };
        using var outside = new Mat(image, new Rect(offsetX + 620, offsetY + 100, marker.Width, marker.Height));
        marker.CopyTo(outside);
        Assert.That(search.Find(image, FriendlyDailyGame.ExpeditionScreenshotArea, frame), Is.Null);
        using var inside = new Mat(image, new Rect(offsetX + 310, offsetY + 810, marker.Width, marker.Height));
        marker.CopyTo(inside);
        var hit = search.Find(image, FriendlyDailyGame.ExpeditionScreenshotArea, frame);
        Assert.That(hit.HasValue, Is.True);
        Assert.That((hit!.Value.X, hit.Value.Y), Is.EqualTo((offsetX + 310, offsetY + 810)));
    }

    [TestCase("doll-exchange-close")]
    [TestCase("doll-card-missing")]
    [TestCase("stone-missing")]
    [TestCase("stone-result")]
    public void SpecialTemplatesMatchOnlyInsideTheirMappedRegions(string template)
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        var (imageType, region, templateX, templateY) = template switch
        {
            "doll-exchange-close" => (FriendlyDailyImage.DollExchangeClose, FriendlyDailyGame.DollExchangeCloseArea, 1805, 21),
            "doll-card-missing" => (FriendlyDailyImage.DollCardMissing, FriendlyDailyGame.DollCardMissingArea, 147, 213),
            "stone-missing" => (FriendlyDailyImage.StoneMissing, FriendlyDailyGame.StoneMissingArea, 120, 213),
            _ => (FriendlyDailyImage.StoneResult, FriendlyDailyGame.StoneResultArea, 900, 220)
        };
        using var search = FriendlyDailyGame.CreateSpecialSearch(assets, imageType);
        var file = template == "stone-missing" ? "doll-card-missing" : template;
        using var marker = Cv2.ImRead(Path.Combine(assets, $"{file}.png"));
        Assert.That(marker.Empty(), Is.False);

        const int offsetX = 11;
        const int offsetY = 29;
        using var image = new Mat(1080 + offsetY, 1920 + offsetX, MatType.CV_8UC3, new Scalar(155, 125, 95));
        var frame = new CapturedFrame(1, image.Width, image.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(offsetX, offsetY, 1920, 1080)
        };
        using var outside = new Mat(image, new Rect(offsetX + 700, offsetY + 25, marker.Width, marker.Height));
        marker.CopyTo(outside);
        Assert.That(search.Find(image, region, frame), Is.Null);

        var x = offsetX + templateX;
        var y = offsetY + templateY;
        using var inside = new Mat(image, new Rect(x, y, marker.Width, marker.Height));
        marker.CopyTo(inside);
        var hit = search.Find(image, region, frame);
        Assert.That(hit.HasValue, Is.True);
        Assert.That(hit!.Value.X, Is.EqualTo(x));
        Assert.That(hit.Value.Y, Is.EqualTo(y));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void NavigationSpaceTemplateMatchesOnlyInsideItsMappedRegion(int divisor)
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var search = FriendlyDailyGame.CreateNavigationSpaceSearch(assets);
        using var original = Cv2.ImRead(Path.Combine(assets, "navigation-space.png"));
        Assert.That(original.Empty(), Is.False);
        using var marker = new Mat();
        Cv2.Resize(original, marker, new Size(Math.Round(original.Width / (double)divisor),
            Math.Round(original.Height / (double)divisor)), 0, 0, InterpolationFlags.Area);

        const int offsetX = 11;
        const int offsetY = 29;
        var width = 1920 / divisor;
        var height = 1080 / divisor;
        using var image = new Mat(height + offsetY, width + offsetX, MatType.CV_8UC3, new Scalar(155, 125, 95));
        var frame = new CapturedFrame(1, image.Width, image.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(offsetX, offsetY, width, height)
        };
        var y = offsetY + 742 / divisor;
        using var outside = new Mat(image, new Rect(offsetX + 1736 / divisor, y, marker.Width, marker.Height));
        marker.CopyTo(outside);
        Assert.That(search.Find(image, FriendlyDailyGame.NavigationSpaceArea, frame), Is.Null);

        var x = offsetX + 1808 / divisor;
        using var inside = new Mat(image, new Rect(x, y, marker.Width, marker.Height));
        marker.CopyTo(inside);
        var hit = search.Find(image, FriendlyDailyGame.NavigationSpaceArea, frame);
        Assert.That(hit.HasValue, Is.True);
        Assert.That(hit!.Value.X, Is.EqualTo(x));
        Assert.That(hit.Value.Y, Is.EqualTo(y));
    }

    [Test]
    public void MissingGiftStopsWithoutSubmittingOrAdvancing()
    {
        var game = new Game(["热贝尔", "热贝尔", "云果"]) { GiftMenu = true };
        var completed = new List<string>();
        var logs = new ConcurrentQueue<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue,
            Fast with { GiftSearch = TimeSpan.FromMilliseconds(120) }, neighborCompleted: completed.Add);

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables),
                new("云果", Chat: true)], CancellationToken.None));

        Assert.That(error!.Message, Does.Contain("热贝尔：未找到礼物"));
        Assert.That(game.Inputs.Any(x => x.At == Scene.Submit || x.Name == "云果"), Is.False);
        Assert.That(logs, Does.Contain("热贝尔：闲聊完成"));
        Assert.That(completed, Is.Empty);
    }

    [Test]
    public void GiftPreludeTimesOutWithoutPressingFForADifferentOrIncompleteName()
    {
        Assert.That(new FriendlyDailyTiming().GiftPreludeTimeout, Is.EqualTo(TimeSpan.FromSeconds(15)));
        var game = new Game(["热贝尔"]) { WrongPrompt = true };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { GiftPreludeTimeout = TimeSpan.FromMilliseconds(130) });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Gift: true)], ct.Token, navigate: true));

        Assert.That(error!.Message, Does.Contain("送礼前置对话超时"));
        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public void DialogueMustFirstOpenBeforeItCanEnd()
    {
        var game = new Game(["热贝尔"]) { DialogueNeverOpens = true };
        var logs = new ConcurrentQueue<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue,
            Fast with { OpenDialogue = TimeSpan.FromMilliseconds(150) });

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Chat: true)], CancellationToken.None));

        Assert.That(error!.Message, Does.Contain("闲聊对话未打开"));
        Assert.That(logs, Is.EqualTo(new[]
        {
            "热贝尔：闲聊前置匹配到心瓶，已点击右侧（1400, 500）"
        }));
        Assert.That(game.Inputs.Any(x => x.At == Scene.Dialogue), Is.False);
    }

    [Test]
    public async Task ChatDialogueTapsSpaceUntilAnOptionAppears()
    {
        var game = new Game(["热贝尔"]) { DialogueSpacesRequired = 2 };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        var summary = await worker.RunAsync([new("热贝尔", Chat: true)], CancellationToken.None);

        var dialogue = game.Inputs.Where(x => x.At == Scene.Dialogue).ToArray();
        Assert.That(summary, Is.EqualTo("已处理 1 位友邻"));
        Assert.That(dialogue.Select(x => x.Action), Is.EqualTo(new[]
        {
            FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click
        }));
        Assert.That(Stopwatch.GetElapsedTime(dialogue[0].Time, dialogue[1].Time),
            Is.GreaterThanOrEqualTo(Fast.AdvanceSpaceInterval));
        Assert.That(dialogue[^1].Point, Is.EqualTo(new FriendlyDailyPoint(1450, 210)));
        Assert.That(game.Inputs.Last(), Is.EqualTo(dialogue[^1]));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task GiftDialogueAndFallbackTapSpaceUntilAnOptionAppears(bool giftMenu)
    {
        var game = new Game(["热贝尔"]) { GiftMenu = giftMenu, GiftPresent = true, DialogueSpacesRequired = 2 };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        await worker.RunAsync([new("热贝尔", Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables)], CancellationToken.None);

        var dialogue = game.Inputs.Where(x => x.At == Scene.Dialogue).ToArray();
        Assert.That(dialogue.Select(x => x.Action), Is.EqualTo(new[]
        {
            FriendlyDailyAction.Space, FriendlyDailyAction.Space, FriendlyDailyAction.Click
        }));
        Assert.That(Stopwatch.GetElapsedTime(dialogue[0].Time, dialogue[1].Time),
            Is.GreaterThanOrEqualTo(Fast.AdvanceSpaceInterval));
        Assert.That(dialogue[^1].Point, Is.EqualTo(new FriendlyDailyPoint(1450, 210)));
        Assert.That(game.Inputs.Last(), Is.EqualTo(dialogue[^1]));
    }

    [Test]
    public async Task CancellationJoinsTheInteractionKeyWatcherBeforeReturning()
    {
        using var ct = new CancellationTokenSource();
        var game = new Game(["云果"])
        {
            WrongPrompt = true, OnInput = ct.Cancel, ShowDialogueMarker = scene => scene == Scene.Prompt
        };
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, neighborCompleted: completed.Add);

        Assert.CatchAsync<OperationCanceledException>(() =>
            worker.RunAsync([new("云果", Chat: true)], ct.Token, navigate: true));
        await Task.Delay(25);
        Assert.That(game.Inputs.Select(x => x.Action), Is.EqualTo(new[] { FriendlyDailyAction.Space }));
        Assert.That(completed, Is.Empty);
    }

    [Test]
    public void DialogueTextRemovesLettersAndDigitsAndRequiresChinese()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FriendlyDailyGame.CleanDialogueText(" A12 "), Is.Empty);
            Assert.That(FriendlyDailyGame.CleanDialogueText("B7。！"), Is.Empty);
            Assert.That(FriendlyDailyGame.CleanDialogueText(" 找你A聊天2。 "), Is.EqualTo("找你聊天。"));
            Assert.That(FriendlyDailyGame.CleanDialogueText("有Ｇ1礼物９！"), Is.EqualTo("有礼物！"));
        });
    }

    [Test]
    public void DarkBackgroundRejectsLightSurfacesAndIgnoresWhiteGlyphPixels()
    {
        using var dark = new Mat(60, 100, MatType.CV_8UC4, new Scalar(42, 46, 53, 255));
        using var light = new Mat(60, 100, MatType.CV_8UC4, new Scalar(125, 130, 140, 255));
        var text = new Rect(20, 20, 35, 16);
        Cv2.Rectangle(dark, text, new Scalar(217, 250, 255, 255), Cv2.FILLED);
        Cv2.Rectangle(light, text, new Scalar(217, 250, 255, 255), Cv2.FILLED);
        Assert.That(FriendlyDailyGame.HasDarkBackground(dark, text), Is.True);
        Assert.That(FriendlyDailyGame.HasDarkBackground(light, text), Is.False);
    }

    [Test]
    public void OptionsRejectPierAndDuplicateNamesWithoutReordering()
    {
        var gift = Guid.NewGuid();
        var options = FriendlyDailyOptions.Normalize([
            new("云果", Gift: true, GiftTemplateRef: gift), new("码头"),
            new("热贝尔", Chat: true, GiftPage: (FriendlyDailyGiftPage)99, ChatCount: 0), new("云果")
        ]);
        Assert.That(options.Neighbors.Select(row => row.Name), Is.EqualTo(new[] { "云果", "热贝尔" }));
        Assert.That(options.Neighbors.Select(row => row.GiftTemplateRef), Is.EqualTo(new Guid?[] { gift, null }));
        Assert.That(options.Neighbors.Select(row => row.GiftPage), Is.All.Null);
        Assert.That(options.Neighbors.Select(row => row.ChatCount), Is.EqualTo(new[] { 1, 1 }));
    }

    [Test]
    public void OptionsKeepSpecialSelectionsOnlyForNeighborsWithNamedSteps()
    {
        var names = HouseFamilyAutomationCatalog.FamilyNames;
        var options = FriendlyDailyOptions.Normalize(names.Select(name => new FriendlyDailyNeighbor(name, Special: true)));
        Assert.That(options.Neighbors.Select(row => row.Name), Is.EqualTo(names));
        Assert.That(options.Neighbors.Select(row => row.SpecialLabel), Is.EqualTo(new[]
        {
            "好运猜石", "探险", null, null, null, "买帽子", "交通问答", null, "切磋", "玩偶兑换"
        }));
        Assert.That(options.Neighbors.Where(row => row.Special).Select(row => row.Name),
            Is.EqualTo(new[] { "热贝尔", "萨飞里", "多杰郎", "哈佩诺", "蛮蛮", "绵朵莉" }));
    }

    [Test]
    public void KnowledgeQuizNeighborIsNotInHouseFamilyOrStartupReviewAndOnlyKeepsSpecial()
    {
        const string name = "墨尔斯";
        var options = FriendlyDailyOptions.Normalize([
            new("云果", Gift: true), new(name, Chat: true, Gift: true, Special: true, GiftTemplateRef: Guid.NewGuid(),
                GiftPage: FriendlyDailyGiftPage.Consumables, ChatCount: 4), new("热贝尔", Chat: true)
        ]);
        var neighbor = options.Neighbors[1];
        Assert.That(FriendlyDailyNeighbor.Names, Does.Contain(name));
        Assert.That(HouseFamilyAutomationCatalog.FamilyNames, Does.Not.Contain(name));
        Assert.That(neighbor, Is.EqualTo(new FriendlyDailyNeighbor(name, Special: true)));
        Assert.That(neighbor.SupportsChatAndGift, Is.False);
        Assert.That(neighbor.HasImplementedStep, Is.True);
        Assert.That((neighbor with { Special = false, Chat = true, Gift = true }).HasImplementedStep, Is.False);
        Assert.That(new FriendlyDailyRunReport(options.Neighbors).ReviewNames, Is.EqualTo(new[] { "云果", "热贝尔" }));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void ChangingThePersonDoesNotTransferTheSavedGift()
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"friendly-daily-test-{Guid.NewGuid():N}");
        try
        {
            var store = new PortableStore(root);
            var legacyGift = Guid.NewGuid();
            var legacyPath = Path.Combine(store.DataDirectory, "friendly-daily", $"{legacyGift:N}.png");
            var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily", "心瓶.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            File.WriteAllBytes(legacyPath, png);
            store.Write("config/settings.json", new
            {
                FriendlyDaily = new
                {
                    Neighbors = new[] { new { Name = "热贝尔", Navigate = true, Chat = true, Gift = true, GiftTemplateRef = legacyGift } }
                }
            });
            Guid? original;
            Guid? other;
            using (var session = new WorkingSession(store))
            {
                Assert.That(session.FriendlyDailyNavigate, Is.False);
                Assert.That(session.FriendlyDailyReviewEnabled, Is.True);
                Assert.That(session.FriendlyDailyNavigation, Is.EqualTo(new FriendlyDailyNavigationOptions()));
                Assert.That(session.FriendlyDailyNeighbors.Single().Chat, Is.True);
                Assert.That(session.FriendlyDailyNeighbors.Single().ChatCount, Is.EqualTo(1));
                Assert.That(session.FriendlyDailyNeighbors.Single().GiftPage, Is.Null);
                Assert.That(session.FriendlyDailyNeighbors.Single().GiftTemplateRef, Is.EqualTo(legacyGift));
                session.SetSafeMode(false);
                session.SetModuleRunning(ModuleId.FriendlyDaily, true);
                var module = session.GetModule(ModuleId.FriendlyDaily);
                Assert.That(module.IsRunning, Is.False);
                Assert.That(module.Phase, Is.EqualTo("热贝尔：请先选择礼物页数"));
                Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
                    () => session.CaptureFriendlyDailyGiftAsync("热贝尔"))!.Message, Does.Contain("请先选择礼物页数"));
                Assert.That(Assert.Throws<InvalidOperationException>(
                    () => session.SaveFriendlyDailyGift("热贝尔", png))!.Message, Does.Contain("请先选择礼物页数"));
                session.SetFriendlyDailyReviewEnabled(false);
                session.SetFriendlyDailyNavigation(new(1100, 320));
                session.SetFriendlyDailyNavigate(true);
                session.SetFriendlyDailyNeighbors([
                    session.FriendlyDailyNeighbors.Single() with { GiftPage = FriendlyDailyGiftPage.PlantingMaterials, ChatCount = 4 },
                    new("云果", Gift: true, GiftPage: FriendlyDailyGiftPage.Creatures)
                ]);
                Assert.That(session.FriendlyDailyNeighbors[0].GiftTemplateRef, Is.EqualTo(legacyGift));
                Assert.That(File.Exists(legacyPath), Is.True);
                session.SaveFriendlyDailyGift("云果", png);
                original = session.FriendlyDailyNeighbors[0].GiftTemplateRef;
                other = session.FriendlyDailyNeighbors[1].GiftTemplateRef;
                Assert.That(original, Is.Not.EqualTo(other));
                session.SetFriendlyDailyNeighbors([
                    session.FriendlyDailyNeighbors[0] with { Name = "萨飞里" },
                    session.FriendlyDailyNeighbors[1]
                ]);
                Assert.That(File.Exists(session.FriendlyDailyScreenshotPath(original)), Is.False);
                Assert.That(File.Exists(session.FriendlyDailyScreenshotPath(other)), Is.True);
            }
            using (var restored = new WorkingSession(store))
            {
                Assert.That(restored.FriendlyDailyNavigate, Is.True);
                Assert.That(restored.FriendlyDailyReviewEnabled, Is.False);
                Assert.That(restored.FriendlyDailyNavigation, Is.EqualTo(new FriendlyDailyNavigationOptions(1100, 320)));
                Assert.That(restored.FriendlyDailyNeighbors.Select(row => row.Name),
                    Is.EqualTo(new[] { "萨飞里", "云果" }));
                Assert.That(restored.FriendlyDailyNeighbors.Select(row => row.GiftTemplateRef),
                    Is.EqualTo(new Guid?[] { null, other }));
                Assert.That(restored.FriendlyDailyNeighbors[1].GiftPage, Is.EqualTo(FriendlyDailyGiftPage.Creatures));
                Assert.That(restored.FriendlyDailyNeighbors.Select(row => row.ChatCount), Is.EqualTo(new[] { 4, 1 }));
            }
        }
        finally
        {
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("friendly-daily-test-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void ExpeditionScreenshotsPersistIndependentlyAndRequireAllThree()
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"friendly-daily-test-{Guid.NewGuid():N}");
        try
        {
            var store = new PortableStore(root);
            var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily", "心瓶.png"));
            FriendlyDailyExpeditionScreenshots saved;
            using (var session = new WorkingSession(store))
            {
                session.SetSafeMode(false);
                session.SetFriendlyDailyNeighbors([new("萨飞里", Special: true), new("云果")]);
                Assert.That(session.FriendlyDailyNeighbors[0].ExpeditionScreenshots, Is.EqualTo(default(FriendlyDailyExpeditionScreenshots)));
                Assert.That(() => session.SaveFriendlyDailyExpedition("云果", 1, png), Throws.InvalidOperationException);
                string[] labels = ["补给1", "补给2", "物资"];
                for (var slot = 1; slot <= labels.Length; slot++)
                {
                    session.SetModuleRunning(ModuleId.FriendlyDaily, true);
                    var module = session.GetModule(ModuleId.FriendlyDaily);
                    Assert.That(module.IsRunning, Is.False);
                    Assert.That(module.Phase, Does.StartWith($"萨飞里：请先设置{labels[slot - 1]}截图"));
                    session.SaveFriendlyDailyExpedition("萨飞里", slot, png);
                }
                var old = session.FriendlyDailyNeighbors[0].ExpeditionScreenshots;
                session.SaveFriendlyDailyExpedition("萨飞里", 2, png);
                saved = session.FriendlyDailyNeighbors[0].ExpeditionScreenshots;
                Assert.That(saved, Is.EqualTo(old with { Second = saved.Second }));
                Assert.That(saved.Second, Is.Not.EqualTo(old.Second));
                Assert.That(File.Exists(session.FriendlyDailyScreenshotPath(old.Second)), Is.False);
                Assert.That(session.FriendlyDailyNeighbors[0].GiftTemplateRef, Is.Null);
            }
            using var restored = new WorkingSession(store);
            var row = restored.FriendlyDailyNeighbors[0];
            Assert.That(row.ExpeditionScreenshots, Is.EqualTo(saved));
            Assert.That(Enumerable.Range(1, 3).Select(slot =>
                File.Exists(restored.FriendlyDailyScreenshotPath(saved.Get(slot)))), Is.All.True);
            restored.SetFriendlyDailyNeighbors([row with { ExpeditionScreenshots = saved.With(1, null) },
                restored.FriendlyDailyNeighbors[1]]);
            Assert.That(File.Exists(restored.FriendlyDailyScreenshotPath(saved.First)), Is.False);
            Assert.That(File.Exists(restored.FriendlyDailyScreenshotPath(saved.Second)), Is.True);
            restored.SetFriendlyDailyNeighbors([restored.FriendlyDailyNeighbors[0] with { Name = "热贝尔" },
                restored.FriendlyDailyNeighbors[1]]);
            Assert.That(restored.FriendlyDailyNeighbors[0].ExpeditionScreenshots, Is.EqualTo(default(FriendlyDailyExpeditionScreenshots)));
            Assert.That(File.Exists(restored.FriendlyDailyScreenshotPath(saved.Second)), Is.False);
            Assert.That(File.Exists(restored.FriendlyDailyScreenshotPath(saved.Third)), Is.False);
        }
        finally
        {
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("friendly-daily-test-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestCase(true, false, "正在核查：准备打开地图")]
    [TestCase(false, false, "等待友邻提示（剩余 1 位）")]
    [TestCase(false, true, "热贝尔：设置追踪点")]
    [TestCase(true, false, "等待友邻提示（剩余 1 位）", true)]
    [TestCase(true, true, "墨尔斯：设置追踪点", true)]
    [Apartment(ApartmentState.STA)]
    public void StartupPhaseRespectsReviewAndNavigationSettings(bool reviewEnabled, bool navigate, string expectedPhase,
        bool knowledgeQuizOnly = false)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"friendly-daily-test-{Guid.NewGuid():N}");
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var store = new PortableStore(root);
            store.Write("config/settings.json", new { Target = new WindowIdentity("", $"{Guid.NewGuid():N}.exe", "") });
            using var session = new WorkingSession(store);
            Assert.That(session.FriendlyDailyReviewEnabled, Is.True);
            session.SetSafeMode(false);
            session.SetFriendlyDailyNeighbors(knowledgeQuizOnly ? [new("墨尔斯", Special: true)] : [new("热贝尔", Chat: true)]);
            session.SetFriendlyDailyReviewEnabled(reviewEnabled);
            session.SetFriendlyDailyNavigate(navigate);

            session.SetModuleRunning(ModuleId.FriendlyDaily, true);
            var clock = Stopwatch.StartNew();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => frame.Continue = session.GetModule(ModuleId.FriendlyDaily).Phase == "正在初始化" &&
                clock.Elapsed < TimeSpan.FromSeconds(8);
            timer.Start();
            try
            {
                Dispatcher.PushFrame(frame);
                Assert.That(session.GetModule(ModuleId.FriendlyDaily).Phase, Is.EqualTo(expectedPhase));
            }
            finally
            {
                timer.Stop();
                session.SetModuleRunning(ModuleId.FriendlyDaily, false);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("friendly-daily-test-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }
    }

    private enum Scene
    {
        Prompt, Reopen, PreludeTransition, Prelude, Heart, Menu, Dialogue, GiftIntro, GiftPage, Gift, Submit, Acknowledge,
        AfterPrelude, LingeringPreludePrompt, UnrecognizedPrelude, ReturnedPreludePrompt, DollIntro, DollExchange,
        StoneResult, StoneReveal, StoneFinish, TrafficQuizIntro, TrafficQuiz, ExpeditionIntro, Expedition,
        KnowledgeQuizIntro, KnowledgeQuiz, KnowledgeQuizFinish
    }
    private readonly record struct Input(Scene At, string Name, FriendlyDailyAction Action, FriendlyDailyPoint Point, long Time);

    private sealed class Game(string[] names) : IFriendlyDailyGame
    {
        private const int DialogueOpeningChecks = 3;
        private readonly object gate = new();
        private long sequence;
        private int index;
        private int promptReads;
        private int reopenSpaces;
        private int preludeSpaces;
        private int unrecognizedPreludeReturns;
        private int menuSpaces;
        private int menuReads;
        private int spaces;
        private int pageClicks;
        private int giftChecks;
        private int dialogueChecks;
        private int dialogueSpaces;
        private int stoneResultClicks;
        private int stoneRevealClicks;
        private int stoneRevealSpaces;
        private int expeditionSlot = 1;
        private int expeditionCloseSearches;
        private int knowledgeQuizStep;
        private int knowledgeQuizSpaces;
        private int knowledgeQuizAnswerClicks;
        private bool rejectedStoneResultClick;
        private bool rejectedStoneRevealClick;
        private int houseEntryPresses;
        private bool preludeRetryRejected;
        private Scene scene;
        public bool GiftMenu { get; init; }
        public string? SpecialMenuText { get; init; }
        public bool SpecialMenuOpensDialogue { get; init; }
        public bool ShowSpecialDialogueChoices { get; init; }
        public Func<int, IReadOnlyList<FriendlyDailyText>>? TrafficQuizAnswers { get; init; }
        public bool KeepKnowledgeQuizPromptVisible { get; init; }
        public bool SuppressKnowledgeQuizPromptReturn { get; init; }
        public int? KnowledgeQuizPromptReturnsAfterAnswers { get; init; }
        public bool RejectSecondKnowledgeQuizClickOnce { get; init; }
        public bool KnowledgeQuizClickRejected { get; private set; }
        public Func<int, bool>? IsExpeditionScreenshotVisible { get; init; }
        public Func<CapturedFrame, bool>? IsDollCardMissing { get; init; }
        public Func<bool>? IsStoneMissing { get; init; }
        public bool RejectSecondStoneClickOnce { get; init; }
        public bool StoneRevealBeforeResult { get; init; }
        public bool KeepStonePromptVisible { get; init; }
        public bool SuppressStonePromptReturn { get; init; }
        public bool StonePromptReturnsAfterFirstClick { get; init; }
        public bool GiftPresent { get; init; }
        public bool GiftInitiallyVisible { get; init; }
        public int GiftListSpacesRequired { get; init; }
        public bool WrongPrompt { get; init; }
        public IReadOnlyDictionary<int, string[]> PromptLeadIns { get; init; } = new Dictionary<int, string[]>();
        public bool DialogueNeverOpens { get; init; }
        public bool DialogueNeverCloses { get; init; }
        public int PreludeSpacesRequired { get; init; }
        public bool KeepPreludePromptVisible { get; init; }
        public bool PauseAfterPrelude { get; init; }
        public bool ShowHeartAfterPrelude { get; init; }
        public bool EchoSecondPreludePromptInDialogue { get; init; }
        public bool RejectFirstPreludeRetry { get; init; }
        public int UnrecognizedPreludeReturns { get; init; }
        public bool ShowHeartOnLastPromptReturn { get; init; }
        public bool HideHeartText { get; init; }
        public int ReopenSpacesRequired { get; init; }
        public int MenuSpacesRequired { get; init; }
        public int GiftMenuDelayFrames { get; init; }
        public int DialogueSpacesRequired { get; init; }
        public Action? OnInput { get; init; }
        public Func<Scene, bool>? ShowDialogueMarker { get; init; }
        public bool HideMenuSpaceMarker { get; init; }
        public Func<int, bool>? IsPromptVisible { get; init; }
        public Func<bool>? IsSecondPreludePromptVisible { get; init; }
        public Func<CapturedFrame, CapturedFrame>? AdjustFrame { get; init; }
        public Func<CapturedFrame, bool>? IsNavigationSpaceVisible { get; init; }
        public Func<bool>? SendNavigationSpace { get; init; }
        public Func<bool>? SendChatMenuClick { get; init; }
        public bool HasHouseEntrance { get; init; }
        public string? HouseDoorPrompt { get; init; }
        public int HouseEntryPressesRequired { get; init; } = 1;
        public Func<bool>? IsIndoorNeighborVisible { get; init; }
        public int HouseEntryCount { get; private set; }
        public long StableSince { get; private set; }
        public long FirstGiftSearchAt { get; private set; }
        public long GiftListMarkerSeenAt { get; private set; }
        public ConcurrentQueue<Input> Inputs { get; } = [];
        public ConcurrentDictionary<Scene, long> FirstPreludeText { get; } = new();
        public ConcurrentQueue<(Scene At, long FrameTime)> HeartSearches { get; } = [];
        public ConcurrentQueue<long> DollCardSearches { get; } = [];
        public ConcurrentQueue<long> StoneMissingSearches { get; } = [];
        public ConcurrentQueue<long> StoneResultSearches { get; } = [];
        public ConcurrentQueue<long> StoneRevealSearches { get; } = [];
        public int StoneIntroPromptReads { get; private set; }
        public int StoneFinishPromptReads { get; private set; }
        internal static FriendlyDailyPoint StoneRevealPoint => new(991, 651);
        internal static FriendlyDailyPoint SpecialDialogueTop => new(1450, 300);
        public int TrafficQuizReads { get; private set; }
        public ConcurrentQueue<(int Slot, long FrameTime, bool Visible)> ExpeditionSearches { get; } = [];
        public ConcurrentQueue<(int Step, long Time, bool Visible)> KnowledgeQuizReads { get; } = [];

        public CapturedFrame LatestFrame
        {
            get
            {
                lock (gate)
                {
                    var frame = new CapturedFrame(++sequence, (int)scene, index, ReadOnlyMemory<byte>.Empty)
                    {
                        CapturedContentTimestamp = Stopwatch.GetTimestamp()
                    };
                    return AdjustFrame?.Invoke(frame) ?? frame;
                }
            }
        }

        public IReadOnlyList<FriendlyDailyText> ReadText(CapturedFrame frame, bool prompt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if ((Scene)frame.Width == Scene.PreludeTransition)
                return prompt && KeepPreludePromptVisible ? [new(names[frame.Height], 0, default)] : [];
            if (prompt)
            {
                if ((Scene)frame.Width == Scene.DollIntro && names[frame.Height] == "热贝尔")
                {
                    StoneIntroPromptReads++;
                    return [new(names[frame.Height], 660, new(1420, 660))];
                }
                if ((Scene)frame.Width == Scene.StoneFinish)
                {
                    return ++StoneFinishPromptReads >= 3 && !SuppressStonePromptReturn || KeepStonePromptVisible
                        ? [new(names[frame.Height], 660, new(1420, 660))] : [];
                }
                if (KeepStonePromptVisible && (Scene)frame.Width is Scene.DollExchange or Scene.StoneResult or
                    Scene.StoneReveal or Scene.Dialogue)
                    return [new(names[frame.Height], 660, new(1420, 660))];
                if ((Scene)frame.Width is Scene.KnowledgeQuiz or Scene.KnowledgeQuizFinish)
                    return KeepKnowledgeQuizPromptVisible || ((Scene)frame.Width == Scene.KnowledgeQuizFinish
                        ? knowledgeQuizSpaces >= 2 && !SuppressKnowledgeQuizPromptReturn
                        : knowledgeQuizStep == KnowledgeQuizPromptReturnsAfterAnswers && knowledgeQuizSpaces >= 1)
                        ? [new(names[frame.Height], 660, new(1420, 660))] : [];
                if ((Scene)frame.Width is Scene.LingeringPreludePrompt or Scene.ReturnedPreludePrompt)
                    return [new(names[frame.Height], 0, default)];
                if ((Scene)frame.Width == Scene.UnrecognizedPrelude)
                    return [new("绵朵", 0, default), new("热贝尔", 20, default)];
                if (KeepPreludePromptVisible && (Scene)frame.Width is Scene.Prelude or Scene.Heart)
                    return [new(names[frame.Height], 0, default)];
                if ((Scene)frame.Width == Scene.AfterPrelude)
                    return IsSecondPreludePromptVisible?.Invoke() == true ? [new(names[frame.Height], 0, default)] : [];
                if ((Scene)frame.Width != Scene.Prompt)
                    return [];
                if (WrongPrompt)
                    return [new("热贝", 0, default), new("绵朵莉", 20, default)];
                lock (gate)
                {
                    if (IsPromptVisible?.Invoke(frame.Height) == false)
                        return [];
                    if (HasHouseEntrance && frame.Height == 0)
                    {
                        if (HouseEntryCount == 0)
                            return [new(names[0], 0, default), new(HouseDoorPrompt ?? $"进入{names[0]}的家", 15, default)];
                        return IsIndoorNeighborVisible?.Invoke() == false
                            ? [] : [new(names[0], 0, default)];
                    }
                    var name = PromptLeadIns.TryGetValue(frame.Height, out var leadIns) &&
                               promptReads < leadIns.Length ? leadIns[promptReads++] : names[frame.Height];
                    return name.Length > 0 ? [new(name, 0, default)] : [];
                }
            }

            var at = (Scene)frame.Width;
            if (ShowSpecialDialogueChoices)
            {
                FriendlyDailyText[] choices = [new("下面", 350, new(1350, 350)), new("继续", 300, SpecialDialogueTop)];
                if (at is Scene.KnowledgeQuiz or Scene.KnowledgeQuizFinish)
                {
                    var title = new FriendlyDailyText("猜猜它是谁？", 210, new(1540, 225));
                    return knowledgeQuizSpaces == 0 ? [title, .. choices] : [title];
                }
                if (at == Scene.DollIntro ||
                    (at is Scene.DollExchange or Scene.StoneResult or Scene.StoneReveal &&
                     Inputs.Count(input => input.At == at && input.Point == SpecialDialogueTop) <=
                     Inputs.Count(input => input.At == at && input.Point == new FriendlyDailyPoint(150, 250))))
                    return choices;
            }
            if (at is Scene.Prelude or Scene.Heart)
                FirstPreludeText.TryAdd(at, Stopwatch.GetTimestamp());
            return at switch
            {
                Scene.Prelude => [new("下面", 350, new(1350, 350)), new("上面", 180, new(1450, 180))],
                Scene.AfterPrelude when EchoSecondPreludePromptInDialogue
                    => [new(names[frame.Height], 658, new(1415, 670))],
                Scene.Heart when !HideHeartText => [new("选项", 180, new(1450, 180))],
                Scene.Menu when menuSpaces < MenuSpacesRequired => [],
                Scene.Menu when SpecialMenuText is { } option
                    => [new("聊", 200, new(1420, 200)), new(option, 260, new(1420, 260))],
                Scene.KnowledgeQuizIntro => [new("欢迎", 300, new(1420, 300))],
                Scene.Menu when names[frame.Height] == "墨尔斯" => [new("再见", 340, new(1510, 340)),
                    new("墨尔斯", 660, new(1420, 660)), new("上面", 200, new(1420, 200))],
                Scene.Menu when GiftMenu && menuReads++ >= GiftMenuDelayFrames
                    => [new("聊", 200, new(1420, 200)), new("礼", 240, new(1420, 240))],
                Scene.Menu => [new("聊", 300, new(1340, 300)), new("聊", 200, new(1420, 200))],
                Scene.Dialogue when dialogueSpaces < DialogueSpacesRequired => [],
                Scene.Dialogue => [new("下面", 350, new(1350, 350)), new("继续", 210, new(1450, 210))],
                Scene.StoneFinish => [new(names[frame.Height], 300, new(1450, 300))],
                _ => []
            };
        }

        public FriendlyDailyPoint? Find(CapturedFrame frame, FriendlyDailyImage image, string neighbor,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (image == FriendlyDailyImage.Heart)
                {
                    var at = (Scene)frame.Width;
                    HeartSearches.Enqueue((at, frame.CapturedContentTimestamp));
                    return at == Scene.Heart || (at == Scene.AfterPrelude && ShowHeartAfterPrelude) ||
                        (at == Scene.ReturnedPreludePrompt && ShowHeartOnLastPromptReturn &&
                         unrecognizedPreludeReturns == UnrecognizedPreludeReturns)
                        ? new(1250, 500) : null;
                }
                if (image == FriendlyDailyImage.Dialogue)
                {
                    var at = (Scene)frame.Width;
                    var visible = ShowDialogueMarker?.Invoke(at) == true || (at switch
                    {
                        Scene.Dialogue => !DialogueNeverOpens && ++dialogueChecks >= DialogueOpeningChecks,
                        Scene.Reopen or Scene.PreludeTransition or Scene.LingeringPreludePrompt or
                            Scene.UnrecognizedPrelude or Scene.GiftIntro or Scene.DollIntro or Scene.TrafficQuizIntro or
                            Scene.ExpeditionIntro or Scene.KnowledgeQuizIntro or Scene.KnowledgeQuiz => true,
                        Scene.KnowledgeQuizFinish => knowledgeQuizSpaces < 2,
                        Scene.Menu => !HideMenuSpaceMarker && menuSpaces < MenuSpacesRequired,
                        _ => false
                    });
                    return visible ? new(1350, 810) : null;
                }
                if (image == FriendlyDailyImage.GiftListClose)
                {
                    if ((Scene)frame.Width != Scene.GiftPage)
                        return null;
                    GiftListMarkerSeenAt = frame.CapturedContentTimestamp;
                    return new(1835, 45);
                }
                if (image == FriendlyDailyImage.NavigationSpace)
                    return IsNavigationSpaceVisible?.Invoke(frame) == true ? new(1840, 757) : null;
                if (image == FriendlyDailyImage.DollExchangeClose)
                {
                    if ((Scene)frame.Width == Scene.Expedition)
                        return ++expeditionCloseSearches == 1 ? new(1832, 35) : new(1842, 45);
                    return (Scene)frame.Width == Scene.DollExchange ? new(1832, 35) : null;
                }
                if (image == FriendlyDailyImage.DollCardMissing)
                {
                    DollCardSearches.Enqueue(frame.CapturedContentTimestamp);
                    return IsDollCardMissing?.Invoke(frame) == true ? new(180, 250) : null;
                }
                if (image == FriendlyDailyImage.StoneMissing)
                {
                    StoneMissingSearches.Enqueue(frame.CapturedContentTimestamp);
                    return IsStoneMissing?.Invoke() == true ? new(150, 240) : null;
                }
                if (image == FriendlyDailyImage.StoneResult)
                {
                    StoneResultSearches.Enqueue(frame.Sequence);
                    return (Scene)frame.Width == Scene.StoneResult && StoneResultSearches.Count >= 3 && stoneResultClicks == 0
                        ? new(930, 240) : null;
                }
                if (image != FriendlyDailyImage.Gift || !GiftPresent)
                    return null;
                var check = ++giftChecks;
                if (check == 1)
                    FirstGiftSearchAt = frame.CapturedContentTimestamp;
                if (check == (GiftInitiallyVisible ? 1 : 4))
                    StableSince = frame.CapturedContentTimestamp;
                return !GiftInitiallyVisible && check is 1 or 3 ? null : new(1440, 250);
            }
        }

        public IReadOnlyList<FriendlyDailyText> ReadTrafficQuizAnswers(CapturedFrame frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return (Scene)frame.Width == Scene.TrafficQuiz && TrafficQuizAnswers is { } answers
                ? answers(++TrafficQuizReads) : [];
        }

        public bool HasKnowledgeQuizQuestion(CapturedFrame frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var visible = (Scene)frame.Width == Scene.KnowledgeQuiz && knowledgeQuizSpaces > 0;
            KnowledgeQuizReads.Enqueue((knowledgeQuizStep, frame.CapturedContentTimestamp, visible));
            return visible;
        }

        public FriendlyDailyPoint? FindStoneRevealText(CapturedFrame frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StoneRevealSearches.Enqueue(frame.Sequence);
            return (Scene)frame.Width == Scene.StoneReveal && stoneRevealSpaces > 0 ||
                (Scene)frame.Width == Scene.StoneResult && StoneRevealBeforeResult ? StoneRevealPoint : null;
        }

        public FriendlyDailyPoint? FindExpeditionScreenshot(CapturedFrame frame, int slot, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var visible = (Scene)frame.Width == Scene.Expedition && expeditionSlot == slot &&
                    IsExpeditionScreenshotVisible?.Invoke(slot) == true;
                ExpeditionSearches.Enqueue((slot, frame.CapturedContentTimestamp, visible));
                return visible ? ExpeditionPoint(slot) : null;
            }
        }

        internal static FriendlyDailyPoint ExpeditionPoint(int slot) => new(260, 200 * slot);

        public Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                if ((Scene)frame.Width != scene || frame.Height != index)
                    return Task.FromResult(false);
                if (scene == Scene.Prompt && action == FriendlyDailyAction.Space && SendNavigationSpace?.Invoke() == false)
                    return Task.FromResult(false);
                if (scene == Scene.Menu && action == FriendlyDailyAction.Click && point.Y == 200 &&
                    SendChatMenuClick?.Invoke() == false)
                    return Task.FromResult(false);
                if (scene == Scene.StoneResult && action == FriendlyDailyAction.Click &&
                    point == new FriendlyDailyPoint(930, 240) && stoneResultClicks == 1 &&
                    RejectSecondStoneClickOnce && !rejectedStoneResultClick)
                {
                    rejectedStoneResultClick = true;
                    return Task.FromResult(false);
                }
                if (scene is Scene.StoneResult or Scene.StoneReveal && action == FriendlyDailyAction.Click &&
                    point == StoneRevealPoint && stoneRevealClicks == 1 &&
                    RejectSecondStoneClickOnce && !rejectedStoneRevealClick)
                {
                    rejectedStoneRevealClick = true;
                    return Task.FromResult(false);
                }
                if (scene == Scene.AfterPrelude && action == FriendlyDailyAction.Interact &&
                    RejectFirstPreludeRetry && !preludeRetryRejected)
                {
                    preludeRetryRejected = true;
                    return Task.FromResult(false);
                }
                var knowledgeQuizAnswer = scene == Scene.KnowledgeQuiz && action == FriendlyDailyAction.Click &&
                    point != SpecialDialogueTop;
                if (knowledgeQuizAnswer && knowledgeQuizAnswerClicks == 1 &&
                    RejectSecondKnowledgeQuizClickOnce && !KnowledgeQuizClickRejected)
                {
                    KnowledgeQuizClickRejected = true;
                    return Task.FromResult(false);
                }
                Inputs.Enqueue(new(scene, names[index], action, point, Stopwatch.GetTimestamp()));
                if (HasHouseEntrance && index == 0 && HouseEntryCount == 0 &&
                    scene == Scene.Prompt && action == FriendlyDailyAction.Interact)
                {
                    if (++houseEntryPresses >= HouseEntryPressesRequired)
                        HouseEntryCount++;
                    OnInput?.Invoke();
                    return Task.FromResult(true);
                }
                if (scene == Scene.Menu && action == FriendlyDailyAction.Space)
                    menuSpaces++;
                if (scene == Scene.Dialogue && action == FriendlyDailyAction.Space)
                    dialogueSpaces++;
                if (scene == Scene.StoneReveal && action == FriendlyDailyAction.Space)
                    stoneRevealSpaces++;
                if (scene is Scene.KnowledgeQuiz or Scene.KnowledgeQuizFinish &&
                    (action == FriendlyDailyAction.Space || (action == FriendlyDailyAction.Click && point == SpecialDialogueTop)))
                    knowledgeQuizSpaces++;
                if (knowledgeQuizAnswer)
                {
                    knowledgeQuizSpaces = 0;
                    if (++knowledgeQuizAnswerClicks == 3)
                    {
                        knowledgeQuizAnswerClicks = 0;
                        knowledgeQuizStep++;
                    }
                }
                if (scene == Scene.Expedition && action == FriendlyDailyAction.Click && point == new FriendlyDailyPoint(1140, 825))
                    expeditionSlot++;
                scene = (scene, action) switch
                {
                    (Scene.Reopen, FriendlyDailyAction.Space) when ++reopenSpaces == ReopenSpacesRequired => Scene.Prompt,
                    (Scene.Prompt, FriendlyDailyAction.Interact) when UnrecognizedPreludeReturns > 0 =>
                        SetPreludeScene(Scene.LingeringPreludePrompt),
                    (Scene.Prompt, FriendlyDailyAction.Interact) when names[index] == "墨尔斯" => Scene.KnowledgeQuizIntro,
                    (Scene.LingeringPreludePrompt, FriendlyDailyAction.Space) when ++preludeSpaces == 3 =>
                        SetPreludeScene(Scene.UnrecognizedPrelude),
                    (Scene.UnrecognizedPrelude, FriendlyDailyAction.Space) when ++preludeSpaces == 5 =>
                        ReturnUnrecognizedPreludePrompt(),
                    (Scene.ReturnedPreludePrompt, FriendlyDailyAction.Interact) =>
                        unrecognizedPreludeReturns < UnrecognizedPreludeReturns
                            ? SetPreludeScene(Scene.LingeringPreludePrompt) : Scene.Heart,
                    (Scene.ReturnedPreludePrompt, FriendlyDailyAction.Click) when ShowHeartOnLastPromptReturn &&
                        unrecognizedPreludeReturns == UnrecognizedPreludeReturns => Scene.Menu,
                    (Scene.Prompt, FriendlyDailyAction.Interact) when PreludeSpacesRequired > 0 => Scene.PreludeTransition,
                    (Scene.Prompt, FriendlyDailyAction.Interact) => Scene.Prelude,
                    (Scene.PreludeTransition, FriendlyDailyAction.Space) when ++preludeSpaces == PreludeSpacesRequired
                        => Scene.Prelude,
                    (Scene.Prelude, FriendlyDailyAction.Click) => PauseAfterPrelude ? Scene.AfterPrelude : Scene.Heart,
                    (Scene.AfterPrelude, FriendlyDailyAction.Interact) => Scene.Heart,
                    (Scene.AfterPrelude, FriendlyDailyAction.Click) when ShowHeartAfterPrelude => Scene.Menu,
                    (Scene.Heart, FriendlyDailyAction.Click) => Scene.Menu,
                    (Scene.KnowledgeQuizIntro, FriendlyDailyAction.Space) => Scene.Menu,
                    (Scene.Menu, FriendlyDailyAction.Click) when names[index] == "墨尔斯" =>
                        point.Y == 260 ? Scene.KnowledgeQuiz : Scene.Dialogue,
                    (Scene.KnowledgeQuiz, FriendlyDailyAction.Click) when knowledgeQuizStep == 3 => Scene.KnowledgeQuizFinish,
                    (Scene.Menu, FriendlyDailyAction.Click) when point.Y == 240 =>
                        GiftListSpacesRequired == 0 ? Scene.GiftPage : Scene.GiftIntro,
                    (Scene.Menu, FriendlyDailyAction.Click) when point.Y == 260 && TrafficQuizAnswers is not null =>
                        Scene.TrafficQuizIntro,
                    (Scene.Menu, FriendlyDailyAction.Click) when point.Y == 260 && IsExpeditionScreenshotVisible is not null =>
                        Scene.ExpeditionIntro,
                    (Scene.Menu, FriendlyDailyAction.Click) when point.Y == 260 && !SpecialMenuOpensDialogue => Scene.DollIntro,
                    (Scene.Menu, FriendlyDailyAction.Click) => Scene.Dialogue,
                    (Scene.DollIntro, FriendlyDailyAction.Space) => Scene.DollExchange,
                    (Scene.DollIntro, FriendlyDailyAction.Click) when point == SpecialDialogueTop => Scene.DollExchange,
                    (Scene.DollExchange, FriendlyDailyAction.Click) when point.X == 1832 => CompleteDialogue(),
                    (Scene.DollExchange, FriendlyDailyAction.Click) when point.X == 1738 => Scene.Dialogue,
                    (Scene.DollExchange, FriendlyDailyAction.Click) when StonePromptReturnsAfterFirstClick &&
                        point == new FriendlyDailyPoint(150, 250) => Scene.StoneFinish,
                    (Scene.DollExchange, FriendlyDailyAction.Click) when point == new FriendlyDailyPoint(770, 615) => Scene.StoneResult,
                    (Scene.StoneResult, FriendlyDailyAction.Click) when point == new FriendlyDailyPoint(930, 240) &&
                        ++stoneResultClicks == 3 => Scene.StoneReveal,
                    (Scene.StoneResult or Scene.StoneReveal, FriendlyDailyAction.Click) when point == StoneRevealPoint &&
                        ++stoneRevealClicks == 3 => Scene.Dialogue,
                    (Scene.TrafficQuizIntro, FriendlyDailyAction.Space) => Scene.TrafficQuiz,
                    (Scene.TrafficQuiz, FriendlyDailyAction.Click) when point == new FriendlyDailyPoint(1560, 830) => Scene.Dialogue,
                    (Scene.ExpeditionIntro, FriendlyDailyAction.Space) => Scene.Expedition,
                    (Scene.Expedition, FriendlyDailyAction.Click) when point == new FriendlyDailyPoint(1700, 980) ||
                        point == new FriendlyDailyPoint(1842, 45) => Scene.Dialogue,
                    (Scene.GiftIntro, FriendlyDailyAction.Space) when ++spaces >= GiftListSpacesRequired => Scene.GiftPage,
                    (Scene.GiftPage, FriendlyDailyAction.Click) when ++pageClicks == 2 => Scene.Gift,
                    (Scene.Gift, FriendlyDailyAction.Click) => Scene.Submit,
                    (Scene.Submit, FriendlyDailyAction.Click) => Scene.Acknowledge,
                    (Scene.Acknowledge, FriendlyDailyAction.Space) => Scene.Dialogue,
                    (Scene.Dialogue, FriendlyDailyAction.Click) when stoneRevealClicks == 3 => Scene.StoneFinish,
                    (Scene.Dialogue, FriendlyDailyAction.Click) when !DialogueNeverCloses => CompleteDialogue(),
                    _ => scene
                };
                OnInput?.Invoke();
                return Task.FromResult(true);
            }
        }

        private Scene SetPreludeScene(Scene next)
        {
            preludeSpaces = 0;
            return next;
        }

        private Scene ReturnUnrecognizedPreludePrompt()
        {
            unrecognizedPreludeReturns++;
            return Scene.ReturnedPreludePrompt;
        }

        private Scene CompleteDialogue()
        {
            index++;
            promptReads = 0;
            reopenSpaces = 0;
            menuSpaces = 0;
            menuReads = 0;
            spaces = 0;
            pageClicks = 0;
            dialogueChecks = 0;
            dialogueSpaces = 0;
            return ReopenSpacesRequired > 0 && index < names.Length && names[index] == names[index - 1]
                ? Scene.Reopen : Scene.Prompt;
        }
    }
}
