using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.CreatureOcr;
using XXB.Core.Cooking;
using XXB.Core.Fishing;
using XXB.Core.Woodcutting;
using XXB.Desktop.Themes;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal enum ModuleId { Fishing, Recognition, Wood, Cooking }
internal enum InferenceTask { Detection, LineSegmentation }
internal enum Backend { CPU = 0, DirectML = 1, CUDA = 2, TensorRT = 3 }
internal enum ScreenshotMethod { PrintWindow, WindowsGraphicsCapture }
internal enum MainWindowCloseBehavior { Ask, Exit, HideToTray }
internal enum LogLevel { Normal, Warning, Error }

internal sealed record WindowTarget(string Id, string Name);
internal sealed record ModuleState(ModuleId Id, bool IsRunning, string Phase);
internal sealed record InferenceOptions(Backend Backend, int Threshold, string Model = "");
internal sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message, long Sequence);
internal sealed record RecognitionCount(string Name, int Count);
internal sealed record RecognitionCountGroup(string Habitat, IReadOnlyList<RecognitionCount> Counts)
{
    public int TotalCount => Counts.Sum(count => count.Count);
}
/// <summary>统计明细的一行：本次运行计数与累计计数并列。</summary>
internal sealed record RecognitionDetailRow(string Name, int RunCount, int TotalCount);
/// <summary>统计明细的一类（按栖息地分组），带本次与累计的合计。</summary>
internal sealed record RecognitionDetailGroup(string Habitat, IReadOnlyList<RecognitionDetailRow> Rows)
{
    public int RunTotal => Rows.Sum(row => row.RunCount);
    public int TotalCount => Rows.Sum(row => row.TotalCount);
}
internal sealed record FishingPreset(FishingOptions Options, InferenceOptions Detection, InferenceOptions Line,
    bool BackgroundReel, WindowRegion? Recognition = null, bool KeepInferenceDevices = false);

internal interface IWorkbenchSession
{
    event EventHandler? Changed;
    event Action<LogEntry>? LogAdded;
    IReadOnlyList<WindowTarget> Targets { get; }
    WindowTarget Target { get; }
    bool SafeMode { get; }
    bool RunAsAdministrator => false;
    ScreenshotMethod CaptureMethod => ScreenshotMethod.PrintWindow;
    string CaptureMethodStatus => "";
    void SetCaptureMethod(ScreenshotMethod method) { }
    string ThemeModeKey => ThemeManager.DefaultKey;
    void SetThemeModeKey(string key) { }
    string AccentThemeKey => AccentThemeManager.DefaultKey;
    void SetAccentThemeKey(string key) { }
    bool PreviewVisible { get; }
    bool CalibrationRunning => false;
    bool SupportsCalibration => false;
    YoloModelCatalog ModelCatalog => YoloModelCatalog.Application;
    bool CanApplyCalibration => false;
    string CalibrationStatus => "";
    void SetCalibration(bool enabled) { }
    void ApplyCalibration() { }
    CapturedFrame? PreviewFrame => null;
    FishingPreviewFrame? FishingPreview => null;
    string PreviewStatus => "";
    PreviewPreferences PreviewPreferences => new();
    void SavePreviewPreferences(PreviewPreferences preferences) { }
    string DataDirectory => "data";
    string LogDirectory => "data/logs";
    bool LogCleanupEnabled => true;
    int LogRetentionDays => 0;
    void SetLogCleanupEnabled(bool enabled) { }
    void SetLogRetentionDays(int days) { }
    void OpenLogDirectory() { }
    WindowRegion Region => new(115, 606, 114, 36);
    bool BackgroundReel => false;
    void SetBackgroundReel(bool enabled) { }
    IReadOnlyList<string> FishingTemplates => [];
    string? SelectedFishingTemplate => null;
    void ApplyFishingTemplate(string name) { }
    FishingPreset CurrentFishingPreset => new(FishingOptions, GetInference(InferenceTask.Detection),
        GetInference(InferenceTask.LineSegmentation), BackgroundReel, Region);
    FishingPreset? ReadFishingTemplate(string name) => null;
    void SaveFishingTemplate(string name, bool overwrite) { }
    void RenameFishingTemplate(string name, string newName) { }
    void DeleteFishingTemplate(string name) { }
    void SetRegion(WindowRegion region) { }
    string? ApplyRegion(RecognitionRegion kind, WindowRegion region);
    bool IsRegionFrameCurrent(CapturedFrame frame) => true;
    void RefreshTargets() { }
    bool HasCatalogEditor => false;
    IReadOnlyList<CatalogEntry> GetCatalog() => [];
    void SaveCatalog(IReadOnlyList<CatalogEntry> entries) { }
    PatrolMethod PatrolMethod => PatrolMethod.WhiteLine;
    void SetPatrolMethod(PatrolMethod method) { }
    FishingOptions FishingOptions => new();
    void SetFishingOptions(FishingOptions options) { }
    WoodOptions WoodOptions => new();
    void SetWoodOptions(WoodOptions options) { }
    CookingOptions CookingOptions => new();
    void SetCookingOptions(CookingOptions options) { }
    bool WoodPaused => false;
    void ToggleWoodPause() { }
    IReadOnlyList<LogEntry> Logs { get; }
    IReadOnlyList<RecognitionCountGroup> RecognitionGroups { get; }
    /// <summary>本次运行（一次启停）的识别统计；不支持时为空。</summary>
    IReadOnlyList<RecognitionCountGroup> RecognitionRunGroups => [];
    /// <summary>明细：本次运行与累计并列，供统计页表格使用。</summary>
    IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups => [];
    ModuleState GetModule(ModuleId module);
    ModuleHotkey? GetModuleHotkey(ModuleId module);
    void SetModuleHotkey(ModuleId module, ModuleHotkey? hotkey);
    InferenceOptions GetInference(InferenceTask task);
    void SetModuleRunning(ModuleId module, bool running);
    void SelectTarget(WindowTarget target);
    void SetInference(InferenceTask task, InferenceOptions options);
    void SetSafeMode(bool enabled);
    void SetRunAsAdministrator(bool enabled) { }
    void SetPreview(bool enabled);
    void StopAll();
}

internal static class WorkbenchInference
{
    internal static (string Path, OnnxBackend Backend, string CacheDirectory) ResolveYolo(
        this IWorkbenchSession session, YoloModelKind kind, string model, Backend backend) =>
        (session.ModelCatalog.RequirePath(kind, model), backend switch
        {
            Backend.CPU => OnnxBackend.CPU,
            Backend.DirectML => OnnxBackend.DirectML,
            Backend.CUDA => OnnxBackend.CUDA,
            Backend.TensorRT => OnnxBackend.TensorRT,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        }, Path.Combine(session.DataDirectory, "cache", "tensorrt"));
}
