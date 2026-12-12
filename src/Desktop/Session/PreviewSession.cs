using XXB.Core.Abstractions;
using XXB.Core.Cooking;
using XXB.Core.Fishing;
using XXB.Core.Woodcutting;
using XXB.Desktop.Themes;

namespace XXB.Desktop.Session;

internal sealed class PreviewSession : IWorkbenchSession
{
    private readonly Dictionary<ModuleId, bool> running = new()
    {
        [ModuleId.Fishing] = false,
        [ModuleId.Recognition] = false,
        [ModuleId.Wood] = false,
        [ModuleId.Cooking] = false
    };

    private readonly Dictionary<InferenceTask, InferenceOptions> inference = new()
    {
        [InferenceTask.Detection] = new(Backend.DirectML, 46),
        [InferenceTask.LineSegmentation] = new(Backend.DirectML, 58)
    };

    private readonly Dictionary<ModuleId, ModuleHotkey> hotkeys = [];
    private readonly List<LogEntry> logs = [];
    private long logSequence;

    public PreviewSession()
    {
        Target = Targets[0];
        Append(LogLevel.Error, "推理", "示例：上一会话初始化失败。");
        Append(LogLevel.Warning, "截图", "示例：短暂丢帧，已恢复。");
        Append(LogLevel.Normal, "运行", "界面预览已就绪。");
    }

    public event EventHandler? Changed;
    public event Action<LogEntry>? LogAdded;
    public IReadOnlyList<WindowTarget> Targets { get; } =
        [new("game", "默认游戏窗口"), new("example", "自选窗口（示例）")];
    public WindowTarget Target { get; private set; }
    public bool SafeMode { get; private set; } = true;
    public bool RunAsAdministrator { get; private set; }
    public ScreenshotMethod CaptureMethod { get; private set; }
    public string CaptureMethodStatus => $"当前选择：{CaptureMethodLabel(CaptureMethod)}";
    public string ThemeModeKey { get; private set; } = ThemeManager.DefaultKey;
    public string AccentThemeKey { get; private set; } = AccentThemeManager.DefaultKey;
    public bool PreviewVisible { get; private set; }
    public string PreviewStatus => "等待检测画面";
    public PreviewPreferences PreviewPreferences { get; private set; } = new();
    public void SavePreviewPreferences(PreviewPreferences preferences) => PreviewPreferences = preferences;
    public string LogDirectory => "data/logs";
    public bool LogCleanupEnabled { get; private set; } = true;
    public int LogRetentionDays { get; private set; }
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
    public IReadOnlyList<RecognitionCountGroup> RecognitionGroups { get; } =
        [new("河流", [new("溪鱼", 6), new("河螺", 2)]), new("海岸", [new("银鳍鱼", 4)])];
    public IReadOnlyList<RecognitionCountGroup> RecognitionRunGroups => RecognitionGroups;
    public IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups { get; } =
    [
        new("河流", [new("溪鱼", 6, 6), new("河螺", 2, 2)]),
        new("海岸", [new("银鳍鱼", 4, 4)])
    ];

    private bool IsBusy => running.Values.Any(active => active);

    public ModuleState GetModule(ModuleId module)
    {
        var active = running[module];
        var phase = !active ? "待启动" : module switch
        {
            ModuleId.Fishing => "等待咬钩",
            ModuleId.Wood => WoodPaused ? "已暂停" : "第 1 行 · 第 1 棵",
            ModuleId.Cooking => "搜索跳过提示",
            _ => "正在识别"
        };
        return new ModuleState(module, active, phase);
    }

    public ModuleHotkey? GetModuleHotkey(ModuleId module) =>
        hotkeys.TryGetValue(module, out var hotkey) ? hotkey : null;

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
        if (running[module] == value)
            return;

        running[module] = value;
        if (module == ModuleId.Wood)
            WoodPaused = false;
        var name = module switch
        {
            ModuleId.Fishing => "钓鱼",
            ModuleId.Wood => "砍树",
            ModuleId.Cooking => "批量烹饪",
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
        Notify("调试", enabled ? "已开启安全模式" : "已关闭安全模式");
    }

    public void SetRunAsAdministrator(bool enabled)
    {
        if (RunAsAdministrator == enabled)
            return;

        RunAsAdministrator = enabled;
        Notify("设置", enabled ? "已开启管理员启动" : "已关闭管理员启动");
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
        WoodPaused = false;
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
