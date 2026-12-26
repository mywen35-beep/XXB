using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop.Session;
using XXB.Desktop.Views;
using XXB.Windows.Inference;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private string? templateError;
    private string templateSaveStatus = "";
    private readonly DispatcherTimer templateSaveStatusTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int fishingTab;
    private readonly Dictionary<YoloModelKind, string[]> modelChoices = [];
    private readonly Dictionary<(YoloModelKind Kind, string Model, Backend Backend), string> benchmarkResults = [];
    private (YoloModelKind Kind, string Model, Backend Backend)? benchmarkInProgress;
    private RecognitionRegionEditor[] regionEditors = [];

    public int FishingTab
    {
        get => fishingTab;
        set
        {
            if (fishingTab != value)
                CancelRegionEdits();
            fishingTab = value;
        }
    }
    public UiCommand SaveAsFishingTemplate { get; }
    public UiCommand RenameFishingTemplate { get; }
    public UiCommand SaveFishingTemplate { get; }
    public UiCommand DeleteFishingTemplate { get; }
    public UiCommand BenchmarkFishModel { get; }
    public UiCommand BenchmarkPatrolModel { get; }
    public UiCommand OpenYoloModelFolder { get; }
    public string? FishBenchmarkResult => GetBenchmarkResult(YoloModelKind.Fish);
    public string? PatrolBenchmarkResult => GetBenchmarkResult(PatrolModelKind);
    public string? TemplateError => templateError;
    public string TemplateSaveStatus => templateSaveStatus;
    public string TemplateComparisonTitle => SelectedFishingTemplate is { } name
        ? $"参数差异（与{name}模板对比）"
        : "参数差异（未选择模板）";
    internal Func<string, string?> TemplateNamePrompt { get; set; } = ShowTemplateNameDialog;
    internal Func<string, bool> TemplateDeleteConfirmationPrompt { get; set; } = ShowTemplateDeleteDialog;

    public string? SelectedFishingTemplate
    {
        get => session.SelectedFishingTemplate;
        set
        {
            if (value is null || value == SelectedFishingTemplate || !CanEditPatrolMethod || !FishingTemplates.Contains(value))
                return;

            TemplateAction(() =>
            {
                session.ApplyFishingTemplate(value);
                CancelRegionEdits();
            });
        }
    }

    public string FishingEnabledSteps
    {
        get
        {
            if (SelectedFishingTemplate is not { } name || session.ReadFishingTemplate(name) is not { } template)
                return "未选择模板";

            var options = template.Options;
            var steps = new List<string>(8);
            if (options.AutoPatrol)
                steps.Add(options.PatrolMethod == PatrolMethod.Coastline ? "海岸环行" : "白线巡线");
            if (options.AutoPatrol && options.Sprint) steps.Add("奔跑");
            if (options.AutoFind) steps.Add("找鱼");
            if (options.Cast) steps.Add("抛竿");
            if (options.Reel) steps.Add("收线");
            if (options.Stamina) steps.Add("体力检测");
            if (options.MonthlyCard) steps.Add("月/季卡跳过");
            if (options.FootprintClaimEnabled) steps.Add("足迹领取");
            return steps.Count == 0 ? "无" : string.Join(" - ", steps);
        }
    }

    public string FishingOverlaySummary
    {
        get
        {
            var parts = new List<string>
            {
                SelectedFishingTemplate ?? "未选择模板"
            };
            var options = session.FishingOptions;
            if (options.MonthlyCard)
                parts.Add("月/季卡跳过");
            if (options.FootprintClaimEnabled)
                parts.Add("足迹领取");
            return string.Join(" · ", parts);
        }
    }

    public string TemplateComparisonEmpty => SelectedFishingTemplate is null ? "未选择模板" : "当前参数与模板一致";
    public IReadOnlyList<FishingTemplateDifference> TemplateDifferences
    {
        get
        {
            if (SelectedFishingTemplate is null || session.ReadFishingTemplate(SelectedFishingTemplate) is not { } saved)
                return [];
            var now = session.CurrentFishingPreset;
            var differences = new List<FishingTemplateDifference>();
            void Compare(string page, string name, object? current, object? value, string unit = "")
            {
                if (!Equals(current, value))
                {
                    var suffix = unit.Length == 0 ? "" : $" {unit}";
                    differences.Add(new(name, Format(current) + suffix, Format(value) + suffix, page));
                }
            }
            static string Format(object? value) => value switch
            {
                bool enabled => enabled ? "开" : "关",
                PatrolMethod.WhiteLine => "白线绕行",
                PatrolMethod.Coastline => "海岸环行",
                "" or null => "默认",
                WindowRegion roi => $"{roi.X}, {roi.Y}, {roi.Width} × {roi.Height}",
                _ => value.ToString() ?? ""
            };
            Compare("寻路", "寻路方法", now.Options.PatrolMethod, saved.Options.PatrolMethod);
            Compare("找鱼", "找鱼 · YOLO 模型", now.Detection.Model, saved.Detection.Model);
            Compare("找鱼", "找鱼 · 推理设备", now.Detection.Backend, saved.Detection.Backend);
            Compare("找鱼", FishConfidence.Name, now.Detection.Threshold, saved.Detection.Threshold, FishConfidence.Unit);
            Compare("寻路", "白线绕行 · YOLO 模型", now.Line.Model, saved.Line.Model);
            Compare("寻路", LineConfidence.Name, now.Line.Threshold, saved.Line.Threshold, LineConfidence.Unit);
            Compare("寻路", "寻路 · 推理设备", now.Line.Backend, saved.Line.Backend);
            Compare("寻路", "海岸环行 · YOLO 模型", now.Options.Coastline.Model, saved.Options.Coastline.Model);
            Compare("模板", "寻路功能开关", now.Options.AutoPatrol, saved.Options.AutoPatrol);
            Compare("寻路", "咬钩后提前找鱼", now.Options.EarlyFishAfterBite, saved.Options.EarlyFishAfterBite);
            Compare("模板", "奔跑功能开关", now.Options.Sprint, saved.Options.Sprint);
            Compare("模板", "找鱼功能开关", now.Options.AutoFind, saved.Options.AutoFind);
            Compare("模板", "抛竿功能开关", now.Options.Cast, saved.Options.Cast);
            Compare("抛竿", "鱼头抛竿", now.Options.FishHeadCast, saved.Options.FishHeadCast);
            Compare("模板", "拉线功能开关", now.Options.Reel, saved.Options.Reel);
            Compare("模板", "补充体力功能开关", now.Options.Stamina, saved.Options.Stamina);
            Compare("模板", "月/季卡跳过", now.Options.MonthlyCard, saved.Options.MonthlyCard);
            Compare("模板", "足迹领取", now.Options.FootprintClaimEnabled, saved.Options.FootprintClaimEnabled);
            Compare("足迹领取", "足迹领取时间", now.Options.FootprintClaimTime.ToString("HH:mm"),
                saved.Options.FootprintClaimTime.ToString("HH:mm"));
            Compare("拉线", "后台左键", now.BackgroundReel, saved.BackgroundReel);
            Compare("抛竿", "拖漂闭合验证", now.Options.CastMotion.ClosedLoop, saved.Options.CastMotion.ClosedLoop);
            if (saved.Recognition is not null)
                Compare("获取统计", "生物 OCR 范围", now.Recognition, saved.Recognition);
            foreach (var (page, parameter) in FishingFieldsByPage)
                Compare(page, parameter.AccessibleName, parameter.Read(now.Options), parameter.Read(saved.Options), parameter.Unit);

            return differences;
        }
    }

    public bool ClosedLoop
    {
        get => session.FishingOptions.CastMotion.ClosedLoop;
        set => session.SetFishingOptions(session.FishingOptions with
        {
            CastMotion = session.FishingOptions.CastMotion with { ClosedLoop = value }
        });
    }

    public string[] CoastlineModels => Models(YoloModelKind.Coastline);
    public bool EarlyFishAfterBite
    {
        get => session.FishingOptions.EarlyFishAfterBite;
        set => session.SetFishingOptions(session.FishingOptions with { EarlyFishAfterBite = value });
    }

    public bool FootprintClaimEnabled
    {
        get => session.FishingOptions.FootprintClaimEnabled;
        set => session.SetFishingOptions(session.FishingOptions with { FootprintClaimEnabled = value });
    }
    public int FootprintClaimHour
    {
        get => session.FishingOptions.FootprintClaimTime.Hour;
        set
        {
            if (value is < 0 or > 23)
                return;
            var current = session.FishingOptions.FootprintClaimTime;
            session.SetFishingOptions(session.FishingOptions with
            {
                FootprintClaimTime = new TimeOnly(value, current.Minute)
            });
        }
    }
    public int FootprintClaimMinute
    {
        get => session.FishingOptions.FootprintClaimTime.Minute;
        set
        {
            if (value is < 0 or > 59)
                return;
            var current = session.FishingOptions.FootprintClaimTime;
            session.SetFishingOptions(session.FishingOptions with
            {
                FootprintClaimTime = new TimeOnly(current.Hour, value)
            });
        }
    }

    public string? CoastlineModel
    {
        get => YoloModelCatalog.Resolve(YoloModelKind.Coastline, session.FishingOptions.Coastline.Model, CoastlineModels);
        set
        {
            if (!string.IsNullOrEmpty(value))
                session.SetFishingOptions(session.FishingOptions with { Coastline = session.FishingOptions.Coastline with { Model = value } });
        }
    }

    public IReadOnlyList<string> CoastlineDirections { get; } = ["向左", "向右", "自动"];
    public int CoastlineDirectionIndex
    {
        get => (int)session.FishingOptions.Coastline.Direction;
        set
        {
            if (value is >= 0 and <= 2)
                session.SetFishingOptions(session.FishingOptions with
                {
                    Coastline = session.FishingOptions.Coastline with { Direction = (CoastlineDirection)value }
                });
        }
    }

    public string[] KengModels => Models(YoloModelKind.Keng);
    public string? KengModel
    {
        get => YoloModelCatalog.Resolve(YoloModelKind.Keng,
            session.GetInference(InferenceTask.Keng).Model, KengModels);
        set
        {
            if (!string.IsNullOrEmpty(value))
                session.SetInference(InferenceTask.Keng,
                    session.GetInference(InferenceTask.Keng) with { Model = value });
        }
    }

    private string[] Models(YoloModelKind kind)
    {
        if (!modelChoices.TryGetValue(kind, out var names))
            modelChoices[kind] = names = session.ModelCatalog.List(kind);
        return names;
    }

    private void OpenYoloModelFolderFromCommand(object? parameter)
    {
        if (parameter is not YoloModelKind kind)
            return;

        var owner = Application.Current?.MainWindow;
        try
        {
            var directory = session.ModelCatalog.EnsureUserModelDirectory(kind);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            var message = $"无法打开模型文件夹：{error.GetBaseException().Message}";
            if (owner is null)
                MessageBox.Show(message, "模型文件夹", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(owner, message, "模型文件夹", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal void RefreshModels(YoloModelKind kind)
    {
        var names = session.ModelCatalog.List(kind);
        if (modelChoices.TryGetValue(kind, out var current) && names.SequenceEqual(current))
            return;

        modelChoices[kind] = names;
        var (choices, selected) = kind switch
        {
            YoloModelKind.Fish => (nameof(DetectionModels), nameof(DetectionModel)),
            YoloModelKind.WhiteLine => (nameof(LineModels), nameof(LineModel)),
            YoloModelKind.Coastline => (nameof(CoastlineModels), nameof(CoastlineModel)),
            YoloModelKind.Keng => (nameof(KengModels), nameof(KengModel)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        PropertyChanged?.Invoke(this, new(choices));
        PropertyChanged?.Invoke(this, new(selected));
        RefreshBenchmarkControls();
    }

    private YoloModelKind PatrolModelKind => UsesWhiteLine ? YoloModelKind.WhiteLine : YoloModelKind.Coastline;

    private (YoloModelKind Kind, string Model, Backend Backend)? SelectedBenchmark(YoloModelKind kind)
    {
        var (model, backend) = kind switch
        {
            YoloModelKind.Fish => (DetectionModel, DetectionBackend),
            YoloModelKind.WhiteLine => (LineModel, LineBackend),
            YoloModelKind.Coastline => (CoastlineModel, LineBackend),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return model is null ? null : (kind, model, backend);
    }

    private bool CanBenchmark(YoloModelKind kind) =>
        benchmarkInProgress is null && CanEditFishing && RunningCount == 0 && SelectedBenchmark(kind) is not null;

    private string? GetBenchmarkResult(YoloModelKind kind)
    {
        if (SelectedBenchmark(kind) is not { } selection)
            return null;

        return benchmarkInProgress == selection ? "测速中…" : benchmarkResults.GetValueOrDefault(selection);
    }

    private async Task RunBenchmarkAsync(YoloModelKind kind)
    {
        if (SelectedBenchmark(kind) is not { } selection)
            return;

        var dispatcher = Dispatcher.CurrentDispatcher;
        benchmarkInProgress = selection;
        RefreshBenchmarkControls();
        string result;
        try
        {
            result = await Task.Run(() =>
            {
                var settings = session.ResolveYolo(selection.Kind, selection.Model, selection.Backend);
                var median = OnnxModel.Benchmark(settings.Path, settings.Backend, settings.CacheDirectory);
                return FormattableString.Invariant($"耗时 {median:F1}ms");
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            result = $"测速失败：{error.Message.Split('\n')[0].Trim()}";
        }

        await dispatcher.InvokeAsync(() =>
        {
            benchmarkResults[selection] = result;
            benchmarkInProgress = null;
            RefreshBenchmarkControls();
        });
    }

    private void RefreshBenchmarkControls()
    {
        PropertyChanged?.Invoke(this, new(nameof(FishBenchmarkResult)));
        PropertyChanged?.Invoke(this, new(nameof(PatrolBenchmarkResult)));
        BenchmarkFishModel.Requery();
        BenchmarkPatrolModel.Requery();
    }

    public IReadOnlyList<FishingField> BiteFields { get; private set; } = [];
    public IReadOnlyList<FishingField> ReelFields { get; private set; } = [];
    public IReadOnlyList<FishingField> StaminaFields { get; private set; } = [];
    public FishingRange DetectionRing { get; }
    public FishingRange ResumeAngle { get; }
    public FishingRange PatrolAngle { get; }
    public FishingRange LeftAlignment { get; }
    public FishingRange RightAlignment { get; }
    public FishingField LineConfidence { get; private set; } = null!;
    public FishingField FishConfidence { get; private set; } = null!;
    public IReadOnlyList<FishingField> WhiteFilterFields { get; private set; } = [];
    public IReadOnlyList<FishingField> CoastDetectionFields { get; private set; } = [];
    public IReadOnlyList<FishingField> DockMovementFields { get; private set; } = [];
    public IReadOnlyList<FishingField> FloatConfidenceFields { get; private set; } = [];
    public IReadOnlyList<FishingField> FindFilterFields { get; private set; } = [];
    public IReadOnlyList<FishingField> FishSchoolFields { get; private set; } = [];
    public IReadOnlyList<FishingField> CastTimingFields { get; private set; } = [];
    public IReadOnlyList<FishingField> CastDragFields { get; private set; } = [];
    public IReadOnlyList<FishingField> BiteDetectionFields { get; private set; } = [];
    public IReadOnlyList<FishingField> TensionDetectionFields { get; private set; } = [];
    public RecognitionRegionEditor PatrolFindRegion { get; private set; } = null!;
    public RecognitionRegionEditor GeneralFindRegion { get; private set; } = null!;
    public RecognitionRegionEditor BiteRegion { get; private set; } = null!;
    public RecognitionRegionEditor TensionRegion { get; private set; } = null!;
    public RecognitionRegionEditor NewCatchDialogueRegion { get; private set; } = null!;
    public RecognitionRegionEditor StaminaRegion { get; private set; } = null!;
    public RecognitionRegionEditor OcrRegion { get; private set; } = null!;

    private void InitializeFishingLayout()
    {
        templateSaveStatusTimer.Tick += OnTemplateSaveStatusTimerTick;
        LineConfidence = new("白线分割阈值", 5, 95, _ => LineThreshold, () => LineThreshold, value => LineThreshold = value, "%")
            { SliderId = "LineThreshold", InputId = "LineValue" };
        FishConfidence = new("鱼（id0）", 5, 95, _ => DetectionThreshold, () => DetectionThreshold, value => DetectionThreshold = value, "%")
            { SliderId = "DetectionThreshold", InputId = "DetectionValue" };
        PitConfidenceField = new("砖（id0）", 5, 95, _ => PitConfidence, () => PitConfidence,
            value => PitConfidence = value, "%")
            { SliderId = "PitConfidenceThreshold", InputId = "PitConfidenceValue" };
        WhiteFilterFields = [.. WhiteLineFields.Skip(4).Take(4), WhiteLineFields[9]];
        CoastDetectionFields = CoastlineFields.Take(6).ToArray();
        DockMovementFields = CoastlineFields.Skip(6).Take(3).ToArray();
        FloatConfidenceFields = DetectionFields.Take(2).ToArray();
        FindFilterFields = DetectionFields.Skip(2).ToArray();
        FishSchoolFields =
        [
            Field("最少鱼数", 2, 20, o => o.FishSchoolMinimumCount,
                (o, x) => o with { FishSchoolMinimumCount = x }, "条", "鱼群预览"),
            Field("鱼中心间距", 10, 1000, o => o.FishSchoolCenterDistancePixels,
                (o, x) => o with { FishSchoolCenterDistancePixels = x }, "px", "鱼群预览")
        ];
        CastTimingFields =
        [
            CastFields[2], CastFields[0], CastFields[1], CastFields[5], CastFields[6]
        ];
        CastDragFields = CastFields.Skip(7).Take(2).ToArray();
        BiteDetectionFields = BiteFields.Take(5).ToArray();
        TensionDetectionFields = ReelFields.Take(7).ToArray();
        PatrolFindRegion = new(session, PickPreviewRegion, RecognitionRegion.PatrolFind, "寻路时找鱼");
        GeneralFindRegion = new(session, PickPreviewRegion, RecognitionRegion.GeneralFind, "其他阶段找鱼");
        BiteRegion = new(session, PickPreviewRegion, RecognitionRegion.Bite, "咬钩检测区域");
        TensionRegion = new(session, PickPreviewRegion, RecognitionRegion.Tension, "张力检测区域");
        NewCatchDialogueRegion = new(session, PickPreviewRegion, RecognitionRegion.NewCatchDialogue, "新鱼对话模板区域");
        StaminaRegion = new(session, PickPreviewRegion, RecognitionRegion.Stamina, "检测区域");
        OcrRegion = new(session, PickPreviewRegion, RecognitionRegion.Ocr, "识别区域");
        regionEditors = [PatrolFindRegion, GeneralFindRegion, BiteRegion, TensionRegion, NewCatchDialogueRegion,
            StaminaRegion, OcrRegion];
    }

    private void CancelRegionEdits()
    {
        foreach (var region in regionEditors)
            region.Cancel();
    }

    private IEnumerable<(string Page, FishingField Field)> FishingFieldsByPage =>
        CommonFields.Select(item => ("寻路", item))
            .Concat(WhiteLineFields.Select(item => ("寻路", item)))
            .Concat(CoastlineFields.Select(item => ("寻路", item)))
            .Concat(DetectionFields.Select(item => ("找鱼", item)))
            .Concat(FindFields.Select(item => ("找鱼", item)))
            .Concat(FishSchoolFields.Select(item => ("找鱼", item)))
            .Concat(AlignFields.Select(item => ("找鱼", item)))
            .Concat(CastFields.Select(item => ("抛竿", item)))
            .Concat(BiteFields.Select(item => ("拉线", item)))
            .Concat(ReelFields.Select(item => ("拉线", item)))
            .Concat(StaminaFields.Select(item => ("体力", item)));

    private IEnumerable<FishingField> AllFishingFields => FishingFieldsByPage.Select(item => item.Field);

    private void InitializeVisionFields()
    {
        BiteFields =
        [
            Field("咬钩超时", 1, 300, o => (int)Math.Round(o.BiteTimeout), (o, x) => o with { BiteTimeout = x }, "s"),
            Field("咬钩截图间隔", FishingOptions.MinimumBiteCaptureIntervalMilliseconds,
                FishingOptions.MaximumBiteCaptureIntervalMilliseconds,
                o => o.BiteCaptureIntervalMilliseconds,
                (o, x) => o with { BiteCaptureIntervalMilliseconds = x }, "ms"),
            ReelField("咬钩模板阈值", 1, 99, o => o.BiteThreshold, (o, x) => o with { BiteThreshold = x }, "%"),
            BiteSearchField("模板最小缩放", ImageSearchOptions.MinimumScalePercentLimit,
                o => o.MinimumScalePercent,
                (o, x) => o with
                {
                    MinimumScalePercent = x,
                    MaximumScalePercent = Math.Max(x, o.MaximumScalePercent)
                }),
            BiteSearchField("模板最大缩放", ImageSearchOptions.MinimumScalePercentLimit,
                o => o.MaximumScalePercent,
                (o, x) => o with
                {
                    MinimumScalePercent = Math.Min(o.MinimumScalePercent, x),
                    MaximumScalePercent = x
                }),
            .. RegionFields("咬钩", RecognitionRegion.Bite)
        ];
        ReelFields =
        [
            ReelField("张力分段数", 2, 30, o => o.LineSegments, (o, x) => o with { LineSegments = x, LooseSegments = Math.Min(x - 1, o.LooseSegments) }),
            ReelField("松线段数阈值", 1, 29, o => o.LooseSegments, (o, x) => o with { LooseSegments = Math.Min(x, o.LineSegments - 1) }),
            ReelField("每段最少红像素", 1, 500, o => o.SegmentPixels, (o, x) => o with { SegmentPixels = x }),
            ReelField("红线厚度阈值", 1, 20, o => o.RedLineThicknessThreshold, (o, x) => o with { RedLineThicknessThreshold = x }, "px"),
            ReelField("红线触发点击次数", 1, 10, o => o.RedLineClickCount, (o, x) => o with { RedLineClickCount = x }, "次"),
            ReelField("红线点击按下时长", ReelVisionOptions.MinimumRedLineClickTimingMilliseconds,
                ReelVisionOptions.MaximumRedLineClickTimingMilliseconds,
                o => o.RedLineClickHoldMilliseconds, (o, x) => o with { RedLineClickHoldMilliseconds = x }, "ms"),
            ReelField("红线松开后间隔", ReelVisionOptions.MinimumRedLineClickTimingMilliseconds,
                ReelVisionOptions.MaximumRedLineClickTimingMilliseconds,
                o => o.RedLineClickIntervalMilliseconds, (o, x) => o with { RedLineClickIntervalMilliseconds = x }, "ms"),
            ReelField("红线色相高端起点", ReelVisionOptions.MinimumRedLineHue + 1,
                ReelVisionOptions.MaximumRedLineHue, o => o.RedLineHueHighStart,
                (o, x) => o with
                {
                    RedLineHueHighStart = Math.Clamp(x,
                        Math.Clamp(o.RedLineHueLowEnd, ReelVisionOptions.MinimumRedLineHue,
                            ReelVisionOptions.MaximumRedLineHue - 1) + 1,
                        ReelVisionOptions.MaximumRedLineHue)
                }, "H"),
            ReelField("红线色相低端终点", ReelVisionOptions.MinimumRedLineHue,
                ReelVisionOptions.MaximumRedLineHue - 1, o => o.RedLineHueLowEnd,
                (o, x) => o with
                {
                    RedLineHueLowEnd = Math.Clamp(x, ReelVisionOptions.MinimumRedLineHue,
                        Math.Clamp(o.RedLineHueHighStart, ReelVisionOptions.MinimumRedLineHue + 1,
                            ReelVisionOptions.MaximumRedLineHue) - 1)
                }, "H"),
            .. RegionFields("张力", RecognitionRegion.Tension)
        ];
        StaminaFields =
        [
            .. RegionFields("体力", RecognitionRegion.Stamina),
            Field("检测间隔", 1, 60, o => o.StaminaVision.MonitoringSeconds,
                (o, x) => o with { StaminaVision = o.StaminaVision with { MonitoringSeconds = x } }, "s")
        ];
    }

    private FishingField[] RegionFields(string group, RecognitionRegion kind)
    {
        FishingField Coordinate(string name, int minimum, int maximum, Func<WindowRegion, int> read,
            Func<WindowRegion, int, WindowRegion> edit) =>
            Field(name, minimum, maximum, o => read(o.ReadRegion(kind)),
                (o, value) => o.WithRegion(kind, edit(o.ReadRegion(kind), value).Normalize()), actionKey: group);

        return
        [
            Coordinate("X", 0, WindowRegion.ReferenceWidth - 1, r => r.X, (r, value) => r with { X = value }),
            Coordinate("Y", 0, WindowRegion.ReferenceHeight - 1, r => r.Y, (r, value) => r with { Y = value }),
            Coordinate("宽", 1, WindowRegion.ReferenceWidth, r => r.Width, (r, value) => r with { Width = value }),
            Coordinate("高", 1, WindowRegion.ReferenceHeight, r => r.Height, (r, value) => r with { Height = value })
        ];
    }

    private FishingField FindField(string name, int min, int max, Func<FindFishOptions, int> get,
        Func<FindFishOptions, int, FindFishOptions> set, string unit = "") =>
        Field(name, min, max, o => get(o.Find), (o, x) => o with { Find = set(o.Find, x) }, unit);

    private FishingField CastField(string name, int min, int max, Func<CastMotionOptions, int> get,
        Func<CastMotionOptions, int, CastMotionOptions> set, string unit = "") =>
        Field(name, min, max, o => get(o.CastMotion), (o, x) => o with { CastMotion = set(o.CastMotion, x) }, unit);

    private FishingField ReelField(string name, int min, int max, Func<ReelVisionOptions, int> get,
        Func<ReelVisionOptions, int, ReelVisionOptions> set, string unit = "") =>
        Field(name, min, max, o => get(o.ReelVision), (o, x) => o with { ReelVision = set(o.ReelVision, x) }, unit);

    private FishingField BiteSearchField(string name, int minimum, Func<ImageSearchOptions, int> get,
        Func<ImageSearchOptions, int, ImageSearchOptions> set) =>
        Field(name, minimum, ImageSearchOptions.MaximumScalePercentLimit,
            o => get(o.ReelVision.ImageSearch(FishingImageSlot.Bite)),
            (o, value) =>
            {
                var reel = o.ReelVision;
                var searches = new Dictionary<FishingImageSlot, ImageSearchOptions>(reel.ImageSearches ?? []);
                searches[FishingImageSlot.Bite] = set(reel.ImageSearch(FishingImageSlot.Bite), value);
                return o with { ReelVision = reel with { ImageSearches = searches } };
            }, "%");

    private FishingField CoastTime(string name, Func<CoastlineOptions, double> get, Func<CoastlineOptions, double, CoastlineOptions> set, string actionKey = "") =>
        Field(name, 0, 15000, o => (int)Math.Round(get(o.Coastline) * 1000), (o, x) => o with { Coastline = set(o.Coastline, x / 1000d) }, "ms", actionKey);

    private bool HasEditableTemplate() => CanEditPatrolMethod && SelectedFishingTemplate is { } name && FishingTemplates.Contains(name);

    private void TemplateAction(Action action)
    {
        templateError = null;
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            templateError = error.Message;
        }
        NotifyTemplateProperties();
    }

    private void SaveSelectedFishingTemplate()
    {
        if (SelectedFishingTemplate is not { } name)
            return;

        SetTemplateSaveStatus("");
        TemplateAction(() => session.SaveFishingTemplate(name, true));
        if (templateError is null)
            SetTemplateSaveStatus("模板已保存");
    }

    private void DeleteSelectedFishingTemplate()
    {
        var name = SelectedFishingTemplate;
        if (name is null)
            return;

        templateError = null;
        if (!TemplateDeleteConfirmationPrompt(name))
            return;

        TemplateAction(() => session.DeleteFishingTemplate(name));
    }

    private void SaveFishingTemplateAs()
    {
        var name = TemplateNamePrompt("")?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return;

        TemplateAction(() => session.SaveFishingTemplate(name, false));
    }

    private void RenameSelectedFishingTemplate()
    {
        var oldName = SelectedFishingTemplate!;
        var name = TemplateNamePrompt(oldName)?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return;

        TemplateAction(() =>
        {
            session.RenameFishingTemplate(oldName, name);
            CancelRegionEdits();
        });
    }

    private static string? ShowTemplateNameDialog(string initialName)
    {
        var title = string.IsNullOrEmpty(initialName) ? "另存为模板" : "重命名模板";
        var dialog = new Views.FishingTemplateNameDialog(title, initialName);
        if (Application.Current?.MainWindow is { } owner)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true ? dialog.TemplateName : null;
    }

    private static bool ShowTemplateDeleteDialog(string name)
    {
        var dialog = new CatalogDeleteDialog(name);
        if (Application.Current?.MainWindow is { } owner)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    private void OnTemplateSaveStatusTimerTick(object? sender, EventArgs e)
    {
        templateSaveStatusTimer.Stop();
        SetTemplateSaveStatus("");
    }

    private void SetTemplateSaveStatus(string value)
    {
        templateSaveStatus = value;
        if (value.Length == 0)
            templateSaveStatusTimer.Stop();
        else
        {
            templateSaveStatusTimer.Stop();
            templateSaveStatusTimer.Start();
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TemplateSaveStatus)));
    }

    private void NotifyTemplateProperties()
    {
        foreach (var property in new[] { nameof(TemplateError), nameof(FishingTemplates), nameof(SelectedFishingTemplate), nameof(TemplateComparisonTitle),
            nameof(TemplateSaveStatus), nameof(TemplateComparisonEmpty), nameof(TemplateDifferences), nameof(FishingOverlaySummary) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        SaveAsFishingTemplate.Requery();
        RenameFishingTemplate.Requery();
        SaveFishingTemplate.Requery();
        DeleteFishingTemplate.Requery();
        Fishing.RefreshTemplateProperties();
    }
}

internal sealed record FishingTemplateDifference(string Name, string Current, string Template, string Page = "");

internal sealed class RecognitionRegionEditor : INotifyPropertyChanged
{
    private readonly IWorkbenchSession session;
    private WindowRegion current;
    private WindowTarget? draftTarget;

    internal RecognitionRegionEditor(IWorkbenchSession session, ICommand pickRegion, RecognitionRegion kind, string title)
    {
        this.session = session;
        Kind = kind;
        Title = title;
        PickRegion = pickRegion;
        current = session.ReadRegion(kind);
        (X, Y, Width, Height) = current;
        Edit = new UiCommand(_ =>
        {
            if (IsEditing)
            {
                Cancel();
                return;
            }

            (X, Y, Width, Height) = current;
            draftTarget = session.Target;
            Notify();
        }, () => session.CanEditRegion(Kind));
        CancelEdit = new UiCommand(_ => Cancel());
        Apply = new UiCommand(_ => ApplyDraft());
    }

    public RecognitionRegion Kind { get; }
    public string Title { get; }
    public string Summary => $"（{current.X}，{current.Y}）{current.Width} × {current.Height} px";
    public bool IsEditing => draftTarget is not null;
    /// <summary>当前是否允许框选/微调；统计页的紧凑行用它整体置灰。</summary>
    public bool CanEdit => session.CanEditRegion(Kind);
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? Error { get; private set; }
    public ICommand PickRegion { get; }
    public UiCommand Edit { get; }
    public ICommand CancelEdit { get; }
    public ICommand Apply { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Refresh()
    {
        var region = session.ReadRegion(Kind);
        var changed = region != current;
        current = region;
        if (IsEditing && (changed || !session.CanEditRegion(Kind) || session.Target != draftTarget))
            Cancel();
        else if (changed)
            Notify(nameof(Summary));
        Edit.Requery();
        Notify(nameof(CanEdit));
    }

    internal void Cancel()
    {
        if (!IsEditing)
            return;

        draftTarget = null;
        Error = null;
        Notify();
    }

    private void ApplyDraft()
    {
        Refresh();
        if (!IsEditing)
            return;

        var draft = new WindowRegion(X, Y, Width, Height);
        Error = draft == draft.Normalize()
            ? session.ApplyRegion(Kind, draft)
            : $"检测区域须在 {WindowRegion.ReferenceWidth} × {WindowRegion.ReferenceHeight} 内。";
        if (Error is null)
            Cancel();
        else
            Notify(nameof(Error));
    }

    private void Notify(string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
