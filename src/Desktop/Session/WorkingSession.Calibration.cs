using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private SessionRun? calibrationRun;
    private (double? X, double? Y) calibrationResult;
    public bool CalibrationRunning => calibrationRun is not null;
    public bool CanApplyCalibration => !CalibrationRunning && (calibrationResult.X.HasValue || calibrationResult.Y.HasValue);
    public string CalibrationStatus { get; private set; } = "";

    public void SetCalibration(bool enabled)
    {
        if (!enabled)
        {
            if (calibrationRun is { } current)
            {
                current.Source.Cancel();
                ReleaseFishingInput();
            }
            return;
        }
        if (disposed || CalibrationRunning || SafeMode || HouseFamilyAutomationRunning ||
            running.ContainsKey(ModuleId.Fishing) || running.ContainsKey(ModuleId.Wood) ||
            running.ContainsKey(ModuleId.Cooking) || running.ContainsKey(ModuleId.Dance) ||
            running.ContainsKey(ModuleId.FriendlyDaily))
            return;
        var run = new SessionRun();
        calibrationRun = run;
        calibrationResult = default;
        CalibrationStatus = "正在加载找鱼模型";
        UpdateCapture();
        Log(LogLevel.Normal, "校准", "开始测定拖漂系数");
        Notify();
        _ = CalibrateAsync(run);
    }

    public void ApplyCalibration()
    {
        if (!CanApplyCalibration || running.ContainsKey(ModuleId.Fishing))
            return;
        var options = settings.Fishing ?? new();
        var candidate = settings with
        {
            Fishing = options with
            {
                MouseScaleX = calibrationResult.X ?? options.MouseScaleX,
                MouseScaleY = calibrationResult.Y ?? options.MouseScaleY
            }
        };
        try
        {
            store.Write(SettingsFile, candidate);
            settings = candidate;
            calibrationResult = default;
            CalibrationStatus = "已应用测定结果";
            Log(LogLevel.Normal, "校准", CalibrationStatus);
            Notify();
        }
        catch (Exception error) when (IsConfigurationError(error))
        {
            Log(LogLevel.Error, "校准", error.Message);
        }
    }

    private async Task CalibrateAsync(SessionRun run)
    {
        var source = run.Source;
        var token = source.Token;
        var route = settings.Fish;
        var options = settings.Fishing ?? new();
        CapturedFrame? target = null;
        long previousSequence = 0;
        try
        {
            using var lease = await Task.Run(() =>
                OpenYoloModel(YoloModelKind.Fish, route.Model, route.Backend, token), token);
            var model = lease.Model;
            CalibrationStatus = "找鱼模型已加载，请切回已绑定的游戏窗口";
            Notify();
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(12))
            {
                token.ThrowIfCancellationRequested();
                if (capture.Latest.Frame is { } current && FishingInput.IsForeground(current))
                {
                    target = current;
                    break;
                }
                await Task.Delay(100, token);
            }
            if (target is null)
                throw new InvalidOperationException("12 秒内未检测到已绑定游戏窗口处于前台。");

            CalibrationStatus = "游戏窗口已就绪，正在准备识别";
            Notify();
            await Task.Delay(350, token);
            calibrationResult = await ScaleCalibration.MeasureAsync(async ct =>
            {
                var timeout = Stopwatch.StartNew();
                while (timeout.Elapsed < TimeSpan.FromSeconds(1))
                {
                    var frame = ActiveFrame();
                    if (frame.Sequence != previousSequence)
                    {
                        previousSequence = frame.Sequence;
                        return await Task.Run(() => model.Detect(frame, route.Threshold / 100f,
                            options.FloatThreshold / 100f, options.AlternateFloatThreshold / 100f), ct);
                    }
                    await Task.Delay(20, ct);
                }
                throw new InvalidOperationException("校准期间没有新画面。");
            },
            (x, y) => input.Apply(ActiveFrame(), new FishingAction(ActionKind.Move, x, y), SafeMode, false),
            () =>
            {
                input.Apply(ActiveFrame(), new FishingAction(ActionKind.PressLeft), SafeMode, false);
                if (!input.IsLeftHeld)
                    throw new InvalidOperationException("未能按住左键。");
            },
            stage =>
            {
                CalibrationStatus = stage switch
                {
                    ScaleCalibrationStage.WaitingForFloat => "正在识别水漂",
                    ScaleCalibrationStage.WaitingForFishAndFloat => "水漂已识别，正在识别鱼",
                    ScaleCalibrationStage.MeasuringHorizontal => "鱼和水漂已识别，正在测量 X 轴",
                    ScaleCalibrationStage.MeasuringVertical => "正在测量 Y 轴",
                    _ => CalibrationStatus
                };
                Notify();
            }, token);
            _ = ActiveFrame();
            CalibrationStatus = calibrationResult is (null, null)
                ? "没有有效样本" : $"建议系数 X {calibrationResult.X?.ToString("F2") ?? "无"}，Y {calibrationResult.Y?.ToString("F2") ?? "无"}";
            Log(calibrationResult is (null, null) ? LogLevel.Warning : LogLevel.Normal, "校准", CalibrationStatus);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            calibrationResult = default;
            CalibrationStatus = "已取消校准";
            Log(LogLevel.Normal, "校准", CalibrationStatus);
        }
        catch (Exception error)
        {
            calibrationResult = default;
            CalibrationStatus = error.Message;
            Log(LogLevel.Warning, "校准", error.Message);
        }
        finally
        {
            ReleaseFishingInput();
            calibrationRun = null;
            source.Dispose();
            run.Completion.SetResult();
            UpdateCapture();
            Notify();
        }

        CapturedFrame ActiveFrame()
        {
            token.ThrowIfCancellationRequested();
            if (SafeMode || target is null || capture.Latest.Frame is not { } frame ||
                frame.Window != target.Window || frame.ProcessId != target.ProcessId || !FishingInput.IsForeground(frame))
                throw new InvalidOperationException("校准需要已绑定窗口持续处于前台。");
            return frame;
        }
    }
}
