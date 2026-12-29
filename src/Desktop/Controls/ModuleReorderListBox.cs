using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using XXB.Desktop.ViewModels;

namespace XXB.Desktop.Controls;

public sealed class ModuleReorderListBox : ListBox
{
    private static readonly DependencyPropertyKey IsLiftedPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsLifted", typeof(bool), typeof(ModuleReorderListBox), new PropertyMetadata(false));

    public static readonly DependencyProperty IsLiftedProperty = IsLiftedPropertyKey.DependencyProperty;
    public static bool GetIsLifted(DependencyObject item) => (bool)item.GetValue(IsLiftedProperty);

    public static Cursor GrabCursor { get; } = LoadGripCursor("ReorderGrab.cur");
    public static Cursor GrabbingCursor { get; } = LoadGripCursor("ReorderGrabbing.cur");

    private static Cursor LoadGripCursor(string fileName)
    {
        // Loading a WPF cursor from a resource stream requires a writable Temp/WPF directory.
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        return File.Exists(path) ? new Cursor(path) : Cursors.Hand;
    }

    private static readonly Duration MoveDuration = new(TimeSpan.FromMilliseconds(150));
    private const double ScrollEdge = 36;
    private readonly DispatcherTimer scrollTimer;
    private Thumb? pressedGrip;
    private ListBoxItem? pressedRow;
    private Point pressPoint;
    private Drag? drag;
    private ScrollViewer? pageScroll;
    private Window? owner;

    public ModuleReorderListBox()
    {
        AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnGripDragStarted));
        AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnGripDragDelta));
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnGripDragCompleted));
        scrollTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        scrollTimer.Tick += ScrollWhileDragging;
        Unloaded += (_, _) => Cancel();
    }

    private void OnGripDragStarted(object sender, DragStartedEventArgs e)
    {
        if (pressedGrip is not null || e.OriginalSource is not Thumb { Name: "ReorderGrip" } grip ||
            ContainerFromElement(this, grip) is not ListBoxItem row)
            return;

        e.Handled = true;
        pressedGrip = grip;
        pressedRow = row;
        pressPoint = Mouse.GetPosition(this);
        pageScroll = FindAncestor<ScrollViewer>(this);
        owner = Window.GetWindow(this);
        if (owner is not null)
        {
            owner.PreviewKeyDown += CancelOnEscape;
            owner.Deactivated += CancelOnDeactivation;
        }
    }

    private void OnGripDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (pressedRow is not { } row || e.OriginalSource != pressedGrip)
            return;

        e.Handled = true;
        var point = Mouse.GetPosition(this);
        if (drag is null && Math.Abs(point.Y - pressPoint.Y) >= SystemParameters.MinimumVerticalDragDistance &&
            BeginReorder(row, pressPoint.Y))
            scrollTimer.Start();

        PreviewReorder(point.Y);
    }

    private void OnGripDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (pressedGrip is null || e.OriginalSource != pressedGrip)
            return;

        e.Handled = true;
        var point = Mouse.GetPosition(this);
        var inColumn = point.X >= 0 && point.X <= ActualWidth;
        var viewportY = pageScroll is { } scroll ? Mouse.GetPosition(scroll).Y : 0;
        var inViewport = pageScroll is null || viewportY >= 0 && viewportY <= pageScroll.ViewportHeight;
        var commit = !e.Canceled && inColumn && inViewport;
        if (commit)
            PreviewReorder(point.Y);
        ReleaseGesture();
        EndReorder(commit);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (drag is null && Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down &&
            DataContext is WorkbenchViewModel model && SelectedItem is ModuleRow module)
        {
            model.MoveVisibleModule(module, SelectedIndex + (key == Key.Up ? -1 : 1));
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    internal bool BeginReorder(ListBoxItem row, double pointerY)
    {
        if (drag is not null || DataContext is not WorkbenchViewModel ||
            ItemContainerGenerator.ItemFromContainer(row) is not ModuleRow module)
            return false;

        var slots = GetSlots();
        var index = Array.FindIndex(slots, slot => slot.Container == row);
        if (index < 0 || slots.Length != Items.Count)
            return false;

        var home = slots[index];
        drag = new Drag(module, slots, index, pointerY - home.Top);
        SetLifted(row, true);
        return true;
    }

    internal void PreviewReorder(double pointerY)
    {
        if (drag is not { } current)
            return;

        var home = current.Slots[current.Source];
        var desiredTop = pointerY - current.PointerInset;
        var top = Math.Clamp(desiredTop, 0, Math.Max(0, ActualHeight - home.Height));
        var center = desiredTop + home.Height / 2;
        var target = 0;
        // Use the layout slots, not the animated positions, to keep the drop target stable.
        foreach (var slot in current.Slots)
            if (slot != home && center >= slot.Top + slot.Height / 2)
                target++;

        var floating = GetTranslation(home.Container);
        floating.BeginAnimation(TranslateTransform.YProperty, null);
        floating.Y = top - home.Top;
        if (target == current.Target)
            return;

        current.Target = target;
        for (var index = 0; index < current.Slots.Length; index++)
        {
            if (index == current.Source)
                continue;
            var offset = index > current.Source && index <= target ? -home.Height :
                index < current.Source && index >= target ? home.Height : 0;
            AnimateOffset(current.Slots[index].Container, offset);
        }
    }

    internal void EndReorder(bool commit)
    {
        if (drag is not { } current)
            return;
        drag = null;
        var selected = SelectedItem;
        var home = current.Slots[current.Source];
        var previous = current.Slots.ToDictionary(slot => slot.Module, slot => slot.Top + GetTranslation(slot.Container).Y);
        SetLifted(home.Container, false);

        if (commit && current.Source != current.Target && DataContext is WorkbenchViewModel model)
        {
            model.MoveVisibleModule(current.Module, current.Target);
            if (SelectedItem != selected && selected is not null)
                SetCurrentValue(SelectedItemProperty, selected);
            UpdateLayout();
        }

        foreach (var slot in GetSlots())
        {
            var translation = GetTranslation(slot.Container);
            translation.BeginAnimation(TranslateTransform.YProperty, null);
            translation.Y = previous.TryGetValue(slot.Module, out var oldTop) ? oldTop - slot.Top : 0;
            if (slot.Module == current.Module && SystemParameters.ClientAreaAnimation && Math.Abs(translation.Y) > 0.5)
            {
                SetLifted(slot.Container, true);
                AnimateOffset(slot.Container, 0, () => SetLifted(slot.Container, false));
            }
            else
                AnimateOffset(slot.Container, 0);
        }
    }

    private void ScrollWhileDragging(object? sender, EventArgs e)
    {
        if (drag is null || pageScroll is not { ScrollableHeight: > 0 } scroll)
            return;

        var pointer = Mouse.GetPosition(this);
        if (pointer.X < 0 || pointer.X > ActualWidth)
            return;

        var step = EdgeScrollStep(Mouse.GetPosition(scroll).Y, scroll.ViewportHeight);
        var next = Math.Clamp(scroll.VerticalOffset + step, 0, scroll.ScrollableHeight);
        if (Math.Abs(next - scroll.VerticalOffset) < 0.1)
            return;

        scroll.ScrollToVerticalOffset(next);
        scroll.UpdateLayout();
        PreviewReorder(Mouse.GetPosition(this).Y);
    }

    internal static double EdgeScrollStep(double y, double height)
    {
        var edge = Math.Min(ScrollEdge, height / 2);
        return y < edge ? -Math.Min(16, (edge - y) * 0.4) :
            y > height - edge ? Math.Min(16, (y - height + edge) * 0.4) : 0;
    }

    private void CancelOnEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        Cancel();
    }

    private void CancelOnDeactivation(object? sender, EventArgs e) => Cancel();

    private void Cancel()
    {
        ReleaseGesture();
        EndReorder(commit: false);
    }

    private void ReleaseGesture()
    {
        var grip = pressedGrip;
        pressedGrip = null;
        pressedRow = null;
        scrollTimer.Stop();
        pageScroll = null;
        if (owner is not null)
        {
            owner.PreviewKeyDown -= CancelOnEscape;
            owner.Deactivated -= CancelOnDeactivation;
            owner = null;
        }
        grip?.CancelDrag();
    }

    private Slot[] GetSlots() => Items.Cast<ModuleRow>()
        .Select(module => ItemContainerGenerator.ContainerFromItem(module) is ListBoxItem item
            ? new Slot(module, item, LayoutInformation.GetLayoutSlot(item).Y, item.ActualHeight)
            : null)
        .OfType<Slot>().ToArray();

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (DependencyObject? current = source; current is not null;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : null)
            if (current is T match)
                return match;
        return null;
    }

    private static void SetLifted(ListBoxItem item, bool lifted)
    {
        item.SetValue(IsLiftedPropertyKey, lifted);
        Panel.SetZIndex(item, lifted ? 1 : 0);
    }

    private static TranslateTransform GetTranslation(ListBoxItem item)
    {
        if (item.RenderTransform is TranslateTransform transform)
            return transform;
        transform = new TranslateTransform();
        item.RenderTransform = transform;
        return transform;
    }

    private static void AnimateOffset(ListBoxItem item, double target, Action? completed = null)
    {
        var transform = GetTranslation(item);
        var from = transform.Y;
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = target;
        if (!SystemParameters.ClientAreaAnimation || Math.Abs(from - target) < 0.5)
        {
            completed?.Invoke();
            return;
        }

        var motion = new DoubleAnimation(from, target, MoveDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        if (completed is not null)
            motion.Completed += (_, _) => completed();
        transform.BeginAnimation(TranslateTransform.YProperty, motion);
    }

    private sealed record Slot(ModuleRow Module, ListBoxItem Container, double Top, double Height);

    private sealed class Drag(ModuleRow module, Slot[] slots, int source, double pointerInset)
    {
        public ModuleRow Module { get; } = module;
        public Slot[] Slots { get; } = slots;
        public int Source { get; } = source;
        public double PointerInset { get; } = pointerInset;
        public int Target { get; set; } = source;
    }
}
