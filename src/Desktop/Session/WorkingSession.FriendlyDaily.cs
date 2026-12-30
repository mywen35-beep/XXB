using System.Diagnostics;
using System.IO;
using System.Windows;
using XXB.Core.Abstractions;
using XXB.Desktop.Views;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyOptions(FriendlyDailyNeighbor[] Neighbors, bool Navigate = false,
    FriendlyDailyNavigationOptions? Navigation = null, bool ReviewEnabled = true)
{
    internal static FriendlyDailyOptions Normalize(IEnumerable<FriendlyDailyNeighbor>? neighbors, bool navigate = false,
        FriendlyDailyNavigationOptions? navigation = null, bool reviewEnabled = true) =>
        new((neighbors ?? [])
            .Where(row => row is not null && FriendlyDailyNeighbor.Names.Contains(row.Name))
            .DistinctBy(row => row.Name, StringComparer.Ordinal)
            .Select(row => row with
            {
                Chat = row.SupportsChatAndGift && row.Chat,
                Gift = row.SupportsChatAndGift && row.Gift,
                ChatCount = row.SupportsChatAndGift ? Math.Max(1, row.ChatCount) : 1,
                Special = row.Special && row.SpecialLabel is not null,
                GiftTemplateRef = row.SupportsChatAndGift && row.GiftTemplateRef != Guid.Empty ? row.GiftTemplateRef : null,
                GiftPage = row.SupportsChatAndGift && row.GiftPage is { } page && Enum.IsDefined(page) ? page : null,
                ExpeditionScreenshots = row.IsExpedition
                    ? row.ExpeditionScreenshots.Keep((_, id) => id != Guid.Empty) : default
            })
            .ToArray(), navigate, (navigation ?? new()).Normalize(), reviewEnabled);
}

internal sealed partial class WorkingSession
{
    private const string FriendlyDailyLabel = "友邻日常";
    private bool friendlyDailyCapturePending;

    public IReadOnlyList<FriendlyDailyNeighbor> FriendlyDailyNeighbors => settings.FriendlyDaily?.Neighbors ?? [];
    public IReadOnlyList<string> FriendlyDailyCompletedNeighbors { get; private set; } = [];
    public bool FriendlyDailyNavigate => settings.FriendlyDaily?.Navigate ?? false;
    public bool FriendlyDailyReviewEnabled => settings.FriendlyDaily?.ReviewEnabled ?? true;
    public FriendlyDailyNavigationOptions FriendlyDailyNavigation => settings.FriendlyDaily?.Navigation ?? new();

    public string? FriendlyDailyScreenshotPath(Guid? templateRef) => templateRef is { } id && id != Guid.Empty
        ? Path.Combine(store.DataDirectory, "friendly-daily", $"{id:N}.png") : null;

    public void SetFriendlyDailyNeighbors(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
    {
        EnsureFriendlyDailyEditable();
        var previous = FriendlyDailyNeighbors.ToDictionary(row => row.Name, StringComparer.Ordinal);
        CommitFriendlyDailyNeighbors(neighbors.Select(row =>
        {
            var old = previous.GetValueOrDefault(row.Name);
            return row with
            {
                GiftTemplateRef = old?.GiftTemplateRef == row.GiftTemplateRef ? row.GiftTemplateRef : null,
                ExpeditionScreenshots = old is null ? default :
                    row.ExpeditionScreenshots.Keep((slot, id) => old.ExpeditionScreenshots.Get(slot) == id)
            };
        }));
    }

    public void SetFriendlyDailyNavigate(bool enabled)
    {
        EnsureFriendlyDailyEditable();
        if (FriendlyDailyNavigate != enabled)
            CommitFriendlyDailyNeighbors(FriendlyDailyNeighbors, enabled);
    }

    public void SetFriendlyDailyReviewEnabled(bool enabled)
    {
        EnsureFriendlyDailyEditable();
        if (FriendlyDailyReviewEnabled != enabled)
            CommitFriendlyDailyNeighbors(FriendlyDailyNeighbors, reviewEnabled: enabled);
    }

    public void SetFriendlyDailyNavigation(FriendlyDailyNavigationOptions navigation)
    {
        EnsureFriendlyDailyEditable();
        navigation = navigation.Normalize();
        if (FriendlyDailyNavigation != navigation)
            CommitFriendlyDailyNeighbors(FriendlyDailyNeighbors, navigation: navigation);
    }

    public void SaveFriendlyDailyGift(string name, byte[] png)
    {
        EnsureFriendlyDailyEditable();
        EnsureFriendlyDailyGiftPageSelected(name);
        SaveFriendlyDailyScreenshot(name, png, (row, id) => row with { GiftTemplateRef = id });
    }

    public void SaveFriendlyDailyExpedition(string name, int slot, byte[] png)
    {
        EnsureFriendlyDailyEditable();
        EnsureFriendlyDailyExpeditionSlot(name, slot);
        SaveFriendlyDailyScreenshot(name, png, (row, id) =>
            row with { ExpeditionScreenshots = row.ExpeditionScreenshots.With(slot, id) });
    }

    private void SaveFriendlyDailyScreenshot(string name, byte[] png,
        Func<FriendlyDailyNeighbor, Guid, FriendlyDailyNeighbor> setScreenshot)
    {
        var id = Guid.NewGuid();
        var path = FriendlyDailyScreenshotPath(id)!;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, png);
            CommitFriendlyDailyNeighbors(FriendlyDailyNeighbors.Select(row =>
                row.Name == name ? setScreenshot(row, id) : row));
        }
        catch
        {
            // Only remove the candidate if the settings never committed it.
            if (!ScreenshotRefs(FriendlyDailyNeighbors).Contains(id))
                TryDeleteFriendlyDailyScreenshot(id);
            throw;
        }
    }

    public async Task<CapturedFrame> CaptureFriendlyDailyGiftAsync(string name)
    {
        EnsureFriendlyDailyEditable();
        EnsureFriendlyDailyGiftPageSelected(name);
        return await CaptureFriendlyDailyScreenshotAsync();
    }

    public async Task<CapturedFrame> CaptureFriendlyDailyExpeditionAsync(string name, int slot)
    {
        EnsureFriendlyDailyEditable();
        EnsureFriendlyDailyExpeditionSlot(name, slot);
        return await CaptureFriendlyDailyScreenshotAsync();
    }

    private async Task<CapturedFrame> CaptureFriendlyDailyScreenshotAsync()
    {
        if (friendlyDailyCapturePending || CalibrationRunning || PitCalibrationRunning ||
            HouseFamilyAutomationRunning || running.Keys.Any(module => module != ModuleId.Recognition))
            throw new InvalidOperationException("请先停止其他操作模块再截图。");

        var identity = TargetIdentity;
        var started = Stopwatch.GetTimestamp();
        friendlyDailyCapturePending = true;
        UpdateCapture();
        try
        {
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                if (disposed || identity != TargetIdentity)
                    throw new InvalidOperationException("目标窗口已变更，截图已取消。");
                if (capture.Latest.Frame is { } frame && frame.CapturedContentTimestamp >= started &&
                    CaptureCoordinateMapper.TryGetClientArea(frame, out _))
                    return frame;
                await Task.Delay(30);
            }
            throw new InvalidOperationException(capture.Latest.Reason ?? "未取得新的游戏截图。");
        }
        finally
        {
            friendlyDailyCapturePending = false;
            UpdateCapture();
        }
    }

    private void EnsureFriendlyDailyEditable()
    {
        if (disposed || running.ContainsKey(ModuleId.FriendlyDaily))
            throw new InvalidOperationException("请先停止友邻日常再修改配置。");
    }

    private void EnsureFriendlyDailyGiftPageSelected(string name)
    {
        var neighbor = FriendlyDailyNeighbors.FirstOrDefault(row => row.Name == name)
            ?? throw new InvalidOperationException("友邻已被移除，无法设置礼物截图。");
        if (!neighbor.SupportsChatAndGift)
            throw new InvalidOperationException($"{name}：没有送礼任务。");
        if (neighbor.GiftPage is null)
            throw new InvalidOperationException($"{name}：请先选择礼物页数。");
    }

    private void EnsureFriendlyDailyExpeditionSlot(string name, int slot)
    {
        if (slot is < 1 or > FriendlyDailyExpeditionScreenshots.Count)
            throw new ArgumentOutOfRangeException(nameof(slot));
        if (!FriendlyDailyNeighbors.Any(row => row.Name == name && row.IsExpedition))
            throw new InvalidOperationException("只有萨飞里可以设置探险截图。");
    }

    private void CommitFriendlyDailyNeighbors(IEnumerable<FriendlyDailyNeighbor> neighbors, bool? navigate = null,
        FriendlyDailyNavigationOptions? navigation = null, bool? reviewEnabled = null)
    {
        var options = FriendlyDailyOptions.Normalize(neighbors, navigate ?? FriendlyDailyNavigate,
            navigation ?? FriendlyDailyNavigation, reviewEnabled ?? FriendlyDailyReviewEnabled);
        var previous = FriendlyDailyNeighbors;
        var candidate = settings with { FriendlyDaily = options };
        store.Write(SettingsFile, candidate);
        settings = candidate;
        foreach (var removed in ScreenshotRefs(previous).Except(ScreenshotRefs(options.Neighbors)))
            TryDeleteFriendlyDailyScreenshot(removed);
        Notify();
    }

    private static IEnumerable<Guid> ScreenshotRefs(IEnumerable<FriendlyDailyNeighbor> neighbors) =>
        neighbors.SelectMany(row => new[]
            { row.GiftTemplateRef, row.ExpeditionScreenshots.First, row.ExpeditionScreenshots.Second, row.ExpeditionScreenshots.Third })
            .OfType<Guid>();

    private void TryDeleteFriendlyDailyScreenshot(Guid id)
    {
        if (FriendlyDailyScreenshotPath(id) is not { } path)
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warning, FriendlyDailyLabel, $"清理旧友邻截图失败：{error.Message}");
        }
    }

    private string? FriendlyDailyStartError()
    {
        if (SafeMode)
            return "请先关闭安全模式";
        if (CalibrationRunning || PitCalibrationRunning ||
            running.Keys.Any(module => module != ModuleId.Recognition))
            return "请先停止其他操作模块";
        if (friendlyDailyCapturePending)
            return "请先完成友邻截图";
        if (!FriendlyDailyNeighbors.Any(row => row.HasImplementedStep))
            return "请为至少一位友邻勾选闲聊、礼物或已支持的专属";
        var missingPage = FriendlyDailyNeighbors.FirstOrDefault(row => row.Gift && row.GiftPage is null);
        if (missingPage is not null)
            return $"{missingPage.Name}：请先选择礼物页数";
        var missing = FriendlyDailyNeighbors.FirstOrDefault(row =>
            row.Gift && !File.Exists(FriendlyDailyScreenshotPath(row.GiftTemplateRef)));
        if (missing is not null)
            return $"{missing.Name}：请先设置礼物截图";
        if (FriendlyDailyNeighbors.FirstOrDefault(row => row.Special && row.IsExpedition) is { } expedition)
        {
            for (var slot = 1; slot <= FriendlyDailyExpeditionScreenshots.Count; slot++)
                if (!File.Exists(FriendlyDailyScreenshotPath(expedition.ExpeditionScreenshots.Get(slot))))
                    return $"{expedition.Name}：请先设置{FriendlyDailyExpeditionScreenshots.GetLabel(slot)}截图";
        }
        return null;
    }

    private Task<string> RunFriendlyDailyAsync(FriendlyDailyRunReport runReport, CancellationToken ct)
    {
        var snapshot = runReport.Neighbors;
        var navigate = FriendlyDailyNavigate;
        var reviewEnabled = FriendlyDailyReviewEnabled;
        var navigation = FriendlyDailyNavigation;
        var dialogueRegion = FishingOptions.ReelVision.NewCatchDialogueRegion;
        var gifts = snapshot.Where(row => row.Gift).ToDictionary(row => row.Name,
            row => FriendlyDailyScreenshotPath(row.GiftTemplateRef)!);
        var expedition = snapshot.FirstOrDefault(row => row.Special && row.IsExpedition);
        var phase = new Progress<string>(value =>
        {
            if (!ct.IsCancellationRequested && IsModuleActive(ModuleId.FriendlyDaily))
                SetPhase(ModuleId.FriendlyDaily, value);
        });
        var progress = new Progress<string>(name =>
        {
            if (ct.IsCancellationRequested || !IsModuleActive(ModuleId.FriendlyDaily))
                return;
            FriendlyDailyCompletedNeighbors = [..FriendlyDailyCompletedNeighbors, name];
            Notify();
        });
        var report = new Progress<string>(message => Log(LogLevel.Normal, FriendlyDailyLabel, message));
        return Task.Run(async () =>
        {
            var bytes = new Dictionary<string, byte[]>();
            foreach (var (name, path) in gifts)
                bytes.Add(name, ReadScreenshot(path, $"{name}：礼物截图"));
            byte[][]? expeditionTemplates = null;
            if (expedition is not null)
            {
                expeditionTemplates = Enumerable.Range(1, FriendlyDailyExpeditionScreenshots.Count)
                    .Select(slot => ReadScreenshot(FriendlyDailyScreenshotPath(expedition.ExpeditionScreenshots.Get(slot))!,
                        $"{expedition.Name}：{FriendlyDailyExpeditionScreenshots.GetLabel(slot)}截图")).ToArray();
            }
            using var game = new FriendlyDailyGame(() =>
            {
                var result = capture.Latest;
                return result.IsFallback ? null : result.Frame;
            }, () => SafeMode, bytes, navigate, ct, dialogueRegion,
                enableDollExchange: snapshot.Any(row => row.Special && row.IsDollExchange),
                enableStoneGuess: snapshot.Any(row => row.Special && row.IsStoneGuess),
                expeditionTemplates: expeditionTemplates);
            var publishPhase = ((IProgress<string>)phase).Report;
            var writeLog = ((IProgress<string>)report).Report;
            var reviewNames = runReport.ReviewNames;
            var runReview = reviewEnabled && reviewNames.Length > 0;
            var portraitNames = navigate ? snapshot.Select(row => row.Name).ToArray() : reviewNames;
            using var reviewGame = runReview || navigate
                ? new FriendlyDailyReviewGame(game, portraitNames, navigate, runReview, ct)
                : null;
            var review = reviewGame is not null
                ? new FriendlyDailyReviewWorker(reviewGame, publishPhase, writeLog,
                    resetLocation: navigate ? ResetLocationAsync : null)
                : null;
            var checks = runReview ? await review!.RunAsync(reviewNames, ct, runReport.RecordReview) : null;

            using var worker = new FriendlyDailyWorker(game, publishPhase, writeLog,
                neighborCompleted: ((IProgress<string>)progress).Report,
                waypoint: navigate
                    ? new FriendlyDailyWaypointAlignment(() => SafeMode ? null : game.LatestFrame,
                        game.TryMoveCamera, game.TrySetWaypointKey)
                    : null,
                selectWaypoint: navigate ? review!.SetWaypointAsync : null,
                runReport: runReport,
                readPreludeRoute: navigate ? reviewGame!.ReadPreludeRoute : null,
                resetAfterHouseVisit: navigate ? review!.ResetAfterHouseVisitAsync : null);
            return await worker.RunAsync(snapshot, ct, navigate, checks, navigation);

            byte[] ReadScreenshot(string path, string label)
            {
                ct.ThrowIfCancellationRequested();
                try { return File.ReadAllBytes(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"{label}无法读取，请重新截图。", error);
                }
            }

            async Task ResetLocationAsync(long afterSequence, CancellationToken token)
            {
                using var reset = new HouseFamilyAutomationWorker(() => game.LatestTargetFrame, () => SafeMode,
                    status =>
                    {
                        var message = $"家装传送重置位置：{status}";
                        publishPhase(message);
                        writeLog(message);
                    });
                await reset.RunLocationResetAsync(afterSequence, token);
            }
        }, ct);
    }

    private void ShowFriendlyDailyReport(string title, string detail, IReadOnlyList<FriendlyDailyResultRow> rows)
    {
        if (uiDispatcher.HasShutdownStarted)
            return;
        _ = uiDispatcher.InvokeAsync(() =>
        {
            if (disposed || running.ContainsKey(ModuleId.FriendlyDaily) || Application.Current is not { } app)
                return;
            ForegroundDialogPresenter.ShowModal(new FriendlyDailyResultsDialog(title, detail, rows), app.MainWindow);
        });
    }
}
