using OpenCvSharp;
using XXB.Core.Abstractions;

namespace XXB.Windows.Inference;

internal static class FriendlyDailyWaypointVision
{
    internal static readonly WindowRegion SearchArea = WindowRegion.FromEdges(280, 80, 1640, 990);
    internal readonly record struct Hit(Point2d Center, bool FromCenter);

    private const int SamplesPerQuadrant = 8;
    private static readonly Point2d[] Directions = Enumerable.Range(0, 4 * SamplesPerQuadrant).Select(i =>
    {
        var angle = Math.Tau * i / (4 * SamplesPerQuadrant);
        return new Point2d(Math.Cos(angle), Math.Sin(angle));
    }).ToArray();

    public static Hit? Find(CapturedFrame frame)
    {
        if ((long)frame.Width * frame.Height * 4 > frame.Bgra.Length ||
            !CaptureCoordinateMapper.TryGetClientArea(frame, out var client) ||
            !CaptureCoordinateMapper.TryMapReferenceRegionToFrame(frame, SearchArea, frame.Width, frame.Height, out var roi))
            return null;

        var sx = client.Width / (double)WindowRegion.ReferenceWidth;
        var sy = client.Height / (double)WindowRegion.ReferenceHeight;
        var step = Math.Max(1, (int)Math.Round(2 * Math.Min(sx, sy)));
        var pixels = frame.Bgra.Span;
        using var mask = CreateMask(pixels, frame.Width, roi, step, cyan: true);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers, PixelConnectivity.Connectivity4);
        Hit? match = null;
        for (var i = 1; i < count; i++)
        {
            var width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width) * step;
            var height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height) * step;
            var w = width / sx;
            var h = height / sy;
            if (w is < 26 or > 64 || h is < 26 or > 64 || Math.Min(w, h) < .72 * Math.Max(w, h))
                continue;
            var x = roi.X + centers.At<double>(i, 0) * step;
            var y = roi.Y + centers.At<double>(i, 1) * step;
            if (FindCenter(pixels, frame.Width, roi, x, y, width, height) is not { } center ||
                !CaptureCoordinateMapper.TryMapFramePointToReference(frame, center.X, center.Y,
                    out var referenceX, out var referenceY))
                continue;
            if (match.HasValue)
                return null;
            match = new(new(referenceX, referenceY), FromCenter: false);
        }
        return match ?? FindFromCenter(frame, roi, sx, sy);
    }

    private static Hit? FindFromCenter(CapturedFrame frame, FrameBounds roi, double sx, double sy)
    {
        var pixels = frame.Bgra.Span;
        var step = Math.Max(1, (int)Math.Min(sx, sy));
        using var mask = CreateMask(pixels, frame.Width, roi, step, cyan: false);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers, PixelConnectivity.Connectivity8);
        Hit? match = null;
        for (var i = 1; i < count; i++)
        {
            var width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            var height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            var w = width * step / sx;
            var h = height * step / sy;
            if (w is < 3 or > 15 || h is < 3 or > 15 ||
                Math.Min(w, h) < .65 * Math.Max(w, h) || area < .45 * width * height)
                continue;

            var x = roi.X + centers.At<double>(i, 0) * step;
            var y = roi.Y + centers.At<double>(i, 1) * step;
            // Check local rings without requiring the outer cyan to be a separate component.
            for (var radius = 13; radius <= 32; radius++)
            {
                var rx = radius * sx;
                var ry = radius * sy;
                if (x - rx < roi.X || x + rx >= roi.Right - .5 ||
                    y - ry < roi.Y || y + ry >= roi.Bottom - .5)
                    break;
                if (!HasRings(pixels, frame.Width, x, y, rx, ry))
                    continue;
                if (match.HasValue)
                    return null;
                if (CaptureCoordinateMapper.TryMapFramePointToReference(frame, x, y, out var referenceX, out var referenceY))
                    match = new(new(referenceX, referenceY), FromCenter: true);
                break;
            }
        }
        return match;
    }

    private static bool HasRings(ReadOnlySpan<byte> pixels, int stride, double x, double y, double rx, double ry)
    {
        var dark = 0;
        var cyan = 0;
        var quadrantCyan = 0;
        for (var i = 0; i < Directions.Length; i++)
        {
            var dx = Directions[i].X * rx;
            var dy = Directions[i].Y * ry;
            dark += (IsDark(pixels, At(.36)) ? 1 : 0) + (IsDark(pixels, At(.46)) ? 1 : 0) +
                    (IsDark(pixels, At(.53)) ? 1 : 0);
            var middle = IsCyan(pixels, At(.82)) ? 1 : 0;
            cyan += (IsCyan(pixels, At(.68)) ? 1 : 0) + middle + (IsCyan(pixels, At(.90)) ? 1 : 0);
            quadrantCyan += middle;
            if ((i + 1) % SamplesPerQuadrant == 0)
            {
                if (quadrantCyan < SamplesPerQuadrant / 2)
                    return false;
                quadrantCyan = 0;
            }

            int At(double fraction) =>
                ((int)Math.Round(y + dy * fraction) * stride + (int)Math.Round(x + dx * fraction)) * 4;
        }
        return dark >= .70 * 3 * Directions.Length && cyan >= .68 * 3 * Directions.Length;
    }

    private static unsafe Mat CreateMask(ReadOnlySpan<byte> pixels, int stride, FrameBounds roi, int step, bool cyan)
    {
        var rows = (roi.Height + step - 1) / step;
        var cols = (roi.Width + step - 1) / step;
        var mask = new Mat(rows, cols, MatType.CV_8UC1);
        for (var y = 0; y < rows; y++)
        {
            var dst = new Span<byte>((void*)mask.Ptr(y), cols);
            var i = ((roi.Y + y * step) * stride + roi.X) * 4;
            for (var x = 0; x < cols; x++, i += step * 4)
                dst[x] = (cyan ? IsCyan(pixels, i) : IsBright(pixels, i)) ? (byte)255 : (byte)0;
        }
        return mask;
    }

    private static bool IsCyan(ReadOnlySpan<byte> pixels, int i)
    {
        var b = pixels[i];
        var g = pixels[i + 1];
        var cyan = Math.Min(g, b);
        return cyan > 145 && cyan - pixels[i + 2] >= 47 && Math.Abs(g - b) < 43;
    }

    private static bool IsBright(ReadOnlySpan<byte> pixels, int i)
    {
        var min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
        var max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
        return min > 150 && max - min < 56;
    }

    private static bool IsDark(ReadOnlySpan<byte> pixels, int i)
    {
        var max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
        var min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
        return max < 125 && max - min < 54;
    }

    private static Point2d? FindCenter(ReadOnlySpan<byte> pixels, int stride, FrameBounds roi,
        double cx, double cy, int width, int height)
    {
        var left = (int)Math.Floor(cx - width * .265);
        var right = (int)Math.Ceiling(cx + width * .265);
        var top = (int)Math.Floor(cy - height * .265);
        var bottom = (int)Math.Ceiling(cy + height * .265);
        if (left < roi.X || right >= roi.Right || top < roi.Y || bottom >= roi.Bottom)
            return null;

        var bright = 0;
        var dark = 0;
        var inner = 0;
        var annulus = 0;
        var sumX = 0d;
        var sumY = 0d;
        for (var y = top; y <= bottom; y++)
        for (var x = left; x <= right; x++)
        {
            var dx = (x - cx) / width;
            var dy = (y - cy) / height;
            var radius = dx * dx + dy * dy;
            if (radius > .265 * .265)
                continue;
            var i = (y * stride + x) * 4;
            if (radius <= .11 * .11)
            {
                inner++;
                if (IsBright(pixels, i))
                {
                    bright++;
                    sumX += x;
                    sumY += y;
                }
            }
            else if (radius >= .15 * .15)
            {
                annulus++;
                if (IsDark(pixels, i))
                    dark++;
            }
        }
        return bright > 0 && dark > 0 && bright >= inner * .36 && dark >= annulus * .5
            ? new Point2d(sumX / bright, sumY / bright) : null;
    }
}
