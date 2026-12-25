using System.Windows;
using XXB.Desktop.Controls;

namespace XXB.Desktop.Views;

internal enum ChildSessionAccountBusyAction
{
    Cancel = 0,
    GrantAdministrator = 1,
    ContinueInChildSession = 2
}

internal partial class ChildSessionAccountBusyDialog : WorkbenchWindow
{
    internal ChildSessionAccountBusyAction SelectedAction { get; private set; } =
        ChildSessionAccountBusyAction.Cancel;

    internal ChildSessionAccountBusyDialog(Window owner, string accountName)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner.Icon;
        MessageText.Text =
            $"账号「{accountName}」不是管理员账号，分身内的 XXB 将无法自动获得管理员权限，可能导致截图或输入失败。请选择处理方式：";
        Loaded += (_, _) => GrantAdminButton.Focus();
    }

    private void OnGrantAdminClick(object sender, RoutedEventArgs e)
    {
        SelectedAction = ChildSessionAccountBusyAction.GrantAdministrator;
        DialogResult = true;
    }

    private void OnContinueClick(object sender, RoutedEventArgs e)
    {
        SelectedAction = ChildSessionAccountBusyAction.ContinueInChildSession;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        SelectedAction = ChildSessionAccountBusyAction.Cancel;
        DialogResult = false;
    }
}
