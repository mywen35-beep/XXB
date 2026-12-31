using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;

[TestFixture]
public sealed class FriendlyDailyTemplateScaleTests
{
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "assets", "friendly-daily");

    [TestCase(540)]
    [TestCase(1080)]
    [TestCase(1440)]
    [TestCase(2160)]
    public void EscapeMatchesAcrossClientResolutions(int height)
    {
        using var search = FriendlyDailyReviewGame.CreateEscapeSearch(Assets);
        VerifyMatch(search, Path.Combine(Assets, "map-esc.png"), WindowRegion.FromEdges(0, 0, 120, 60), height);
    }

    [TestCase("portrait")]
    [TestCase("moersi-portrait")]
    [TestCase("map-house")]
    [TestCase("gift-list-close")]
    [TestCase("navigation-space")]
    [TestCase("doll-exchange-close")]
    [TestCase("doll-card-missing")]
    [TestCase("stone-result")]
    public void PreviouslyNarrowTemplatesMatchAt1440p(string name)
    {
        var (search, region) = name switch
        {
            "portrait" => (FriendlyDailyReviewGame.CreatePortraitSearch(Assets, "热贝尔"),
                WindowRegion.FromEdges(44, 875, 1877, 1000)),
            "moersi-portrait" => (FriendlyDailyReviewGame.CreatePortraitSearch(Assets, "墨尔斯"),
                WindowRegion.FromEdges(44, 875, 1877, 1000)),
            "map-house" => (FriendlyDailyReviewGame.CreateHouseMarkerSearch(Assets),
                FriendlyDailyReviewGame.HouseMarkerArea),
            "gift-list-close" => (FriendlyDailyGame.CreateGiftListCloseSearch(Assets),
                FriendlyDailyGame.GiftListArea),
            "navigation-space" => (FriendlyDailyGame.CreateNavigationSpaceSearch(Assets),
                FriendlyDailyGame.NavigationSpaceArea),
            "doll-exchange-close" => (FriendlyDailyGame.CreateSpecialSearch(Assets, FriendlyDailyImage.DollExchangeClose),
                FriendlyDailyGame.DollExchangeCloseArea),
            "doll-card-missing" => (FriendlyDailyGame.CreateSpecialSearch(Assets, FriendlyDailyImage.DollCardMissing),
                FriendlyDailyGame.DollCardMissingArea),
            _ => (FriendlyDailyGame.CreateSpecialSearch(Assets, FriendlyDailyImage.StoneResult),
                FriendlyDailyGame.StoneResultArea)
        };
        using (search)
            VerifyMatch(search, name == "portrait" ? HouseFamilyAutomationCatalog.FamilyAssetPath("热贝尔")
                : Path.Combine(Assets, $"{name}.png"), region, 1440);
    }

    [TestCase(1920, 1080, 1440, true)]
    [TestCase(2560, 1440, 1080, true)]
    [TestCase(1920, 1080, 2160, true)]
    [TestCase(1920, 1080, 1080, false)]
    public async Task SavedScreenshotUsesItsCaptureSizeOrFallsBackToNativePixels(
        int sourceWidth, int sourceHeight, int targetHeight, bool includeMetadata)
    {
        using var image = Cv2.ImRead(Path.Combine(Assets, "stone-result.png"), ImreadModes.Grayscale);
        var pixels = new byte[image.Width * image.Height];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        var crop = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Gray8, null, pixels, image.Width);
        byte[] png;
        if (includeMetadata)
            png = FriendlyDailyImageSearch.EncodeScreenshot(crop, sourceWidth, sourceHeight);
        else
            Cv2.ImEncode(".png", image, out png);

        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, png);
        try
        {
            // Runtime screenshot loading and PNG metadata reading happen on a worker thread.
            await Task.Run(() =>
            {
                var saved = File.ReadAllBytes(path);
                using var screenshot = FriendlyDailyGame.CreateScreenshotSearch(saved);
                var wrongRegion = FriendlyDailyGame.ExpeditionScreenshotArea;
                var giftRegion = FriendlyDailyGame.GiftArea;
                var (frame, native) = MakeFrame(targetHeight);
                using (native)
                {
                    var target = Paste(native, frame, giftRegion, image, targetHeight / (double)sourceHeight);
                    Assert.That(screenshot.Find(native, wrongRegion, frame), Is.Null);
                    var hit = screenshot.Find(native, giftRegion, frame);
                    Assert.That(hit, Is.Not.Null);
                    Assert.That((hit!.Value.X, hit.Value.Y, hit.Value.Width, hit.Value.Height),
                        Is.EqualTo((target.X, target.Y, target.Width, target.Height)));
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void VerifyMatch(FriendlyDailyImageSearch search, string path, WindowRegion region, int height)
    {
        using var marker = Cv2.ImRead(path, ImreadModes.Grayscale);
        Assert.That(marker.Empty(), Is.False, path);
        var (frame, native) = MakeFrame(height);
        using (native)
        {
            Assert.That(search.Find(native, region, frame), Is.Null);
            var target = Paste(native, frame, region, marker, height / 1080d);
            var hit = search.Find(native, region, frame);
            Assert.That(hit, Is.Not.Null, path);
            Assert.That((hit!.Value.X, hit.Value.Y, hit.Value.Width, hit.Value.Height),
                Is.EqualTo((target.X, target.Y, target.Width, target.Height)), path);
        }
    }

    private static (CapturedFrame Frame, Mat Native) MakeFrame(int height)
    {
        const int x = 11, y = 29;
        var width = height * 16 / 9;
        var native = new Mat(height + y, width + x, MatType.CV_8UC1, Scalar.All(35));
        return (new CapturedFrame(1, native.Width, native.Height, ReadOnlyMemory<byte>.Empty)
        {
            ClientAreaInFrame = new(x, y, width, height)
        }, native);
    }

    private static Rect Paste(Mat native, CapturedFrame frame, WindowRegion region, Mat marker, double scale)
    {
        Assert.That(CaptureCoordinateMapper.TryMapReferenceRegionToFrame(frame, region,
            native.Width, native.Height, out var bounds), Is.True);
        var width = (int)Math.Round(marker.Width * scale);
        var height = (int)Math.Round(marker.Height * scale);
        Assert.That(width <= bounds.Width && height <= bounds.Height, Is.True);
        var rect = new Rect(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2,
            width, height);
        using var destination = new Mat(native, rect);
        Cv2.Resize(marker, destination, rect.Size, 0, 0, scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        return rect;
    }
}
