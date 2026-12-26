using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Storage;

[TestFixture]
public sealed class FriendlyDailyTests
{
    private static readonly FriendlyDailyTiming Fast = new()
    {
        GiftPreludeTimeout = TimeSpan.FromSeconds(2),
        PreludeHeartDelay = TimeSpan.FromMilliseconds(20),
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
        using var worker = new FriendlyDailyWorker(game, _ => { }, logs.Enqueue, Fast,
            neighborCompleted: name => logs.Enqueue($"{name}：整位完成"));

        var summary = await worker.RunAsync([
            new("热贝尔", Chat: true, Gift: true, Special: true),
            new("伊佐奇", Special: true),
            new("云果", Chat: true)
        ], CancellationToken.None, navigate: true);

        Assert.Multiple(() =>
        {
            Assert.That(summary, Is.EqualTo("已处理 2 位友邻，跳过 1 位"));
            Assert.That(logs.Where(message => message.Contains("尚未实现的")),
                Is.EqualTo(new[] { "热贝尔：已跳过尚未实现的「好运猜石」" }));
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
        });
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
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add);
        var summary = await worker.RunAsync([
            new("热贝尔", Chat: true, Gift: true),
            new("多杰郎", Chat: true),
            new("云果", Chat: true, Gift: true, GiftPage: FriendlyDailyGiftPage.Consumables),
            new("鹤玉", Chat: true, Gift: true),
            new("蛮蛮", Chat: true)
        ], ct.Token, review: new Dictionary<string, FriendlyDailyChecks>
        {
            ["热贝尔"] = new(true, true),
            ["多杰郎"] = new(true, false),
            ["云果"] = new(true, false),
            ["鹤玉"] = new(false, true)
        });

        Assert.That(summary, Does.Contain("核查已完成 2 位"));
        Assert.That(completed, Is.EqualTo(new[] { "热贝尔", "多杰郎", "云果", "鹤玉", "蛮蛮" }));
        Assert.That(game.Inputs.Where(x => x.Action == FriendlyDailyAction.Interact).Select(x => x.Name),
            Is.EqualTo(new[] { "云果", "鹤玉", "蛮蛮" }));
        Assert.That(game.Inputs.Where(x => x.At == Scene.Menu && x.Action == FriendlyDailyAction.Click)
            .Select(x => (x.Name, x.Point.Y)), Is.EqualTo(new[] { ("云果", 240d), ("鹤玉", 200d), ("蛮蛮", 200d) }));
    }

    [Test]
    public async Task FullyReviewedQueueDoesNotSendInteractionInput()
    {
        var game = new Game([]);
        var completed = new List<string>();
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast, completed.Add);
        await worker.RunAsync([new("热贝尔", Chat: true, Gift: true)], CancellationToken.None,
            navigate: true, review: new Dictionary<string, FriendlyDailyChecks> { ["热贝尔"] = new(true, true) });
        Assert.That(completed, Is.EqualTo(new[] { "热贝尔" }));
        Assert.That(game.Inputs, Is.Empty);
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

    [Test]
    public async Task MissingNameAfterFAllowsRepeatedSpaceWhileReadingPreludeText()
    {
        var game = new Game(["热贝尔"]) { PreludeSpacesRequired = 3 };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { }, Fast);

        var summary = await worker.RunAsync([new("热贝尔", Chat: true)], CancellationToken.None);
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
    public async Task ChatPreludeWaitsForFreshFramesEvenPastTheGiftPreludeTimeout()
    {
        var delay = new FriendlyDailyTiming().PreludeHeartDelay;
        Assert.That(delay, Is.EqualTo(TimeSpan.FromMilliseconds(500)));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var game = new Game(["热贝尔"]);
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { GiftPreludeTimeout = TimeSpan.FromMilliseconds(250), PreludeHeartDelay = delay });

        var summary = await worker.RunAsync([new("热贝尔", Chat: true)], ct.Token);

        Assert.That(summary, Is.EqualTo("已处理 1 位友邻"));
        var searches = game.HeartSearches.ToArray();
        Assert.That(searches.Select(search => search.At), Is.EqualTo(new[] { Scene.Prelude, Scene.Heart }));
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
        var game = new Game(["热贝尔"]) { MenuSpacesRequired = int.MaxValue };
        using var worker = new FriendlyDailyWorker(game, _ => { }, _ => { },
            Fast with { OpenDialogue = TimeSpan.FromMilliseconds(150) });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var error = Assert.ThrowsAsync<TimeoutException>(() =>
            worker.RunAsync([new("热贝尔", Chat: true)], ct.Token));

        Assert.That(error!.Message, Does.Contain("未找到互动菜单的「聊」"));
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
        Assert.That(game.Inputs, Is.Not.Empty);
        Assert.That(game.Inputs.Select(x => x.Action), Is.All.EqualTo(FriendlyDailyAction.Space));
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
        Assert.That(logs, Is.EqualTo(new[] { "热贝尔：闲聊前置匹配到心瓶，已点击右侧（1400, 500）" }));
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
    public async Task CancellationJoinsBothPreludeWatchersBeforeReturning()
    {
        using var ct = new CancellationTokenSource();
        var game = new Game(["云果"]) { WrongPrompt = true, OnInput = ct.Cancel };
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
            new("热贝尔", Chat: true, GiftPage: (FriendlyDailyGiftPage)99), new("云果")
        ]);
        Assert.That(options.Neighbors.Select(row => row.Name), Is.EqualTo(new[] { "云果", "热贝尔" }));
        Assert.That(options.Neighbors.Select(row => row.GiftTemplateRef), Is.EqualTo(new Guid?[] { gift, null }));
        Assert.That(options.Neighbors.Select(row => row.GiftPage), Is.All.Null);
    }

    [Test]
    public void OptionsKeepSpecialSelectionsOnlyForNeighborsWithNamedSteps()
    {
        var names = HouseFamilyAutomationCatalog.FamilyNames;
        var options = FriendlyDailyOptions.Normalize(names.Select(name => new FriendlyDailyNeighbor(name, Special: true)));
        Assert.That(options.Neighbors.Select(row => row.Name), Is.EqualTo(names));
        Assert.That(options.Neighbors.Select(row => row.SpecialLabel), Is.EqualTo(new[]
        {
            "好运猜石", "探险", null, null, null, "买帽子", "交通问答", null, "对决", "玩偶兑换"
        }));
        Assert.That(options.Neighbors.Where(row => row.Special).Select(row => row.Name),
            Is.EqualTo(new[] { "热贝尔", "萨飞里", "多杰郎", "哈佩诺", "蛮蛮", "绵朵莉" }));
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
                Assert.That(session.FriendlyDailyNeighbors.Single().Chat, Is.True);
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
                session.SetFriendlyDailyNavigate(true);
                session.SetFriendlyDailyNeighbors([
                    session.FriendlyDailyNeighbors.Single() with { GiftPage = FriendlyDailyGiftPage.PlantingMaterials },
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
                Assert.That(File.Exists(session.FriendlyDailyGiftPath(original)), Is.False);
                Assert.That(File.Exists(session.FriendlyDailyGiftPath(other)), Is.True);
            }
            using (var restored = new WorkingSession(store))
            {
                Assert.That(restored.FriendlyDailyNavigate, Is.True);
                Assert.That(restored.FriendlyDailyNeighbors.Select(row => row.Name),
                    Is.EqualTo(new[] { "萨飞里", "云果" }));
                Assert.That(restored.FriendlyDailyNeighbors.Select(row => row.GiftTemplateRef),
                    Is.EqualTo(new Guid?[] { null, other }));
                Assert.That(restored.FriendlyDailyNeighbors[1].GiftPage, Is.EqualTo(FriendlyDailyGiftPage.Creatures));
            }
        }
        finally
        {
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("friendly-daily-test-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }
    }

    private enum Scene
    {
        Prompt, Reopen, PreludeTransition, Prelude, Heart, Menu, Dialogue, GiftIntro, GiftPage, Gift, Submit, Acknowledge
    }
    private readonly record struct Input(Scene At, string Name, FriendlyDailyAction Action, FriendlyDailyPoint Point, long Time);

    private sealed class Game(string[] names) : IFriendlyDailyGame
    {
        private const int DialogueOpeningChecks = 3;
        private readonly object gate = new();
        private readonly TaskCompletionSource preludeOcrEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource preludeAdvanced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long sequence;
        private int index;
        private int promptReads;
        private int reopenSpaces;
        private int preludeSpaces;
        private int menuSpaces;
        private int menuReads;
        private int spaces;
        private int pageClicks;
        private int giftChecks;
        private int dialogueChecks;
        private int dialogueSpaces;
        private Scene scene;
        public bool GiftMenu { get; init; }
        public bool GiftPresent { get; init; }
        public bool GiftInitiallyVisible { get; init; }
        public int GiftListSpacesRequired { get; init; }
        public bool WrongPrompt { get; init; }
        public IReadOnlyDictionary<int, string[]> PromptLeadIns { get; init; } = new Dictionary<int, string[]>();
        public bool DialogueNeverOpens { get; init; }
        public int PreludeSpacesRequired { get; init; }
        public int ReopenSpacesRequired { get; init; }
        public int MenuSpacesRequired { get; init; }
        public int GiftMenuDelayFrames { get; init; }
        public int DialogueSpacesRequired { get; init; }
        public Action? OnInput { get; init; }
        public long StableSince { get; private set; }
        public long FirstGiftSearchAt { get; private set; }
        public long GiftListMarkerSeenAt { get; private set; }
        public ConcurrentQueue<Input> Inputs { get; } = [];
        public ConcurrentDictionary<Scene, long> FirstPreludeText { get; } = new();
        public ConcurrentQueue<(Scene At, long FrameTime)> HeartSearches { get; } = [];

        public CapturedFrame LatestFrame
        {
            get
            {
                lock (gate)
                    return new(++sequence, (int)scene, index, ReadOnlyMemory<byte>.Empty)
                    {
                        CapturedContentTimestamp = Stopwatch.GetTimestamp()
                    };
            }
        }

        public IReadOnlyList<FriendlyDailyText> ReadText(CapturedFrame frame, bool prompt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if ((Scene)frame.Width == Scene.PreludeTransition)
            {
                // Keep the first body OCR in progress while the prompt watcher sends its taps.
                if (prompt)
                    preludeOcrEntered.Task.Wait(ct);
                else
                {
                    preludeOcrEntered.TrySetResult();
                    preludeAdvanced.Task.Wait(ct);
                }
                return [];
            }
            if (prompt)
            {
                if ((Scene)frame.Width != Scene.Prompt)
                    return [];
                if (WrongPrompt)
                    return [new("热贝", 0, default), new("绵朵莉", 20, default)];
                lock (gate)
                {
                    var name = PromptLeadIns.TryGetValue(frame.Height, out var leadIns) &&
                               promptReads < leadIns.Length ? leadIns[promptReads++] : names[frame.Height];
                    return name.Length > 0 ? [new(name, 0, default)] : [];
                }
            }

            var at = (Scene)frame.Width;
            if (at is Scene.Prelude or Scene.Heart)
                FirstPreludeText.TryAdd(at, Stopwatch.GetTimestamp());
            return at switch
            {
                Scene.Prelude => [new("下面", 350, new(1350, 350)), new("上面", 180, new(1450, 180))],
                Scene.Heart => [new("选项", 180, new(1450, 180))],
                Scene.Menu when menuSpaces < MenuSpacesRequired => [],
                Scene.Menu when GiftMenu && menuReads++ >= GiftMenuDelayFrames
                    => [new("聊", 200, new(1420, 200)), new("礼", 240, new(1420, 240))],
                Scene.Menu => [new("聊", 300, new(1340, 300)), new("聊", 200, new(1420, 200))],
                Scene.Dialogue when dialogueSpaces < DialogueSpacesRequired => [],
                Scene.Dialogue => [new("下面", 350, new(1350, 350)), new("继续", 210, new(1450, 210))],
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
                    return at == Scene.Heart ? new(1250, 500) : null;
                }
                if (image == FriendlyDailyImage.Dialogue)
                    return !DialogueNeverOpens && (Scene)frame.Width == Scene.Dialogue &&
                        ++dialogueChecks >= DialogueOpeningChecks
                        ? new(1350, 810) : null;
                if (image == FriendlyDailyImage.GiftListClose)
                {
                    if ((Scene)frame.Width != Scene.GiftPage)
                        return null;
                    GiftListMarkerSeenAt = frame.CapturedContentTimestamp;
                    return new(1835, 45);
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

        public Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                if ((Scene)frame.Width != scene || frame.Height != index)
                    return Task.FromResult(false);
                Inputs.Enqueue(new(scene, names[index], action, point, Stopwatch.GetTimestamp()));
                if (scene == Scene.Menu && action == FriendlyDailyAction.Space)
                    menuSpaces++;
                if (scene == Scene.Dialogue && action == FriendlyDailyAction.Space)
                    dialogueSpaces++;
                scene = (scene, action) switch
                {
                    (Scene.Reopen, FriendlyDailyAction.Space) when ++reopenSpaces == ReopenSpacesRequired => Scene.Prompt,
                    (Scene.Prompt, FriendlyDailyAction.Interact) when PreludeSpacesRequired > 0 => Scene.PreludeTransition,
                    (Scene.Prompt, FriendlyDailyAction.Interact) => Scene.Prelude,
                    (Scene.PreludeTransition, FriendlyDailyAction.Space) when ++preludeSpaces == PreludeSpacesRequired
                        => CompletePreludeTransition(),
                    (Scene.Prelude, FriendlyDailyAction.Click) => Scene.Heart,
                    (Scene.Heart, FriendlyDailyAction.Click) => Scene.Menu,
                    (Scene.Menu, FriendlyDailyAction.Click) when point.Y == 240 =>
                        GiftListSpacesRequired == 0 ? Scene.GiftPage : Scene.GiftIntro,
                    (Scene.Menu, FriendlyDailyAction.Click) => Scene.Dialogue,
                    (Scene.GiftIntro, FriendlyDailyAction.Space) when ++spaces >= GiftListSpacesRequired => Scene.GiftPage,
                    (Scene.GiftPage, FriendlyDailyAction.Click) when ++pageClicks == 2 => Scene.Gift,
                    (Scene.Gift, FriendlyDailyAction.Click) => Scene.Submit,
                    (Scene.Submit, FriendlyDailyAction.Click) => Scene.Acknowledge,
                    (Scene.Acknowledge, FriendlyDailyAction.Space) => Scene.Dialogue,
                    (Scene.Dialogue, FriendlyDailyAction.Click) => CompleteDialogue(),
                    _ => scene
                };
                OnInput?.Invoke();
                return Task.FromResult(true);
            }
        }

        private Scene CompletePreludeTransition()
        {
            preludeAdvanced.TrySetResult();
            return Scene.Prelude;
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
