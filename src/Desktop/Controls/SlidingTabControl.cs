using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace XXB.Desktop.Controls;

public sealed class SlidingTabControl : TabControl
{
    private const int EnterMilliseconds = 230;
    public static readonly DependencyProperty SkipContentTransitionProperty =
        DependencyProperty.RegisterAttached("SkipContentTransition", typeof(bool), typeof(SlidingTabControl),
            new PropertyMetadata(false));

    private Grid? rail;
    private Border? indicator;
    private Grid? viewport;
    private Border? incoming;
    private Image? outgoing;
    private ContentPresenter? contentHost;
    private Rect indicatorTarget = Rect.Empty;
    private int indicatorIndex = -1;
    private int presentedIndex = -1;
    private int outgoingIndex = -1;
    private int transition;

    public static bool GetSkipContentTransition(DependencyObject element) =>
        (bool)element.GetValue(SkipContentTransitionProperty);

    public static void SetSkipContentTransition(DependencyObject element, bool value) =>
        element.SetValue(SkipContentTransitionProperty, value);

    public SlidingTabControl()
    {
        Loaded += (_, _) => PositionIndicator();
        LayoutUpdated += (_, _) => PositionIndicator();
        Unloaded += (_, _) =>
        {
            ResetContent();
            ResetIndicator();
        };
    }

    public override void OnApplyTemplate()
    {
        ResetContent();
        ResetIndicator();
        base.OnApplyTemplate();
        rail = GetTemplateChild("PART_Rail") as Grid;
        indicator = GetTemplateChild("PART_Indicator") as Border;
        viewport = GetTemplateChild("PART_Viewport") as Grid;
        incoming = GetTemplateChild("PART_Incoming") as Border;
        outgoing = GetTemplateChild("PART_Outgoing") as Image;
        contentHost = GetTemplateChild("PART_SelectedContentHost") as ContentPresenter;
        presentedIndex = SelectedIndex;
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, this))
        {
            base.OnSelectionChanged(e);
            return;
        }

        var previousIndex = presentedIndex;
        var nextIndex = SelectedIndex;
        presentedIndex = nextIndex;
        var canAnimate = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation
            && previousIndex >= 0 && nextIndex >= 0 && previousIndex != nextIndex
            && !SkipsContentTransition(previousIndex) && !SkipsContentTransition(nextIndex)
            && viewport is not null && incoming is not null && outgoing is not null;
        var snapshot = canAnimate ? CaptureContent() : null;
        var direction = nextIndex > previousIndex ? 1 : -1;
        var returning = snapshot is not null && outgoingIndex == nextIndex;
        var startX = returning ? outgoing!.RenderTransform.Value.OffsetX : direction * 34;
        var startOpacity = returning ? outgoing!.Opacity : .45;
        var previousX = incoming?.RenderTransform.Value.OffsetX ?? 0;
        var previousOpacity = incoming?.Opacity ?? 1;

        base.OnSelectionChanged(e);

        if (presentedIndex != nextIndex)
            return;
        ResetContent();
        if (snapshot is null)
            return;

        outgoingIndex = previousIndex;
        outgoing!.Width = snapshot.Width;
        outgoing.Height = snapshot.Height;
        outgoing.Source = snapshot;
        var sequence = transition;
        AnimatePage(outgoing, previousX, -24 * direction, previousOpacity, 0, 180, () =>
        {
            if (sequence == transition)
            {
                outgoing.Source = null;
                outgoing.ClearValue(WidthProperty);
                outgoing.ClearValue(HeightProperty);
                outgoingIndex = -1;
            }
        });
        AnimatePage(incoming!, startX, 0, startOpacity, 1, EnterMilliseconds, () =>
        {
            if (sequence == transition)
                ResetContent();
        });
        if (viewport is not null && contentHost is not null)
        {
            contentHost.Measure(new Size(viewport.ActualWidth > 0 ? viewport.ActualWidth : double.PositiveInfinity,
                double.PositiveInfinity));
            var targetHeight = contentHost.DesiredSize.Height;
            if (targetHeight > 0 && Math.Abs(snapshot.Height - targetHeight) > 1)
            {
                viewport.MinHeight = targetHeight;
                viewport.BeginAnimation(MinHeightProperty,
                    Motion(snapshot.Height, targetHeight, EnterMilliseconds));
            }
        }
    }

    private bool SkipsContentTransition(int index) =>
        index >= 0 && index < Items.Count && Items[index] is DependencyObject item &&
        GetSkipContentTransition(item);

    private RenderTargetBitmap? CaptureContent()
    {
        if (contentHost is not { ActualWidth: > 0, ActualHeight: > 0, IsArrangeValid: true } host ||
            PresentationSource.FromVisual(host)?.RootVisual is not FrameworkElement root)
            return null;

        var width = Math.Min(host.ActualWidth, root.ActualWidth);
        var height = Math.Min(host.ActualHeight, root.ActualHeight);
        if (width <= 0 || height <= 0)
            return null;

        // Keep one frame of the departing page while WPF transfers focus and hosts the real selected content.
        var dpi = VisualTreeHelper.GetDpi(host);
        var snapshot = new RenderTargetBitmap((int)Math.Ceiling(width * dpi.DpiScaleX),
            (int)Math.Ceiling(height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        snapshot.Render(host);
        snapshot.Freeze();
        return snapshot;
    }

    private void ResetContent()
    {
        ++transition;
        outgoingIndex = -1;
        if (outgoing is not null)
        {
            outgoing.Source = null;
            outgoing.ClearValue(WidthProperty);
            outgoing.ClearValue(HeightProperty);
            ResetPage(outgoing);
        }
        if (incoming is not null)
            ResetPage(incoming);
        if (viewport is not null)
        {
            viewport.BeginAnimation(MinHeightProperty, null);
            viewport.MinHeight = 0;
        }
    }

    private static void ResetPage(UIElement page)
    {
        page.BeginAnimation(OpacityProperty, null);
        page.Opacity = 1;
        page.RenderTransform = Transform.Identity;
    }

    private void PositionIndicator()
    {
        if (rail is null || indicator is null || !IsLoaded)
            return;
        if (SelectedItem is not TabItem header)
        {
            ResetIndicator();
            return;
        }
        if (!rail.IsAncestorOf(header) || !header.IsArrangeValid || header.ActualWidth <= 0 || header.ActualHeight <= 0)
            return;

        var target = header.TransformToAncestor(rail).TransformBounds(new Rect(header.RenderSize));
        if (target == indicatorTarget && indicatorIndex == SelectedIndex)
            return;

        var animate = indicatorIndex >= 0 && indicatorIndex != SelectedIndex && SystemParameters.ClientAreaAnimation && IsVisible;
        var previous = indicator.RenderTransform.Value;
        var previousWidth = indicator.Width;
        var previousHeight = indicator.Height;
        indicatorIndex = SelectedIndex;
        indicatorTarget = target;

        indicator.Visibility = Visibility.Visible;
        var position = new TranslateTransform(target.X, target.Y);
        indicator.RenderTransform = position;
        indicator.BeginAnimation(WidthProperty, null);
        indicator.BeginAnimation(HeightProperty, null);
        indicator.Width = target.Width;
        indicator.Height = target.Height;
        if (animate)
        {
            position.BeginAnimation(TranslateTransform.XProperty, Motion(previous.OffsetX, target.X, EnterMilliseconds));
            position.BeginAnimation(TranslateTransform.YProperty, Motion(previous.OffsetY, target.Y, EnterMilliseconds));
            indicator.BeginAnimation(WidthProperty, Motion(previousWidth, target.Width, EnterMilliseconds));
            indicator.BeginAnimation(HeightProperty, Motion(previousHeight, target.Height, EnterMilliseconds));
        }
    }

    private void ResetIndicator()
    {
        indicatorIndex = -1;
        indicatorTarget = Rect.Empty;
        if (indicator is not null)
            indicator.Visibility = Visibility.Collapsed;
    }

    private static void AnimatePage(UIElement page, double fromX, double toX, double fromOpacity, double toOpacity,
        int milliseconds, Action complete)
    {
        // Set base values to the animation endpoints so FillBehavior.Stop never flashes back to the old value.
        page.Opacity = toOpacity;
        var translation = new TranslateTransform(toX, 0);
        page.RenderTransform = translation;
        translation.BeginAnimation(TranslateTransform.XProperty, Motion(fromX, toX, milliseconds));
        var opacity = Motion(fromOpacity, toOpacity, milliseconds);
        opacity.Completed += (_, _) => complete();
        page.BeginAnimation(OpacityProperty, opacity);
    }

    private static DoubleAnimation Motion(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
}
