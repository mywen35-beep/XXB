namespace XXB.Core.Fishing;

public enum FishingImageSlot { Bite, Tool, NewCatch1, NewCatch2, NewCatch3, NewCatchDialogue, MonthCard }

public sealed record ImageSearchOptions(int Similarity = 80, string? Asset = null)
{
    public const int MinimumScalePercentLimit = 25;
    public const int MaximumScalePercentLimit = 300;

    public int MinimumScalePercent { get; init; } = 70;
    public int MaximumScalePercent { get; init; } = 210;
    public bool ColorMatch { get; init; }
}
