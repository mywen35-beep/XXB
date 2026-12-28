using XXB.Core.Abstractions;
using XXB.Core.Cooking;
using XXB.Core.Fishing;
using XXB.Core.Woodcutting;
using XXB.Desktop.Themes;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal sealed class PreviewSession : IWorkbenchSession
{
    private bool pitCalibrationPreference;
    private readonly Dictionary<ModuleId, bool> running = new()
    {
        [ModuleId.Fishing] = false,
        [ModuleId.Recognition] = false,
        [ModuleId.Wood] = false,
        [ModuleId.Cooking] = false,
        [ModuleId.Dance] = false,
        [ModuleId.FriendlyDaily] = false
    };

    private readonly Dictionary<InferenceTask, InferenceOptions> inference = new()
    {
        [InferenceTask.Detection] = new(Backend.DirectML, 46),
        [InferenceTask.LineSegmentation] = new(Backend.DirectML, 58),
        [InferenceTask.Keng] = new(Backend.DirectML, 50)
    };

    private readonly Dictionary<ModuleId, ModuleHotkey> hotkeys = [];
    private readonly List<LogEntry> logs = [];
    private long logSequence;
    private bool recognitionGroupByQuality;
    private bool runningStatusOverlayEnabled;
    private RunningOverlayOptions runningOverlayAppearance = RunningOverlayOptions.Default;
    private bool danceOverlayEnabled = true;
    private bool danceAutoKeyEnabled;
    private DanceOverlayOptions danceOverlayAppearance = DanceOverlayOptions.Default;
    private int dancePlaybackOffsetMilliseconds = -80;
    private bool houseFamilyAutomationRunning;
    private readonly List<HouseFamilyTransferEntry> houseFamilyEntries =
        [new(HouseFamilyTransferEntry.LegacyDefaultId, HouseFamilyAutomationCatalog.PierDestination, string.Empty)];
    private Guid selectedHouseFamilyEntryId = HouseFamilyTransferEntry.LegacyDefaultId;
    private bool houseFamilyOverlayEnabled;
    private string houseFamilyAutomationStatus = "预览模式，不会发送输入";
    public PreviewSession()
    {
        Target = Targets[0];
        Append(LogLevel.Error, "推理", "示例：上一会话初始化失败。");
        Append(LogLevel.Warning, "截图", "示例：短暂丢帧，已恢复。");
        Append(LogLevel.Normal, "运行", "界面预览已就绪。");
    }

    public event EventHandler? Changed;
    public IReadOnlyList<FriendlyDailyNeighbor> FriendlyDailyNeighbors { get; private set; } = [];
    public bool FriendlyDailyNavigate { get; private set; }
    public bool FriendlyDailyReviewEnabled { get; private set; } = true;
    public FriendlyDailyNavigationOptions FriendlyDailyNavigation { get; private set; } = new();
    public void SetFriendlyDailyNeighbors(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
    {
        FriendlyDailyNeighbors = FriendlyDailyOptions.Normalize(neighbors).Neighbors;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public void SetFriendlyDailyNavigate(bool enabled)
    {
        FriendlyDailyNavigate = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetFriendlyDailyReviewEnabled(bool enabled)
    {
        FriendlyDailyReviewEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetFriendlyDailyNavigation(FriendlyDailyNavigationOptions navigation)
    {
        FriendlyDailyNavigation = navigation.Normalize();
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public event Action<LogEntry>? LogAdded;
    public IReadOnlyList<WindowTarget> Targets { get; } =
        [new("game", "默认游戏窗口"), new("example", "自选窗口（示例）")];
    public WindowTarget Target { get; private set; }
    public bool SafeMode { get; private set; } = true;
    public bool KeepGameForeground { get; private set; }
    public bool RunAsAdministrator { get; private set; }
    public ScreenshotMethod CaptureMethod { get; private set; }
    public string CaptureMethodStatus => $"当前选择：{CaptureMethodLabel(CaptureMethod)}";
    public string ThemeModeKey { get; private set; } = ThemeManager.DefaultKey;
    public string AccentThemeKey { get; private set; } = AccentThemeManager.DefaultKey;
    public bool PreviewVisible { get; private set; }
    public string PreviewStatus => "等待检测画面";
    public PreviewPreferences PreviewPreferences { get; private set; } = new();
    public bool PitCalibrationEnabled => pitCalibrationPreference || running[ModuleId.Wood];
    public bool PitCalibrationRunning => running[ModuleId.Wood] && PitCalibrationEnabled;
    public string PitCalibrationStatus => PitCalibrationRunning ? "示例：随砍树运行" : "未启动";
    public PitCalibrationOptions PitCalibrationOptions { get; private set; } = new();
    public bool CanEditPitCalibration => !running[ModuleId.Wood] && !houseFamilyAutomationRunning;
    public void SavePreviewPreferences(PreviewPreferences preferences) => PreviewPreferences = preferences;

    public void SetPitCalibrationEnabled(bool enabled)
    {
        if (running[ModuleId.Wood] || houseFamilyAutomationRunning || pitCalibrationPreference == enabled)
            return;
        pitCalibrationPreference = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetPitCalibration(bool enabled) => SetPitCalibrationEnabled(enabled);

    public void SetPitCalibrationOptions(PitCalibrationOptions options)
    {
        if (!options.IsValid || running[ModuleId.Wood] || houseFamilyAutomationRunning ||
            PitCalibrationOptions == options)
            return;
        PitCalibrationOptions = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public string LogDirectory => "data/logs";
    public bool LogCleanupEnabled { get; private set; } = true;
    public int LogRetentionDays { get; private set; }
    public bool RunningStatusOverlayEnabled => runningStatusOverlayEnabled;
    public RunningOverlayOptions RunningOverlayAppearance => runningOverlayAppearance;
    public bool DanceOverlayEnabled => danceOverlayEnabled;
    public bool DanceAutoKeyEnabled => danceAutoKeyEnabled;
    public event Action? DanceJudgmentCountsChanged { add { } remove { } }
    public int DancePerfectCount => 0;
    public int DanceGreatCount => 0;
    public int DanceWrongCount => 0;
    public DanceOverlayOptions DanceOverlayAppearance => danceOverlayAppearance;
    public int DancePlaybackOffsetMilliseconds => dancePlaybackOffsetMilliseconds;
    public string SelectedHouseFamily => SelectedHouseFamilyEntry?.Family ?? HouseFamilyAutomationCatalog.DefaultFamily;
    public IReadOnlyList<HouseFamilyTransferEntry> HouseFamilyEntries => houseFamilyEntries;
    public HouseFamilyTransferEntry? SelectedHouseFamilyEntry =>
        houseFamilyEntries.FirstOrDefault(entry => entry.Id == selectedHouseFamilyEntryId);
    public bool HouseFamilyOverlayEnabled => houseFamilyOverlayEnabled;
    public ModuleHotkey? HouseFamilyHotkey => SelectedHouseFamilyEntry?.Hotkey;
    public bool HouseFamilyAutomationRunning => houseFamilyAutomationRunning;
    public bool CanSelectHouseFamily => !houseFamilyAutomationRunning;
    public bool CanDeleteHouseFamilyEntry => CanSelectHouseFamily && houseFamilyEntries.Count > 1;
    public bool CanStartHouseFamilyAutomation => !houseFamilyAutomationRunning &&
        !running.Values.Any(active => active);
    public string HouseFamilyAutomationStatus => houseFamilyAutomationStatus;
    public FishingOptions FishingOptions { get; private set; } = new();
    public WoodOptions WoodOptions { get; private set; } = new();
    public CookingOptions CookingOptions { get; private set; } = new();
    public bool WoodPaused { get; private set; }
    public void SetWoodOptions(WoodOptions options)
    {
        WoodOptions = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCookingOptions(CookingOptions options)
    {
        if (options == CookingOptions)
            return;
        CookingOptions = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleWoodPause()
    {
        if (!running[ModuleId.Wood])
            return;
        WoodPaused = !WoodPaused;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public WindowRegion Region { get; private set; } = new(115, 606, 114, 36);
    public PatrolMethod PatrolMethod => FishingOptions.PatrolMethod;
    public bool BackgroundReel { get; private set; }
    public IReadOnlyList<LogEntry> Logs => logs.ToArray();
    public bool RecognitionGroupByQuality => recognitionGroupByQuality;
    public IReadOnlyList<RecognitionCountGroup> RecognitionGroups => PreviewGroups()
        .Select(group => new RecognitionCountGroup(group.Key,
            group.Select(row => new RecognitionCount(row.Name, row.Count)).ToArray())).ToArray();
    public IReadOnlyList<RecognitionCountGroup> RecognitionRunGroups => RecognitionGroups;
    public IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups => PreviewGroups()
        .Select(group => new RecognitionDetailGroup(group.Key,
            group.Select(row => new RecognitionDetailRow(row.Name, row.Count, row.Count)).ToArray())).ToArray();

    public void SetRecognitionGroupByQuality(bool enabled)
    {
        if (recognitionGroupByQuality == enabled)
            return;
        recognitionGroupByQuality = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private bool IsBusy => running.Values.Any(active => active) || houseFamilyAutomationRunning;

    private IGrouping<string, (string Name, string Habitat, string Quality, int Count)>[] PreviewGroups() => [];

    public ModuleState GetModule(ModuleId module)
    {
        var active = running[module];
        var phase = !active ? "待启动" : module switch
        {
            ModuleId.Fishing => "等待咬钩",
            ModuleId.Wood => WoodPaused ? "已暂停" : "第 1 行 · 第 1 棵",
            ModuleId.Cooking => "搜索跳过提示",
            ModuleId.Dance => "准备预演",
            ModuleId.FriendlyDaily => "预览友邻日常",
            _ => "正在识别"
        };
        return new ModuleState(module, active, phase);
    }

    public ModuleHotkey? GetModuleHotkey(ModuleId module) =>
        hotkeys.TryGetValue(module, out var hotkey) ? hotkey : null;

    public ModuleHotkey StopAllHotkey { get; private set; } = ModuleHotkey.StopAllDefault;

    public void SetStopAllHotkey(ModuleHotkey hotkey) => StopAllHotkey = hotkey;

    public void SetModuleHotkey(ModuleId module, ModuleHotkey? hotkey)
    {
        if (hotkey is { } value)
            hotkeys[module] = value;
        else
            hotkeys.Remove(module);
    }

    public InferenceOptions GetInference(InferenceTask task) => inference[task];

    public void SetRegion(WindowRegion region)
    {
        var normalized = region.Normalize();
        if (this.CanEditRegion(RecognitionRegion.Ocr) && Region != normalized)
        {
            Region = normalized;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public string? ApplyRegion(RecognitionRegion kind, WindowRegion region)
    {
        if (!this.CanEditRegion(kind))
            return "请先停止相关模块";
        if (region != region.Normalize())
            return "识别区域超出窗口范围";
        if (kind == RecognitionRegion.Ocr)
            SetRegion(region);
        else
            SetFishingOptions(FishingOptions.WithRegion(kind, region));
        return null;
    }

    public void SetFishingOptions(FishingOptions options)
    {
        if (options == FishingOptions || running[ModuleId.Fishing])
            return;
        FishingOptions = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetPatrolMethod(PatrolMethod method) => SetFishingOptions(FishingOptions with { PatrolMethod = method });

    public void SetBackgroundReel(bool enabled)
    {
        BackgroundReel = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetModuleRunning(ModuleId module, bool value)
    {
        if (value && houseFamilyAutomationRunning)
            return;
        if (value && module is not (ModuleId.Recognition or ModuleId.FriendlyDaily) &&
            running[ModuleId.FriendlyDaily])
            return;
        if (value && module == ModuleId.FriendlyDaily && (SafeMode ||
            running.Any(item => item.Key != ModuleId.Recognition && item.Value)))
            return;
        if (value && module == ModuleId.Dance &&
            (SafeMode || running[ModuleId.Fishing] || running[ModuleId.Wood] ||
             running[ModuleId.Cooking]))
        {
            Notify("跳舞", SafeMode ? "请先关闭安全模式" : "请先停止其他操作模块");
            return;
        }
        if (value && module is ModuleId.Fishing or ModuleId.Wood or ModuleId.Cooking &&
            running[ModuleId.Dance])
        {
            Notify("运行", "跳舞正在运行，请先停止它");
            return;
        }
        if (value && module == ModuleId.Fishing && FishingOptions.Recognition &&
            running[ModuleId.Recognition])
        {
            Notify("钓鱼", "获取统计正在运行，请先停止它或关闭钓鱼识别统计");
            return;
        }
        if (value && module == ModuleId.Recognition && running[ModuleId.Fishing] &&
            FishingOptions.Recognition)
        {
            Notify("获取统计", "钓鱼已启用识别统计，当前由钓鱼占用");
            return;
        }
        if (!value && module == ModuleId.Recognition && running[ModuleId.Fishing] &&
            FishingOptions.Recognition)
            return;
        if (running[module] == value)
            return;

        running[module] = value;
        if (module == ModuleId.Fishing && FishingOptions.Recognition)
            running[ModuleId.Recognition] = value;
        if (module == ModuleId.Wood)
            WoodPaused = false;
        var name = module switch
        {
            ModuleId.Fishing => "钓鱼",
            ModuleId.Wood => "砍树",
            ModuleId.Cooking => "批量烹饪",
            ModuleId.Dance => "跳舞",
            ModuleId.FriendlyDaily => "友邻日常",
            _ => "获取统计"
        };
        Notify(name, value ? GetModule(module).Phase : "已停止");
    }

    public void SelectTarget(WindowTarget target)
    {
        if (IsBusy || Target == target || !Targets.Contains(target))
            return;

        Target = target;
        Notify("窗口", $"已选择{target.Name}");
    }

    public void SetInference(InferenceTask task, InferenceOptions options)
    {
        if (running[ModuleId.Fishing] || inference[task] == options)
            return;

        inference[task] = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSafeMode(bool enabled)
    {
        if (SafeMode == enabled)
            return;

        SafeMode = enabled;
        if (enabled)
        {
            StopHouseFamilyAutomation();
            SetModuleRunning(ModuleId.Dance, false);
            SetModuleRunning(ModuleId.FriendlyDaily, false);
        }
        Notify("调试", enabled ? "已开启安全模式" : "已关闭安全模式");
    }

    public void SetRunAsAdministrator(bool enabled)
    {
        if (RunAsAdministrator == enabled)
            return;

        RunAsAdministrator = enabled;
        Notify("设置", enabled ? "已开启管理员启动" : "已关闭管理员启动");
    }

    public void SetKeepGameForeground(bool enabled)
    {
        if (KeepGameForeground == enabled)
            return;

        KeepGameForeground = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCaptureMethod(ScreenshotMethod method)
    {
        if (!Enum.IsDefined(method) || CaptureMethod == method)
            return;

        CaptureMethod = method;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLogCleanupEnabled(bool enabled)
    {
        if (LogCleanupEnabled == enabled)
            return;

        LogCleanupEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLogRetentionDays(int days)
    {
        days = Math.Clamp(days, 0, 3650);
        if (LogRetentionDays == days)
            return;

        LogRetentionDays = days;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetRunningStatusOverlayEnabled(bool enabled)
    {
        if (runningStatusOverlayEnabled == enabled)
            return;
        runningStatusOverlayEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetDanceOverlayEnabled(bool enabled)
    {
        if (danceOverlayEnabled == enabled)
            return;
        danceOverlayEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetDanceAutoKeyEnabled(bool enabled)
    {
        if (danceAutoKeyEnabled == enabled)
            return;
        danceAutoKeyEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetDancePlaybackOffsetMilliseconds(int milliseconds)
    {
        milliseconds = Math.Clamp(milliseconds, -500, 500);
        if (dancePlaybackOffsetMilliseconds == milliseconds)
            return;
        dancePlaybackOffsetMilliseconds = milliseconds;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetRunningOverlayAppearance(RunningOverlayOptions options)
    {
        options = options.Normalize();
        if (runningOverlayAppearance == options)
            return;
        runningOverlayAppearance = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetDanceOverlayAppearance(DanceOverlayOptions options)
    {
        options = options.Normalize();
        if (danceOverlayAppearance == options)
            return;
        danceOverlayAppearance = options;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSelectedHouseFamily(string family)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryFamily(selectedEntry.Id, family);
    }

    public void SetHouseFamilyEntryFamily(Guid entryId, string family)
    {
        if (!HouseFamilyAutomationCatalog.IsKnownTarget(family) ||
            !CanSelectHouseFamily ||
            houseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Family == family)
            return;
        ReplaceHouseFamilyEntry(entry with { Family = family });
    }

    public void SelectHouseFamilyEntry(Guid? id)
    {
        if (!CanSelectHouseFamily || id is not { } selectedId ||
            !houseFamilyEntries.Any(entry => entry.Id == selectedId) ||
            selectedHouseFamilyEntryId == selectedId)
            return;
        selectedHouseFamilyEntryId = selectedId;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void AddHouseFamilyEntry()
    {
        if (!CanSelectHouseFamily)
            return;
        var entry = HouseFamilyTransferEntry.Create(SelectedHouseFamily);
        houseFamilyEntries.Add(entry);
        selectedHouseFamilyEntryId = entry.Id;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteSelectedHouseFamilyEntry()
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            DeleteHouseFamilyEntry(selectedEntry.Id);
    }

    public void DeleteHouseFamilyEntry(Guid entryId)
    {
        if (!CanDeleteHouseFamilyEntry || !houseFamilyEntries.Any(entry => entry.Id == entryId))
            return;
        houseFamilyEntries.RemoveAll(entry => entry.Id == entryId);
        if (!houseFamilyEntries.Any(entry => entry.Id == selectedHouseFamilyEntryId))
            selectedHouseFamilyEntryId = houseFamilyEntries[0].Id;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSelectedHouseFamilyNote(string note)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryNote(selectedEntry.Id, note);
    }

    public void SetHouseFamilyEntryNote(Guid entryId, string note)
    {
        if (!CanSelectHouseFamily ||
            houseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Note == note)
            return;
        ReplaceHouseFamilyEntry(entry with { Note = note });
    }

    public void SetHouseFamilyOverlayEnabled(bool enabled)
    {
        if (houseFamilyOverlayEnabled == enabled)
            return;
        houseFamilyOverlayEnabled = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetHouseFamilyHotkey(ModuleHotkey? hotkey)
    {
        if (SelectedHouseFamilyEntry is { } selectedEntry)
            SetHouseFamilyEntryHotkey(selectedEntry.Id, hotkey);
    }

    public void SetHouseFamilyEntryHotkey(Guid entryId, ModuleHotkey? hotkey)
    {
        if (!CanSelectHouseFamily ||
            houseFamilyEntries.FirstOrDefault(entry => entry.Id == entryId) is not { } entry ||
            entry.Hotkey == hotkey)
            return;
        ReplaceHouseFamilyEntry(entry with { Hotkey = hotkey });
    }

    private void ReplaceHouseFamilyEntry(HouseFamilyTransferEntry updatedEntry)
    {
        var index = houseFamilyEntries.FindIndex(entry => entry.Id == updatedEntry.Id);
        if (index < 0)
            return;
        houseFamilyEntries[index] = updatedEntry;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void StartHouseFamilyAutomation(Guid? entryId = null)
    {
        if (!CanStartHouseFamilyAutomation ||
            (entryId is { } requestedId && !houseFamilyEntries.Any(entry => entry.Id == requestedId)))
            return;
        houseFamilyAutomationRunning = true;
        houseFamilyAutomationStatus = "预览模拟运行，不会发送输入";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void StopHouseFamilyAutomation()
    {
        if (!houseFamilyAutomationRunning)
            return;
        houseFamilyAutomationRunning = false;
        houseFamilyAutomationStatus = "预览模拟已停止";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetThemeModeKey(string key)
    {
        if (!ThemeManager.IsKnownKey(key) || ThemeModeKey == key)
            return;

        ThemeModeKey = key;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetAccentThemeKey(string key)
    {
        if (!AccentThemeManager.IsKnownKey(key) || AccentThemeKey == key)
            return;

        AccentThemeKey = key;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetPreview(bool enabled)
    {
        if (PreviewVisible == enabled)
            return;

        PreviewVisible = enabled;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void StopAll()
    {
        if (!IsBusy)
            return;

        running[ModuleId.Fishing] = false;
        running[ModuleId.Recognition] = false;
        running[ModuleId.Wood] = false;
        running[ModuleId.Cooking] = false;
        running[ModuleId.Dance] = false;
        running[ModuleId.FriendlyDaily] = false;
        WoodPaused = false;
        houseFamilyAutomationRunning = false;
        houseFamilyAutomationStatus = "预览模拟已停止";
        Notify("运行", "已停止全部任务");
    }

    private void Notify(string source, string message)
    {
        Append(LogLevel.Normal, source, message);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Append(LogLevel level, string source, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, source, message, ++logSequence);
        logs.Insert(0, entry);
        if (logs.Count > 200)
            logs.RemoveAt(logs.Count - 1);
        LogAdded?.Invoke(entry);
    }

    private static string CaptureMethodLabel(ScreenshotMethod method) => method switch
    {
        ScreenshotMethod.WindowsGraphicsCapture => "Windows Graphics Capture (WGC)",
        _ => "PrintWindow"
    };
}
