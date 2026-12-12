using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Cooking;
using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

public readonly record struct CookingImageHit(int X, int Y, int Width, int Height, double Score, double Scale)
{
    public double CenterX => X + Width / 2d;
    public double CenterY => Y + Height / 2d;
}

public sealed class CookingVision : IDisposable
{
    private readonly FishingImageSearch search;
    private readonly CookingOptions options;

    public CookingVision(string templatePath, CookingOptions options)
        : this(File.ReadAllBytes(templatePath), options)
    {
    }

    public CookingVision(byte[] encodedTemplate, CookingOptions options)
    {
        ArgumentNullException.ThrowIfNull(encodedTemplate);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid)
            throw new InvalidDataException("烹饪搜图配置无效。");

        this.options = options;
        search = new FishingImageSearch(encodedTemplate, new ImageSearchOptions(options.Similarity)
        {
            MinimumScalePercent = options.MinimumScalePercent,
            MaximumScalePercent = options.MaximumScalePercent
        });
    }

    public CookingImageHit? Find(CapturedFrame frame)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _) ||
            options.RequireSixteenByNine && !CaptureCoordinateMapper.IsSixteenByNine(frame))
            return null;

        using var image = FishingVision.NativeImage(frame);
        if (search.Find(image, options.SkipRegion, frame) is not { } hit)
            return null;

        return new CookingImageHit(hit.X, hit.Y, hit.Width, hit.Height, hit.Score, hit.Scale);
    }

    public void Dispose() => search.Dispose();
}
