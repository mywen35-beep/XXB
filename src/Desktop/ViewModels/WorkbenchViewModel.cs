using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using XXB.Core.Fishing;
using XXB.Desktop;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;
using XXB.Desktop.Themes;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel : INotifyPropertyChanged
{
    private const string GitHubRepositoryUrl = "https://github.com/mywen35-beep/XXB";
    private readonly IWorkbenchSession session;
    private readonly UiCommand stopAll;
    private readonly bool isChildSession;
    private readonly ChildSessionDataStore? childSessionData;
    private readonly ObservableCollection<string> childSessionLogs = [];
    private string childSessionGamePath = "";
    private string childSessionStatus = "尚未连接";
    private bool canConnectChildSession;
    private bool canStopChildSession;
    private uint? childSessionWindowSessionId;
    private int desktopTwinTab;
    private string page = "Run";
    private int debugTab;
    private ModuleRow? selectedModule;
    private string? catalogError;
    private long? recognitionStartedTimestamp;
    private TimeSpan? recognitionAccumulatedDuration;
    private long? recognitionRunStartedTimestamp;
    private TimeSpan? recognitionRunDuration;
    private bool recognitionWasRunning;
    private readonly DispatcherTimer runtimeTimer;
    private readonly DispatcherTimer logTimer;
    private readonly object pendingLogsLock = new();
    private readonly Queue<LogEntry> pendingLogs = [];
    private readonly LogRowCollection logRows = new();
    private long lastLogSequence;
    private int logViewActive;

    public WorkbenchViewModel(IWorkbenchSession session, bool isChildSession = false)
    {
        this.session = session;
        this.isChildSession = isChildSession;
        childSessionData = isChildSession ? null : new ChildSessionDataStore(session.DataDirectory);
        childSessionGamePath = childSessionData?.SelectedExecutablePath ?? "";
        canConnectChildSession = File.Exists(childSessionGamePath);
        Logs = new ReadOnlyObservableCollection<LogRow>(logRows);
        Navigate = new UiCommand(value =>
        {
            if (value is string destination && Page != destination)
            {
                CancelRegionEdits();
                Page = destination;
                UpdateLogViewActivation();
                Refresh();
            }
        });
        Fishing = new ModuleRow(this, session, ModuleId.Fishing, "钓鱼", "\uE7FC");
        Recognition = new ModuleRow(this, session, ModuleId.Recognition, "获取统计", "\uE8A1");
        Wood = new ModuleRow(this, session, ModuleId.Wood, "砍树", "\uE8B8");
        Cooking = new ModuleRow(this, session, ModuleId.Cooking, "批量烹饪", "\uE7B8");
        Modules = [Fishing, Recognition, Wood, Cooking];
        VisibleModules = [Fishing, Wood, Cooking];
        InitializeWoodControls();
        SelectedModule = Fishing;
        runtimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        runtimeTimer.Tick += (_, _) => Recognition.Refresh();
        logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        logTimer.Tick += (_, _) => FlushPendingLogs();
        stopAll = new UiCommand(_ => session.StopAll(), () => !CanSelectTarget);
        ToggleCalibration = new UiCommand(_ => session.SetCalibration(!session.CalibrationRunning),
            () => session.CalibrationRunning ||
                session.SupportsCalibration && !session.SafeMode && !Fishing.IsRunning && !Wood.IsRunning);
        ApplyCalibration = new UiCommand(_ => session.ApplyCalibration(),
            () => session.CanApplyCalibration && !Fishing.IsRunning);
        BenchmarkFishModel = new UiCommand(async _ => await RunBenchmarkAsync(YoloModelKind.Fish),
            () => CanBenchmark(YoloModelKind.Fish));
        BenchmarkPatrolModel = new UiCommand(async _ => await RunBenchmarkAsync(PatrolModelKind),
            () => CanBenchmark(PatrolModelKind));
        ImportYoloModel = new UiCommand(ImportYoloModelFromDialog,
            () => !modelImportInProgress);
        TogglePreview = new UiCommand(_ => session.SetPreview(!session.PreviewVisible));
        OpenFishingTutorial = new UiCommand(_ => ShowFishingTutorial());
        OpenDesktopTwinHelp = new UiCommand(_ => ShowDesktopTwinHelp());
        OpenGitHubRepository = new UiCommand(_ => OpenGitHubRepositoryPage());
        SelectChildSessionGame = new UiCommand(SelectChildSessionGamePath, () => !this.isChildSession);
        ConnectChildSession = new UiCommand(_ => ChildSessionConnectRequested?.Invoke(this, EventArgs.Empty),
            () => CanConnectChildSession);
        ShowChildSessionWindow = new UiCommand(
            _ => ChildSessionWindowShowRequested?.Invoke(this, EventArgs.Empty),
            () => CanShowChildSessionWindow);
        StopChildSession = new UiCommand(_ => ChildSessionStopRequested?.Invoke(this, EventArgs.Empty),
            () => !this.isChildSession && canStopChildSession);
        CheckRuntimeEnvironment = new UiCommand(owner =>
        {
            var dialog = new RuntimeEnvironmentDialog { Owner = owner as Window ?? Application.Current?.MainWindow };
            dialog.ShowDialog();
        });
        PickPreviewRegion = new UiCommand(parameter =>
        {
            if (parameter is RecognitionRegion kind && session.CanEditRegion(kind))
            {
                CancelRegionEdits();
                PreviewRegionRequested?.Invoke(kind);
            }
        });
        RefreshTargets = new UiCommand(_ => session.RefreshTargets(), () => CanSelectTarget);
        OpenLogDirectory = new UiCommand(_ => session.OpenLogDirectory());
        SaveAsFishingTemplate = new UiCommand(_ => SaveFishingTemplateAs(), () => CanEditPatrolMethod);
        RenameFishingTemplate = new UiCommand(_ => RenameSelectedFishingTemplate(), HasEditableTemplate);
        SaveFishingTemplate = new UiCommand(_ => ConfirmTemplateSave(), HasEditableTemplate);
        DeleteFishingTemplate = new UiCommand(_ => DeleteSelectedFishingTemplate(), HasEditableTemplate);
        CancelTemplateChange = new UiCommand(_ => ClearTemplateConfirmation());
        CommitTemplateChange = new UiCommand(_ =>
        {
            var name = SelectedFishingTemplate!;
            ClearTemplateConfirmation();
            TemplateAction(() => session.SaveFishingTemplate(name, true));
        }, () => HasEditableTemplate() && saveTemplateConfirmationPending);
        EditCatalog = new UiCommand(_ =>
        {
            catalogError = null;
            try
            {
                var editor = new Views.CatalogEditor(session) { Owner = Application.Current.MainWindow };
                editor.ShowDialog();
            }
            catch (Exception error)
            {
                catalogError = $"无法打开目录：{error.Message}";
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CatalogError)));
        }, () => session.HasCatalogEditor && !Recognition.IsRunning);
        ExportRecognition = new UiCommand(_ => ExportRecognitionStatistics());
        AlignFields =
        [
            Field("左侧到位区起点", 0, 99, o => o.LeftStart, (o, x) => o with { LeftStart = Math.Min(x, o.LeftEnd) }, "%"),
            Field("左侧到位区终点", 0, 99, o => o.LeftEnd, (o, x) => o with { LeftEnd = Math.Clamp(x, o.LeftStart, o.RightStart) }, "%"),
            Field("右侧到位区起点", 0, 100, o => o.RightStart, (o, x) => o with { RightStart = Math.Clamp(x, o.LeftEnd, o.RightEnd) }, "%"),
            Field("右侧到位区终点", 0, 100, o => o.RightEnd, (o, x) => o with { RightEnd = Math.Max(x, o.RightStart) }, "%")
        ];
        LeftAlignment = new("左侧到位区", AlignFields[0], AlignFields[1], "%");
        RightAlignment = new("右侧到位区", AlignFields[2], AlignFields[3], "%");
        CastFields =
        [
            Field("短按后对准等待", 0, 15000, o => (int)Math.Round(o.RangeDwell * 1000), (o, x) => o with { RangeDwell = x / 1000d }, "ms"),
            Field("抛竿按住保护", 50, 15000, o => (int)Math.Round(o.FloatTimeout * 1000), (o, x) => o with { FloatTimeout = x / 1000d }, "ms"),
            Field("短按 W 时长", 20, 1000, o => o.ForwardMilliseconds, (o, x) => o with { ForwardMilliseconds = x }, "ms"),
            Field("拖动修正系数 X", 10, 2000, o => (int)Math.Round(o.MouseScaleX * 100), (o, x) => o with { MouseScaleX = x / 100d }),
            Field("拖动修正系数 Y", 10, 2000, o => (int)Math.Round(o.MouseScaleY * 100), (o, x) => o with { MouseScaleY = x / 100d }),
            CastField("拖漂移动速度", 500, 5000, o => o.DragSpeed, (o, x) => o with { DragSpeed = x }, "px/s"),
            CastField("鱼框边缘距离", 10, 200, o => o.Arrival, (o, x) => o with { Arrival = x }, "px"),
            CastField("拖漂到位停留", 0, 1500, o => o.HoldMilliseconds, (o, x) => o with { HoldMilliseconds = x }, "ms"),
            Field("失败几次后凑近", 1, 10, o => o.CastRetryLimit, (o, x) => o with { CastRetryLimit = x }, "次"),
            Field("凑近 W 时长", 20, 2000, o => o.ApproachForwardMilliseconds,
                (o, x) => o with { ApproachForwardMilliseconds = x }, "ms")
        ];
        DetectionFields =
        [
            Field("正常鱼漂（id1）", 5, 95, o => o.FloatThreshold, (o, x) => o with { FloatThreshold = x }, "%"),
            Field("失败鱼漂（id2）", 5, 95, o => o.AlternateFloatThreshold, (o, x) => o with { AlternateFloatThreshold = x }, "%"),
            FindField("IOU 阈值", 10, 90, o => o.OverlapThreshold, (o, x) => o with { OverlapThreshold = x }, "%")
        ];
        FindFields =
        [
            FindField("转视角速度", 500, 5000, o => o.TurnSpeed, (o, x) => o with { TurnSpeed = x }, "px/s"),
            FindField("停巡线窗口", FishingCycle.MinimumSightingWindowMilliseconds,
                FishingCycle.MaximumSightingWindowMilliseconds,
                o => o.SightingWindowMilliseconds, (o, x) => o with { SightingWindowMilliseconds = x }, "ms"),
            FindField("停巡线命中率", FishingCycle.MinimumSightingHitPercent, 100,
                o => o.SightingHitPercent, (o, x) => o with { SightingHitPercent = x }, "%"),
            .. RegionFields("寻路找鱼", RecognitionRegion.PatrolFind),
            .. RegionFields("其他阶段找鱼", RecognitionRegion.GeneralFind)
        ];
        CommonFields =
        [
            Field("X", 0, 1919, o => o.WhiteLine.FeetX, (o, x) => o with { WhiteLine = o.WhiteLine with { FeetX = x } }),
            Field("Y", 0, 1079, o => o.WhiteLine.FeetY, (o, x) => o with { WhiteLine = o.WhiteLine with { FeetY = x } })
        ];
        WhiteLineFields =
        [
            Field("每帧转动量（转动速度）", 1, 500, o => o.LineTurn, (o, x) => o with { LineTurn = x }),
            Field("寻路时角度", 90, 270, o => o.WhiteLine.Arc, (o, x) => o with { WhiteLine = o.WhiteLine with { Arc = x } }, "°"),
            Field("检测环内径", 10, 300, o => o.WhiteLine.InnerRadius, (o, x) => o with { WhiteLine = o.WhiteLine with { InnerRadius = Math.Min(x, o.WhiteLine.OuterRadius) } }),
            Field("检测环外径", 80, 800, o => o.WhiteLine.OuterRadius, (o, x) => o with { WhiteLine = o.WhiteLine with { OuterRadius = Math.Max(x, o.WhiteLine.InnerRadius) } }),
            Field("最少白点", 5, 150, o => o.WhiteLine.MinimumPoints, (o, x) => o with { WhiteLine = o.WhiteLine with { MinimumPoints = x } }),
            Field("范围扩张", 0, 600, o => o.WhiteLine.RadiusGrowth, (o, x) => o with { WhiteLine = o.WhiteLine with { RadiusGrowth = x } }),
            Field("厚度过滤", 0, 300, o => o.WhiteLine.MaximumHalfWidth, (o, x) => o with { WhiteLine = o.WhiteLine with { MaximumHalfWidth = x } }),
            Field("保留前 K 大块", 0, 20, o => o.WhiteLine.TopComponents, (o, x) => o with { WhiteLine = o.WhiteLine with { TopComponents = x } }),
            Field("脚下安全距离", 0, 120, o => o.WhiteLine.FeetGap, (o, x) => o with { WhiteLine = o.WhiteLine with { FeetGap = x } }),
            Field("最小径向跨度", 0, 400, o => o.WhiteLine.MinimumRadialSpan, (o, x) => o with { WhiteLine = o.WhiteLine with { MinimumRadialSpan = x } }),
            Field("转视角时角度 起", 0, 270, o => o.WhiteLine.ResumeFrom, (o, x) => o with { WhiteLine = o.WhiteLine with { ResumeFrom = Math.Min(x, o.WhiteLine.ResumeTo) } }, "°"),
            Field("转视角时角度 止", 0, 270, o => o.WhiteLine.ResumeTo, (o, x) => o with { WhiteLine = o.WhiteLine with { ResumeTo = Math.Max(x, o.WhiteLine.ResumeFrom) } }, "°"),
            Field("寻路 D 按住", 50, 2000, o => o.WhiteLine.DPulseMilliseconds,
                (o, x) => o with { WhiteLine = o.WhiteLine with { DPulseMilliseconds = x } }, "ms"),
            Field("寻路 D 间隔", 200, 5000, o => o.WhiteLine.DPulseIntervalMilliseconds,
                (o, x) => o with { WhiteLine = o.WhiteLine with { DPulseIntervalMilliseconds = x } }, "ms")
        ];
        DetectionRing = new("检测环（内径-外径）", WhiteLineFields[2], WhiteLineFields[3], "px");
        // 寻路时角度：起/止都可调，角度按屏幕坐标（0=右、90=下、180=左、270=上）顺时针从「起」扫到「止」，
        // 跨 0° 自动回绕。存的是 ArcStart + Arc（扫过的角度），默认 45→180 等于原来的 Arc=135。
        PatrolAngle = new("寻路时角度",
            Field("起", 0, 359, o => o.WhiteLine.SectorStart,
                (o, x) =>
                {
                    var end = o.WhiteLine.ArcEnd;
                    return o with
                    {
                        WhiteLine = o.WhiteLine with
                        {
                            ArcStart = x,
                            Arc = Math.Clamp(((end - x) % 360 + 360) % 360, 10, 359)
                        }
                    };
                }, "°"),
            Field("止", 0, 359, o => o.WhiteLine.ArcEnd,
                (o, x) => o with
                {
                    WhiteLine = o.WhiteLine with
                    {
                        Arc = Math.Clamp(((x - o.WhiteLine.SectorStart) % 360 + 360) % 360, 10, 359)
                    }
                }, "°"), "°");
        ResumeAngle = new("转视角时角度", WhiteLineFields[10], WhiteLineFields[11], "°");
        CoastlineFields =
        [
            Field("实例置信度", 5, 95, o => o.Coastline.Confidence, (o, x) => o with { Coastline = o.Coastline with { Confidence = x } }, "%"),
            Field("掩码阈值", 5, 95, o => o.Coastline.MaskThreshold, (o, x) => o with { Coastline = o.Coastline with { MaskThreshold = x } }, "%"),
            Field("面海目标 X", 20, 80, o => o.Coastline.TargetX, (o, x) => o with { Coastline = o.Coastline with { TargetX = x } }, "%"),
            Field("海岸转向速度", 200, 8000, o => o.Coastline.TurnSpeed, (o, x) => o with { Coastline = o.Coastline with { TurnSpeed = x } }, "px/s"),
            Field("海岸最小转向速度", 200, 8000, o => o.Coastline.MinimumTurnSpeed, (o, x) => o with { Coastline = o.Coastline with { MinimumTurnSpeed = x } }, "px/s"),
            Field("目标岸距", 40, 350, o => o.Coastline.ShoreGap, (o, x) => o with { Coastline = o.Coastline with { ShoreGap = x } }),
            CoastTime("后退", o => o.DockBack, (o, x) => o with { DockBack = x }, "S+D"),
            CoastTime("侧移", o => o.DockRight, (o, x) => o with { DockRight = x }, "A/D"),
            CoastTime("前进", o => o.DockForward, (o, x) => o with { DockForward = x }, "W"),
            CoastTime("动作结束后等待", o => o.DockCooldown, (o, x) => o with { DockCooldown = x }),
            Field("鼠标发送周期", 4, 200, o => o.Coastline.MouseStepMilliseconds,
                (o, x) => o with { Coastline = o.Coastline with { MouseStepMilliseconds = x } }, "ms"),
            Field("无鱼移鼠间隔", 5, 300, o => o.Coastline.NoFishNudgeSeconds,
                (o, x) => o with { Coastline = o.Coastline with { NoFishNudgeSeconds = x } }, "s"),
            Field("无鱼移鼠距离", 1, 300, o => o.Coastline.NoFishNudgePixels,
                (o, x) => o with { Coastline = o.Coastline with { NoFishNudgePixels = x } }, "px")
        ];
        InitializeVisionFields();
        InitializeFishingLayout();
        session.Changed += (_, _) => Refresh();
        session.LogAdded += OnLogAdded;
        InitializeChildControl();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Page { get => page; private set => page = value; }
    public ICommand Navigate { get; }
    public UiCommand OpenLogDirectory { get; }
    public UiCommand OpenFishingTutorial { get; }
    public UiCommand OpenDesktopTwinHelp { get; }
    public UiCommand OpenGitHubRepository { get; }
    public UiCommand SelectChildSessionGame { get; }
    public UiCommand ConnectChildSession { get; }
    public UiCommand ShowChildSessionWindow { get; }
    public UiCommand StopChildSession { get; }
    public UiCommand CheckRuntimeEnvironment { get; }
    public ICommand StopAll => stopAll;
    public ICommand TogglePreview { get; }
    public ICommand PickPreviewRegion { get; }
    internal event Action<RecognitionRegion>? PreviewRegionRequested;
    internal event EventHandler? ChildSessionConnectRequested;
    internal event EventHandler? ChildSessionWindowShowRequested;
    internal event EventHandler? ChildSessionStopRequested;
    public IReadOnlyList<string> ChildSessionLogs => childSessionLogs;
    public string ChildSessionGamePath => childSessionGamePath;
    public string ChildSessionStatus => childSessionStatus;
    public bool CanConnectChildSession =>
        !isChildSession && childSessionWindowSessionId is null &&
        File.Exists(childSessionGamePath) && canConnectChildSession;
    public bool CanShowChildSessionWindow => !isChildSession && childSessionWindowSessionId is not null;

    internal void AddChildSessionLog(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => AddChildSessionLog(message)));
            return;
        }

        childSessionLogs.Insert(0, $"{DateTime.Now:HH:mm:ss} {message}");
        if (childSessionLogs.Count > 200)
            childSessionLogs.RemoveAt(childSessionLogs.Count - 1);
    }

    internal void SetChildSessionState(string status, bool canConnect, bool canStop, uint? sessionId)
    {
        childSessionStatus = status;
        canConnectChildSession = canConnect;
        canStopChildSession = canStop;
        childSessionWindowSessionId = sessionId;
        SetChildControlSession(sessionId);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSessionStatus)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanConnectChildSession)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanShowChildSessionWindow)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        ConnectChildSession.Requery();
        ShowChildSessionWindow.Requery();
        StopChildSession.Requery();
        LaunchChildSessionGame.Requery();
    }

    private void ExportRecognitionStatistics()
    {
        var path = Path.Combine(session.DataDirectory, "exports", "识别统计.csv");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
            var csv = RecognitionCsvExport.Build(
                session.RecognitionDetailGroups, DateTime.Now, RecognitionRuntime,
                RecognitionTotalCount, existing);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.Move(temporary, path, overwrite: true);
            RecognitionExportStatus = $"已导出：{path}";
        }
        catch (Exception error)
        {
            RecognitionExportStatus = $"导出失败：{error.Message}";
        }

        Recognition.Refresh();
    }

    private void SelectChildSessionGamePath(object? parameter)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要在桌面分身中启动的游戏",
            Filter = "应用程序 (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(parameter as Window ?? Application.Current?.MainWindow) != true)
            return;

        try
        {
            childSessionData!.SaveSelectedExecutablePath(dialog.FileName);
            childSessionGamePath = Path.GetFullPath(dialog.FileName);
            canConnectChildSession = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSessionGamePath)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanConnectChildSession)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
            ConnectChildSession.Requery();
            LaunchChildSessionGame.Requery();
            AddChildSessionLog($"游戏路径已设置：{childSessionGamePath}");
        }
        catch (Exception error)
        {
            AddChildSessionLog($"保存游戏路径失败：{error.GetBaseException().Message}");
        }
    }

    public UiCommand ToggleCalibration { get; }
    public UiCommand ApplyCalibration { get; }
    public bool SupportsCalibration => session.SupportsCalibration;
    public string CalibrationLabel => session.CalibrationRunning ? "取消拖动修正" : "拖动修正";
    public string CalibrationStatus => session.CalibrationStatus;
    public UiCommand RefreshTargets { get; }
    public UiCommand EditCatalog { get; }
    public UiCommand ExportRecognition { get; }
    internal string RecognitionExportStatus { get; private set; } = "";
    public string? CatalogError => catalogError;
    public ModuleRow Fishing { get; }
    public ModuleRow Recognition { get; }
    public ModuleRow Cooking { get; }
    public IReadOnlyList<ModuleRow> Modules { get; }
    /// <summary>运行页左侧显示的模块；获取统计改为通用 OCR 开关，不再占一行。</summary>
    public IReadOnlyList<ModuleRow> VisibleModules { get; }
    public ModuleRow? SelectedModule
    {
        get => selectedModule;
        set
        {
            if (value is null || value == selectedModule)
                return;
            selectedModule = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedModule)));
        }
    }
    public IReadOnlyList<WindowTarget> Targets => session.Targets;
    public WindowTarget Target { get => session.Target; set => session.SelectTarget(value); }
    public int RunningCount => Modules.Count(module => module.IsRunning);
    public string RecognitionRuntime => FormatRuntime(recognitionStartedTimestamp is { } started
        ? (recognitionAccumulatedDuration ?? TimeSpan.Zero) + Stopwatch.GetElapsedTime(started)
        : recognitionAccumulatedDuration);
    /// <summary>本次运行耗时：运行时实时计时，停止后保留最后一次的最终值。</summary>
    public string RecognitionRunRuntime => FormatRuntime(recognitionRunStartedTimestamp is { } runStarted
        ? Stopwatch.GetElapsedTime(runStarted)
        : recognitionRunDuration);
    public int RecognitionTotalCount => RecognitionGroups.Sum(group => group.Counts.Sum(count => count.Count));
    public int RecognitionRunTotalCount => session.RecognitionRunGroups.Sum(group => group.Counts.Sum(count => count.Count));
    public bool CanSelectTarget => RunningCount == 0 && CanEditFishing;
    public string TargetStatus => CanSelectTarget ? "" : "运行期间锁定";
    public bool SafeMode { get => session.SafeMode; set => session.SetSafeMode(value); }
    public bool RunAsAdministrator
    {
        get => session.RunAsAdministrator;
        set
        {
            if (session.RunAsAdministrator == value)
                return;

            session.SetRunAsAdministrator(value);
            if (!value || session is not WorkingSession)
                return;

            const string prompt = "已保存管理员启动设置。是否立即以管理员身份重启？\n选择“否”后，设置将在下次启动时生效。";
            var owner = Application.Current?.MainWindow;
            var answer = owner is null
                ? MessageBox.Show(prompt, "管理员启动", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(owner, prompt, "管理员启动", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;

            if (!StartupElevation.TryRestartAsAdministrator(out var error))
            {
                if (error is not null)
                {
                    const string title = "管理员启动失败";
                    var message = $"无法立即以管理员身份重启：{error}\n管理员启动设置已保留，下次启动时仍会请求权限。";
                    if (owner is null)
                        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                    else
                        MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }

            owner?.Close();
        }
    }
    public IReadOnlyList<ThemeModeChoice> ThemeModeChoices => ThemeManager.Choices;
    public IReadOnlyList<string> CaptureMethodChoices { get; } =
        ["PrintWindow", "Windows Graphics Capture (WGC)"];
    public int CaptureMethodIndex
    {
        get => (int)session.CaptureMethod;
        set
        {
            if (Enum.IsDefined((ScreenshotMethod)value))
                session.SetCaptureMethod((ScreenshotMethod)value);
        }
    }
    public string CaptureMethodStatus => session.CaptureMethodStatus;
    public string ThemeModeKey
    {
        get => session.ThemeModeKey;
        set
        {
            if (!ThemeManager.IsKnownKey(value) || session.ThemeModeKey == value)
                return;

            session.SetThemeModeKey(value);
            ThemeManager.Apply(session.ThemeModeKey);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeKey)));
        }
    }
    public IReadOnlyList<AccentThemeChoice> AccentThemeChoices => AccentThemeManager.Choices;
    public string AccentThemeKey
    {
        get => session.AccentThemeKey;
        set
        {
            if (!AccentThemeManager.IsKnownKey(value) || session.AccentThemeKey == value)
                return;

            session.SetAccentThemeKey(value);
            AccentThemeManager.Apply(session.AccentThemeKey);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentThemeKey)));
        }
    }
    public bool PreviewVisible => session.PreviewVisible;
    internal IWorkbenchSession Session => session;
    public string DataDirectory => session.DataDirectory;
    public IReadOnlyList<string> CloseBehaviorChoices { get; } = ["每次询问", "退出软件", "最小化到托盘"];
    public int CloseBehaviorIndex
    {
        get => session is WorkingSession workingSession ? (int)workingSession.CloseBehavior : 0;
        set
        {
            if (session is WorkingSession workingSession && Enum.IsDefined((MainWindowCloseBehavior)value))
                workingSession.SetCloseBehavior((MainWindowCloseBehavior)value);
        }
    }
    public string LogDirectory => session.LogDirectory;
    public bool LogCleanupEnabled
    {
        get => session.LogCleanupEnabled;
        set => session.SetLogCleanupEnabled(value);
    }
    public int LogRetentionDays
    {
        get => session.LogRetentionDays;
        set => session.SetLogRetentionDays(value);
    }
    public string LogCleanupStatus
    {
        get
        {
            if (!session.LogCleanupEnabled)
                return "定期清理已关闭";

            if (session.LogRetentionDays == 0)
                return "软件正常退出时删除全部日志文件";

            return $"保留最近 {session.LogRetentionDays} 天的日志，启动时清理更早的文件";
        }
    }
    public bool BackgroundReel { get => session.BackgroundReel; set => session.SetBackgroundReel(value); }
    public int RoiX { get => session.Region.X; set => session.SetRegion(session.Region with { X = value }); }
    public int RoiY { get => session.Region.Y; set => session.SetRegion(session.Region with { Y = value }); }
    public int RoiWidth { get => session.Region.Width; set => session.SetRegion(session.Region with { Width = value }); }
    public int RoiHeight { get => session.Region.Height; set => session.SetRegion(session.Region with { Height = value }); }
    public bool CanEditFishing => !session.CalibrationRunning;
    public bool CanEditInferenceDevice => CanEditFishing && !Fishing.IsRunning;
    public bool CanEditPatrolMethod => CanEditFishing && !Fishing.IsRunning;
    public IReadOnlyList<string> PatrolMethods { get; } = ["白线绕行", "海岸环行"];
    public int PatrolMethodIndex { get => (int)session.PatrolMethod; set { if (value is 0 or 1) session.SetPatrolMethod((PatrolMethod)value); } }
    public bool UsesWhiteLine => session.PatrolMethod == PatrolMethod.WhiteLine;
    public IReadOnlyList<string> WhiteLineRings { get; } = ["外圈", "内圈"];
    public int WhiteLineRingIndex
    {
        get => session.FishingOptions.WhiteLine.InnerRing ? 1 : 0;
        set
        {
            if (value is not (0 or 1))
                return;
            var options = session.FishingOptions;
            session.SetFishingOptions(options with
            {
                WhiteLine = options.WhiteLine with { InnerRing = value == 1 }
            });
        }
    }
    public IReadOnlyList<FishingField> AlignFields { get; }
    public IReadOnlyList<FishingField> CastFields { get; }
    public IReadOnlyList<FishingField> DetectionFields { get; }
    public IReadOnlyList<FishingField> FindFields { get; }
    public IReadOnlyList<FishingField> CommonFields { get; }
    public IReadOnlyList<FishingField> WhiteLineFields { get; }
    public IReadOnlyList<FishingField> CoastlineFields { get; }
    public bool AutoPatrol { get => session.FishingOptions.AutoPatrol; set => session.SetFishingOptions(session.FishingOptions with { AutoPatrol = value }); }
    public bool Sprint { get => session.FishingOptions.Sprint; set => session.SetFishingOptions(session.FishingOptions with { Sprint = value }); }
    public bool AutoFind { get => session.FishingOptions.AutoFind; set => session.SetFishingOptions(session.FishingOptions with { AutoFind = value }); }
    public bool AutoCast { get => session.FishingOptions.Cast; set => session.SetFishingOptions(session.FishingOptions with { Cast = value }); }
    public bool AutoReel { get => session.FishingOptions.Reel; set => session.SetFishingOptions(session.FishingOptions with { Reel = value }); }
    public bool RefillStamina { get => session.FishingOptions.Stamina; set => session.SetFishingOptions(session.FishingOptions with { Stamina = value }); }
    public bool RecognitionStatistics { get => session.FishingOptions.Recognition; set => session.SetFishingOptions(session.FishingOptions with { Recognition = value }); }
    public bool MonthlyCard { get => session.FishingOptions.MonthlyCard; set => session.SetFishingOptions(session.FishingOptions with { MonthlyCard = value }); }
    public IReadOnlyList<string> FishingTemplates => session.FishingTemplates;
    public string PreviewLabel => PreviewVisible ? "关闭预览" : "打开预览";
    public int DesktopTwinTab
    {
        get => desktopTwinTab;
        set
        {
            if (desktopTwinTab == value)
                return;
            desktopTwinTab = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DesktopTwinTab)));
        }
    }
    public int DebugTab
    {
        get => debugTab;
        set
        {
            if (debugTab == value)
                return;
            debugTab = value;
            UpdateLogViewActivation();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DebugTab)));
        }
    }
    public Backend[] Backends { get; } = Enum.GetValues<Backend>();
    public string[] DetectionModels => Models(YoloModelKind.Fish);
    public string[] LineModels => Models(YoloModelKind.WhiteLine);
    public string? DetectionModel
    {
        get => YoloModelCatalog.Resolve(YoloModelKind.Fish, session.GetInference(InferenceTask.Detection).Model, DetectionModels);
        set { if (!string.IsNullOrEmpty(value)) session.SetInference(InferenceTask.Detection, session.GetInference(InferenceTask.Detection) with { Model = value }); }
    }
    public string? LineModel
    {
        get => YoloModelCatalog.Resolve(YoloModelKind.WhiteLine, session.GetInference(InferenceTask.LineSegmentation).Model, LineModels);
        set { if (!string.IsNullOrEmpty(value)) session.SetInference(InferenceTask.LineSegmentation, session.GetInference(InferenceTask.LineSegmentation) with { Model = value }); }
    }
    public IReadOnlyList<RecognitionCountGroup> RecognitionGroups => session.RecognitionGroups;
    public IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups => session.RecognitionDetailGroups;
    public ReadOnlyObservableCollection<LogRow> Logs { get; }

    private void OnLogAdded(LogEntry entry)
    {
        if (Volatile.Read(ref logViewActive) == 0)
            return;
        lock (pendingLogsLock)
        {
            if (Volatile.Read(ref logViewActive) == 0)
                return;
            if (pendingLogs.Count == 200)
                pendingLogs.Dequeue();
            pendingLogs.Enqueue(entry);
        }
    }

    private void UpdateLogViewActivation()
    {
        var shouldBeActive = Page == "Debug" && DebugTab == 0;
        if (shouldBeActive == (Volatile.Read(ref logViewActive) != 0))
            return;

        if (!shouldBeActive)
        {
            Volatile.Write(ref logViewActive, 0);
            logTimer.Stop();
            lock (pendingLogsLock)
                pendingLogs.Clear();
            return;
        }

        lock (pendingLogsLock)
            pendingLogs.Clear();
        Volatile.Write(ref logViewActive, 1);
        var snapshot = session.Logs.OrderBy(entry => entry.Sequence).TakeLast(200).ToArray();
        lastLogSequence = snapshot.Length == 0 ? 0 : snapshot[^1].Sequence;
        logRows.ReplaceWith(snapshot);
        logTimer.Start();
    }

    private static void ShowFishingTutorial()
    {
        var dialog = new Views.FishingTutorialDialog
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.ShowDialog();
    }

    private static void ShowDesktopTwinHelp()
    {
        var dialog = new Views.DesktopTwinHelpDialog
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.ShowDialog();
    }

    private static void OpenGitHubRepositoryPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(GitHubRepositoryUrl) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception error)
        {
            MessageBox.Show($"无法打开 GitHub 仓库：{error.Message}", "无法打开链接",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void FlushPendingLogs()
    {
        if (Volatile.Read(ref logViewActive) == 0)
            return;

        bool signaled;
        lock (pendingLogsLock)
        {
            signaled = pendingLogs.Count > 0;
            pendingLogs.Clear();
        }
        if (!signaled)
            return;

        var snapshot = session.Logs.OrderBy(entry => entry.Sequence).TakeLast(200);
        foreach (var entry in snapshot)
        {
            if (entry.Sequence <= lastLogSequence)
                continue;
            logRows.AddBounded(entry);
            lastLogSequence = entry.Sequence;
        }
    }

    public Backend DetectionBackend
    {
        get => session.GetInference(InferenceTask.Detection).Backend;
        set => session.SetInference(InferenceTask.Detection, session.GetInference(InferenceTask.Detection) with { Backend = value });
    }

    public Backend LineBackend
    {
        get => session.GetInference(InferenceTask.LineSegmentation).Backend;
        set => session.SetInference(InferenceTask.LineSegmentation, session.GetInference(InferenceTask.LineSegmentation) with { Backend = value });
    }

    public int DetectionThreshold
    {
        get => session.GetInference(InferenceTask.Detection).Threshold;
        set => session.SetInference(InferenceTask.Detection, session.GetInference(InferenceTask.Detection) with { Threshold = value });
    }

    public int LineThreshold
    {
        get => session.GetInference(InferenceTask.LineSegmentation).Threshold;
        set => session.SetInference(InferenceTask.LineSegmentation, session.GetInference(InferenceTask.LineSegmentation) with { Threshold = value });
    }

    private void Refresh()
    {
        var recognitionRunning = Recognition.IsRunning;
        if (recognitionRunning && !recognitionWasRunning)
        {
            recognitionStartedTimestamp = Stopwatch.GetTimestamp();
            // 本次运行重新计时；上一轮的最终值先清掉，避免启动瞬间还显示旧时长。
            recognitionRunStartedTimestamp = recognitionStartedTimestamp;
            recognitionRunDuration = null;
            runtimeTimer.Start();
        }
        else if (!recognitionRunning && recognitionWasRunning)
        {
            if (recognitionStartedTimestamp is { } started)
                recognitionAccumulatedDuration = (recognitionAccumulatedDuration ?? TimeSpan.Zero) +
                    Stopwatch.GetElapsedTime(started);
            recognitionStartedTimestamp = null;
            if (recognitionRunStartedTimestamp is { } runStarted)
                recognitionRunDuration = Stopwatch.GetElapsedTime(runStarted);
            recognitionRunStartedTimestamp = null;
            runtimeTimer.Stop();
        }
        recognitionWasRunning = recognitionRunning;

        if (fishingTab switch
            {
                1 => !AutoPatrol,
                2 => !AutoFind,
                3 => !AutoCast,
                4 => !AutoReel,
                5 => !RefillStamina,
                _ => false
            })
            FishingTab = 0;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var row in Modules)
            row.Refresh();
        ToggleWoodPause.Requery();
        RefreshChildModuleControls();
        stopAll.Requery();
        RefreshTargets.Requery();
        NotifyTemplateProperties();
        ToggleCalibration.Requery();
        ApplyCalibration.Requery();
        BenchmarkFishModel.Requery();
        BenchmarkPatrolModel.Requery();
        EditCatalog.Requery();
        foreach (var field in AllFishingFields)
            field.Refresh();
        PatrolAngle.Start.Refresh();
        PatrolAngle.End.Refresh();
        LineConfidence.Refresh();
        FishConfidence.Refresh();
        foreach (var region in regionEditors)
            region.Refresh();
    }

    private static string FormatRuntime(TimeSpan? duration)
    {
        if (duration is null)
            return "尚未运行";
        var value = duration.Value;
        return $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
    }

    private FishingField Field(string name, int minimum, int maximum, Func<FishingOptions, int> get,
        Func<FishingOptions, int, FishingOptions> set, string unit = "", string actionKey = "") =>
        new(name, minimum, maximum, get, () => get(session.FishingOptions),
            value => session.SetFishingOptions(set(session.FishingOptions, value)), unit) { ActionKey = actionKey };

    private sealed class LogRowCollection : ObservableCollection<LogRow>
    {
        public void ReplaceWith(IEnumerable<LogEntry> entries)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var entry in entries)
                Items.Add(new LogRow(entry));
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public void AddBounded(LogEntry entry)
        {
            if (Count == 200)
                RemoveAt(0);
            Add(new LogRow(entry));
        }
    }
}

internal sealed class FishingRange
{
    public FishingRange(string name, FishingField start, FishingField end, string unit)
    {
        Name = name;
        Start = start;
        End = end;
        Unit = unit;
        Start.PropertyChanged += OnEndpointChanged;
        End.PropertyChanged += OnEndpointChanged;
    }

    public string Name { get; }
    public FishingField Start { get; }
    public FishingField End { get; }
    public string Unit { get; }
    public int Span => Math.Max(0, End.Value - Start.Value);
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnEndpointChanged(object? sender, PropertyChangedEventArgs e) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Span)));
}

internal sealed class FishingField(string name, int minimum, int maximum, Func<FishingOptions, int> read,
    Func<int> get, Action<int> set, string unit) : INotifyPropertyChanged
{
    public string Name => name;
    public string Unit => unit;
    public string ActionKey { get; init; } = "";
    public string SliderId { get; init; } = "";
    public string InputId { get; init; } = "";
    public string AccessibleName => ActionKey.Length == 0 ? Name : $"{ActionKey} {Name}";
    public int Minimum => minimum;
    public int Maximum => maximum;
    public bool ShowSlider => Unit is "%" or "°";
    public int Value { get => get(); set => set(value); }
    public int Read(FishingOptions options) => read(options);
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
}

internal sealed class ModuleRow : INotifyPropertyChanged
{
    private readonly WorkbenchViewModel owner;
    private readonly IWorkbenchSession session;
    private readonly ModuleId id;
    private readonly UiCommand toggle;

    public ModuleRow(WorkbenchViewModel owner, IWorkbenchSession session, ModuleId id, string name, string glyph)
    {
        this.owner = owner;
        this.session = session;
        this.id = id;
        Name = name;
        Glyph = glyph;
        toggle = new UiCommand(_ => session.SetModuleRunning(id, !IsRunning), () => !IsBlocked);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ModuleId Id => id;
    public string Name { get; }
    public string Glyph { get; }
    public bool IsRunning => session.GetModule(id).IsRunning;
    public bool IsFishing => id == ModuleId.Fishing;
    public bool IsRecognition => id == ModuleId.Recognition;
    public bool IsWood => id == ModuleId.Wood;
    public bool IsCooking => id == ModuleId.Cooking;
    public bool CanEditCooking => IsCooking && !IsRunning && !IsBlocked;
    public int CookingNoMatchTimeoutSeconds
    {
        get => session.CookingOptions.NoMatchTimeoutSeconds;
        set => session.SetCookingOptions(
            session.CookingOptions with { NoMatchTimeoutSeconds = value });
    }
    /// <summary>运行页「批量烹饪」的说明：直接写清启动前提与退出条件，X 就是下方的等待参数。</summary>
    public string CookingSummary =>
        "先选择要批量烹饪的食物，启动后自动无限点击开始烹饪与跳过。" +
        $"自动停止条件：右上角 Esc 搜索不到超过 {CookingNoMatchTimeoutSeconds} 秒（即下方「Esc 等待最大时长」）。";
    public bool IsBlocked => !IsRunning &&
        (IsFishing && (session.CalibrationRunning || owner.Wood.IsRunning || owner.Cooking.IsRunning) ||
         IsWood && (session.SafeMode || session.CalibrationRunning ||
                    owner.Fishing.IsRunning || owner.Cooking.IsRunning) ||
         IsCooking && (session.SafeMode || session.CalibrationRunning ||
                       owner.Fishing.IsRunning || owner.Wood.IsRunning));
    public bool CanEditSteps => IsFishing && !IsRunning && !IsBlocked;
    public IReadOnlyList<string> FishingTemplates => owner.FishingTemplates;
    public string? SelectedFishingTemplate
    {
        get => owner.SelectedFishingTemplate;
        set => owner.SelectedFishingTemplate = value;
    }
    public string FishingEnabledSteps => owner.FishingEnabledSteps;
    public bool AutoPatrol { get => owner.AutoPatrol; set => owner.AutoPatrol = value; }
    public bool Sprint { get => owner.Sprint; set => owner.Sprint = value; }
    public bool AutoFind { get => owner.AutoFind; set => owner.AutoFind = value; }
    public bool AutoCast { get => owner.AutoCast; set => owner.AutoCast = value; }
    public bool AutoReel { get => owner.AutoReel; set => owner.AutoReel = value; }
    public bool RefillStamina { get => owner.RefillStamina; set => owner.RefillStamina = value; }
    /// <summary>补充体力只对会消耗体力的模块有意义（钓鱼、砍树）。</summary>
    public bool SupportsStamina => IsFishing || IsWood;
    public bool MonthlyCard { get => owner.MonthlyCard; set => owner.MonthlyCard = value; }
    /// <summary>识别统计的偏好开关：与体力一致，开关只决定要不要，实际启停跟随钓鱼模块。</summary>
    public bool RecognitionEnabled
    {
        get => owner.RecognitionStatistics;
        set
        {
            if (value == owner.RecognitionStatistics)
                return;
            owner.RecognitionStatistics = value;
        }
    }
    public bool CanToggleStamina => owner.CanEditFishing && !owner.Fishing.IsRunning && !owner.Wood.IsRunning;
    public bool CanToggleRecognition => owner.CanEditFishing && !owner.Fishing.IsRunning && !owner.Wood.IsRunning;
    public string RecognitionRuntime => owner.RecognitionRuntime;
    public string RecognitionRunRuntime => owner.RecognitionRunRuntime;
    public int RecognitionTotalCount => owner.RecognitionTotalCount;
    public int RecognitionRunTotalCount => owner.RecognitionRunTotalCount;
    public IReadOnlyList<RecognitionCountGroup> RecognitionGroups => owner.RecognitionGroups;
    public IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups => owner.RecognitionDetailGroups;
    public UiCommand ExportRecognition => owner.ExportRecognition;
    public string RecognitionExportStatus => owner.RecognitionExportStatus;
    public bool ShowPhase => Phase != "待启动" || IsBlocked;
    public string Phase => session.GetModule(id).Phase;
    public string Status => IsRunning ? "运行中" : IsBlocked ? "不可启动" : "待启动";
    public string ToggleLabel => IsRunning ? "停止" : "启动";
    public string ToggleAutomationName => ToggleLabel + Name;
    public string ToggleGlyph => IsRunning ? "\uE71A" : "\uE768";
    public ModuleHotkey? Hotkey => session.GetModuleHotkey(id);
    public string HotkeyLabel => Hotkey?.ToString() ?? "未设置";
    public string ListLabel => Hotkey is { } hotkey ? $"{Name}（{hotkey}）" : Name;
    public bool HasHotkey => Hotkey.HasValue;
    public string? HotkeyError { get; private set; }
    public ICommand Toggle => toggle;
    public void ToggleFromHotkey()
    {
        if (IsRunning)
        {
            session.SetModuleRunning(id, false);
            return;
        }

        if (toggle.CanExecute(null))
            toggle.Execute(null);
    }

    public void SaveHotkey(ModuleHotkey? hotkey)
    {
        session.SetModuleHotkey(id, hotkey);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotkeyLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasHotkey)));
    }

    public void SetHotkeyError(string? error)
    {
        if (HotkeyError == error)
            return;
        HotkeyError = error;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotkeyError)));
    }

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        toggle.Requery();
    }

    public void RefreshTemplateProperties()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FishingTemplates)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedFishingTemplate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FishingEnabledSteps)));
    }
}

internal sealed class LogRow(LogEntry entry)
{
    public string Time => entry.Time.ToString("HH:mm:ss");
    public string Source => entry.Source;
    public string Message => entry.Message;
    public bool IsWarning => entry.Level == LogLevel.Warning;
    public bool IsError => entry.Level == LogLevel.Error;
    public string Level => entry.Level switch
    {
        LogLevel.Warning => "警告",
        LogLevel.Error => "错误",
        _ => "信息"
    };
}

internal sealed class UiCommand(Action<object?> execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            execute(parameter);
    }

    public void Requery() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
