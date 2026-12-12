namespace XXB.Core.Abstractions;

public sealed record WindowIdentity(string Title, string Process, string ClassName);
public sealed record CapturedFrame(long Sequence, int Width, int Height, ReadOnlyMemory<byte> Bgra,
    nint Window = 0, uint ProcessId = 0)
{
    public FrameBounds? ClientAreaInFrame { get; init; }
    public bool ClientAreaMappingFailed { get; init; }
}

public readonly record struct FrameBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public bool IsWithin(int width, int height) =>
        X >= 0 && Y >= 0 && Width > 0 && Height > 0 && (long)X + Width <= width && (long)Y + Height <= height;
}

public static class CaptureCoordinateMapper
{
    public static bool TryGetClientArea(CapturedFrame frame, out FrameBounds area)
    {
        area = frame.ClientAreaInFrame ?? new FrameBounds(0, 0, frame.Width, frame.Height);
        return !frame.ClientAreaMappingFailed && area.IsWithin(frame.Width, frame.Height);
    }

    public static bool TryMapReferencePointToFrame(CapturedFrame frame, double x, double y,
        out double frameX, out double frameY)
    {
        frameX = frameY = 0;
        if (!TryGetClientArea(frame, out var area) ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            x < 0 || x >= WindowRegion.ReferenceWidth || y < 0 || y >= WindowRegion.ReferenceHeight)
            return false;

        frameX = area.X + x * area.Width / WindowRegion.ReferenceWidth;
        frameY = area.Y + y * area.Height / WindowRegion.ReferenceHeight;
        return true;
    }

    public static bool TryMapReferencePointToClient(CapturedFrame frame, double x, double y,
        out double clientX, out double clientY)
    {
        clientX = clientY = 0;
        if (!TryGetClientArea(frame, out var area) ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            x < 0 || x >= WindowRegion.ReferenceWidth ||
            y < 0 || y >= WindowRegion.ReferenceHeight)
            return false;

        clientX = x * area.Width / WindowRegion.ReferenceWidth;
        clientY = y * area.Height / WindowRegion.ReferenceHeight;
        return true;
    }

    public static bool IsSixteenByNine(CapturedFrame frame, double tolerance = .01) =>
        TryGetClientArea(frame, out var area) && IsSixteenByNine(area, tolerance);

    public static bool IsSixteenByNine(FrameBounds area, double tolerance = .01)
    {
        if (area.Width <= 0 || area.Height <= 0 || !double.IsFinite(tolerance) || tolerance < 0)
            return false;

        var ratio = area.Width / (double)area.Height;
        return Math.Abs(ratio - 16d / 9d) <= tolerance;
    }

    public static bool TryMapFramePointToReference(CapturedFrame frame, double x, double y,
        out double referenceX, out double referenceY)
    {
        referenceX = referenceY = 0;
        if (!TryGetClientArea(frame, out var area) ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            x < area.X || x >= area.Right || y < area.Y || y >= area.Bottom)
            return false;

        referenceX = (x - area.X) * WindowRegion.ReferenceWidth / area.Width;
        referenceY = (y - area.Y) * WindowRegion.ReferenceHeight / area.Height;
        return true;
    }

    public static bool TryMapReferenceRegionToFrame(CapturedFrame frame, WindowRegion region,
        int targetWidth, int targetHeight, out FrameBounds bounds)
    {
        if (!TryGetClientArea(frame, out var area))
        {
            bounds = default;
            return false;
        }

        return TryMapReferenceRegionToFrame(area, frame.Width, frame.Height, region,
            targetWidth, targetHeight, out bounds);
    }

    public static bool TryMapReferenceRegionToFrame(FrameBounds clientArea, int frameWidth, int frameHeight,
        WindowRegion region, int targetWidth, int targetHeight, out FrameBounds bounds)
    {
        bounds = default;
        if (frameWidth <= 0 || frameHeight <= 0 || targetWidth <= 0 || targetHeight <= 0 ||
            !clientArea.IsWithin(frameWidth, frameHeight))
            return false;

        region = region.Normalize();
        var left = (clientArea.X + region.X * (double)clientArea.Width / WindowRegion.ReferenceWidth) *
                   targetWidth / frameWidth;
        var top = (clientArea.Y + region.Y * (double)clientArea.Height / WindowRegion.ReferenceHeight) *
                  targetHeight / frameHeight;
        var right = (clientArea.X + region.Right * (double)clientArea.Width / WindowRegion.ReferenceWidth) *
                    targetWidth / frameWidth;
        var bottom = (clientArea.Y + region.Bottom * (double)clientArea.Height / WindowRegion.ReferenceHeight) *
                     targetHeight / frameHeight;
        var x = Math.Clamp((int)Math.Floor(left), 0, targetWidth);
        var y = Math.Clamp((int)Math.Floor(top), 0, targetHeight);
        var r = Math.Clamp((int)Math.Ceiling(right), x, targetWidth);
        var b = Math.Clamp((int)Math.Ceiling(bottom), y, targetHeight);
        if (r <= x || b <= y)
            return false;

        bounds = new FrameBounds(x, y, r - x, b - y);
        return true;
    }
}

public sealed record CaptureResult(CapturedFrame? Frame, string? Reason)
{
    public TimeSpan? RetryDelay { get; init; }
    public bool IsFallback { get; init; }
}

public interface IWindowCapture
{
    IReadOnlyList<WindowIdentity> ListWindows();
    CaptureResult Capture(WindowIdentity target);
}
