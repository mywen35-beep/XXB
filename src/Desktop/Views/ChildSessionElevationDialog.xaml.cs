using System.Windows;
using XXB.Desktop.Controls;

namespace XXB.Desktop.Views;

internal partial class ChildSessionElevationDialog : WorkbenchWindow
{
    internal bool EnableRunAsAdministrator => RememberChoiceCheckBox.IsChecked == true;

    internal ChildSessionElevationDialog(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner.Icon;
        Loaded += (_, _) => RestartButton.Focus();
    }

    private void OnRememberChanged(object sender, RoutedEventArgs e)
    {
        NoteText.Text = EnableRunAsAdministrator
            ? "将修改「设置 → 管理员启动」开关，后续启动自动以管理员身份运行。"
            : "仅本次临时提权，不会修改「设置 → 管理员启动」开关。";
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
