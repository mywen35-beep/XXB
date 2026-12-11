using System.IO;
using XXB.Core.Fishing;

namespace XXB.Windows.Storage;

internal sealed class FishingImageAssets(string builtInDirectory, string? dataDirectory)
{
    public byte[] Read(FishingImageSlot slot, string? asset)
    {
        if (asset is null)
            return File.ReadAllBytes(Path.Combine(builtInDirectory, slot switch
            {
                FishingImageSlot.Bite => "bite_icon.png",
                FishingImageSlot.Tool => "tab.png",
                FishingImageSlot.Jump => "jump.png",
                FishingImageSlot.NewCatch1 => "new_fish_1.png",
                FishingImageSlot.NewCatch2 => "new_fish_2.png",
                FishingImageSlot.NewCatch3 => "new_fish_3.png",
                FishingImageSlot.NewCatchDialogue => "new_catch_dialogue.png",
                FishingImageSlot.MonthCard => "month_card.png",
                _ => throw new ArgumentOutOfRangeException(nameof(slot))
            }));
        if (dataDirectory is null || asset.Length != 64 || !asset.All(Uri.IsHexDigit))
            throw new InvalidDataException("自定义模板标识无效。");
        return File.ReadAllBytes(Path.Combine(dataDirectory, "fishing-images", asset + ".png"));
    }
}
