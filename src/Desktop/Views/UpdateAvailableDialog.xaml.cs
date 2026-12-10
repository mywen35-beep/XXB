using System.Windows;
using XXB.Desktop.Controls;
using XXB.Desktop.Updates;

namespace XXB.Desktop.Views;

internal partial class UpdateAvailableDialog : WorkbenchWindow
{
    internal UpdateAction? SelectedAction { get; private set; }

    internal UpdateAvailableDialog(UpdateService.AvailableUpdate update, string? sourceWarning)
    {
        InitializeComponent();
        VersionText.Text = $"XXB {update.Version}";
        ReleaseNotesText.Text = update.ReleaseNotes is { Length: > 0 } notes
            ? notes
            : "此版本没有可用的发行说明。";
        var hasAssets = update.GitCode is not null || update.GitHub is not null;
        AutomaticUpdateButton.IsEnabled = hasAssets;
        DownloadPortablePackageButton.IsEnabled = hasAssets;
        SourceStatusText.Text = string.Join(
            Environment.NewLine,
            new[]
            {
                sourceWarning,
                "两个操作都会优先尝试 GitCode，失败后自动切换 GitHub。",
                "增量包不可用时，可手动选择下载便携包。",
                "便携包会保存到当前 XXB 所在文件夹，不会自动解压。"
            }.Where(message => !string.IsNullOrWhiteSpace(message)));
    }

    private void ChooseAutomaticUpdate(object sender, RoutedEventArgs e) =>
        Choose(UpdateAction.AutomaticUpdate);

    private void ChoosePortablePackage(object sender, RoutedEventArgs e) =>
        Choose(UpdateAction.DownloadPortablePackage);

    private void Choose(UpdateAction action)
    {
        SelectedAction = action;
        DialogResult = true;
    }

    internal enum UpdateAction
    {
        AutomaticUpdate,
        DownloadPortablePackage
    }
}
