using System.Diagnostics;
using System.IO;
using XXB.Core.Abstractions;

namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyOptions(FriendlyDailyNeighbor[] Neighbors, bool Navigate = false)
{
    internal static FriendlyDailyOptions Normalize(IEnumerable<FriendlyDailyNeighbor>? neighbors, bool navigate = false) =>
        new((neighbors ?? [])
            .Where(row => row is not null && HouseFamilyAutomationCatalog.FamilyNames.Contains(row.Name))
            .DistinctBy(row => row.Name, StringComparer.Ordinal)
            .Select(row => row with
            {
                Special = row.Special && row.SpecialLabel is not null,
                GiftTemplateRef = row.GiftTemplateRef == Guid.Empty ? null : row.GiftTemplateRef,
                GiftPage = row.GiftPage is { } page && Enum.IsDefined(page) ? page : null
            })
            .ToArray(), navigate);
}

internal sealed partial class WorkingSession
{
    private const string FriendlyDailyLabel = "友邻日常";
    private bool friendlyDailyCapturePending;

    public IReadOnlyList<FriendlyDailyNeighbor> FriendlyDailyNeighbors => settings.FriendlyDaily?.Neighbors ?? [];
    public IReadOnlyList<string> FriendlyDailyCompletedNeighbors { get; private set; } = [];
    public bool FriendlyDailyNavigate => settings.FriendlyDaily?.Navigate ?? false;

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

    private void CommitFriendlyDailyNeighbors(IEnumerable<FriendlyDailyNeighbor> neighbors, bool? navigate = null)
    {
        var options = FriendlyDailyOptions.Normalize(neighbors, navigate ?? FriendlyDailyNavigate);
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
            return "请为至少一位友邻勾选闲聊或礼物";
        var missingPage = FriendlyDailyNeighbors.FirstOrDefault(row => row.Gift && row.GiftPage is null);
        if (missingPage is not null)
            return $"{missingPage.Name}：请先选择礼物页数";
        var missing = FriendlyDailyNeighbors.FirstOrDefault(row =>
            row.Gift && !File.Exists(FriendlyDailyGiftPath(row.GiftTemplateRef)));
        return missing is null ? null : $"{missing.Name}：请先设置礼物截图";
    }

    private Task<string> RunFriendlyDailyAsync(CancellationToken ct)
    {
        var snapshot = FriendlyDailyNeighbors.ToArray();
        var navigate = FriendlyDailyNavigate;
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
            }, () => SafeMode, bytes, ct);
            var publishPhase = ((IProgress<string>)phase).Report;
            var writeLog = ((IProgress<string>)report).Report;
            var reviewNames = snapshot.Select(row => row.Name).ToArray();
            IReadOnlyDictionary<string, FriendlyDailyChecks> checks;
            using (var reviewGame = new FriendlyDailyReviewGame(game, reviewNames, ct))
                checks = await new FriendlyDailyReviewWorker(reviewGame, publishPhase, writeLog).RunAsync(reviewNames, ct);

            using var worker = new FriendlyDailyWorker(game, publishPhase, writeLog,
                neighborCompleted: ((IProgress<string>)progress).Report);
            return await worker.RunAsync(snapshot, ct, navigate, checks);
        }, ct);
    }
}
