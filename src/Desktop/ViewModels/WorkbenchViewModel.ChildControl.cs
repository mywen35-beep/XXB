using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private readonly ObservableCollection<ChildModuleControl> childControlModules = [];
    private readonly ObservableCollection<string> childControlLogs = [];
    private readonly ChildSessionControlClient childControlClient = new();
    private IReadOnlyList<string> childFishingTemplates = [];
    private DispatcherTimer? childControlTimer;
    private uint? childControlSessionId;
    private long childControlLastLogSequence;
    private string childControlStatus = "尚未连接到分身会话";
    private string? childSelectedFishingTemplate;
    private string? pendingChildFishingTemplate;
    private bool childCanSelectFishingTemplate;
    private ChildRecognitionSnapshot? childRecognition;
    private bool childTemplateRequestInProgress;
    private bool childControlXxbRunning;
    private bool childControlRequestInProgress;
    private bool childXxbLaunchInProgress;
    private bool childSessionGameLaunchInProgress;
    private bool childXxbActivationInProgress;
    private uint? automaticChildGameLaunchAttemptedSessionId;
    private uint? pendingAutomaticChildGameLaunchSessionId;

    private void InitializeChildControl()
    {
        childControlModules.Add(new ChildModuleControl(this, ModuleId.Fishing, "钓鱼"));
        ToggleChildModule = new UiCommand(parameter =>
        {
            if (parameter is ChildModuleControl module)
                _ = ToggleChildModuleAsync(module);
        });
        LaunchChildXxb = new UiCommand(_ => RequestChildXxbLaunch(),
            () => childControlSessionId is not null && !childControlXxbRunning && !childXxbLaunchInProgress);
        LaunchChildSessionGame = new UiCommand(_ => RequestChildSessionGameLaunch(),
            () => CanLaunchChildSessionGame);
        ActivateChildSessionXxb = new UiCommand(_ => RequestChildSessionXxbActivation(),
            () => CanActivateChildSessionXxb);
        childControlTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        childControlTimer.Tick += (_, _) => _ = PollChildControlAsync();
    }

    public ObservableCollection<ChildModuleControl> ChildControlModules => childControlModules;
    public ObservableCollection<string> ChildControlLogs => childControlLogs;
    public UiCommand ToggleChildModule { get; private set; } = null!;
    public UiCommand LaunchChildXxb { get; private set; } = null!;
    public UiCommand LaunchChildSessionGame { get; private set; } = null!;
    public UiCommand ActivateChildSessionXxb { get; private set; } = null!;
    public string ChildControlStatus => childControlStatus;
    public bool ChildControlXxbRunning => childControlXxbRunning;
    public bool ChildControlHasSession => childControlSessionId is not null;
    public bool CanLaunchChildSessionGame =>
        !isChildSession && childSessionWindowSessionId is not null &&
        childControlXxbRunning && File.Exists(childSessionGamePath) &&
        !childControlRequestInProgress && !childSessionGameLaunchInProgress;
    public bool CanActivateChildSessionXxb =>
        !isChildSession && childSessionWindowSessionId is not null &&
        childControlXxbRunning && !childControlRequestInProgress && !childXxbActivationInProgress;
    public bool IsChildSession => isChildSession;
    public IReadOnlyList<string> ChildFishingTemplates => childFishingTemplates;
    /// <summary>分身里的获取统计快照；未连接时为 null。</summary>
    public ChildRecognitionSnapshot? ChildRecognition => childRecognition;
    public string? ChildSelectedFishingTemplate
    {
        get => childSelectedFishingTemplate;
        set
        {
            if (value is null || value == childSelectedFishingTemplate)
                return;
            if (!CanSelectChildFishingTemplate || !childFishingTemplates.Contains(value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
                return;
            }

            childSelectedFishingTemplate = value;
            pendingChildFishingTemplate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
            SendPendingChildFishingTemplate();
        }
    }
    public bool CanSelectChildFishingTemplate =>
        !isChildSession && childControlXxbRunning && childCanSelectFishingTemplate &&
        !childTemplateRequestInProgress;
    internal event EventHandler? ChildXxbLaunchRequested;
    internal event EventHandler? ChildSessionGameLaunchRequested;
    internal event EventHandler? ChildSessionXxbActivationRequested;

    internal void CompleteChildSessionGameLaunch()
    {
        childSessionGameLaunchInProgress = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        LaunchChildSessionGame.Requery();
    }

    internal void CompleteChildSessionXxbActivation()
    {
        childXxbActivationInProgress = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        ActivateChildSessionXxb.Requery();
    }

    private void RequestChildSessionGameLaunch()
    {
        if (!CanLaunchChildSessionGame)
            return;

        childSessionGameLaunchInProgress = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        LaunchChildSessionGame.Requery();
        ChildSessionGameLaunchRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestChildSessionXxbActivation()
    {
        if (!CanActivateChildSessionXxb)
            return;

        childXxbActivationInProgress = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        ActivateChildSessionXxb.Requery();
        ChildSessionXxbActivationRequested?.Invoke(this, EventArgs.Empty);
    }

    internal Task<string?> LaunchChildSessionGameFromControlPageAsync()
    {
        return childControlSessionId is { } sessionId
            ? LaunchChildSessionGameAsync(sessionId, automatic: false)
            : Task.FromResult<string?>("请先连接桌面分身。");
    }

    internal Task<string?> ActivateChildSessionXxbFromControlPageAsync()
    {
        return childControlSessionId is { } sessionId
            ? ActivateChildSessionXxbAsync(sessionId)
            : Task.FromResult<string?>("请先连接桌面分身。");
    }

    internal void SetChildControlSession(uint? sessionId)
    {
        if (childControlSessionId == sessionId)
            return;

        childControlSessionId = sessionId;
        childControlXxbRunning = false;
        childXxbActivationInProgress = false;
        automaticChildGameLaunchAttemptedSessionId = null;
        pendingAutomaticChildGameLaunchSessionId = null;
        childSessionGameLaunchInProgress = false;
        pendingChildFishingTemplate = null;
        childControlLastLogSequence = 0;
        childControlLogs.Clear();
        childFishingTemplates = [];
        childSelectedFishingTemplate = null;
        childCanSelectFishingTemplate = false;
        childRecognition = null;
        NotifyChildSnapshot();
        if (sessionId is not null)
        {
            childControlStatus = "正在检查分身中的 XXB";
            childControlTimer?.Start();
            _ = PollChildControlAsync();
        }
        else
        {
            childControlStatus = "尚未连接到分身会话";
            childControlTimer?.Stop();
            foreach (var module in childControlModules)
                module.UpdateRemoteState(false, "未连接");
        }

        NotifyChildControlState();
    }

    internal void CompleteChildXxbLaunch(string? error)
    {
        childXxbLaunchInProgress = false;
        if (error is null)
        {
            childControlStatus = "已发送启动请求，正在等待分身 XXB 响应";
            AddChildControlLog("已发送分身 XXB 启动请求。");
        }
        else
        {
            childControlStatus = error;
            AddChildControlLog(error);
        }
        NotifyChildControlState();
        LaunchChildXxb.Requery();
        _ = PollChildControlAsync();
    }

    internal bool CanToggleChildModule(ChildModuleControl module) =>
        !isChildSession && childControlSessionId is not null && childControlXxbRunning &&
        !childControlRequestInProgress && module.IsAvailable;

    private async Task ToggleChildModuleAsync(ChildModuleControl module)
    {
        if (!CanToggleChildModule(module))
            return;
        await SendModuleStateAsync(module, !module.IsRunning);
    }

    private async Task SendModuleStateAsync(ChildModuleControl module, bool isRunning)
    {
        if (!CanToggleChildModule(module))
        {
            AddChildControlLog($"分身中的 XXB 当前不可控制，未发送{module.Name}操作。");
            return;
        }

        var sessionId = childControlSessionId;
        if (sessionId is null)
            return;

        childControlRequestInProgress = true;
        RefreshChildModuleControls();
        try
        {
            var response = await childControlClient.SendAsync(sessionId.Value,
                new ChildControlRequest("set-module", module.Id.ToString(), isRunning));
            ApplyChildControlResponse(sessionId.Value, response);
        }
        catch (ChildControlRequestRejectedException error)
        {
            ApplyChildControlResponse(sessionId.Value, error.Response);
            AddChildControlLog($"分身控制请求被拒绝：{error.Message}");
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId.Value);
            AddChildControlLog($"分身控制请求失败：{error.GetBaseException().Message}");
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void SendPendingChildFishingTemplate()
    {
        if (pendingChildFishingTemplate is not { } templateName || childControlRequestInProgress)
            return;

        if (!CanSelectChildFishingTemplate || !childFishingTemplates.Contains(templateName))
        {
            pendingChildFishingTemplate = null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
            AddChildControlLog("分身当前无法切换钓鱼模板。");
            return;
        }

        pendingChildFishingTemplate = null;
        _ = SetChildFishingTemplateAsync(templateName);
    }

    private async Task SetChildFishingTemplateAsync(string templateName)
    {
        if (childControlRequestInProgress || !CanSelectChildFishingTemplate ||
            childControlSessionId is not { } sessionId)
            return;

        childControlRequestInProgress = true;
        childTemplateRequestInProgress = true;
        NotifyChildControlState();
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("set-fishing-template", TemplateName: templateName));
            ApplyChildControlResponse(sessionId, response);
        }
        catch (ChildControlRequestRejectedException error)
        {
            ApplyChildControlResponse(sessionId, error.Response);
            AddChildControlLog($"无法切换分身钓鱼模板：{error.Message}");
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId);
            AddChildControlLog($"分身模板切换失败：{error.GetBaseException().Message}");
        }
        finally
        {
            childTemplateRequestInProgress = false;
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private async Task PollChildControlAsync()
    {
        if (childControlRequestInProgress || childControlSessionId is not { } sessionId || isChildSession)
            return;

        childControlRequestInProgress = true;
        try
        {
            var response = await childControlClient.SendAsync(sessionId, new ChildControlRequest("snapshot"));
            ApplyChildControlResponse(sessionId, response);
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId);
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void ApplyChildControlResponse(uint sessionId, ChildControlResponse response)
    {
        if (childControlSessionId != sessionId)
            return;

        var wasRunning = childControlXxbRunning;
        childControlXxbRunning = true;
        if (!wasRunning)
            QueueAutomaticChildGameLaunch(sessionId);
        childControlStatus = "已连接到分身中的 XXB";
        foreach (var remoteModule in response.Modules)
        {
            if (Enum.TryParse<ModuleId>(remoteModule.Id, out var moduleId))
                childControlModules.FirstOrDefault(module => module.Id == moduleId)?
                    .UpdateRemoteState(remoteModule.IsRunning, remoteModule.Phase);
        }

        if (!childFishingTemplates.SequenceEqual(response.FishingTemplates))
        {
            childFishingTemplates = response.FishingTemplates;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildFishingTemplates)));
        }
        if (childSelectedFishingTemplate != response.SelectedFishingTemplate)
        {
            childSelectedFishingTemplate = response.SelectedFishingTemplate;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
        }
        childCanSelectFishingTemplate = response.CanSelectFishingTemplate;
        if (childRecognition is null)
        {
            childRecognition = new ChildRecognitionSnapshot();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildRecognition)));
        }
        childRecognition.Update(response.RecognitionRunRuntime ?? "", response.RecognitionRunTotalCount,
            response.RecognitionRuntime ?? "", response.RecognitionTotalCount, response.RecognitionGroups ?? []);

        foreach (var entry in response.Logs.OrderBy(entry => entry.Sequence))
        {
            if (entry.Sequence <= childControlLastLogSequence)
                continue;
            childControlLastLogSequence = entry.Sequence;
            var level = entry.Level switch
            {
                nameof(LogLevel.Warning) => "警告",
                nameof(LogLevel.Error) => "错误",
                _ => "信息"
            };
            AddChildControlLog($"{entry.Time:HH:mm:ss} [{level}] {entry.Source} {entry.Message}");
        }

        NotifyChildControlState();
        LaunchChildXxb.Requery();
        LaunchChildSessionGame.Requery();
        ActivateChildSessionXxb.Requery();
    }

    private void QueueAutomaticChildGameLaunch(uint sessionId)
    {
        if (isChildSession
            || childSessionWindowSessionId != sessionId
            || automaticChildGameLaunchAttemptedSessionId == sessionId)
            return;

        automaticChildGameLaunchAttemptedSessionId = sessionId;
        if (!File.Exists(childSessionGamePath))
        {
            const string message = "分身中的 XXB 已就绪，但游戏路径无效，未能自动启动游戏。";
            AddChildControlLog(message);
            AddChildSessionLog(message);
            return;
        }

        pendingAutomaticChildGameLaunchSessionId = sessionId;
    }

    private void SendPendingAutomaticChildGameLaunch()
    {
        if (childControlRequestInProgress
            || childSessionGameLaunchInProgress
            || pendingAutomaticChildGameLaunchSessionId is not { } sessionId)
            return;

        pendingAutomaticChildGameLaunchSessionId = null;
        if (childControlSessionId != sessionId
            || childSessionWindowSessionId != sessionId
            || !childControlXxbRunning
            || !File.Exists(childSessionGamePath))
            return;

        _ = LaunchChildSessionGameAsync(sessionId, automatic: true);
    }

    private async Task<string?> LaunchChildSessionGameAsync(uint sessionId, bool automatic)
    {
        if (childControlSessionId != sessionId || !childControlXxbRunning)
            return "分身中的 XXB 尚未就绪，无法启动游戏。";

        var executablePath = childSessionGamePath;
        if (!File.Exists(executablePath))
            return "游戏路径无效，请重新选择游戏程序。";

        if (childControlRequestInProgress)
        {
            if (automatic)
                pendingAutomaticChildGameLaunchSessionId = sessionId;
            return "分身控制请求正在处理中，请稍后重试。";
        }

        childControlRequestInProgress = true;
        childSessionGameLaunchInProgress = true;
        NotifyChildControlState();
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("launch-game", ExecutablePath: executablePath));
            if (childControlSessionId != sessionId)
                return "分身会话已变化，无法确认游戏启动结果。";

            ApplyChildControlResponse(sessionId, response);
            const string message = "已通过分身中的 XXB 请求启动游戏。";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return null;
        }
        catch (ChildControlRequestRejectedException error)
        {
            if (childControlSessionId == sessionId)
                ApplyChildControlResponse(sessionId, error.Response);
            var message = automatic
                ? $"分身自动启动游戏失败：{error.Message}"
                : $"分身启动游戏失败：{error.Message}";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return message;
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            if (childControlSessionId == sessionId)
                MarkChildXxbUnavailable(sessionId);
            var message = $"分身游戏启动请求失败：{error.GetBaseException().Message}";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return message;
        }
        finally
        {
            childControlRequestInProgress = false;
            if (childControlSessionId == sessionId)
            {
                childSessionGameLaunchInProgress = false;
                NotifyChildControlState();
                LaunchChildSessionGame.Requery();
            }
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private async Task<string?> ActivateChildSessionXxbAsync(uint sessionId)
    {
        if (childControlSessionId != sessionId || !childControlXxbRunning)
            return "分身中的 XXB 尚未就绪，无法切到前台。";

        if (childControlRequestInProgress)
            return "分身控制请求正在处理中，请稍后重试。";

        childControlRequestInProgress = true;
        NotifyChildControlState();
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("activate-window"));
            if (childControlSessionId != sessionId)
                return "分身会话已变化，无法确认前台切换结果。";

            ApplyChildControlResponse(sessionId, response);
            return null;
        }
        catch (ChildControlRequestRejectedException error)
        {
            if (childControlSessionId == sessionId)
                ApplyChildControlResponse(sessionId, error.Response);
            return $"分身切到前台失败：{error.Message}";
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            if (childControlSessionId == sessionId)
                MarkChildXxbUnavailable(sessionId);
            return $"分身前台切换请求失败：{error.GetBaseException().Message}";
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void MarkChildXxbUnavailable(uint sessionId)
    {
        if (childControlSessionId != sessionId)
            return;

        childControlXxbRunning = false;
        childControlStatus = "分身中的 XXB 未运行";
        pendingChildFishingTemplate = null;
        childTemplateRequestInProgress = false;
        childCanSelectFishingTemplate = false;
        childFishingTemplates = [];
        childSelectedFishingTemplate = null;
        childRecognition = null;
        foreach (var module in childControlModules)
            module.UpdateRemoteState(false, "未连接");
        NotifyChildSnapshot();
        NotifyChildControlState();
        LaunchChildXxb.Requery();
    }

    private void RequestChildXxbLaunch()
    {
        if (childControlSessionId is null || childControlXxbRunning || childXxbLaunchInProgress)
            return;

        childXxbLaunchInProgress = true;
        childControlStatus = "正在向分身发送 XXB 启动请求";
        NotifyChildControlState();
        LaunchChildXxb.Requery();
        ChildXxbLaunchRequested?.Invoke(this, EventArgs.Empty);
    }

    private void AddChildControlLog(string message)
    {
        childControlLogs.Insert(0, $"{DateTime.Now:HH:mm:ss} {message}");
        if (childControlLogs.Count > 200)
            childControlLogs.RemoveAt(childControlLogs.Count - 1);
    }

    private void RefreshChildModuleControls()
    {
        foreach (var module in childControlModules)
            module.Refresh();
    }

    private void NotifyChildControlState()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlStatus)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlXxbRunning)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlHasSession)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelectChildFishingTemplate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        LaunchChildSessionGame.Requery();
        ActivateChildSessionXxb.Requery();
        RefreshChildModuleControls();
    }

    private void NotifyChildSnapshot()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildFishingTemplates)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildRecognition)));
    }

    private static bool IsChildControlTransportError(Exception error) =>
        error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or
            JsonException or InvalidDataException;
}

internal sealed class ChildModuleControl : INotifyPropertyChanged
{
    private readonly WorkbenchViewModel owner;
    private bool isRunning;
    private bool isAvailable;
    private string phase = "未连接";
    private readonly UiCommand toggle;

    public ChildModuleControl(WorkbenchViewModel owner, ModuleId id, string name)
    {
        this.owner = owner;
        Id = id;
        Name = name;
        toggle = new UiCommand(_ => owner.ToggleChildModule.Execute(this),
            () => owner.CanToggleChildModule(this));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ModuleId Id { get; }
    public string Name { get; }
    public bool IsRunning => isRunning;
    public bool IsFishing => Id == ModuleId.Fishing;
    public bool IsBlocked => false;
    public string Phase => phase;
    public string Status => !IsAvailable ? "未连接" : IsRunning ? "运行中" : "待启动";
    public bool ShowPhase => IsAvailable && (IsRunning || Phase != "待启动");
    public string ToggleLabel => isRunning ? "停止" : "启动";
    public string ToggleAutomationName => ToggleLabel + Name;
    public string ToggleGlyph => isRunning ? "\uE71A" : "\uE768";
    public bool IsAvailable => isAvailable;
    public IReadOnlyList<string> FishingTemplates => owner.ChildFishingTemplates;
    public string? SelectedFishingTemplate
    {
        get => owner.ChildSelectedFishingTemplate;
        set
        {
            owner.ChildSelectedFishingTemplate = value;
            Refresh();
        }
    }
    public bool CanSelectFishingTemplate => owner.CanSelectChildFishingTemplate;
    public UiCommand Toggle => toggle;

    public void UpdateRemoteState(bool running, string newPhase)
    {
        isAvailable = owner.ChildControlXxbRunning;
        isRunning = running;
        phase = newPhase;
        Refresh();
    }

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        toggle.Requery();
    }
}

/// <summary>分身返回的获取统计：运行时长/计数原地更新，避免每秒重建统计表把展开状态收起来。</summary>
internal sealed class ChildRecognitionSnapshot : INotifyPropertyChanged
{
    private string runRuntime = "00:00:00";
    private int runTotalCount;
    private string runtime = "00:00:00";
    private int totalCount;
    private IReadOnlyList<ChildControlRecognitionGroup> detailGroups = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RecognitionRunRuntime
    {
        get => runRuntime;
        private set => Set(ref runRuntime, value, nameof(RecognitionRunRuntime));
    }

    public int RecognitionRunTotalCount
    {
        get => runTotalCount;
        private set => Set(ref runTotalCount, value, nameof(RecognitionRunTotalCount));
    }

    public string RecognitionRuntime
    {
        get => runtime;
        private set => Set(ref runtime, value, nameof(RecognitionRuntime));
    }

    public int RecognitionTotalCount
    {
        get => totalCount;
        private set => Set(ref totalCount, value, nameof(RecognitionTotalCount));
    }

    public IReadOnlyList<ChildControlRecognitionGroup> RecognitionDetailGroups
    {
        get => detailGroups;
        private set
        {
            if (GroupsEqual(detailGroups, value))
                return;
            detailGroups = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionDetailGroups)));
        }
    }

    public void Update(string newRunRuntime, int newRunTotalCount, string newRuntime, int newTotalCount,
        IReadOnlyList<ChildControlRecognitionGroup> groups)
    {
        RecognitionRunRuntime = newRunRuntime;
        RecognitionRunTotalCount = newRunTotalCount;
        RecognitionRuntime = newRuntime;
        RecognitionTotalCount = newTotalCount;
        RecognitionDetailGroups = groups;
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static bool GroupsEqual(
        IReadOnlyList<ChildControlRecognitionGroup> current,
        IReadOnlyList<ChildControlRecognitionGroup> updated) =>
        current.Count == updated.Count && current.Zip(updated).All(pair =>
            pair.First.Habitat == pair.Second.Habitat &&
            pair.First.Rows.Length == pair.Second.Rows.Length &&
            pair.First.Rows.Zip(pair.Second.Rows).All(row =>
                row.First.Name == row.Second.Name &&
                row.First.RunCount == row.Second.RunCount &&
                row.First.TotalCount == row.Second.TotalCount));
}
