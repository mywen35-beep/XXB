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
            .Where(row => row is not null && HouseFamilyAutomationCatalog.FamilyNames.Contains(row.Name))
            .DistinctBy(row => row.Name, StringComparer.Ordinal)
            .Select(row => row with
            {
                ChatCount = Math.Max(1, row.ChatCount),
                Special = row.Special && row.SpecialLabel is not null,
                GiftTemplateRef = row.GiftTemplateRef == Guid.Empty ? null : row.GiftTemplateRef,
                GiftPage = row.GiftPage is { } page && Enum.IsDefined(page) ? page : null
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

    public string? FriendlyDailyGiftPath(Guid? templateRef) => templateRef is { } id && id != Guid.Empty
        ? Path.Combine(store.DataDirectory, "friendly-daily", $"{id:N}.png") : null;

    public void SetFriendlyDailyNeighbors(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
    {
        EnsureFriendlyDailyEditable();
        var previous = FriendlyDailyNeighbors.ToDictionary(row => row.Name, row => row.GiftTemplateRef);
        CommitFriendlyDailyNeighbors(neighbors.Select(row => row.GiftTemplateRef.HasValue &&
            previous.GetValueOrDefault(row.Name) != row.GiftTemplateRef ? row with { GiftTemplateRef = null } : row));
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
        var id = Guid.NewGuid();
        var path = FriendlyDailyGiftPath(id)!;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, png);
            CommitFriendlyDailyNeighbors(FriendlyDailyNeighbors.Select(row =>
                row.Name == name ? row with { GiftTemplateRef = id } : row));
        }
        catch
        {
            // Only remove the candidate if the settings never committed it.
            if (!FriendlyDailyNeighbors.Any(row => row.GiftTemplateRef == id))
                TryDeleteFriendlyDailyGift(id);
            throw;
        }
    }

    public async Task<CapturedFrame> CaptureFriendlyDailyGiftAsync(string name)
    {
        EnsureFriendlyDailyEditable();
        EnsureFriendlyDailyGiftPageSelected(name);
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
        if (neighbor.GiftPage is null)
            throw new InvalidOperationException($"{name}：请先选择礼物页数。");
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
        var retained = options.Neighbors.Select(row => row.GiftTemplateRef).ToHashSet();
        foreach (var removed in previous.Select(row => row.GiftTemplateRef).Distinct())
            if (removed.HasValue && !retained.Contains(removed))
                TryDeleteFriendlyDailyGift(removed.Value);
        Notify();
    }

    private void TryDeleteFriendlyDailyGift(Guid id)
    {
        if (FriendlyDailyGiftPath(id) is not { } path)
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warning, FriendlyDailyLabel, $"清理旧礼物截图失败：{error.Message}");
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
            return "请先完成礼物截图";
        if (!FriendlyDailyNeighbors.Any(row => row.HasImplementedStep))
            return "请为至少一位友邻勾选闲聊、礼物或已支持的专属";
        var missingPage = FriendlyDailyNeighbors.FirstOrDefault(row => row.Gift && row.GiftPage is null);
        if (missingPage is not null)
            return $"{missingPage.Name}：请先选择礼物页数";
        var missing = FriendlyDailyNeighbors.FirstOrDefault(row =>
            row.Gift && !File.Exists(FriendlyDailyGiftPath(row.GiftTemplateRef)));
        return missing is null ? null : $"{missing.Name}：请先设置礼物截图";
    }

    private Task<string> RunFriendlyDailyAsync(FriendlyDailyRunReport runReport, CancellationToken ct)
    {
        var snapshot = runReport.Neighbors;
        var navigate = FriendlyDailyNavigate;
        var reviewEnabled = FriendlyDailyReviewEnabled;
        var navigation = FriendlyDailyNavigation;
        var dialogueRegion = FishingOptions.ReelVision.NewCatchDialogueRegion;
        var gifts = snapshot.Where(row => row.Gift).ToDictionary(row => row.Name,
            row => FriendlyDailyGiftPath(row.GiftTemplateRef)!);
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
            {
                ct.ThrowIfCancellationRequested();
                try { bytes.Add(name, File.ReadAllBytes(path)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"{name}：礼物截图无法读取，请重新截图。", error);
                }
            }
            using var game = new FriendlyDailyGame(() =>
            {
                var result = capture.Latest;
                return result.IsFallback ? null : result.Frame;
            }, () => SafeMode, bytes, navigate, ct, dialogueRegion,
                enableDollExchange: snapshot.Any(row => row.Special && row.IsDollExchange),
                enableStoneGuess: snapshot.Any(row => row.Special && row.IsStoneGuess));
            var publishPhase = ((IProgress<string>)phase).Report;
            var writeLog = ((IProgress<string>)report).Report;
            var reviewNames = snapshot.Select(row => row.Name).ToArray();
            using var reviewGame = reviewEnabled || navigate
                ? new FriendlyDailyReviewGame(game, reviewNames, navigate, reviewEnabled, ct)
                : null;
            var review = reviewGame is not null
                ? new FriendlyDailyReviewWorker(reviewGame, publishPhase, writeLog,
                    resetLocation: navigate ? ResetLocationAsync : null)
                : null;
            var checks = reviewEnabled ? await review!.RunAsync(reviewNames, ct, runReport.RecordReview) : null;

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
