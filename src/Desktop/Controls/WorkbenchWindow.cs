using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace XXB.Desktop.Controls;

public class WorkbenchWindow : Window
{
    public const double TitleHeight = 50;
    public const double ShadowInset = 20;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmSizing = 0x0214;
    private const int WmMoving = 0x0216;

    public static readonly DependencyProperty CaptionHeightProperty = DependencyProperty.Register(
        nameof(CaptionHeight), typeof(double), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(TitleHeight, FrameworkPropertyMetadataOptions.AffectsMeasure, OnCaptionHeightChanged));

    public static readonly DependencyProperty ResizeContentAspectRatioProperty = DependencyProperty.Register(
        nameof(ResizeContentAspectRatio), typeof(double), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(0d));

    public static readonly DependencyProperty ResizeBorderInsetProperty = DependencyProperty.Register(
        nameof(ResizeBorderInset), typeof(double), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(ShadowInset, OnResizeBorderInsetChanged));

    public static readonly DependencyProperty KeepWindowOnScreenWhileMovingProperty = DependencyProperty.Register(
        nameof(KeepWindowOnScreenWhileMoving), typeof(bool), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty CaptionTitleFontSizeProperty = DependencyProperty.Register(
        nameof(CaptionTitleFontSize), typeof(double), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(18d));

    public static readonly DependencyProperty ShowMaximizeButtonProperty = DependencyProperty.Register(
        nameof(ShowMaximizeButton), typeof(bool), typeof(WorkbenchWindow),
        new FrameworkPropertyMetadata(true));

    public static readonly DependencyProperty CaptionActionsProperty = DependencyProperty.Register(
        nameof(CaptionActions), typeof(object), typeof(WorkbenchWindow));

    public double CaptionHeight
    {
        get => (double)GetValue(CaptionHeightProperty);
        set => SetValue(CaptionHeightProperty, value);
    }

    public double ResizeContentAspectRatio
    {
        get => (double)GetValue(ResizeContentAspectRatioProperty);
        set => SetValue(ResizeContentAspectRatioProperty, value);
    }

    public double ResizeBorderInset
    {
        get => (double)GetValue(ResizeBorderInsetProperty);
        set => SetValue(ResizeBorderInsetProperty, value);
    }

    public bool KeepWindowOnScreenWhileMoving
    {
        get => (bool)GetValue(KeepWindowOnScreenWhileMovingProperty);
        set => SetValue(KeepWindowOnScreenWhileMovingProperty, value);
    }

    public double CaptionTitleFontSize
    {
        get => (double)GetValue(CaptionTitleFontSizeProperty);
        set => SetValue(CaptionTitleFontSizeProperty, value);
    }

    public bool ShowMaximizeButton
    {
        get => (bool)GetValue(ShowMaximizeButtonProperty);
        set => SetValue(ShowMaximizeButtonProperty, value);
    }

    public object? CaptionActions
    {
        get => GetValue(CaptionActionsProperty);
        set => SetValue(CaptionActionsProperty, value);
    }

    private readonly WindowChrome chrome = new()
    {
        GlassFrameThickness = new Thickness(0),
        CornerRadius = new CornerRadius(0),
        UseAeroCaptionButtons = false
    };

    public WorkbenchWindow()
    {
        WindowChrome.SetWindowChrome(this, chrome);
        UpdateChrome();
        CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => SystemCommands.MinimizeWindow(this)));
        CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) => SystemCommands.MaximizeWindow(this)));
        CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (_, _) => SystemCommands.RestoreWindow(this)));
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => SystemCommands.CloseWindow(this)));
    }

    private static void OnCaptionHeightChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is WorkbenchWindow window)
            window.UpdateChrome();
    }

    private static void OnResizeBorderInsetChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is WorkbenchWindow window)
            window.UpdateChrome();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(ApplyWindowSizeLimits);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateChrome();
    }

    private void UpdateChrome()
    {
        const double resizeWidth = 5;
        bool maximized = WindowState == WindowState.Maximized;
        chrome.ResizeBorderThickness = new Thickness(maximized ? 0 : Math.Max(0, ResizeBorderInset) + resizeWidth);
        chrome.CaptionHeight = maximized ? CaptionHeight : Math.Max(0, CaptionHeight - resizeWidth);
    }

    private nint ApplyWindowSizeLimits(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmMoving
            && lParam != 0
            && KeepWindowOnScreenWhileMoving
            && TryGetMoveWorkArea(hwnd, Marshal.PtrToStructure<PixelRect>(lParam), out var workArea))
        {
            var nativeBounds = Marshal.PtrToStructure<PixelRect>(lParam);
            var bounds = new ResizeBounds(
                nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom);
            var adjusted = ConstrainMoveBounds(bounds,
                new ResizeBounds(workArea.Left, workArea.Top, workArea.Right, workArea.Bottom));
            if (adjusted != bounds)
            {
                Marshal.StructureToPtr(new PixelRect
                {
                    Left = adjusted.Left,
                    Top = adjusted.Top,
                    Right = adjusted.Right,
                    Bottom = adjusted.Bottom
                }, lParam, false);
                handled = true;
                return 1;
            }
            return 0;
        }

        if (message == WmSizing
            && lParam != 0
            && ResizeContentAspectRatio > 0
            && TryGetContentInsets(hwnd, out var horizontalInset, out var verticalInset))
        {
            var sizingLimits = GetResizeWindowLimits(hwnd);
            var nativeBounds = Marshal.PtrToStructure<PixelRect>(lParam);
            var bounds = new ResizeBounds(
                nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom);
            var adjusted = ConstrainResizeBounds(bounds, (WindowSizingEdge)wParam.ToInt32(),
                ResizeContentAspectRatio, horizontalInset, verticalInset,
                sizingLimits.MinWidth, sizingLimits.MinHeight,
                sizingLimits.MaxWidth, sizingLimits.MaxHeight);
            if (adjusted != bounds)
            {
                Marshal.StructureToPtr(new PixelRect
                {
                    Left = adjusted.Left,
                    Top = adjusted.Top,
                    Right = adjusted.Right,
                    Bottom = adjusted.Bottom
                }, lParam, false);
                handled = true;
                return 1;
            }
            return 0;
        }

        if (message != WmGetMinMaxInfo)
            return 0;

        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var dpi = VisualTreeHelper.GetDpi(this);
        limits.MinTrackSize.X = Math.Max(limits.MinTrackSize.X, (int)Math.Ceiling(MinWidth * dpi.DpiScaleX));
        limits.MinTrackSize.Y = Math.Max(limits.MinTrackSize.Y, (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));

        // Keep the borderless window inside the current monitor's work area.
        var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor))
        {
            limits.MaxPosition.X = monitor.Work.Left - monitor.Bounds.Left;
            limits.MaxPosition.Y = monitor.Work.Top - monitor.Bounds.Top;
            limits.MaxSize.X = monitor.Work.Right - monitor.Work.Left;
            limits.MaxSize.Y = monitor.Work.Bottom - monitor.Work.Top;
        }

        Marshal.StructureToPtr(limits, lParam, false);
        handled = true;
        return 0;
    }

    private bool TryGetMoveWorkArea(nint hwnd, PixelRect proposedBounds, out PixelRect workArea)
    {
        var width = proposedBounds.Right - proposedBounds.Left;
        var height = proposedBounds.Bottom - proposedBounds.Top;
        var center = new PixelPoint
        {
            X = proposedBounds.Left + width / 2,
            Y = proposedBounds.Top + height / 2
        };
        var targetMonitor = MonitorFromPoint(center, 2);
        if (TryGetMonitorWorkArea(targetMonitor, width, height, out workArea))
            return true;

        return TryGetMonitorWorkArea(MonitorFromWindow(hwnd, 2), width, height, out workArea);
    }

    private static bool TryGetMonitorWorkArea(nint monitor, int windowWidth, int windowHeight, out PixelRect workArea)
    {
        workArea = default;
        if (monitor == 0)
            return false;

        var monitorInfo = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return false;

        workArea = monitorInfo.Work;
        return windowWidth > 0
            && windowHeight > 0
            && windowWidth <= workArea.Right - workArea.Left
            && windowHeight <= workArea.Bottom - workArea.Top;
    }

    private ResizeWindowLimits GetResizeWindowLimits(nint hwnd)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var minWidth = MinWidth * dpi.DpiScaleX;
        var minHeight = MinHeight * dpi.DpiScaleY;
        var maxWidth = double.PositiveInfinity;
        var maxHeight = double.PositiveInfinity;
        var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor))
        {
            maxWidth = monitor.Work.Right - monitor.Work.Left;
            maxHeight = monitor.Work.Bottom - monitor.Work.Top;
        }
        return new ResizeWindowLimits(minWidth, minHeight, maxWidth, maxHeight);
    }

    private bool TryGetContentInsets(nint hwnd, out double horizontalInset, out double verticalInset)
    {
        horizontalInset = 0;
        verticalInset = 0;
        if (Content is not FrameworkElement content
            || content.ActualWidth <= 0
            || content.ActualHeight <= 0
            || !GetWindowRect(hwnd, out var windowBounds))
            return false;

        try
        {
            var topLeft = content.PointToScreen(new Point(0, 0));
            var bottomRight = content.PointToScreen(new Point(content.ActualWidth, content.ActualHeight));
            horizontalInset = Math.Max(0, windowBounds.Right - windowBounds.Left - (bottomRight.X - topLeft.X));
            verticalInset = Math.Max(0, windowBounds.Bottom - windowBounds.Top - (bottomRight.Y - topLeft.Y));
            return double.IsFinite(horizontalInset) && double.IsFinite(verticalInset);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static ResizeBounds ConstrainResizeBounds(
        ResizeBounds bounds,
        WindowSizingEdge edge,
        double aspectRatio,
        double horizontalInset,
        double verticalInset,
        double minWindowWidth,
        double minWindowHeight,
        double maxWindowWidth,
        double maxWindowHeight)
    {
        var hasLeft = edge is WindowSizingEdge.Left or WindowSizingEdge.TopLeft or WindowSizingEdge.BottomLeft;
        var hasRight = edge is WindowSizingEdge.Right or WindowSizingEdge.TopRight or WindowSizingEdge.BottomRight;
        var hasTop = edge is WindowSizingEdge.Top or WindowSizingEdge.TopLeft or WindowSizingEdge.TopRight;
        var hasBottom = edge is WindowSizingEdge.Bottom or WindowSizingEdge.BottomLeft or WindowSizingEdge.BottomRight;
        if ((!hasLeft && !hasRight && !hasTop && !hasBottom)
            || !double.IsFinite(aspectRatio)
            || aspectRatio <= 0
            || !double.IsFinite(horizontalInset)
            || !double.IsFinite(verticalInset))
            return bounds;

        var minContentWidth = Math.Max(1,
            Math.Max(minWindowWidth - horizontalInset, (minWindowHeight - verticalInset) * aspectRatio));
        var maxContentWidth = Math.Min(
            maxWindowWidth - horizontalInset,
            (maxWindowHeight - verticalInset) * aspectRatio);
        maxContentWidth = Math.Max(minContentWidth, maxContentWidth);

        var requestedWidth = Math.Max(1, bounds.Width - horizontalInset);
        var requestedHeight = Math.Max(1, bounds.Height - verticalInset);
        double contentWidth;
        if (hasLeft || hasRight)
            contentWidth = Math.Clamp(requestedWidth, minContentWidth, maxContentWidth);
        else if (hasTop || hasBottom)
            contentWidth = Math.Clamp(requestedHeight * aspectRatio, minContentWidth, maxContentWidth);
        else
            return bounds;

        if ((hasLeft || hasRight) && (hasTop || hasBottom))
        {
            var widthFromHeight = Math.Clamp(requestedHeight * aspectRatio, minContentWidth, maxContentWidth);
            var heightAdjustment = Math.Abs(widthFromHeight / aspectRatio - requestedHeight);
            var widthAdjustment = Math.Abs(contentWidth - requestedWidth);
            if (heightAdjustment < widthAdjustment)
                contentWidth = widthFromHeight;
        }

        contentWidth = Math.Clamp(contentWidth, minContentWidth, maxContentWidth);
        var outerWidth = Math.Max(1, (int)Math.Round(contentWidth + horizontalInset));
        var outerHeight = Math.Max(1, (int)Math.Round(contentWidth / aspectRatio + verticalInset));

        var left = bounds.Left;
        var top = bounds.Top;
        var right = bounds.Right;
        var bottom = bounds.Bottom;
        if (hasLeft)
            left = right - outerWidth;
        else if (hasRight)
            right = left + outerWidth;
        else
        {
            var centerX = (bounds.Left + bounds.Right) / 2d;
            left = (int)Math.Round(centerX - outerWidth / 2d);
            right = left + outerWidth;
        }

        if (hasTop)
            top = bottom - outerHeight;
        else if (hasBottom)
            bottom = top + outerHeight;
        else
        {
            var centerY = (bounds.Top + bounds.Bottom) / 2d;
            top = (int)Math.Round(centerY - outerHeight / 2d);
            bottom = top + outerHeight;
        }

        return new ResizeBounds(left, top, right, bottom);
    }

    internal static ResizeBounds ConstrainMoveBounds(ResizeBounds bounds, ResizeBounds workArea)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0
            || bounds.Width > workArea.Width || bounds.Height > workArea.Height)
            return bounds;

        var left = Math.Clamp(bounds.Left, workArea.Left, workArea.Right - bounds.Width);
        var top = Math.Clamp(bounds.Top, workArea.Top, workArea.Bottom - bounds.Height);
        return new ResizeBounds(left, top, left + bounds.Width, top + bounds.Height);
    }

    internal readonly record struct ResizeBounds(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    internal enum WindowSizingEdge
    {
        Left = 1,
        Right = 2,
        Top = 3,
        TopLeft = 4,
        TopRight = 5,
        Bottom = 6,
        BottomLeft = 7,
        BottomRight = 8
    }

    private readonly record struct ResizeWindowLimits(
        double MinWidth, double MinHeight, double MaxWidth, double MaxHeight);

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public PixelRect Bounds, Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PixelPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out PixelRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(PixelPoint point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}
