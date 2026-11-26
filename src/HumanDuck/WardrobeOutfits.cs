namespace HumanDuck;

internal sealed record WardrobeOutfitPreset(string Name, string TopStyle, string BottomStyle);

internal static class WardrobeOutfits
{
    internal static IReadOnlyList<WardrobeOutfitPreset> Presets { get; } =
    [
        new("圆领短袖与短裤", "tee", "shorts"),
        new("无袖上衣与短裤", "tank", "shorts"),
        new("长袖上衣与长裤", "long-sleeve", "pants")
    ];
}
