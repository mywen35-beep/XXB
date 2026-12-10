using System.Windows;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal partial class MainWindowCloseDialog : WorkbenchWindow
{
    internal MainWindowCloseDialog(Window owner, bool trayAvailable, bool rememberChoice)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner.Icon;
        HideToTrayButton.IsEnabled = trayAvailable;
        TrayUnavailableNote.Visibility = trayAvailable ? Visibility.Collapsed : Visibility.Visible;
        RememberChoiceCheckBox.IsChecked = rememberChoice;
    }

    internal MainWindowCloseBehavior? SelectedChoice { get; private set; }
    internal bool RememberChoice => RememberChoiceCheckBox.IsChecked == true;

    private void HideToTray(object sender, RoutedEventArgs e) => Choose(MainWindowCloseBehavior.HideToTray);

    private void Exit(object sender, RoutedEventArgs e) => Choose(MainWindowCloseBehavior.Exit);

    private void Choose(MainWindowCloseBehavior choice)
    {
        SelectedChoice = choice;
        DialogResult = true;
    }
}
