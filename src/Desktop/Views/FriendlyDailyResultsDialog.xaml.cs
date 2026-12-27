using System.Windows;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal partial class FriendlyDailyResultsDialog : WorkbenchWindow
{
    internal FriendlyDailyResultsDialog(string title, string detail, IReadOnlyList<FriendlyDailyResultRow> rows)
    {
        InitializeComponent();
        Title = title;
        DetailText.Text = detail;
        DetailText.ToolTip = detail;
        Results.ItemsSource = rows;
    }

    private void Dismiss(object sender, RoutedEventArgs e) => DialogResult = true;
}
