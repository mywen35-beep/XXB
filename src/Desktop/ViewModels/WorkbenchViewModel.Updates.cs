using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using XXB.Desktop.Updates;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromMinutes(30);
    private readonly HashSet<string> automaticallyPromptedVersions = new(StringComparer.Ordinal);
    private UpdateService? updateService;
    private UpdateService.AvailableUpdate? availableUpdate;
    private DispatcherTimer? updateCheckTimer;
    private bool updateBusy;
    private string updateStatus = "自动更新仅适用于便携版。";
    private string updateReleaseNotes = "";
    private CancellationTokenSource? updateDownloadCancellation;
    private bool updateRestartPending;

    public UiCommand CheckForUpdates { get; private set; } = null!;
    public string UpdateStatus => updateStatus;
    public string UpdateReleaseNotes => updateReleaseNotes;
    public bool HasAvailableUpdate => availableUpdate is not null;
    public string UpdateBadgeText => availableUpdate is { } update
        ? $"新版本 v{update.Version}"
        : "";
    public string UpdateReleaseNotesHeading => availableUpdate is { } update
        ? $"XXB {update.Version} 更新内容"
        : "更新内容";
    internal bool IsUpdateRestartPending => updateRestartPending;

    internal bool PrepareForApplicationClosing()
    {
        if (updateRestartPending)
            return true;

        updateDownloadCancellation?.Cancel();
        return false;
    }

    internal void InitializeUpdates(bool enabled)
    {
        updateService = enabled ? UpdateService.CreateForPortableInstall() : null;
        CheckForUpdates = new UiCommand(_ => _ = CheckForUpdatesAsync(manual: true),
            () => !updateBusy && updateService is not null);

        if (updateService is null)
            SetUpdateStatus(enabled ? "当前安装不支持自动更新。" : "自动更新仅适用于便携版。");
    }

    internal void StartUpdateChecks()
    {
        if (updateService is null || updateCheckTimer is not null)
            return;

        updateCheckTimer = new DispatcherTimer { Interval = UpdateCheckInterval };
        updateCheckTimer.Tick += (_, _) => _ = CheckForUpdatesAsync(manual: false);
        updateCheckTimer.Start();
        _ = CheckForUpdatesAsync(manual: false, promptOnUpdate: true);
    }

    private async Task CheckForUpdatesAsync(bool manual, bool promptOnUpdate = false)
    {
        if (updateService is null || updateBusy)
            return;

        updateBusy = true;
        RefreshUpdateCommands();
        if (manual)
        {
            SetUpdateStatus("正在检查更新…");
        }
        try
        {
            var result = await updateService.CheckAsync();
            if (result.Update is not { } update)
            {
                SetAvailableUpdate(null);
                SetUpdateReleaseNotes("");
                SetUpdateStatus(result.SourceWarning ??
                    $"已是最新版本（{result.CurrentVersion}）。");
                return;
            }

            SetAvailableUpdate(update);
            SetUpdateReleaseNotes(result.ReleaseNotes is { Length: > 0 } notes
                ? notes
                : "此版本没有可用的发行说明。");
            SetUpdateStatus(result.SourceWarning is { Length: > 0 } warning
                ? $"发现新版本 {update.Version}。{warning}"
                : $"发现新版本 {update.Version}，等待选择下载线路。");

            if (manual || (promptOnUpdate && automaticallyPromptedVersions.Add(update.Version)))
            {
                while (ShowUpdateActionDialog(update, result.SourceWarning) is { } action)
                {
                    if (action == UpdateAvailableDialog.UpdateAction.AutomaticUpdate)
                    {
                        if (await DownloadAndApplyUpdateAsync(update))
                            return;
                    }
                    else
                    {
                        await DownloadPortablePackageAsync(update);
                        return;
                    }
                }
                SetUpdateStatus($"已跳过版本 {update.Version}，软件可继续使用。");
            }
            else if (!manual)
            {
                SetUpdateStatus($"发现新版本 {update.Version}，可在设置页手动检查并选择更新。");
            }
        }
        catch (Exception error)
        {
            SetUpdateStatus($"检查更新失败：{error.GetBaseException().Message}");
        }
        finally
        {
            updateBusy = false;
            RefreshUpdateCommands();
        }
    }

    private async Task<bool> DownloadAndApplyUpdateAsync(
        UpdateService.AvailableUpdate update)
    {
        while (true)
        {
            using var cancellation = new CancellationTokenSource();
            updateDownloadCancellation = cancellation;
            try
            {
                if (updateService is null)
                    return true;

                var progress = new Progress<UpdateService.UpdateDownloadProgress>(value =>
                {
                    var percent = value.TotalBytes is > 0
                        ? $" {Math.Clamp(value.BytesDownloaded * 100d / value.TotalBytes.Value, 0, 100):0}%"
                        : "";
                    SetUpdateStatus(
                        $"正在从 {GetUpdateSourceName(value.Source)} 下载 {value.AssetName}{percent}");
                });
                SetUpdateStatus("正在查找增量包（优先尝试 GitCode，失败后切换 GitHub）…");
                var downloaded = await updateService.DownloadAsync(update, progress, cancellation.Token);
                updateService.StartUpdater(downloaded);
                updateRestartPending = true;
                SetUpdateStatus("更新包已校验，正在关闭并替换程序…");
                Application.Current.MainWindow?.Close();
                return true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                SetUpdateStatus("更新下载已取消，软件可继续使用。");
                return true;
            }
            catch (UpdateService.LocalSaveException error)
            {
                ShowLocalSaveFailure(error);
                return false;
            }
            catch (Exception error)
            {
                var message = error.GetBaseException().Message;
                SetUpdateStatus($"更新失败：{message}");
                var choice = MessageBox.Show(
                    Application.Current.MainWindow,
                    $"{message}\n\n重试：重新尝试下载增量包\n取消：返回更新窗口",
                    "XXB 更新失败",
                    MessageBoxButton.RetryCancel,
                    MessageBoxImage.Error);
                if (choice == MessageBoxResult.Retry)
                    continue;

                return false;
            }
            finally
            {
                if (ReferenceEquals(updateDownloadCancellation, cancellation))
                    updateDownloadCancellation = null;
            }
        }
    }

    private async Task DownloadPortablePackageAsync(UpdateService.AvailableUpdate update)
    {
        while (true)
        {
            using var cancellation = new CancellationTokenSource();
            updateDownloadCancellation = cancellation;
            try
            {
                if (updateService is null)
                    return;

                var progress = new Progress<UpdateService.UpdateDownloadProgress>(value =>
                {
                    var percent = value.TotalBytes is > 0
                        ? $" {Math.Clamp(value.BytesDownloaded * 100d / value.TotalBytes.Value, 0, 100):0}%"
                        : "";
                    SetUpdateStatus(
                        $"正在从 {GetUpdateSourceName(value.Source)} 下载 {value.AssetName}{percent}");
                });
                SetUpdateStatus("正在准备下载完整便携包（优先尝试 GitCode，失败后切换 GitHub）…");
                var downloaded = await updateService.DownloadPortablePackageAsync(
                    update, progress, cancellation.Token);
                SetUpdateStatus(
                    $"便携包已下载并校验：{downloaded.PackagePath}（{GetUpdateSourceName(downloaded.Source)}）");
                return;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                SetUpdateStatus("便携包下载已取消，软件可继续使用。");
                return;
            }
            catch (UpdateService.LocalSaveException error)
            {
                ShowLocalSaveFailure(error);
                return;
            }
            catch (Exception error)
            {
                var message = error.GetBaseException().Message;
                SetUpdateStatus($"便携包下载失败：{message}");
                var choice = MessageBox.Show(
                    Application.Current.MainWindow,
                    $"{message}\n\n重试：再次按 GitCode 优先、GitHub 备用尝试\n取消：取消下载",
                    "XXB 便携包下载失败",
                    MessageBoxButton.RetryCancel,
                    MessageBoxImage.Error);
                if (choice == MessageBoxResult.Retry)
                    continue;

                SetUpdateStatus($"已取消便携包下载版本 {update.Version}，软件可继续使用。");
                return;
            }
            finally
            {
                if (ReferenceEquals(updateDownloadCancellation, cancellation))
                    updateDownloadCancellation = null;
            }
        }
    }

    private void ShowLocalSaveFailure(UpdateService.LocalSaveException error)
    {
        SetUpdateStatus(error.Message);
        MessageBox.Show(Application.Current.MainWindow, error.Message,
            "XXB 更新包保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static string GetUpdateSourceName(UpdateService.UpdateDownloadSource source) =>
        source == UpdateService.UpdateDownloadSource.GitCode
            ? "GitCode 主线路"
            : "GitHub 备用线路";

    private static UpdateAvailableDialog.UpdateAction? ShowUpdateActionDialog(
        UpdateService.AvailableUpdate update,
        string? sourceWarning)
    {
        var dialog = new UpdateAvailableDialog(update, sourceWarning)
        {
            Owner = Application.Current?.MainWindow
        };
        dialog.ShowDialog();
        return dialog.SelectedAction;
    }

    private void SetUpdateStatus(string value)
    {
        if (updateStatus == value)
            return;

        updateStatus = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateStatus)));
    }

    private void RefreshUpdateCommands()
    {
        CheckForUpdates.Requery();
    }

    private void SetUpdateReleaseNotes(string value)
    {
        if (updateReleaseNotes == value)
            return;

        updateReleaseNotes = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateReleaseNotes)));
    }

    private void SetAvailableUpdate(UpdateService.AvailableUpdate? value)
    {
        var versionChanged = availableUpdate?.Version != value?.Version;
        availableUpdate = value;
        if (!versionChanged)
            return;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasAvailableUpdate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateBadgeText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateReleaseNotesHeading)));
    }
}
