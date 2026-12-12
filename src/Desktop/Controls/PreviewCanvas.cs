using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

namespace XXB.Desktop.Controls;

public sealed class PreviewCanvas : FrameworkElement
{
    private static readonly Pen FishPen = MakePen(Colors.LimeGreen);
    private static readonly Pen FloatPen = MakePen(Colors.Gold);
    private static readonly Pen SchoolPen = MakePen(Colors.DeepSkyBlue);
    private static readonly Pen CenterPen = MakePen(Colors.White);
    private static readonly Pen FindPen = MakePen(Colors.LightGreen);
    private static readonly Pen OcrPen = MakePen(Colors.MediumTurquoise);
    private static readonly Pen TabPen = MakePen(Colors.HotPink);
    private static readonly Pen StaminaPen = MakePen(Colors.Magenta);
    private static readonly Pen BitePen = MakePen(Colors.Cyan);
    private static readonly Pen ReelPen = MakePen(Colors.Orange);
    private static readonly Pen NewCatchPen = MakePen(Colors.LightCoral);
    private static readonly Pen RingPen = MakePen(Colors.LightBlue);
    private static readonly Pen DirectionPen = MakePen(Colors.Yellow, 4);
    private static readonly Pen PreviousRegionPen = new(Brushes.White, 1.5) { DashStyle = DashStyles.Dash };
    private static readonly Pen DraftPen = MakePen(Colors.Cyan, 2);
    private static readonly Typeface LabelTypeface = new(SystemFonts.MessageFontFamily, FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    private readonly Dictionary<(string Text, Brush Brush), FormattedText> labelText = [];
    private double labelDpi;
    private WriteableBitmap? bitmap;
    private BitmapSource? maskBitmap;
    private PatrolMask? paintedMask;
    private CapturedFrame? frame;
    private FishingPreviewFrame? detail;
    private FishingOptions? options;
    private WindowRegion? roi;
    private WindowRegion? findRegion;
    private PreviewMarker markers;
    private IReadOnlyList<Rect> schools = [];
    private WindowRegion? previousRegion;
    private WindowRegion? selectedRegion;
    private WindowRegion? dragRegion;
    private Point? dragOrigin;

    internal CapturedFrame? DisplayedFrame => frame;
    private Rect ClientImageBounds => bitmap is null || frame is null ||
        !CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea)
            ? Rect.Empty
            : GetClientImageBounds(ImageBounds, frame.Width, frame.Height, clientArea);
    internal WindowRegion? SelectedRegion => selectedRegion;
    internal event EventHandler? RegionSelected;

    internal void SetRegionEditing(WindowRegion? original)
    {
        dragOrigin = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        previousRegion = original;
        selectedRegion = dragRegion = null;
        Cursor = original is null ? null : Cursors.Cross;
        InvalidateVisual();
    }

    private Rect ImageBounds => bitmap is null ? Rect.Empty : GetImageBounds(RenderSize, bitmap.PixelWidth, bitmap.PixelHeight);

    internal static Rect GetImageBounds(Size viewport, int width, int height)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
            return Rect.Empty;
        var scale = Math.Min(viewport.Width / width, viewport.Height / height);
        return new((viewport.Width - scale * width) / 2, (viewport.Height - scale * height) / 2,
            scale * width, scale * height);
    }

    private static Rect GetClientImageBounds(Rect imageBounds, int frameWidth, int frameHeight, FrameBounds clientArea)
    {
        if (imageBounds.IsEmpty || frameWidth <= 0 || frameHeight <= 0)
            return Rect.Empty;
        var scaleX = imageBounds.Width / frameWidth;
        var scaleY = imageBounds.Height / frameHeight;
        return new(imageBounds.Left + clientArea.X * scaleX, imageBounds.Top + clientArea.Y * scaleY,
            clientArea.Width * scaleX, clientArea.Height * scaleY);
    }

    private static Point ToReference(Rect bounds, Point point) => new(
        Math.Clamp((point.X - bounds.Left) / bounds.Width, 0, 1) * WindowRegion.ReferenceWidth,
        Math.Clamp((point.Y - bounds.Top) / bounds.Height, 0, 1) * WindowRegion.ReferenceHeight);

    internal static WindowRegion? FromDrag(Point first, Point second)
    {
        var left = (int)Math.Round(Math.Min(first.X, second.X));
        var top = (int)Math.Round(Math.Min(first.Y, second.Y));
        var right = (int)Math.Round(Math.Max(first.X, second.X));
        var bottom = (int)Math.Round(Math.Max(first.Y, second.Y));
        return right > left && bottom > top ? new(left, top, right - left, bottom - top) : null;
    }

    internal bool BeginDrag(Point point)
    {
        var bounds = ClientImageBounds;
        if (previousRegion is null || !bounds.Contains(point))
            return false;
        dragOrigin = ToReference(bounds, point);
        dragRegion = null;
        return true;
    }

    internal void MoveDrag(Point point)
    {
        if (dragOrigin is not { } start || ClientImageBounds is not { IsEmpty: false } bounds)
            return;
        var next = FromDrag(start, ToReference(bounds, point));
        if (dragRegion != next)
        {
            dragRegion = next;
            InvalidateVisual();
        }
    }

    internal void EndDrag(Point point)
    {
        if (dragOrigin is null)
            return;
        MoveDrag(point);
        var completed = dragRegion;
        CancelDrag();
        if (completed is { } draft)
        {
            selectedRegion = draft;
            RegionSelected?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CancelDrag()
    {
        dragOrigin = null;
        dragRegion = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!BeginDrag(e.GetPosition(this)))
            return;
        e.Handled = true;
        if (!CaptureMouse())
            CancelDrag();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        MoveDrag(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (dragOrigin is null)
            return;
        e.Handled = true;
        EndDrag(e.GetPosition(this));
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (dragOrigin is not null)
            CancelDrag();
    }

    internal void UpdateFrame(CapturedFrame? next, FishingPreviewFrame? overlays, FishingOptions fishing,
        WindowRegion recognition, WindowRegion? searchRegion, PreviewMarker flags)
    {
        if (ReferenceEquals(frame, next) && ReferenceEquals(detail, overlays) && options == fishing &&
            roi == recognition && findRegion == searchRegion && flags == markers)
            return;

        if (!ReferenceEquals(frame, next))
        {
            if (next is null)
                bitmap = null;
            else
                CopyFrame(next);
        }
        var schoolSettingsChanged = options?.FishSchoolMinimumCount != fishing.FishSchoolMinimumCount ||
                                    options?.FishSchoolCenterDistancePixels != fishing.FishSchoolCenterDistancePixels;
        if (!ReferenceEquals(detail, overlays) || schoolSettingsChanged ||
            (flags & PreviewMarker.School) != (markers & PreviewMarker.School))
            schools = (flags & PreviewMarker.School) != 0 && overlays?.Detections.Boxes is { } boxes
                ? GroupFish(boxes, fishing.FishSchoolMinimumCount, fishing.FishSchoolCenterDistancePixels)
                : [];
        var mask = (flags & PreviewMarker.Mask) != 0 ? overlays?.Patrol?.Mask : null;
        if (!ReferenceEquals(mask, paintedMask))
        {
            maskBitmap = mask is null ? null : CreateMask(mask);
            paintedMask = mask;
        }
        frame = next;
        detail = overlays;
        options = fishing;
        roi = recognition;
        findRegion = searchRegion;
        markers = flags;
        InvalidateVisual();
    }

    internal void SetMarkers(PreviewMarker flags)
    {
        if (options is { } fishing && roi is { } recognition)
            UpdateFrame(frame, detail, fishing, recognition, findRegion, flags);
    }

    private void CopyFrame(CapturedFrame next)
    {
        if (bitmap is null || bitmap.PixelWidth != next.Width || bitmap.PixelHeight != next.Height)
            bitmap = new WriteableBitmap(next.Width, next.Height, 96, 96, PixelFormats.Bgr32, null);
        var bounds = new Int32Rect(0, 0, next.Width, next.Height);
        if (MemoryMarshal.TryGetArray(next.Bgra, out var data) && data.Array is { } pixels)
            bitmap.WritePixels(bounds, pixels, next.Width * 4, data.Offset);
        else
            bitmap.WritePixels(bounds, next.Bgra.ToArray(), next.Width * 4, 0);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var bounds = ImageBounds;
        if (bitmap is null || bounds.IsEmpty)
            return;

        drawing.DrawImage(bitmap, bounds);
        if (options is null || roi is not { } recognition || frame is null ||
            !CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return;

        drawing.PushClip(new RectangleGeometry(bounds));
        var frameScaleX = bounds.Width / frame.Width;
        var frameScaleY = bounds.Height / frame.Height;
        var scaleX = frameScaleX * clientArea.Width / WindowRegion.ReferenceWidth;
        var scaleY = frameScaleY * clientArea.Height / WindowRegion.ReferenceHeight;
        var transform = new MatrixTransform(scaleX, 0, 0, scaleY,
            bounds.Left + clientArea.X * frameScaleX, bounds.Top + clientArea.Y * frameScaleY);
        List<(string Text, Brush Brush, Rect Bounds, bool IsPoint)>? labels = null;
        drawing.PushTransform(transform);

        if (paintedMask is { } mask && maskBitmap is not null)
            drawing.DrawImage(maskBitmap, new Rect(mask.Left, mask.Top, mask.Width * mask.Scale, maskBitmap.PixelHeight * mask.Scale));

        var feet = new Point(options.WhiteLine.FeetX, options.WhiteLine.FeetY);
        var reel = options.ReelVision;
        if (findRegion is { } find)
            DrawRegion(PreviewMarker.FindRegion, "找鱼", FindPen, ToRect(find));
        DrawRegion(PreviewMarker.OcrRegion, "ocr", OcrPen, ToRect(recognition));
        DrawRegion(PreviewMarker.TabRegion, "Tab监测", TabPen, ToRect(FishingVision.ToolLabelRegion));
        DrawRegion(PreviewMarker.StaminaRegion, "体力", StaminaPen, ToRect(options.StaminaVision.Region));
        DrawRegion(PreviewMarker.BiteRegion, "咬钩", BitePen, ToRect(reel.BiteRegion));
        DrawRegion(PreviewMarker.ReelRegion, "拉线", ReelPen, ToRect(reel.TensionRegion));
        DrawRegion(PreviewMarker.NewCatchDialogueRegion, "新鱼对话模板", NewCatchPen,
            ToRect(reel.NewCatchDialogueRegion));
        if (Shows(PreviewMarker.Feet))
            Cross(feet, ReelPen, "人物基准点");

        if (detail?.Detections.Boxes is { } boxes)
            foreach (var box in boxes)
            {
                if (box.Right <= box.Left || box.Bottom <= box.Top)
                    continue;
                var isFish = box.ClassId == 0;
                DrawRegion(isFish ? PreviewMarker.Fish : PreviewMarker.Float, isFish ? "鱼" : "水漂",
                    isFish ? FishPen : FloatPen, new Rect(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top));
            }
        foreach (var school in schools)
            DrawRegion(PreviewMarker.School, "鱼群", SchoolPen, school);
        if (Shows(PreviewMarker.Center) && detail is { } result)
        {
            if (result.Detections.Fish is { } fish)
                Cross(new Point(fish.X, fish.Y), CenterPen, "鱼中心");
            if (result.Detections.Float is { } bobber)
                Cross(new Point(bobber.X, bobber.Y), CenterPen, "水漂中心");
        }
        if (detail?.Patrol is { } patrol)
        {
            if (Shows(PreviewMarker.Ring) && options.PatrolMethod == PatrolMethod.WhiteLine)
            {
                DrawArc(drawing, feet, options.WhiteLine.InnerRadius, options.WhiteLine.SectorStart, options.WhiteLine.Arc);
                DrawArc(drawing, feet, detail.Radius, options.WhiteLine.SectorStart, options.WhiteLine.Arc);
            }
            if (Shows(PreviewMarker.Points))
            {
                var labeled = false;
                foreach (var point in patrol.Points)
                {
                    var center = new Point(point.X, point.Y);
                    drawing.DrawEllipse(Brushes.LightGreen, null, center, 2, 2);
                    if (!labeled)
                        labeled = AddLabel("采样点", Brushes.LightGreen, new Rect(center, new Size()), true);
                }
            }
            if (Shows(PreviewMarker.Direction) && detail.Direction is { } direction)
            {
                var angle = direction.Angle * Math.PI / 180;
                drawing.DrawLine(DirectionPen, feet, feet + new Vector(Math.Cos(angle), Math.Sin(angle)) * detail.Radius);
            }
            if (Shows(PreviewMarker.Direction) && detail.CoastHeading is { } heading)
                drawing.DrawLine(DirectionPen, feet, new Point(Math.Clamp(heading, 0, 1) * 1920, feet.Y - 155));
        }
        drawing.Pop();
        drawing.Pop();

        if (labels is not null)
            foreach (var label in labels)
                DrawLabel(drawing, label.Text, label.Brush, label.Bounds, label.IsPoint);

        if (previousRegion is { } original)
        {
            drawing.PushClip(new RectangleGeometry(bounds));
            drawing.DrawRectangle(null, PreviousRegionPen, transform.TransformBounds(ToRect(original)));
            if ((dragRegion ?? selectedRegion) is { } draft)
                drawing.DrawRectangle(null, DraftPen, transform.TransformBounds(ToRect(draft)));
            drawing.Pop();
        }

        void Cross(Point point, Pen pen, string label)
        {
            drawing.DrawLine(pen, point + new Vector(-10, 0), point + new Vector(10, 0));
            drawing.DrawLine(pen, point + new Vector(0, -10), point + new Vector(0, 10));
            AddLabel(label, pen.Brush, new Rect(point.X - 10, point.Y - 10, 20, 20), true);
        }

        void DrawRegion(PreviewMarker marker, string label, Pen pen, Rect region)
        {
            if (Shows(marker) && region.Width > 0 && region.Height > 0)
            {
                drawing.DrawRectangle(null, pen, region);
                AddLabel(label, pen.Brush, region);
            }
        }

        bool AddLabel(string text, Brush brush, Rect marker, bool isPoint = false)
        {
            var anchor = transform.TransformBounds(marker);
            if (!bounds.IntersectsWith(anchor))
                return false;
            (labels ??= []).Add((text, brush, anchor, isPoint));
            return true;
        }
    }

    private void DrawLabel(DrawingContext drawing, string label, Brush brush, Rect marker, bool isPoint)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (labelDpi != dpi)
        {
            labelText.Clear();
            labelDpi = dpi;
        }
        if (!labelText.TryGetValue((label, brush), out var text))
        {
            text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                LabelTypeface, 12, brush, dpi);
            labelText.Add((label, brush), text);
        }

        const double gap = 3;
        const double padding = 2;
        var width = Math.Ceiling(text.Width) + padding * 2;
        var height = Math.Ceiling(text.Height);
        var x = marker.Left;
        var y = marker.Top - height - gap;
        if (isPoint)
        {
            x = marker.Right + gap;
            if (x + width > RenderSize.Width)
                x = marker.Left - width - gap;
            y = marker.Top + (marker.Height - height) / 2;
        }
        else if (y < 0)
            y = marker.Bottom + height + gap <= RenderSize.Height ? marker.Bottom + gap : marker.Top;

        x = Math.Clamp(x, 0, Math.Max(0, RenderSize.Width - width));
        y = Math.Clamp(y, 0, Math.Max(0, RenderSize.Height - height));
        drawing.DrawRectangle(Brushes.Black, null, new Rect(x, y, width, height));
        drawing.DrawText(text, new Point(x + padding, y));
    }

    private static Rect ToRect(WindowRegion region) =>
        new(region.X, region.Y, Math.Max(0, region.Width), Math.Max(0, region.Height));

    private bool Shows(PreviewMarker marker) => (markers & marker) != 0;

    private static void DrawArc(DrawingContext drawing, Point center, double radius, double startAngle, double sweep)
    {
        // 屏幕坐标 y 向下，角度增大即视觉顺时针；sweep > 180 必须标成优弧，否则只画短的那一边。
        var begin = center + new Vector(Math.Cos(startAngle * Math.PI / 180), Math.Sin(startAngle * Math.PI / 180)) * radius;
        var endAngle = (startAngle + sweep) * Math.PI / 180;
        var end = center + new Vector(Math.Cos(endAngle), Math.Sin(endAngle)) * radius;
        var path = new StreamGeometry();
        using (var context = path.Open())
        {
            context.BeginFigure(begin, false, false);
            context.ArcTo(end, new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        drawing.DrawGeometry(null, RingPen, path);
    }

    private static IReadOnlyList<Rect> GroupFish(IReadOnlyList<DetectionBox> detections, int minimumCount,
        int centerDistancePixels)
    {
        minimumCount = Math.Max(1, minimumCount);
        var candidates = detections.Where(box => box.ClassId == 0)
            .Select(box => new FishCandidate(new(box.X, box.Y, 0), box.Score,
                box.Right - box.Left, box.Bottom - box.Top))
            .ToList();
        return FishSchoolGrouping.Group(candidates, centerDistancePixels)
            .Where(school => school.Members.Count >= minimumCount)
            .Select(school => new Rect(new Point(school.Left, school.Top),
                new Point(school.Right, school.Bottom)))
            .ToList();
    }

    // 码头必须和沙滩、木栈道拉开色相，否则半透明叠加后两者混成一片黄，看不出码头在哪。
    private static readonly Color DockMaskColor = Color.FromRgb(255, 0, 110);
    private static readonly Color BeachMaskColor = Color.FromRgb(255, 214, 92);
    private static readonly Color SeaMaskColor = Color.FromRgb(0, 176, 255);

    private static BitmapSource CreateMask(PatrolMask mask)
    {
        var colors = new byte[mask.Pixels.Length * 4];
        for (var i = 0; i < mask.Pixels.Length; i++)
        {
            var value = mask.Pixels[i];
            if (value == 0)
                continue;
            // 三类用不同透明度：沙滩压淡避免糊屏，海洋居中，码头加重保证一眼可见。
            var (color, alpha) = mask.Coastline
                ? (value & 4) != 0 ? (DockMaskColor, (byte)170)
                    : (value & 2) != 0 ? (BeachMaskColor, (byte)70)
                    : (SeaMaskColor, (byte)95)
                : (Colors.LimeGreen, (byte)85);
            colors[i * 4] = color.B;
            colors[i * 4 + 1] = color.G;
            colors[i * 4 + 2] = color.R;
            colors[i * 4 + 3] = alpha;
        }
        var bitmap = BitmapSource.Create(mask.Width, mask.Pixels.Length / mask.Width, 96, 96, PixelFormats.Bgra32, null,
            colors, mask.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Pen MakePen(Color color, double thickness = 3)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
