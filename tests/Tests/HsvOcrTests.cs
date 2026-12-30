using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Ocr;

[TestFixture]
public sealed class HsvOcrTests
{
    [Test]
    public void HsvOcrUsesPerCallColorRangesAndGroupsNearbyGlyphFragments()
    {
        using var image = new Mat(32, 40, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var orange = new Scalar(0, 128, 255, 255);
        var blue = new Scalar(255, 0, 0, 255);
        Cv2.Rectangle(image, new Rect(4, 8, 3, 12), orange, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(9, 8, 3, 12), orange, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(26, 8, 3, 12), blue, Cv2.FILLED);

        using var ocr = new HsvOcr(crop =>
        {
            var mean = Cv2.Mean(crop);
            return mean.Val2 > mean.Val0 ? "0" : "2";
        });
        var frame = CreateFrame(image);

        var orangeResults = ocr.Recognize(frame, WindowRegion.Full,
            new HsvOcrOptions(8, 18, 110, 255, 130, 255));
        Assert.That(orangeResults.Select(result => result.Text), Is.EqualTo(new[] { "0" }));
        Assert.That(orangeResults[0].Bounds.X, Is.EqualTo(4));
        Assert.That(orangeResults[0].Bounds.Width, Is.GreaterThanOrEqualTo(8));

        var blueResults = ocr.Recognize(frame, WindowRegion.Full,
            new HsvOcrOptions(110, 130, 100, 255, 100, 255));
        Assert.That(blueResults.Select(result => result.Text), Is.EqualTo(new[] { "2" }));
        Assert.That(blueResults[0].Bounds.X, Is.EqualTo(26));
    }

    [Test]
    public void HsvOcrRejectsMaskAtMaximumCoverage()
    {
        using var image = new Mat(32, 40, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        Cv2.Rectangle(image, new Rect(0, 0, 20, 32), new Scalar(0, 128, 255, 255), Cv2.FILLED);
        var recognitionCalls = 0;
        using var ocr = new HsvOcr(_ =>
        {
            recognitionCalls++;
            return "9";
        });
        var options = new HsvOcrOptions(8, 18, 110, 255, 130, 255)
        {
            MaximumMaskCoverageRatio = 0.5
        };

        var results = ocr.Recognize(CreateFrame(image), WindowRegion.Full, options);

        Assert.That(results, Is.Empty);
        Assert.That(recognitionCalls, Is.Zero);
    }

    [Test]
    public void HsvOcrCanSendOnlyBinaryHsvMaskToRecognizer()
    {
        using var image = new Mat(32, 40, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var orange = new Scalar(0, 128, 255, 255);
        Cv2.Rectangle(image, new Rect(4, 8, 3, 12), orange, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(9, 8, 3, 12), orange, Cv2.FILLED);
        var receivedBinaryMask = false;
        using var ocr = new HsvOcr(crop =>
        {
            var hasSelectedPixel = false;
            var hasExcludedPixel = false;
            var isBinaryMask = crop.Channels() == 3;
            var cropHeight = crop.Height;
            var cropWidth = crop.Width;
            for (var y = 0; y < cropHeight; y++)
            for (var x = 0; x < cropWidth; x++)
            {
                var pixel = crop.At<Vec3b>(y, x);
                isBinaryMask &= pixel.Item0 == pixel.Item1 && pixel.Item1 == pixel.Item2 &&
                    (pixel.Item0 == 0 || pixel.Item0 == 255);
                hasSelectedPixel |= pixel.Item0 == 255;
                hasExcludedPixel |= pixel.Item0 == 0;
            }

            receivedBinaryMask = isBinaryMask && hasSelectedPixel && hasExcludedPixel;
            return "0";
        });
        var options = new HsvOcrOptions(8, 18, 110, 255, 130, 255)
        {
            UseMaskOnlyForRecognition = true
        };

        var results = ocr.Recognize(CreateFrame(image), WindowRegion.Full, options);

        Assert.That(results.Select(result => result.Text), Is.EqualTo(new[] { "0" }));
        Assert.That(receivedBinaryMask, Is.True);
    }

    [Test]
    public void TrafficQuizFindsBrownTextAgainstLightAnswerBackground()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(203, 225, 232, 255));
        var brown = new Scalar(56, 88, 109, 255);
        Cv2.Rectangle(image, new Rect(1354, 699, 8, 24), brown, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(1366, 699, 8, 24), brown, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(1354, 260, 30, 24), brown, Cv2.FILLED);

        using var ocr = new HsvOcr(_ => "听工作中的哈佩诺的");
        var answers = FriendlyDailyGame.ReadTrafficQuizAnswers(CreateFrame(image), ocr, CancellationToken.None);

        Assert.That(answers, Is.EqualTo(new[]
        {
            new FriendlyDailyText("听工作中的哈佩诺的", 699, new(1364, 711))
        }));
    }

    [Test]
    public void FishingUsesMaskFilterWhileWoodKeepsGenericHsvOptions()
    {
        Assert.That(StaminaDepletionRules.FishingHsvOptions.MaximumMaskCoverageRatio, Is.EqualTo(0.5));
        Assert.That(StaminaDepletionRules.FishingHsvOptions.UseMaskOnlyForRecognition, Is.True);
        Assert.That(StaminaDepletionRules.HsvOptions.MaximumMaskCoverageRatio, Is.Null);
        Assert.That(StaminaDepletionRules.HsvOptions.UseMaskOnlyForRecognition, Is.False);
    }

    [Test]
    public void StaminaRulesUseSeparateFishingAndWoodDigitSets()
    {
        foreach (var digit in new[] { "0", "1", "2", "3", "4", "5", "10", "" })
        {
            var result = new HsvOcrResult(digit, new Rect(0, 0, 1, 1));
            var expectedFishing = digit == "0";
            var expectedWood = digit is "0" or "1" or "2";

            Assert.That(StaminaDepletionRules.IsFishingDepleted([result]), Is.EqualTo(expectedFishing), digit);
            Assert.That(StaminaDepletionRules.IsWoodDepleted([result]), Is.EqualTo(expectedWood), digit);
        }
    }

    private static CapturedFrame CreateFrame(Mat image)
    {
        var pixels = new byte[checked(image.Width * image.Height * 4)];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        return new(1, image.Width, image.Height, pixels);
    }
}
