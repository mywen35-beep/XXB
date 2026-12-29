using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal sealed class FriendlyDailyScreenshotPicker : Window
{
    private readonly BitmapSource source;
    private readonly Canvas canvas;
    private readonly Rectangle outline;
    private readonly FrameBounds limit;
    private readonly string label;
    private Point? start;

    public FriendlyDailyScreenshotPicker(string label, CapturedFrame frame, WindowRegion searchArea)
    {
        this.label = label;
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var area) ||
            !CaptureCoordinateMapper.TryMapReferenceRegionToFrame(frame, searchArea,
                frame.Width, frame.Height, out limit))
            throw new InvalidOperationException("无法定位截图中的游戏客户区。");

        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32,
            null, frame.Bgra.ToArray(), checked(frame.Width * 4));
        source = new CroppedBitmap(bitmap, new Int32Rect(area.X, area.Y, area.Width, area.Height));
        source.Freeze();

        Title = $"框选{label}";
        Width = Math.Min(1080, SystemParameters.WorkArea.Width);
        Height = Math.Min(680, SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.Black;
        var surface = new Grid { Width = area.Width, Height = area.Height, ClipToBounds = true };
        surface.Children.Add(new Image { Source = source, Stretch = Stretch.Fill });
        canvas = new Canvas { Background = Brushes.Transparent, Cursor = Cursors.Cross };
        outline = new Rectangle
        {
            Stroke = Brushes.White, StrokeThickness = 3, Fill = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
            Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        canvas.Children.Add(outline);
        surface.Children.Add(canvas);
        Content = new Viewbox { Child = surface, Stretch = Stretch.Uniform };
        canvas.MouseLeftButtonDown += (_, args) =>
        {
            start = args.GetPosition(canvas);
            canvas.CaptureMouse();
            UpdateOutline(start.Value, start.Value);
        };
        canvas.MouseMove += (_, args) =>
        {
            if (start is { } from)
                UpdateOutline(from, args.GetPosition(canvas));
        };
        canvas.MouseLeftButtonUp += (_, args) => SaveSelection(args.GetPosition(canvas));
        canvas.LostMouseCapture += (_, _) =>
        {
            start = null;
            outline.Visibility = Visibility.Collapsed;
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
                DialogResult = false;
        };
    }

    internal byte[]? Png { get; private set; }

    private void SaveSelection(Point end)
    {
        if (start is not { } from)
            return;
        start = null;
        canvas.ReleaseMouseCapture();
        var rect = Selection(from, end);
        var left = (int)Math.Floor(rect.Left);
        var top = (int)Math.Floor(rect.Top);
        var width = (int)Math.Ceiling(rect.Right) - left;
        var height = (int)Math.Ceiling(rect.Bottom) - top;
        if (rect.Width < 8 || rect.Height < 8 || width > limit.Width || height > limit.Height)
        {
            Title = $"框选尺寸无效，请重新框选{label}";
            return;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(source, new Int32Rect(left, top, width, height))));
        using var bytes = new MemoryStream();
        encoder.Save(bytes);
        Png = bytes.ToArray();
        DialogResult = true;
    }

    private void UpdateOutline(Point from, Point end)
    {
        var rect = Selection(from, end);
        Canvas.SetLeft(outline, rect.X);
        Canvas.SetTop(outline, rect.Y);
        outline.Width = rect.Width;
        outline.Height = rect.Height;
        outline.Visibility = Visibility.Visible;
    }

    private Rect Selection(Point a, Point b) => new(ClampToImage(a), ClampToImage(b));

    private Point ClampToImage(Point point) => new(
        Math.Clamp(point.X, 0, source.PixelWidth), Math.Clamp(point.Y, 0, source.PixelHeight));
}
