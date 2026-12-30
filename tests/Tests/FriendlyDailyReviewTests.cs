using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Tests;

[TestFixture]
public sealed class FriendlyDailyReviewTests
{
    private static readonly string[] ConfiguredNames = ["萨飞里", "热贝尔", "云果"];
    private static readonly FriendlyDailyReviewTiming Fast = new()
    {
        EscapeRetry = TimeSpan.FromMilliseconds(5),
        MapOpen = TimeSpan.FromMilliseconds(10),
        MapHintPoll = TimeSpan.FromMilliseconds(5),
        LocationResetSettle = TimeSpan.Zero,
        PortraitConfirmDelay = TimeSpan.FromMilliseconds(10),
        PortraitOpen = TimeSpan.FromMilliseconds(10),
        NameRetry = TimeSpan.FromMilliseconds(10),
        NameConfirmWindow = TimeSpan.FromMilliseconds(250),
        DragSettle = TimeSpan.FromMilliseconds(5),
        CaptureTimeout = TimeSpan.FromSeconds(1)
    };

    [Test]
    public async Task SetsEachWaypointWithTwoButtonClicksAndStartsFromAFreshFrameWithoutAnotherMapPress()
    {
        var readinessChecks = 0;
        var game = new ReviewGame
        {
            EscapeHintOnRead = () => ++readinessChecks % 2 == 0,
            PortraitOnSearch = (_, _) => new(new(620, 940), .97),
            HouseMarkerOnRead = reads => reads == 1
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        var readyFrames = new List<CapturedFrame>();
        for (var neighbor = 0; neighbor < 2; neighbor++)
        {
            var selection = await worker.SetWaypointAsync(ConfiguredNames[neighbor], ct.Token);
            Assert.That(selection.ReadyAt, Is.EqualTo(game.LastFrame.CapturedContentTimestamp));
            Assert.That(selection.RequiresHouseEntry, Is.EqualTo(neighbor == 0));
            readyFrames.Add(game.LastFrame);
        }

        Assert.That(game.Searches, Is.EqualTo(new[] { ConfiguredNames[0], ConfiguredNames[0],
            ConfiguredNames[1], ConfiguredNames[1] }));
        var actions = new[] { FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor, FriendlyDailyAction.Click,
            FriendlyDailyAction.Click, FriendlyDailyAction.Click };
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(actions.Concat(actions)));
        Assert.That(game.EscapeFrames, Has.Count.EqualTo(4));
        Assert.That(game.RightEscapeFrames, Has.Count.EqualTo(2));
        Assert.That(game.HouseMarkerFrames, Has.Count.EqualTo(2));
        Assert.That(game.EscapeFrames[2].Sequence, Is.GreaterThan(readyFrames[0].Sequence));
        for (var neighbor = 0; neighbor < 2; neighbor++)
        {
            var i = neighbor * actions.Length;
            var atCursor = game.Inputs[i + 1];
            var portrait = game.Inputs[i + 2];
            var first = game.Inputs[i + 3];
            var second = game.Inputs[i + 4];
            Assert.That(game.Inputs[i].Frame.Sequence, Is.EqualTo(game.EscapeFrames[2 * neighbor + 1].Sequence));
            Assert.That(atCursor.Frame.Sequence, Is.EqualTo(game.RightEscapeFrames[neighbor].Sequence));
            Assert.That(Stopwatch.GetElapsedTime(game.Inputs[i].Time, atCursor.Time),
                Is.GreaterThanOrEqualTo(Fast.MapOpen));
            Assert.That(game.PortraitFrames[2 * neighbor].CapturedContentTimestamp, Is.GreaterThanOrEqualTo(atCursor.Time));
            Assert.That(portrait.Point, Is.EqualTo(new FriendlyDailyPoint(620, 940)));
            Assert.That(first.Point, Is.EqualTo(new FriendlyDailyPoint(1700, 800)));
            Assert.That(game.HouseMarkerFrames[neighbor].Sequence, Is.EqualTo(first.Frame.Sequence));
            Assert.That(game.HouseMarkerFrames[neighbor].Sequence, Is.GreaterThan(portrait.Frame.Sequence));
            Assert.That(second.Point, Is.EqualTo(first.Point));
            Assert.That(Stopwatch.GetElapsedTime(first.Time, second.Frame.CapturedContentTimestamp),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(800)));
            Assert.That(Stopwatch.GetElapsedTime(portrait.Time, first.Time),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200)));
            Assert.That(readyFrames[neighbor].Sequence, Is.GreaterThan(second.Frame.Sequence));
            Assert.That(Stopwatch.GetElapsedTime(second.Time, readyFrames[neighbor].CapturedContentTimestamp),
                Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200)));
        }
        Assert.That(game.MapOpen, Is.False);
        Assert.That(game.NameFrames, Is.Empty);
        Assert.That(game.MapHintFrames, Is.Not.Empty);
    }

    [Test]
    public async Task RetriesWaypointMapOnceWhenRightEscapeIsStillVisible()
    {
        var game = new ReviewGame
        {
            EscapeAfter = 0,
            OnMap = attempt => attempt == 2,
            PortraitOnSearch = (_, _) => new(new(620, 940), .97)
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.SetWaypointAsync(ConfiguredNames[0], ct.Token);

        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] {
            FriendlyDailyAction.Map, FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor,
            FriendlyDailyAction.Click, FriendlyDailyAction.Click, FriendlyDailyAction.Click
        }));
        Assert.That(game.EscapeFrames, Has.Count.EqualTo(1));
        Assert.That(game.RightEscapeFrames, Has.Count.EqualTo(2));
        for (var i = 0; i < 2; i++)
        {
            var frame = game.RightEscapeFrames[i];
            Assert.That(frame.Sequence, Is.GreaterThan(game.Inputs[i].Frame.Sequence));
            Assert.That(Stopwatch.GetElapsedTime(game.Inputs[i].Time, frame.CapturedContentTimestamp),
                Is.GreaterThanOrEqualTo(Fast.MapOpen));
            Assert.That(game.Inputs[i + 1].Frame.Sequence, Is.EqualTo(frame.Sequence));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StopsWaypointSetupWhenTheOneMapRetryFails(bool rejectRetry)
    {
        var game = new ReviewGame
        {
            EscapeAfter = 0,
            OnMap = _ => false,
            RejectMapAttempt = rejectRetry ? 2 : null
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SetWaypointAsync(ConfiguredNames[0], CancellationToken.None))!.Message,
            Does.Contain(rejectRetry ? "未能补按 M" : "补按 M 后右上角 Esc 仍在"));
        Assert.That(game.Inputs.Select(input => input.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Map, FriendlyDailyAction.Map }));
        Assert.That(game.RightEscapeFrames, Has.Count.EqualTo(rejectRetry ? 1 : 2));
        Assert.That(game.Searches, Is.Empty);
    }

    [Test]
    public async Task ResetAfterHouseVisitUsesTheCurrentFrameAndWaitsForTheGameWithoutOpeningMap()
    {
        var name = ConfiguredNames[0];
        var steps = new List<string>();
        var resets = 0;
        var readinessChecks = 0;
        long transferFinishedAt = 0;
        long leftEscapeFoundAt = 0;
        var game = new ReviewGame
        {
            EscapeHintOnRead = () =>
            {
                steps.Add("核查左上角 Esc");
                if (++readinessChecks != 2)
                    return false;
                leftEscapeFoundAt = Stopwatch.GetTimestamp();
                return true;
            }
        };
        var worker = new FriendlyDailyReviewWorker(game, steps.Add, _ => { }, Fast, (sequence, token) =>
        {
            resets++;
            Assert.That(sequence, Is.EqualTo(game.LastFrame.Sequence));
            Assert.That(game.EscapeFrames, Is.Empty);
            Assert.That(token.IsCancellationRequested, Is.False);
            steps.Add("传送按键已发送");
            transferFinishedAt = Stopwatch.GetTimestamp();
            return Task.CompletedTask;
        });

        await worker.ResetAfterHouseVisitAsync(name, CancellationToken.None);

        Assert.That(resets, Is.EqualTo(1));
        Assert.That(game.EscapeFrames.Select(frame => frame.CapturedContentTimestamp),
            Is.All.GreaterThanOrEqualTo(transferFinishedAt));
        Assert.That(steps, Is.EqualTo(new[]
        {
            $"{name}：家装传送重置位置", "传送按键已发送", $"{name}：家装传送后等待左上角 Esc",
            "核查左上角 Esc", "核查左上角 Esc", $"{name}：已确认左上角 Esc，等待 3 秒", $"{name}：位置重置完成"
        }));
        Assert.That(Stopwatch.GetElapsedTime(leftEscapeFoundAt), Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(2950)));
        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public async Task CancellationAfterHouseVisitEscapeDoesNotReportCompletion()
    {
        var name = ConfiguredNames[0];
        var phases = new List<string>();
        var logs = new List<string>();
        using var ct = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new ReviewGame { EscapeHintOnRead = () => true };
        var worker = new FriendlyDailyReviewWorker(game, phase =>
        {
            phases.Add(phase);
            if (phase == $"{name}：已确认左上角 Esc，等待 3 秒")
                waiting.SetResult();
        }, logs.Add, Fast, (_, _) => Task.CompletedTask);

        var reset = worker.ResetAfterHouseVisitAsync(name, ct.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(reset.IsCompleted, Is.False);
        ct.Cancel();

        Assert.CatchAsync<OperationCanceledException>(
            () => reset.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.That(phases, Does.Not.Contain($"{name}：位置重置完成"));
        Assert.That(logs, Does.Not.Contain($"{name}：位置重置完成"));
        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public void ResetAfterHouseVisitDoesNotReportCompletionWithoutLeftEscape()
    {
        var name = ConfiguredNames[0];
        var phases = new List<string>();
        var game = new ReviewGame { EscapeHintOnRead = () => false };
        var worker = new FriendlyDailyReviewWorker(game, phases.Add, _ => { },
            Fast with { CaptureTimeout = TimeSpan.FromMilliseconds(150) }, (_, _) => Task.CompletedTask);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.ResetAfterHouseVisitAsync(name, CancellationToken.None))!.Message,
            Does.Contain("左上角 Esc 未出现"));
        Assert.That(phases, Is.EqualTo(new[] { $"{name}：家装传送重置位置", $"{name}：家装传送后等待左上角 Esc" }));
        Assert.That(game.RightEscapeFrames, Is.Empty);
        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public void MissingEscapeHintBeforeWaypointMapOpenTimesOutWithoutSendingAnyInput()
    {
        var game = new ReviewGame { EscapeHintOnRead = () => false };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { },
            Fast with { CaptureTimeout = TimeSpan.FromMilliseconds(300) });

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SetWaypointAsync(ConfiguredNames[0], CancellationToken.None))!.Message,
            Does.Contain("左上角 Esc"));
        Assert.That(game.EscapeFrames.Count, Is.GreaterThan(1));
        Assert.That(game.Inputs, Is.Empty);
        Assert.That(game.MapHintFrames, Is.Empty);
    }

    [Test]
    public void CancellingWhileWaitingForWaypointMapReadinessDoesNotPressMap()
    {
        using var ct = new CancellationTokenSource();
        var game = new ReviewGame
        {
            EscapeHintOnRead = () =>
            {
                ct.Cancel();
                return true;
            }
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);

        Assert.CatchAsync<OperationCanceledException>(() => worker.SetWaypointAsync(ConfiguredNames[0], ct.Token));
        Assert.That(game.Inputs, Is.Empty);
    }

    [Test]
    public void MapUnavailableHintMatchesEveryIndividualCharacter()
    {
        foreach (var character in "该服务在当前区域不可用")
            Assert.That(FriendlyDailyGame.MatchesMapUnavailableHint($"!{character}1"), Is.True,
                $"应命中单字 {character}");
        Assert.That(FriendlyDailyGame.MatchesMapUnavailableHint("设置追踪点"), Is.False);
        Assert.That(FriendlyDailyGame.MatchesMapUnavailableHint(""), Is.False);
    }

    [Test]
    public async Task TransientMapHintResetsBeforeAnyClickAndRetriesTheSameNeighbor()
    {
        var name = ConfiguredNames[0];
        var resets = 0;
        var readinessChecks = 0;
        var timing = Fast with { MapOpen = TimeSpan.FromMilliseconds(300) };
        var game = new ReviewGame
        {
            OnMap = attempt => attempt == 2,
            MapHintOnRead = read => read == 2 ? "域" : null,
            EscapeHintOnRead = () => ++readinessChecks is 1 or 3 or 5,
            PortraitOnSearch = (_, _) => new(new(620, 940), .97)
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, timing, (sequence, token) =>
        {
            resets++;
            Assert.That(token, Is.EqualTo(ct.Token));
            Assert.That(sequence, Is.EqualTo(game.MapHintFrames[1].Sequence));
            Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Map }));
            Assert.That(game.RightEscapeFrames, Is.Empty);
            Assert.That(game.MapOpen, Is.False);
            return Task.CompletedTask;
        });

        await worker.SetWaypointAsync(name, ct.Token);

        Assert.That(resets, Is.EqualTo(1));
        Assert.That(Stopwatch.GetElapsedTime(game.Inputs[0].Time, game.MapHintFrames[1].CapturedContentTimestamp),
            Is.LessThan(timing.MapOpen));
        Assert.That(game.Searches, Is.EqualTo(new[] { name, name }));
        Assert.That(game.EscapeFrames, Has.Count.EqualTo(5));
        Assert.That(game.Inputs[1].Frame.Sequence, Is.EqualTo(game.EscapeFrames[^1].Sequence));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] {
            FriendlyDailyAction.Map, FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor,
            FriendlyDailyAction.Click, FriendlyDailyAction.Click, FriendlyDailyAction.Click
        }));
        Assert.That(game.MapOpen, Is.False);
    }

    [Test]
    public void RepeatedMapHintDoesNotTeleportAgainOrClick()
    {
        var resets = 0;
        var game = new ReviewGame { EscapeAfter = 0, OnMap = _ => false, MapHintOnRead = _ => "服" };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast, (_, _) =>
        {
            resets++;
            return Task.CompletedTask;
        });

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SetWaypointAsync(ConfiguredNames[0], CancellationToken.None))!.Message,
            Does.Contain("位置重置后仍提示"));
        Assert.That(resets, Is.EqualTo(1));
        Assert.That(game.Searches, Is.Empty);
        Assert.That(game.Inputs.Select(input => input.Action),
            Is.EqualTo(new[] { FriendlyDailyAction.Map, FriendlyDailyAction.Map }));
    }

    [Test]
    public void CancellingDuringLocationResetDoesNotRetryMap()
    {
        using var ct = new CancellationTokenSource();
        var game = new ReviewGame { EscapeAfter = 0, OnMap = _ => false, MapHintOnRead = _ => "区" };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast, (_, token) =>
        {
            ct.Cancel();
            return Task.FromCanceled(token);
        });

        Assert.CatchAsync<OperationCanceledException>(() => worker.SetWaypointAsync(ConfiguredNames[0], ct.Token));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Map }));
    }

    [Test]
    public void DoesNotRetryMapUntilTheGameIsReady()
    {
        var readinessChecks = 0;
        var game = new ReviewGame
        {
            OnMap = _ => false,
            MapHintOnRead = _ => "用",
            EscapeHintOnRead = () => ++readinessChecks == 1
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { },
            Fast with { CaptureTimeout = TimeSpan.FromMilliseconds(100) }, (_, _) => Task.CompletedTask);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SetWaypointAsync(ConfiguredNames[0], CancellationToken.None))!.Message,
            Does.Contain("未检测到游戏画面恢复"));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Map }));
    }

    [Test]
    public void MissingWaypointPortraitClosesMapWithoutClickingTheWaypointButton()
    {
        var game = new ReviewGame { EscapeAfter = 0, PortraitOnSearch = (_, _) => null };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.SetWaypointAsync(ConfiguredNames[0], CancellationToken.None))!.Message,
            Does.Contain("未设置追踪点"));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] {
            FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor, FriendlyDailyAction.DragLeft,
            FriendlyDailyAction.DragRight, FriendlyDailyAction.Map
        }));
        Assert.That(game.MapOpen, Is.False);
    }

    [Test]
    public void CancellingAfterTheFirstWaypointButtonClickDoesNotSendTheSecond()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clicks = 0;
        var game = new ReviewGame
        {
            EscapeAfter = 0,
            PortraitOnSearch = (_, _) => new(new(620, 940), .97),
            OnInput = action =>
            {
                if (action == FriendlyDailyAction.Click && ++clicks == 2)
                    ct.Cancel();
            }
        };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);

        Assert.CatchAsync<OperationCanceledException>(() => worker.SetWaypointAsync(ConfiguredNames[0], ct.Token));
        Assert.That(game.Inputs.Count(input => input.Point == new FriendlyDailyPoint(1700, 800)), Is.EqualTo(1));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Map), Is.EqualTo(1));
    }

    [Test]
    public async Task ChecksOnlyConfiguredNeighborsInTheirListOrderAndClosesTheMap()
    {
        var game = new ReviewGame { EscapeAfter = 2 };
        var logs = new List<string>();
        var phases = new List<string>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new FriendlyDailyReviewWorker(game, phases.Add, logs.Add, Fast)
            .RunAsync(ConfiguredNames, ct.Token);
        var names = ConfiguredNames;
        var actions = game.Inputs.Select(input => input.Action).ToArray();

        Assert.That(game.Searches.Distinct(), Is.EqualTo(names));
        Assert.That(game.Searches, Is.EqualTo(new[] {
            names[0], names[0], names[0], names[1], names[1], names[2], names[2], names[2]
        }));
        Assert.That(actions, Is.EqualTo(new[] {
            FriendlyDailyAction.Escape, FriendlyDailyAction.Escape, FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor,
            FriendlyDailyAction.DragLeft, FriendlyDailyAction.Click, FriendlyDailyAction.Click,
            FriendlyDailyAction.DragLeft, FriendlyDailyAction.DragRight, FriendlyDailyAction.Map
        }));
        Assert.That(game.MapOpen, Is.False);
        Assert.That(game.LastFrame.Sequence, Is.GreaterThan(game.Inputs[^1].Frame.Sequence));
        Assert.That(game.MapHintFrames, Is.Empty);
        Assert.That(result.Keys, Is.EquivalentTo(names.Take(2)));
        Assert.That(result[names[0]], Is.EqualTo(new FriendlyDailyChecks(true, false)));
        Assert.That(result[names[1]], Is.EqualTo(new FriendlyDailyChecks(false, true)));
        Assert.That(logs, Does.Contain($"{names[0]}：头像匹配 92.0%，参考坐标 (500, 935)，已发送点击"));
        Assert.That(logs, Does.Contain($"{names[2]}：未找到头像，未核查"));
        Assert.That(phases.Where(phase => phase.Contains("第 ")), Is.EqualTo(new[] {
            $"正在核查：第 1/3 位（{names[0]}）",
            $"正在核查：第 2/3 位（{names[1]}）",
            $"正在核查：第 3/3 位（{names[2]}）"
        }));
        var mapClick = game.Inputs.Single(input => input.Action == FriendlyDailyAction.ClickAtCursor);
        Assert.That(Stopwatch.GetElapsedTime(game.Inputs[2].Time, mapClick.Frame.CapturedContentTimestamp),
            Is.GreaterThanOrEqualTo(Fast.MapOpen));
        Assert.That(game.PortraitFrames[0].Sequence, Is.GreaterThan(mapClick.Frame.Sequence));
        Assert.That(game.PortraitFrames[0].CapturedContentTimestamp, Is.GreaterThanOrEqualTo(mapClick.Time));
        Assert.That(logs, Does.Contain("地图准备：已发送原地左键单击"));
        var clicks = game.Inputs.Where(input => input.Action == FriendlyDailyAction.Click).ToArray();
        Assert.That(clicks.Select(click => click.Point), Is.All.EqualTo(new FriendlyDailyPoint(500, 935)));
        Assert.That(game.CheckFrames.Zip(clicks).All(pair =>
            pair.First.Sequence > pair.Second.Frame.Sequence &&
            Stopwatch.GetElapsedTime(pair.Second.Time, pair.First.CapturedContentTimestamp) >= Fast.PortraitOpen), Is.True);
    }

    [Test]
    public void ReportsConfirmedChecksBeforeReviewCanBeCancelled()
    {
        var names = ConfiguredNames.Take(2).ToArray();
        var game = new ReviewGame { EscapeAfter = 0, PortraitOnSearch = (_, _) => new(new(620, 940), .97) };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);
        var report = new FriendlyDailyRunReport(names.Select(name =>
            new FriendlyDailyNeighbor(name, Chat: true, Gift: true)).ToArray());
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync(names, ct.Token, (name, checks) =>
        {
            report.RecordReview(name, checks);
            ct.Cancel();
        }));

        Assert.That(report.GetRows().Select(row => (row.Chat, row.Gift)), Is.EqualTo(new[]
        {
            ("开启 · 核查已完成", "开启 · 未完成"),
            ("开启 · 未完成", "开启 · 未完成")
        }));
    }

    [Test]
    public async Task DoesNotRetryMapClickWhenTheCursorIsOutsideTheGame()
    {
        var name = ConfiguredNames[1];
        var game = new ReviewGame { EscapeAfter = 0, CursorOverGame = false };
        var logs = new List<string>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new FriendlyDailyReviewWorker(game, _ => { }, logs.Add, Fast)
            .RunAsync([name], ct.Token);

        Assert.That(result.Keys, Is.EqualTo(new[] { name }));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] {
            FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor, FriendlyDailyAction.Click, FriendlyDailyAction.Map
        }));
        Assert.That(logs.Any(message => message.Contains("原地左键未发送")), Is.True);
    }

    [Test]
    public async Task RechecksPortraitAfterTheDelayAndClicksItsNewCoordinates()
    {
        var point = new FriendlyDailyPoint(620, 940);
        var game = new ReviewGame
        {
            PortraitOnSearch = (_, count) => count == 1 ? new(new(500, 935), .92) : new(point, .97)
        };
        var logs = new List<string>();
        var timing = Fast with { PortraitConfirmDelay = new FriendlyDailyReviewTiming().PortraitConfirmDelay };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await new FriendlyDailyReviewWorker(game, _ => { }, logs.Add, timing)
            .RunAsync([ConfiguredNames[0]], ct.Token);

        Assert.That(game.PortraitFrames, Has.Count.EqualTo(2));
        var first = game.PortraitFrames[0];
        var confirmed = game.PortraitFrames[1];
        var click = game.Inputs.Single(input => input.Action == FriendlyDailyAction.Click);
        Assert.That(timing.PortraitConfirmDelay, Is.EqualTo(TimeSpan.FromMilliseconds(150)));
        Assert.That(Stopwatch.GetElapsedTime(first.CapturedContentTimestamp, confirmed.CapturedContentTimestamp),
            Is.GreaterThanOrEqualTo(timing.PortraitConfirmDelay));
        Assert.That(confirmed.Sequence, Is.GreaterThan(first.Sequence));
        Assert.That(click.Frame, Is.SameAs(confirmed));
        Assert.That(click.Point, Is.EqualTo(point));
        Assert.That(logs, Does.Contain($"{ConfiguredNames[0]}：头像匹配 97.0%，参考坐标 (620, 940)，已发送点击"));
    }

    [Test]
    public async Task DisappearingPortraitIsNotClickedAndUsesTheExistingDragRetries()
    {
        var first = ConfiguredNames[0];
        var next = ConfiguredNames[1];
        var game = new ReviewGame
        {
            EscapeAfter = 0,
            PortraitOnSearch = (name, count) => name == next || count == 1 ? new(new(500, 935), .92) : null
        };
        var logs = new List<string>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new FriendlyDailyReviewWorker(game, _ => { }, logs.Add, Fast).RunAsync([first, next], ct.Token);

        Assert.That(game.Searches, Is.EqualTo(new[] { first, first, first, first, next, next }));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] {
            FriendlyDailyAction.Map, FriendlyDailyAction.ClickAtCursor, FriendlyDailyAction.DragLeft, FriendlyDailyAction.DragRight,
            FriendlyDailyAction.Click, FriendlyDailyAction.Map
        }));
        Assert.That(result.Keys, Is.EqualTo(new[] { next }));
        Assert.That(logs, Does.Contain($"{first}：头像复核未命中，未点击"));
        Assert.That(logs, Does.Contain($"{first}：未找到头像，未核查"));
    }

    [Test]
    public async Task WaitsForTheRightSideNameAndReadsChecksFromTheConfirmedFrame()
    {
        var name = ConfiguredNames[0];
        var game = new ReviewGame { NameOnRead = (selected, read) => read == 1 ? "鹤玉" : selected };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast).RunAsync([name], ct.Token);

        Assert.That(result[name], Is.EqualTo(new FriendlyDailyChecks(true, false)));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Click), Is.EqualTo(1));
        Assert.That(game.NameFrames, Has.Count.EqualTo(2));
        var first = game.NameFrames[0].Frame;
        var confirmed = game.NameFrames[1].Frame;
        Assert.That(confirmed.Sequence, Is.GreaterThan(first.Sequence));
        Assert.That(Stopwatch.GetElapsedTime(first.CapturedContentTimestamp, confirmed.CapturedContentTimestamp),
            Is.GreaterThanOrEqualTo(Fast.NameRetry));
        Assert.That(game.CheckFrames.Single(), Is.SameAs(confirmed));
    }

    [TestCase("鹤玉", "右侧最后识别为「鹤玉」")]
    [TestCase(null, "未识别到右侧姓名")]
    public async Task LeavesUnconfirmedNeighborUncheckedAndContinues(string? actual, string detail)
    {
        var first = ConfiguredNames[0];
        var next = ConfiguredNames[1];
        var game = new ReviewGame { NameOnRead = (selected, _) => selected == first ? actual : selected };
        var logs = new List<string>();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new FriendlyDailyReviewWorker(game, _ => { }, logs.Add, Fast).RunAsync([first, next], ct.Token);

        Assert.That(result.Keys, Is.EqualTo(new[] { next }));
        Assert.That(result[next], Is.EqualTo(new FriendlyDailyChecks(false, true)));
        Assert.That(game.NameFrames.Count(entry => entry.Selected == first), Is.GreaterThan(1));
        Assert.That(game.CheckFrames.Single(), Is.SameAs(game.NameFrames.Single(entry => entry.Selected == next).Frame));
        Assert.That(logs, Does.Contain($"{first}：{detail}，未核查"));
        Assert.That(game.MapOpen, Is.False);
    }

    [TestCase(5, true)]
    [TestCase(6, false)]
    public async Task EscapeRetryIsCappedAtFiveButSearchesAfterTheLastPress(int revealAfter, bool opens)
    {
        var game = new ReviewGame { EscapeAfter = revealAfter };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        if (opens)
            await worker.RunAsync(ConfiguredNames, ct.Token);
        else
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync(ConfiguredNames, ct.Token))!.Message,
                Does.Contain("按 Esc 5 次"));

        var escapes = game.Inputs.Where(input => input.Action == FriendlyDailyAction.Escape).ToArray();
        Assert.That(escapes.Length, Is.EqualTo(5));
        Assert.That(game.EscapeFrames.Count, Is.EqualTo(6));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.Map), Is.EqualTo(opens ? 2 : 0));
        Assert.That(game.Inputs.Count(input => input.Action == FriendlyDailyAction.ClickAtCursor), Is.EqualTo(opens ? 1 : 0));
        Assert.That(game.EscapeFrames.Skip(1).Zip(escapes).All(pair =>
            Stopwatch.GetElapsedTime(pair.Second.Time, pair.First.CapturedContentTimestamp) >= Fast.EscapeRetry), Is.True);
    }

    [Test]
    public void CancellationDoesNotSendFurtherInput()
    {
        using var ct = new CancellationTokenSource();
        var game = new ReviewGame { OnInput = _ => ct.Cancel() };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);
        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync(ConfiguredNames, ct.Token));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Escape }));
    }

    [Test]
    public void CancellationAfterOpeningMapDoesNotClickOrSearch()
    {
        using var ct = new CancellationTokenSource();
        var game = new ReviewGame { EscapeAfter = 0, OnInput = _ => ct.Cancel() };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { }, Fast);

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunAsync(ConfiguredNames, ct.Token));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Map }));
        Assert.That(game.PortraitFrames, Is.Empty);
    }

    [Test]
    public void ReusedImagesDoNotConsumeEscapeAttempts()
    {
        var game = new ReviewGame { Freeze = true };
        var worker = new FriendlyDailyReviewWorker(game, _ => { }, _ => { },
            Fast with { CaptureTimeout = TimeSpan.FromMilliseconds(70) });
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.RunAsync(ConfiguredNames, CancellationToken.None))!.Message,
            Does.Contain("未取得新的游戏画面"));
        Assert.That(game.Inputs.Select(input => input.Action), Is.EqualTo(new[] { FriendlyDailyAction.Escape }));
    }

    [Test]
    public void PreludeRoutePrioritizesTheWaypointAndUsesOnlyTheRightEscapeHint()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var esc = Cv2.ImRead(Path.Combine(assets, "map-esc.png"));
        using var search = FriendlyDailyReviewGame.CreateEscapeSearch(assets);
        var waypoint = FriendlyDailyWaypointTests.MakeFrame(1920, 1080, (960, 124, 42, true));
        var client = waypoint.ClientAreaInFrame!.Value;
        using var image = new Mat(waypoint.Height, waypoint.Width, MatType.CV_8UC4, Scalar.All(0));
        var pixels = new byte[waypoint.Bgra.Length];

        DrawEscape(20);
        Assert.That(ReadRoute(), Is.EqualTo(FriendlyDailyPreludeRoute.Interact));

        image.SetTo(Scalar.All(0));
        DrawEscape(1840);
        Assert.That(ReadRoute(), Is.EqualTo(FriendlyDailyPreludeRoute.ResetWaypoint));

        Marshal.Copy(waypoint.Bgra.ToArray(), 0, image.Data, pixels.Length);
        DrawEscape(1840);
        Assert.That(ReadRoute(), Is.EqualTo(FriendlyDailyPreludeRoute.ResumeWaypoint));

        void DrawEscape(int x)
        {
            using var corner = new Mat(image, new Rect(client.X + x, client.Y + 12, esc.Width, esc.Height));
            Cv2.CvtColor(esc, corner, ColorConversionCodes.BGR2BGRA);
        }

        FriendlyDailyPreludeRoute ReadRoute()
        {
            Marshal.Copy(image.Data, pixels, 0, pixels.Length);
            return FriendlyDailyReviewGame.ReadPreludeRoute(waypoint with { Bgra = pixels }, search, CancellationToken.None);
        }
    }

    [Test]
    public void KnowledgeQuizWaypointLoadsItsPackagedPortrait()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var portrait = Cv2.ImRead(Path.Combine(assets, "moersi-portrait.png"));
        Assert.That(portrait.Empty(), Is.False);
        using var search = FriendlyDailyReviewGame.CreatePortraitSearch(assets, "墨尔斯");
        using var native = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(190, 110, 65, 255));
        using var crop = new Mat(native, new Rect(555, 915, portrait.Width, portrait.Height));
        Cv2.CvtColor(portrait, crop, ColorConversionCodes.BGR2BGRA);
        var frame = new CapturedFrame(1, native.Width, native.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(0, 0, 1920, 1080)
        };

        var hit = search.Find(native, WindowRegion.FromEdges(44, 875, 1877, 1000), frame, CancellationToken.None);

        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.X, Is.EqualTo(555));
        Assert.That(hit.Value.Y, Is.EqualTo(915));
    }

    [Test]
    public void ReadsOnlyYellowCheckShapesInTheTwoMappedRegions()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var esc = Cv2.ImRead(Path.Combine(assets, "map-esc.png"));
        using var source = Cv2.ImRead(Path.Combine(assets, "map-check.png"));
        Assert.That(esc.Empty() || source.Empty(), Is.False);
        using var mask = new Mat();
        FriendlyDailyReviewGame.ExtractYellow(source, mask);
        Assert.That(Cv2.CountNonZero(mask), Is.InRange(100, 250));

        const int offsetX = 11;
        const int offsetY = 29;
        using var native = new Mat(1080 + offsetY, 1920 + offsetX, MatType.CV_8UC4, new Scalar(190, 110, 65, 255));
        var frame = new CapturedFrame(1, native.Width, native.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(offsetX, offsetY, 1920, 1080)
        };
        using var chat = new Mat(native, new Rect(offsetX + 1645, offsetY + 660, mask.Width, mask.Height));
        using var gift = new Mat(native, new Rect(offsetX + 1648, offsetY + 710, mask.Width, mask.Height));
        using var outside = new Mat(native, new Rect(offsetX + 1648, offsetY + 740, mask.Width, mask.Height));
        var yellow = new Scalar(95, 240, 255, 255);
        outside.SetTo(yellow, mask);
        Assert.That(Read(), Is.EqualTo(new FriendlyDailyChecks(false, false)));
        chat.SetTo(yellow, mask);
        gift.SetTo(yellow);
        Assert.That(Read(), Is.EqualTo(new FriendlyDailyChecks(true, false)));
        gift.SetTo(new Scalar(245, 245, 245, 255));
        gift.SetTo(yellow, mask);
        Assert.That(Read(), Is.EqualTo(new FriendlyDailyChecks(true, true)));
        chat.SetTo(new Scalar(35, 35, 35, 255));
        Assert.That(Read(), Is.EqualTo(new FriendlyDailyChecks(false, true)));

        FriendlyDailyChecks Read() => FriendlyDailyReviewGame.MatchChecks(native, frame, mask, CancellationToken.None);
    }

    [TestCase(1)]
    [TestCase(2)]
    public void HouseMarkerMatchesOnlyInsideTheMapRegionWithClientScaling(int divisor)
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");
        using var search = FriendlyDailyReviewGame.CreateHouseMarkerSearch(assets);
        using var original = Cv2.ImRead(Path.Combine(assets, "map-house.png"));
        using var marker = new Mat();
        Cv2.Resize(original, marker, new(Math.Round(original.Width / (double)divisor),
            Math.Round(original.Height / (double)divisor)), 0, 0, InterpolationFlags.Area);
        const int offsetX = 11;
        const int offsetY = 29;
        var width = 1920 / divisor;
        var height = 1080 / divisor;
        using var image = new Mat(height + offsetY, width + offsetX, MatType.CV_8UC4, new Scalar(155, 125, 95, 255));
        var pixels = new byte[image.Width * image.Height * 4];
        var frame = new CapturedFrame(1, image.Width, image.Height, pixels)
        {
            ClientAreaInFrame = new(offsetX, offsetY, width, height)
        };

        DrawMarker(490 - original.Width);
        Assert.That(Match(), Is.False);
        DrawMarker(900);
        Assert.That(Match(), Is.True);

        void DrawMarker(int x)
        {
            using var block = new Mat(image, new Rect(offsetX + x / divisor, offsetY + 520 / divisor,
                marker.Width, marker.Height));
            Cv2.CvtColor(marker, block, ColorConversionCodes.BGR2BGRA);
        }

        bool Match()
        {
            Marshal.Copy(image.Data, pixels, 0, pixels.Length);
            return FriendlyDailyReviewGame.HasHouseMarker(frame, search, CancellationToken.None);
        }
    }

    private sealed class ReviewGame : IFriendlyDailyReviewGame
    {
        private string candidate = "";
        private string selected = "";
        private int nameReads;
        private int escapePresses;
        private int mapPresses;
        private int waypointClicks;
        public int EscapeAfter { get; init; } = 2;
        public Action<FriendlyDailyAction>? OnInput { get; init; }
        public Func<string, int, FriendlyDailyPortraitHit?>? PortraitOnSearch { get; init; }
        public Func<string, int, string?>? NameOnRead { get; init; }
        public Func<int, bool>? OnMap { get; init; }
        public int? RejectMapAttempt { get; init; }
        public Func<int, string?>? MapHintOnRead { get; init; }
        public Func<int, bool>? HouseMarkerOnRead { get; init; }
        public Func<bool>? EscapeHintOnRead { get; init; }
        public bool CursorOverGame { get; init; } = true;
        public bool Freeze { get; init; }
        public bool MapOpen { get; private set; }
        public List<string> Searches { get; } = [];
        public List<CapturedFrame> EscapeFrames { get; } = [];
        public List<CapturedFrame> RightEscapeFrames { get; } = [];
        public List<CapturedFrame> MapHintFrames { get; } = [];
        public List<CapturedFrame> HouseMarkerFrames { get; } = [];
        public List<CapturedFrame> PortraitFrames { get; } = [];
        public List<(string Selected, CapturedFrame Frame)> NameFrames { get; } = [];
        public List<CapturedFrame> CheckFrames { get; } = [];
        public List<(FriendlyDailyAction Action, FriendlyDailyPoint Point, CapturedFrame Frame, long Time)> Inputs { get; } = [];
        public CapturedFrame LastFrame { get; private set; } = new(0, 1920, 1080, ReadOnlyMemory<byte>.Empty);
        public CapturedFrame? LatestFrame => Freeze && LastFrame.Sequence > 0 ? LastFrame : LastFrame = LastFrame with
        {
            Sequence = LastFrame.Sequence + 1,
            CapturedContentTimestamp = Stopwatch.GetTimestamp()
        };

        public bool HasEscapeHint(CapturedFrame frame, CancellationToken ct)
        {
            EscapeFrames.Add(frame);
            return EscapeHintOnRead?.Invoke() ?? escapePresses >= EscapeAfter;
        }

        public bool HasRightEscapeHint(CapturedFrame frame, CancellationToken ct)
        {
            RightEscapeFrames.Add(frame);
            return !MapOpen;
        }

        public string? ReadMapUnavailableHint(CapturedFrame frame, CancellationToken ct)
        {
            MapHintFrames.Add(frame);
            return MapHintOnRead?.Invoke(MapHintFrames.Count);
        }

        public bool HasHouseMarker(CapturedFrame frame, CancellationToken ct)
        {
            Assert.That(MapOpen, Is.True);
            HouseMarkerFrames.Add(frame);
            return HouseMarkerOnRead?.Invoke(HouseMarkerFrames.Count) ?? false;
        }

        public FriendlyDailyPortraitHit? FindPortrait(CapturedFrame frame, string name, CancellationToken ct)
        {
            Assert.That(MapOpen, Is.True);
            PortraitFrames.Add(frame);
            Searches.Add(name);
            candidate = name;
            if (PortraitOnSearch is { } search)
                return search(name, Searches.Count);
            return name == ConfiguredNames[2] || (name == ConfiguredNames[0] && Searches.Count == 1)
                ? null : new(new(500, 935), .92);
        }

        public string? ReadSelectedName(CapturedFrame frame, CancellationToken ct)
        {
            NameFrames.Add((selected, frame));
            return NameOnRead is { } read ? read(selected, ++nameReads) : selected;
        }

        public FriendlyDailyChecks ReadChecks(CapturedFrame frame, CancellationToken ct)
        {
            CheckFrames.Add(frame);
            return selected == ConfiguredNames[0] ? new(true, false) : new(false, true);
        }

        public Task<bool> ActAsync(CapturedFrame frame, FriendlyDailyAction action, FriendlyDailyPoint point, CancellationToken ct)
        {
            Inputs.Add((action, point, frame, Stopwatch.GetTimestamp()));
            if (action == FriendlyDailyAction.Escape)
                escapePresses++;
            if (action == FriendlyDailyAction.Map)
            {
                if (++mapPresses == RejectMapAttempt)
                    return Task.FromResult(false);
                MapOpen = OnMap?.Invoke(mapPresses) ?? !MapOpen;
                waypointClicks = 0;
            }
            if (action == FriendlyDailyAction.Click)
            {
                selected = candidate;
                nameReads = 0;
                if (point == new FriendlyDailyPoint(1700, 800) && ++waypointClicks == 2)
                    MapOpen = false;
            }
            OnInput?.Invoke(action);
            return Task.FromResult(action != FriendlyDailyAction.ClickAtCursor || CursorOverGame);
        }
    }
}
