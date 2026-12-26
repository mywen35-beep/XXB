using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop.Session;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

internal static partial class Program
{
    private static void TestFishingImageSearch()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "image-search-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var builtIn = Path.Combine(AppContext.BaseDirectory, "assets", "templates");
        const string assetId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Directory.CreateDirectory(Path.Combine(data, "fishing-images"));

        try
        {
            using var template = CreateTemplate(32, 16);
            Check(Cv2.ImEncode(".png", template, out var encoded), "encode a synthetic template");
            File.WriteAllBytes(Path.Combine(data, "fishing-images", assetId + ".png"), encoded);

            var defaultOptions = new ReelVisionOptions().ImageSearch(FishingImageSlot.Bite);
            Check(defaultOptions.Similarity == 80, "template search keeps its default similarity threshold");
            var persisted = JsonSerializer.Deserialize<ImageSearchOptions>(
                $$"""{"Similarity":76,"Asset":"{{assetId}}"}""")!;
            Check(persisted.Similarity == 76 && persisted.Asset == assetId,
                "existing template settings retain similarity and template asset");

            var templatesWithoutDialogue = Path.Combine(root, "templates-without-dialogue");
            Directory.CreateDirectory(templatesWithoutDialogue);
            foreach (var file in new[] { "bite_icon.png", "tab.png" })
                File.Copy(Path.Combine(builtIn, file), Path.Combine(templatesWithoutDialogue, file));
            var missingDialogueTemplateRejected = false;
            try
            {
                using var visionWithoutDialogue = new FishingVision(templatesWithoutDialogue);
            }
            catch (FileNotFoundException error) when (
                error.FileName?.Contains("new_catch_dialogue.png", StringComparison.Ordinal) == true)
            {
                missingDialogueTemplateRejected = true;
            }
            Check(missingDialogueTemplateRejected,
                "new-catch image recognition requires its dialogue template");

            var region = new WindowRegion(270, 190, 300, 220);
            var bounds = FishingImageSearch.SearchBounds(region, 1600, 1000);
            Check(bounds.X == 225 && bounds.Y == 175 && bounds.Width == 250 && bounds.Height == 205,
                "search region maps to the native 16:10 frame");

            using var search = new FishingImageSearch(encoded, new(Similarity: 99), useAlpha: false);
            TestTransparentTemplateMask();
            TestOversizedTemplateRejection();
            var runtimeOptions = new ReelVisionOptions(BiteThreshold: 99)
            {
                BiteRegion = region,
                ImageSearches = new()
                {
                    [FishingImageSlot.Bite] = new(Similarity: 80, Asset: assetId)
                }
            };
            using var vision = new FishingVision(builtIn, runtimeOptions, dataDirectory: data);
            var biteCapture = CreateCapture(template, 1600, 1000, 312, 264, 1, 1, 1) with
            {
                ClientAreaInFrame = new FrameBounds(20, 40, 1536, 864)
            };
            var bite = vision.Observe(biteCapture, FishingStage.Bite, null, null, includeBitePosition: true);
            Check(bite.Bite && bite.BiteTemplateCenter is { } center &&
                Math.Abs(center.X - (328 - 20) * 1920d / 1536) <= 2 &&
                Math.Abs(center.Y - (272 - 40) * 1080d / 864) <= 2,
                $"the bite template center maps from the inset client frame to reference coordinates: {bite.BiteTemplateCenter}");
            var legacyBite = vision.Observe(biteCapture, FishingStage.Bite, null, null);
            Check(legacyBite.Bite && legacyBite.BiteTemplateCenter is null,
                "bite matching still works without requesting its position");

            TestFishingToolTabImage(vision);
            using (var monthCardOnlyVision = new FishingVision(
                builtIn, reelEnabled: false, dataDirectory: data, monthCardDetectionEnabled: true))
                TestFishingToolTabImage(monthCardOnlyVision);
            TestStaminaVision();
            TestNewCatchStopsRedLine(vision);
            TestRedLineSegmentSlopeConsistency();

            foreach (var scale in new[] { .75, 1.35, 1.5 })
            {
                var capture = CreateCapture(template, 1600, 1000, 240, 200, scale, scale, (long)(scale * 100));
                using var frame = FishingVision.NativeImage(capture);
                var hit = search.Find(frame, region);
                var expectedWidth = (int)Math.Round(template.Width * scale);
                var expectedHeight = (int)Math.Round(template.Height * scale);
                Check(hit is { X: 240, Y: 200, Score: >= .99 } &&
                    hit.Value.Width == expectedWidth && hit.Value.Height == expectedHeight &&
                    Math.Abs(hit.Value.Width / (double)hit.Value.Height - template.Width / (double)template.Height) < .06,
                    $"template matches at {scale:P0} while preserving its aspect ratio ({hit})");
                Check(vision.Observe(capture, FishingStage.Bite, null, null).Bite,
                    "runtime fishing detection uses scaled template matching on the native frame");
                Check(search.Find(frame, new(0, 0, 100, 100)) is null,
                    "template matches remain constrained to the configured search region");
            }

            var stretched = CreateCapture(template, 1600, 1000, 240, 200, 1.5, 1.0, 3);
            using (var frame = FishingVision.NativeImage(stretched))
            {
                var timer = Stopwatch.StartNew();
                var miss = search.Find(frame, WindowRegion.Full);
                Console.WriteLine($"Full-window negative template scale search: {timer.Elapsed.TotalMilliseconds:F1} ms");
                Check(miss is null, "independent horizontal stretching does not count as proportional scaling");
            }

            Console.WriteLine("PASS template settings, native-frame scaling, aspect ratio, ROI and runtime search");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestFishingToolTabImage(FishingVision vision)
    {
        var screenshotPath = Path.Combine(AppContext.BaseDirectory, "TestAssets", "fishing-tool-tab.png");
        var screenshot = ReadCapture(screenshotPath, 10);
        Check(vision.DetectTool(screenshot),
            "the grayscale image matcher recognizes the Tab fishing-tool label in the supplied screenshot");

        var withoutLabel = CreateTextCapture("无提示", 11);
        Check(!vision.DetectTool(withoutLabel),
            "the tool image matcher ignores a frame without the Tab label");
    }

    private static CapturedFrame ReadCapture(string path, long sequence)
    {
        using var source = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        Check(!source.Empty(), $"load screenshot fixture '{path}'");
        using var bgra = new Mat();
        Cv2.CvtColor(source, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[bgra.Width * bgra.Height * 4];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new(sequence, bgra.Width, bgra.Height, pixels);
    }

    private static void TestStaminaVision()
    {
        var options = new StaminaVisionOptions();
        using var image = new Mat(WindowRegion.ReferenceHeight, WindowRegion.ReferenceWidth,
            MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var region = options.Region.Normalize();
        Cv2.Ellipse(image,
            new OpenCvSharp.Point(region.X + region.Width / 2, region.Y + region.Height / 2),
            new OpenCvSharp.Size(8, 12), 0, 0, 360, new Scalar(0, 150, 255, 255), 4);
        var pixels = new byte[image.Width * image.Height * 4];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        var warningFrame = new CapturedFrame(1, image.Width, image.Height, pixels);
        using var ocr = new HsvOcr(_ => "0");
        var recognized = ocr.Recognize(warningFrame, options.Region, StaminaDepletionRules.FishingHsvOptions);
        Check(recognized.Any(result => result.Text == "0"),
            "HSVOCR recognizes the HSV-selected stamina digit in the configured region");

        var emptyFrame = new CapturedFrame(2, image.Width, image.Height, new byte[pixels.Length]);
        Check(ocr.Recognize(emptyFrame, options.Region, StaminaDepletionRules.FishingHsvOptions).Count == 0,
            "HSVOCR ignores a blank stamina region");
    }

    private static void TestNewCatchStopsRedLine(FishingVision vision)
    {
        var plainFrame = WithRedLine(CreateTextCapture("无提示", 20), 20);
        var textOnlyFrame = WithRedLine(CreateTextCapture("到达", 21), 21);
        var laterTextFrame = WithRedLine(CreateTextCapture("鲑鱼获得奖励", 22), 22);
        var plain = vision.Observe(plainFrame, FishingStage.Reel, null, null);
        var textOnly = vision.Observe(textOnlyFrame, FishingStage.Reel, null, null);
        var laterText = vision.Observe(laterTextFrame, FishingStage.Reel, null, null);
        Check(plain.RedLine && !plain.NewCatch,
            "red-line detection remains active when no dialogue template is present");
        Check(textOnly.RedLine && !textOnly.NewCatch && laterText.RedLine && !laterText.NewCatch,
            "OCR text alone no longer triggers new-catch detection or suppresses red-line detection");
    }

    private static void TestRedLineSegmentSlopeConsistency()
    {
        double[] straightSlopes = [.42, .44, .40, .43, .42, .41, .44, .40, .43];
        double[] bentSlopes = [.42, .43, .40, .44, .85, 1.1, .12, -.2, -.55];
        double[] noisyStraightSlopes = [.42, .44, double.NaN, .40, .43, .42, double.NaN, .41, .44];

        Check(FishingVision.AreRedLineSegmentSlopesConsistent(straightSlopes, .42, looseSegments: 3),
            "a straight red line is accepted when segment slopes agree");
        Check(FishingVision.AreRedLineSegmentSlopesConsistent(noisyStraightSlopes, .42, looseSegments: 3),
            "a straight red line tolerates up to three unsupported or noisy segments");
        Check(!FishingVision.AreRedLineSegmentSlopesConsistent(bentSlopes, .42, looseSegments: 3),
            "a red candidate with inconsistent segment slopes is rejected");

        var templates = Path.Combine(AppContext.BaseDirectory, "assets", "templates");
        using var vision = new FishingVision(templates);
        var lineFrame = WithRedLine(CreateTextCapture("无提示", 30), 30);
        Check(vision.Observe(lineFrame, FishingStage.Reel, null, null).RedLine,
            "the complete red-line detector keeps a straight synthetic fishing line");
        var fragmentedLineFrame = WithFragmentedRedLine(CreateTextCapture("无提示", 31), 31);
        Check(vision.Observe(fragmentedLineFrame, FishingStage.Reel, null, null).RedLine,
            "the complete red-line detector combines collinear red pixels across gaps");
        var bentLineFrame = WithBentRedLine(CreateTextCapture("无提示", 32), 32);
        Check(!vision.Observe(bentLineFrame, FishingStage.Reel, null, null).RedLine,
            "the complete red-line detector rejects a bent line with inconsistent segment slopes");

        var samplePaths = Environment.GetEnvironmentVariable("XXB_REDLINE_SAMPLE_PATHS");
        if (!string.IsNullOrWhiteSpace(samplePaths))
        {
            using var sampleVision = new FishingVision(templates, reelEnabled: false);
            var sequence = 33L;
            var missedSamples = new List<string>();
            foreach (var path in samplePaths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var sample = ReadCapture(path, sequence++);
                var detected = sampleVision.Observe(sample, FishingStage.Reel, null, null).RedLine;
                Console.WriteLine($"Red-line sample {Path.GetFileName(path)}: {detected}");
                if (detected)
                    continue;

                missedSamples.Add(Path.GetFileName(path));
            }
            Check(missedSamples.Count == 0,
                $"all confirmed red-line samples are detected (missed: {string.Join(", ", missedSamples)})");
        }
    }

    private static CapturedFrame WithRedLine(CapturedFrame frame, long sequence)
    {
        const int startX = 450, startY = 630, steps = 330;
        var pixels = frame.Bgra.ToArray();
        for (var step = 0; step <= steps; step++)
        for (var thickness = -1; thickness <= 1; thickness++)
        {
            var x = startX + step * 2 + thickness;
            var y = startY - step + thickness;
            var offset = (y * frame.Width + x) * 4;
            pixels[offset] = 0;
            pixels[offset + 1] = 0;
            pixels[offset + 2] = 255;
            pixels[offset + 3] = 255;
        }
        return frame with { Sequence = sequence, Bgra = pixels };
    }

    private static CapturedFrame WithFragmentedRedLine(CapturedFrame frame, long sequence)
    {
        const int startX = 450, startY = 630, steps = 330;
        var pixels = frame.Bgra.ToArray();
        for (var step = 0; step <= steps; step++)
        {
            if (step % 40 >= 28)
                continue;

            for (var thickness = -1; thickness <= 1; thickness++)
            {
                var x = startX + step * 2 + thickness;
                var y = startY - step + thickness;
                var offset = (y * frame.Width + x) * 4;
                pixels[offset] = 0;
                pixels[offset + 1] = 0;
                pixels[offset + 2] = 255;
                pixels[offset + 3] = 255;
            }
        }
        return frame with { Sequence = sequence, Bgra = pixels };
    }

    private static CapturedFrame WithBentRedLine(CapturedFrame frame, long sequence)
    {
        var vertices = new (int X, int Y)[]
        {
            (450, 630), (600, 570), (750, 450), (900, 420), (1050, 330)
        };
        var pixels = frame.Bgra.ToArray();
        for (var segment = 0; segment < vertices.Length - 1; segment++)
        {
            var start = vertices[segment];
            var end = vertices[segment + 1];
            var steps = Math.Max(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
            for (var step = 0; step <= steps; step++)
            for (var thickness = -1; thickness <= 1; thickness++)
            {
                var x = (int)Math.Round(start.X + (end.X - start.X) * step / (double)steps) + thickness;
                var y = (int)Math.Round(start.Y + (end.Y - start.Y) * step / (double)steps) + thickness;
                var offset = (y * frame.Width + x) * 4;
                pixels[offset] = 0;
                pixels[offset + 1] = 0;
                pixels[offset + 2] = 255;
                pixels[offset + 3] = 255;
            }
        }
        return frame with { Sequence = sequence, Bgra = pixels };
    }

    private static void TestFishingNewCatchOcr(string assets)
    {
        var firstDialog = CreateTextCapture("到达", 1);
        var secondDialog = CreateTextCapture("鲑鱼获得奖励", 2);
        using var recognizer = new PaddleTextRecognizer(Path.Combine(assets, "ocr"));
        var firstText = recognizer.Recognize(firstDialog, new(422, 734, 1075, 335), 960);
        var secondText = recognizer.Recognize(secondDialog, new(422, 734, 1075, 335), 960);
        Console.WriteLine($"First dialogue OCR: '{firstText}'");
        Console.WriteLine($"Second dialogue OCR: '{secondText}'");

        var tracker = new NewCatchDialogueTracker();
        Check(tracker.Observe(firstText, FishingStage.Reel),
            "the first-dialog OCR cue immediately arms region clicking");
        Check(tracker.MatchedCue == "到",
            "the OCR first-dialog detector accepts and records one matching character");
        Check(tracker.Observe(null, FishingStage.Reel),
            "the OCR cue remains latched through a blank frame");
        Check(!string.IsNullOrWhiteSpace(secondText) && tracker.Observe(secondText, FishingStage.Reel),
            "the OCR cue remains active when the next dialog text is arbitrary");

        var cycle = new FishingCycle(new() { AutoFind = false });
        cycle.Tick(new(default, default, true, false, false), TimeSpan.Zero);
        Check(cycle.Stage == FishingStage.Reel, "the OCR confirmation test starts in the reel stage");
        var firstClick = cycle.Tick(new(default, default, false, false, false,
            NewCatch: tracker.Observe(firstText, FishingStage.Reel), NewCatchCue: tracker.MatchedCue),
            TimeSpan.FromMilliseconds(100));
        var repeatedClick = cycle.Tick(new(default, default, false, false, false,
            NewCatch: tracker.Observe(null, FishingStage.Reel), NewCatchCue: tracker.MatchedCue),
            TimeSpan.FromMilliseconds(270));
        Check(firstClick.Select(action => action.Kind)
                .SequenceEqual([ActionKind.ReleaseLeft, ActionKind.ClickNewCatchRegion]) &&
            repeatedClick.Select(action => action.Kind)
                .SequenceEqual([ActionKind.ReleaseLeft, ActionKind.ClickNewCatchRegion]) &&
            cycle.Stage == FishingStage.Reel,
            "the first OCR hit starts region clicking and a blank OCR frame does not stop it");
        var confirmed = cycle.Tick(new(default, default, false, true, false,
            NewCatch: tracker.Observe(secondText, FishingStage.Reel), NewCatchCue: tracker.MatchedCue),
            TimeSpan.FromMilliseconds(440));
        Check(confirmed.Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition is { Reason: FishingTransitionReason.NewCatch, Evidence: "到" },
            "the tool indicator stops region clicking and confirms the catch");

        var clickPoint = FishingInput.RegionCenterClientPoint(FishingVision.NewCatchRegion, 960, 540);
        Check(clickPoint == (479, 450),
            "background click coordinates map the OCR region center into the captured frame");
        Check(Enumerable.Range(0, 1000)
                .Select(_ => WorkingSession.NextNewCatchClickIntervalMilliseconds())
                .All(milliseconds => milliseconds is >= 200 and <= 600),
            "new-catch click delays stay within the inclusive 200–600 ms range");

        Console.WriteLine("PASS fishing new-catch OCR latch, repeated region clicks and Tool confirmation");
    }

    private static CapturedFrame CreateTextCapture(string text, long sequence)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, new WpfRect(0, 0, 1920, 1080));
            context.DrawRectangle(Brushes.White, null, new WpfRect(422, 734, 1075, 335));
            var label = new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"), System.Windows.FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 32, Brushes.Black, 1);
            context.DrawText(label, new WpfPoint(450, 760));
        }

        var bitmap = new RenderTargetBitmap(1920, 1080, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var pixels = new byte[1920 * 1080 * 4];
        bitmap.CopyPixels(pixels, 1920 * 4, 0);
        return new(sequence, 1920, 1080, pixels);
    }

    private static void TestTransparentTemplateMask()
    {
        const int backgroundBlue = 17;
        const int backgroundGreen = 31;
        const int backgroundRed = 49;
        using var template = new Mat(32, 48, MatType.CV_8UC4,
            new Scalar(backgroundBlue, backgroundGreen, backgroundRed, 0));
        for (var y = 8; y < 24; y++)
        for (var x = 12; x < 36; x++)
            template.Set(y, x, new Vec4b(
                (byte)((x * 37 + y * 13 + 19) % 256),
                (byte)((x * 11 + y * 53 + 71) % 256),
                (byte)((x * 29 + y * 31 + 137) % 256), 255));
        Check(Cv2.ImEncode(".png", template, out var encoded), "encode a sparse-alpha template");

        using var search = new FishingImageSearch(encoded, new(Similarity: 99));
        using var frame = new Mat(240, 320, MatType.CV_8UC3,
            new Scalar(backgroundBlue, backgroundGreen, backgroundRed));
        using (var target = new Mat(frame, new OpenCvSharp.Rect(180, 120, template.Width, template.Height)))
        using (var bgr = new Mat())
        {
            Cv2.CvtColor(template, bgr, ColorConversionCodes.BGRA2BGR);
            bgr.CopyTo(target);
        }

        var hit = search.Find(frame, WindowRegion.Full);
        Check(hit is { X: 180, Y: 120, Score: >= .99, Scale: 1 },
            $"coarse search retains a sparse transparent mask ({hit})");
    }

    private static void TestOversizedTemplateRejection()
    {
        using var tooWide = new Mat(1, 8193, MatType.CV_8UC1, Scalar.All(0));
        Check(Cv2.ImEncode(".png", tooWide, out var tooWideEncoded), "encode an over-dimension template");
        Check(RejectsTemplate(tooWideEncoded), "template edge length is bounded before scale generation");

        using var tooManyPixels = new Mat(4096, 4097, MatType.CV_8UC1, Scalar.All(0));
        Check(Cv2.ImEncode(".png", tooManyPixels, out var tooManyPixelsEncoded),
            "encode an over-pixel-count template");
        Check(RejectsTemplate(tooManyPixelsEncoded), "template pixel count is bounded before scale generation");

        using var tooManyVariants = new Mat(1500, 1500, MatType.CV_8UC1, Scalar.All(0));
        Check(Cv2.ImEncode(".png", tooManyVariants, out var tooManyVariantsEncoded),
            "encode a template with a valid source size but excessive scale variants");
        Check(RejectsTemplate(tooManyVariantsEncoded), "scale variant memory is bounded for valid source templates");

        static bool RejectsTemplate(byte[] encoded)
        {
            try
            {
                using var _ = new FishingImageSearch(encoded, new());
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        }
    }

    private static Mat CreateTemplate(int width, int height)
    {
        var template = new Mat(height, width, MatType.CV_8UC3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            template.Set(y, x, new Vec3b(
                (byte)((x * 37 + y * 13 + 19) % 256),
                (byte)((x * 11 + y * 53 + 71) % 256),
                (byte)((x * 29 + y * 31 + 137) % 256)));
        return template;
    }

    private static CapturedFrame CreateCapture(Mat template, int width, int height, int x, int y,
        double scaleX, double scaleY, long sequence)
    {
        var scaledWidth = (int)Math.Round(template.Width * scaleX);
        var scaledHeight = (int)Math.Round(template.Height * scaleY);
        using var frame = new Mat(height, width, MatType.CV_8UC4, new Scalar(17, 31, 49, 255));
        using var bgra = new Mat();
        using var scaled = new Mat();
        using var target = new Mat(frame, new OpenCvSharp.Rect(x, y, scaledWidth, scaledHeight));
        Cv2.CvtColor(template, bgra, ColorConversionCodes.BGR2BGRA);
        Cv2.Resize(bgra, scaled, new OpenCvSharp.Size(scaledWidth, scaledHeight), 0, 0,
            scaleX < 1 || scaleY < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        scaled.CopyTo(target);
        var pixels = new byte[width * height * 4];
        Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
        return new(sequence, width, height, pixels);
    }
}
