using System.Windows.Threading;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    public void SetSelectedHouseFamily(string family)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryFamily(selectedEntry.Id, family);
    }

    public void SetHouseFamilyEntryFamily(Guid entryId, string family)
    {
        if (!CanSelectHouseFamily || !HouseFamilyAutomationCatalog.IsKnownTarget(family) ||
            HouseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Family == family)
            return;

        ReplaceHouseFamilyEntry(entry with { Family = family });
    }

    public void SelectHouseFamilyEntry(Guid? id)
    {
        if (!CanSelectHouseFamily || id is not { } selectedId ||
            !HouseFamilyEntries.Any(entry => entry.Id == selectedId) ||
            settings.SelectedHouseFamilyEntryId == selectedId)
            return;

        var selectedFamily = HouseFamilyEntries.First(entry => entry.Id == selectedId).Family;
        settings = settings with
        {
            SelectedHouseFamilyEntryId = selectedId,
            SelectedHouseFamily = selectedFamily
        };
        SaveSettings();
    }

    public void AddHouseFamilyEntry()
    {
        if (!CanSelectHouseFamily)
            return;

        var entries = HouseFamilyEntries.ToList();
        var entry = HouseFamilyTransferEntry.Create(SelectedHouseFamily);
        entries.Add(entry);
        settings = settings with
        {
            HouseFamilyEntries = entries,
            SelectedHouseFamilyEntryId = entry.Id,
            SelectedHouseFamily = entry.Family
        };
        SaveSettings();
    }

    public void DeleteSelectedHouseFamilyEntry()
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            DeleteHouseFamilyEntry(selectedEntry.Id);
    }

    public void DeleteHouseFamilyEntry(Guid entryId)
    {
        if (!CanDeleteHouseFamilyEntry || !HouseFamilyEntries.Any(entry => entry.Id == entryId))
            return;

        var entries = HouseFamilyEntries.Where(entry => entry.Id != entryId).ToList();
        var selectedEntry = entries.FirstOrDefault(entry =>
            entry.Id == settings.SelectedHouseFamilyEntryId) ?? entries[0];
        settings = settings with
        {
            HouseFamilyEntries = entries,
            SelectedHouseFamilyEntryId = selectedEntry.Id,
            SelectedHouseFamily = selectedEntry.Family
        };
        SaveSettings();
    }

    public void SetSelectedHouseFamilyNote(string note)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryNote(selectedEntry.Id, note);
    }

    public void SetHouseFamilyEntryNote(Guid entryId, string note)
    {
        if (!CanSelectHouseFamily ||
            HouseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Note == note)
            return;

        ReplaceHouseFamilyEntry(entry with { Note = note });
    }

    public void SetHouseFamilyOverlayEnabled(bool enabled)
    {
        if (HouseFamilyOverlayEnabled == enabled)
            return;

        settings = settings with { HouseFamilyOverlayEnabled = enabled };
        SaveSettings();
        UpdateCapture();
    }

    public void SetHouseFamilyHotkey(ModuleHotkey? hotkey)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryHotkey(selectedEntry.Id, hotkey);
    }

    public void SetHouseFamilyEntryHotkey(Guid entryId, ModuleHotkey? hotkey)
    {
        if (!CanSelectHouseFamily ||
            HouseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Hotkey == hotkey)
            return;

        ReplaceHouseFamilyEntry(entry with { Hotkey = hotkey });
    }

    private void ReplaceHouseFamilyEntry(HouseFamilyTransferEntry updatedEntry)
    {
        var entries = HouseFamilyEntries
            .Select(entry => entry.Id == updatedEntry.Id ? updatedEntry : entry)
            .ToList();
        settings = settings with
        {
            HouseFamilyEntries = entries,
            SelectedHouseFamily = settings.SelectedHouseFamilyEntryId == updatedEntry.Id
                ? updatedEntry.Family
                : settings.SelectedHouseFamily
        };
        SaveSettings();
    }

    public void StartHouseFamilyAutomation(Guid? entryId = null)
    {
        var entry = entryId is { } requestedId
            ? HouseFamilyEntries.FirstOrDefault(candidate => candidate.Id == requestedId)
            : SelectedHouseFamilyEntry;
        if (entry is null)
        {
            houseFamilyAutomationStatus = "传送项目已不存在";
            Notify();
            return;
        }

        if (!CanStartHouseFamilyAutomation)
        {
            houseFamilyAutomationStatus = SafeMode
                ? "请先关闭安全模式"
                : "请先停止其他操作";
            Notify();
            return;
        }

        HouseFamilyAutomationWorker? workerRef = null;
        var worker = new HouseFamilyAutomationWorker(
            () => capture.Latest.Frame,
            () => SafeMode,
            status => PostToUi(() =>
            {
                if (disposed || !ReferenceEquals(houseFamilyAutomationWorker, workerRef))
                    return;
                houseFamilyAutomationStatus = status;
                Notify();
            }));
        workerRef = worker;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterSequence = capture.Latest.Frame?.Sequence ?? 0;
        houseFamilyAutomationWorker = worker;
        houseFamilyAutomationCompletion = completion;
        houseFamilyAutomationStatus = "正在准备家庭自动化";
        UpdateCapture();
        Log(LogLevel.Normal, "家庭自动化", $"开始处理{entry.DisplayLabel}");
        Notify();
        _ = RunHouseFamilyAutomationAsync(worker, entry.Family, afterSequence, completion);
    }

    public void StopHouseFamilyAutomation()
    {
        if (!HouseFamilyAutomationRunning)
            return;

        houseFamilyAutomationStatus = "正在停止";
        houseFamilyAutomationWorker?.Stop();
        SyncGameForeground();
        Notify();
    }

    private async Task RunHouseFamilyAutomationAsync(
        HouseFamilyAutomationWorker worker,
        string family,
        long afterSequence,
        TaskCompletionSource completion)
    {
        string? finalStatus = null;
        Exception? failure = null;
        try
        {
            await Task.Run(() => worker.RunAsync(family, afterSequence)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (worker.IsCancellationRequested)
        {
            finalStatus = "已停止";
        }
        catch (Exception error)
        {
            finalStatus = $"运行失败：{error.Message}";
            failure = error;
        }
        finally
        {
            void Finish()
            {
                if (ReferenceEquals(houseFamilyAutomationWorker, worker))
                {
                    worker.Dispose();
                    houseFamilyAutomationWorker = null;
                    if (finalStatus is not null)
                        houseFamilyAutomationStatus = finalStatus;
                    if (failure is not null)
                        Log(LogLevel.Error, "家庭自动化", failure.Message);
                    completion.TrySetResult();
                    if (!disposed)
                        UpdateCapture();
                }
                else
                {
                    completion.TrySetResult();
                }
                Notify();
            }

            if (!uiDispatcher.HasShutdownStarted && !uiDispatcher.HasShutdownFinished)
                await uiDispatcher.InvokeAsync(Finish, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
            else
            {
                worker.Dispose();
                completion.TrySetResult();
            }
        }
    }
}
