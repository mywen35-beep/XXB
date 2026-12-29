using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestRunPageScrolling(MainWindow window, WorkbenchViewModel viewModel)
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();

        var page = (ScrollViewer)window.FindName("PageScroll");
        var modules = FindVisual<ListBox>(page, list => AutomationProperties.GetName(list) == "模块清单")
            ?? throw new InvalidOperationException("Run page module list is missing.");
        var firstRow = (ListBoxItem)modules.ItemContainerGenerator.ContainerFromIndex(0);
        Check(page.ScrollableHeight > 0, "the minimum-height Run page has overflow");
        Wheel(firstRow, -120);
        window.UpdateLayout();
        Check(page.VerticalOffset > 0, "wheel down over a module row scrolls the outer Run page");
        Wheel(firstRow, 120);
        window.UpdateLayout();
        Check(page.VerticalOffset == 0, "wheel up over a module row returns the Run page to the top");

        Check(firstRow.ActualHeight is >= 50 and <= 60, "a standard module row is compact at minimum window width");
        modules.SetCurrentValue(Selector.SelectedItemProperty, viewModel.Wood);
        Check(ReferenceEquals(viewModel.SelectedModule, viewModel.Wood) &&
            FindVisual<Button>(modules, button => ReferenceEquals(button.Command, viewModel.Wood.Toggle)) is { IsVisible: true },
            "the compact module list preserves selection binding and its toggle command");

        var rows = Enumerable.Range(1, 15).Select(index =>
            new FriendlyDailyResultRow($"Neighbor {index}", "Done", "Done", "Not selected")).ToArray();
        var report = new FriendlyDailyResultsDialog("Friendly Daily", "Completed", rows)
        {
            Owner = window,
            Height = 335,
            ShowActivated = false
        };
        try
        {
            report.Show();
            report.UpdateLayout();
            var reportScroll = FindVisual<ScrollViewer>(report)
                ?? throw new InvalidOperationException("The report has no scroll viewer.");
            var reportBar = FindVisual<ScrollBar>(reportScroll, bar => bar.Orientation == Orientation.Vertical);
            Check(reportScroll.ScrollableHeight > 0 && reportBar is { IsVisible: true } &&
                ReferenceEquals(reportBar.Style?.BasedOn, window.FindResource("PageScrollBar")),
                "the overflowing report uses the main window's vertical scrollbar style");
            Wheel(reportScroll, -120);
            report.UpdateLayout();
            Check(reportScroll.VerticalOffset > 0, "the themed report still scrolls");
        }
        finally
        {
            report.Close();
        }

        TestRunModuleReorder(window, viewModel, (ModuleReorderListBox)modules);
        TestRunModuleOrderPersistence();

        static void Wheel(UIElement source, int delta) =>
            source.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent
            });
    }

    private static void TestRunModuleReorder(MainWindow window, WorkbenchViewModel model, ModuleReorderListBox list)
    {
        var original = model.VisibleModules.ToArray();
        model.Session.SetModuleRunning(ModuleId.Fishing, true);
        window.UpdateLayout();
        var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var next = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
        var last = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(original.Length - 1);
        var startY = Center(first);
        var lastY = Center(last) + 5;
        var grip = FindVisual<Thumb>(first, thumb => AutomationProperties.GetAutomationId(thumb) == "ModuleReorderGrip")
            ?? throw new InvalidOperationException("The first module has no drag grip.");
        Check(grip.IsVisible &&
            FindVisual<Button>(first, button => ReferenceEquals(button.Command, model.Fishing.Toggle)) is { IsVisible: true },
            "runtime rows show their grip and keep the independent toggle at the minimum width");

        var grabCursor = grip.Cursor;
        var dragState = typeof(Thumb).GetProperty(nameof(Thumb.IsDragging))!;
        dragState.SetValue(grip, true);
        var grabbingCursor = grip.Cursor;
        dragState.SetValue(grip, false);
        Check(ReferenceEquals(grabCursor, ModuleReorderListBox.GrabCursor) &&
            ReferenceEquals(grabbingCursor, ModuleReorderListBox.GrabbingCursor) &&
            !ReferenceEquals(grabCursor, Cursors.Hand) && !ReferenceEquals(grabbingCursor, Cursors.Hand) &&
            !ReferenceEquals(grabbingCursor, grabCursor) && ReferenceEquals(grip.Cursor, grabCursor),
            "the grip switches between the custom grab and grabbing cursors with the Thumb drag state");

        grip.RaiseEvent(new DragStartedEventArgs(0, 0)
        {
            RoutedEvent = Thumb.DragStartedEvent
        });
        Check(list.BeginReorder(first, startY), "the first running module can be picked up");
        list.PreviewReorder(lastY);
        window.UpdateLayout();
        Check(ModuleReorderListBox.GetIsLifted(first) && Panel.GetZIndex(first) > Panel.GetZIndex(next) &&
            FindVisual<Border>(first, row => row.Name == "Row")?.Effect is not null &&
            first.RenderTransform is TranslateTransform { Y: > 0 } &&
            next.RenderTransform is TranslateTransform shift &&
            (double)shift.GetAnimationBaseValue(TranslateTransform.YProperty) == -first.ActualHeight &&
            model.VisibleModules.SequenceEqual(original),
            "the lifted row follows the pointer, neighbors make room, and preview does not commit order");
        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
            Environment.TickCount, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        grip.RaiseEvent(escape);
        Check(escape.Handled && model.VisibleModules.SequenceEqual(original),
            "Escape cancels the gesture routed from the grip and restores the original order");
        Check(list.BeginReorder(first, startY), "a cancelled drag can start again");
        list.PreviewReorder(lastY);
        list.EndReorder(commit: true);
        Check(model.VisibleModules.SequenceEqual(original.Skip(1).Append(original[0])) &&
            model.Modules.SequenceEqual(original) && model.Fishing.IsRunning &&
            ReferenceEquals(model.SelectedModule, model.Wood) && ReferenceEquals(list.SelectedItem, model.Wood),
            "dropping updates only the Run order and preserves module activity and selection");

        window.UpdateLayout();
        var moved = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(original.Length - 1);
        Check(ReferenceEquals(moved.Content, model.Fishing) && list.BeginReorder(moved, Center(moved)),
            "the moved item's real container is at the new location and remains draggable");
        var firstAfterMove = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        list.PreviewReorder(Center(firstAfterMove) - 5);
        list.EndReorder(commit: true);
        Check(model.VisibleModules.SequenceEqual(original), "dropping upward can restore the first slot");
        model.Session.SetModuleRunning(ModuleId.Fishing, false);

        Check(ModuleReorderListBox.EdgeScrollStep(5, 400) < 0 &&
            ModuleReorderListBox.EdgeScrollStep(200, 400) == 0 &&
            ModuleReorderListBox.EdgeScrollStep(395, 400) > 0,
            "edge-scrolling changes direction at the viewport edges without scrolling in the middle");

        static double Center(ListBoxItem row) => LayoutInformation.GetLayoutSlot(row).Y + row.ActualHeight / 2;
    }

    private static void TestRunModuleOrderPersistence()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"run-module-order-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            store.Write("config/settings.json", new { RunModuleOrder = new[] { "Dance", "Dance", "Unknown", "Wood" } });
            ModuleId[] saved;
            using (var session = new WorkingSession(store))
            {
                var viewModel = new WorkbenchViewModel(session);
                Check(viewModel.VisibleModules.Select(row => row.Id).SequenceEqual(
                        new[] { ModuleId.Dance, ModuleId.Wood, ModuleId.Fishing, ModuleId.Recognition, ModuleId.Cooking, ModuleId.FriendlyDaily }),
                    "saved IDs ignore missing and duplicate entries and append other modules in the default order");
                viewModel.MoveVisibleModule(viewModel.FriendlyDaily, 0);
                saved = viewModel.VisibleModules.Select(row => row.Id).ToArray();
            }

            using var restored = new WorkingSession(store);
            var reloaded = new WorkbenchViewModel(restored);
            Check(saved[0] == ModuleId.FriendlyDaily && reloaded.VisibleModules.Select(row => row.Id).SequenceEqual(saved),
                "module sort order survives restarting the workbench");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
