using System.Runtime.InteropServices;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Cooking;
using XXB.Windows.Inference;

internal static partial class Program
{
    private static void TestCooking()
    {
        var options = new CookingOptions();
        Check(options.SkipRegion == new WindowRegion(1680, 40, 80, 60) &&
            options.FallbackClickX == 1740 && options.FallbackClickY == 1000 &&
            options.MatchOffsetX == 120 && options.ClickCount == 3 &&
            options.NoMatchTimeoutSeconds == CookingOptions.DefaultNoMatchTimeoutSeconds &&
            !(options with { NoMatchTimeoutSeconds = 0 }).IsValid &&
            options.IsValid,
            "cooking defaults keep the requested search region, fallback point, offset and triple click");

        var sixteenByNine = new CapturedFrame(1, 1600, 900, new byte[1600 * 900 * 4]);
        Check(CaptureCoordinateMapper.IsSixteenByNine(sixteenByNine) &&
            CaptureCoordinateMapper.TryMapReferencePointToClient(
                sixteenByNine, options.FallbackClickX, options.FallbackClickY, out var clientX, out var clientY) &&
            Math.Abs(clientX - 1450) < .001 && Math.Abs(clientY - (1000d * 900 / 1080)) < .001,
            "fallback reference coordinates scale correctly on a 1600x900 client");

        var wgcFrame = new CapturedFrame(2, 2000, 1200, new byte[2000 * 1200 * 4])
        {
            ClientAreaInFrame = new FrameBounds(40, 50, 1920, 1080)
        };
        Check(CaptureCoordinateMapper.TryMapReferencePointToFrame(
                wgcFrame, options.FallbackClickX, options.FallbackClickY, out var frameX, out var frameY) &&
            Math.Abs(frameX - 1780) < .001 && Math.Abs(frameY - 1050) < .001 &&
            CaptureCoordinateMapper.TryMapFramePointToReference(
                wgcFrame, frameX, frameY, out var referenceX, out var referenceY) &&
            Math.Abs(referenceX - options.FallbackClickX) < .001 &&
            Math.Abs(referenceY - options.FallbackClickY) < .001,
            "WGC client-area offsets round-trip reference coordinates");

        using var template = CreateCookingTemplate();
        Check(Cv2.ImEncode(".png", template, out var encoded), "encode the cooking template fixture");
        using var vision = new CookingVision(encoded, options);
        foreach (var (width, height) in new[] { (1600, 900), (1920, 1080), (2560, 1440) })
        {
            using var frameImage = CreateCookingFrame(template, width, height);
            var frame = ToCookingFrame(frameImage, width, height);
            var hit = vision.Find(frame);
            Check(hit is { } match &&
                Math.Abs(match.CenterX - 1720 * width / 1920d) < 3 &&
                Math.Abs(match.CenterY - 67.5 * height / 1080d) < 3,
                $"cooking template matches at {width}x{height} with the same reference center");
        }

        var invalidGeometry = new CapturedFrame(6, 1600, 1000, new byte[1600 * 1000 * 4]);
        Check(!CaptureCoordinateMapper.IsSixteenByNine(invalidGeometry) &&
            vision.Find(invalidGeometry) is null,
            "cooking pauses and rejects non-16:9 client geometry");

        Console.WriteLine("PASS cooking defaults, 16:9 scaling, WGC offsets and multi-size template matching");
    }

    private static Mat CreateCookingTemplate()
    {
        var template = new Mat(25, 40, MatType.CV_8UC3);
        var rows = template.Rows;
        var cols = template.Cols;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
            template.Set(y, x, new Vec3b(
                (byte)((x * 37 + y * 11 + 17) % 256),
                (byte)((x * 13 + y * 29 + 53) % 256),
                (byte)((x * 7 + y * 43 + 101) % 256)));
        return template;
    }

    private static Mat CreateCookingFrame(Mat template, int width, int height)
    {
        var scale = width / 1920d;
        var resized = new Mat();
        Cv2.Resize(template, resized,
            new Size((int)Math.Round(template.Width * scale), (int)Math.Round(template.Height * scale)),
            0, 0, scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        var frame = new Mat(height, width, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var x = (int)Math.Round(1700 * scale);
        var y = (int)Math.Round(55 * height / 1080d);
        using var target = new Mat(frame, new Rect(x, y, resized.Width, resized.Height));
        using var bgra = new Mat();
        Cv2.CvtColor(resized, bgra, ColorConversionCodes.BGR2BGRA);
        bgra.CopyTo(target);
        resized.Dispose();
        return frame;
    }

    private static CapturedFrame ToCookingFrame(Mat image, int width, int height)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        return new CapturedFrame(1, width, height, pixels);
    }
}
