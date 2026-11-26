using System.Numerics;

namespace HumanDuck;

internal sealed record MaterialEditLook(SurfaceAppearance Surface, MouthAppearance Mouth, MaterialOverrides? Maps = null);

internal sealed record MakeupLook(string Name, MakeupAppearance Makeup, LashStyle Lashes, Vector3 Dye, float Roughness)
{
    internal static readonly MakeupLook[] BuiltIn =
    [
        new("清透日常", new()
        {
            Foundation = MakeupAppearance.Default.Foundation with { Style = 1, Amount = .12f, Concealer = .22f },
            Eyes = new(1, new(.11f, .047f, .023f), new(.21f, .12f, .07f), .38f, .76f),
            Blush = new(2, new(.48f, .16f, .13f), Vector3.Zero, .23f, .64f),
            Lips = new(1, new(.39f, .12f, .10f), Vector3.Zero, .42f, .43f)
        }, LashStyle.ShortFine, new(.045f, .024f, .015f), .44f),
        new("暖杏微光", new()
        {
            Foundation = MakeupAppearance.Default.Foundation with { Style = 1, Amount = .18f, Concealer = .32f },
            Eyes = new(4, new(.19f, .063f, .026f), new(.47f, .22f, .087f), .58f, .39f, .12f),
            Blush = new(4, new(.59f, .17f, .071f), Vector3.Zero, .40f, .55f),
            Lips = new(2, new(.53f, .115f, .065f), Vector3.Zero, .66f, .26f)
        }, LashStyle.LongSlightCurl, new(.06f, .029f, .013f), .36f),
        new("冷调烟熏", new()
        {
            Foundation = MakeupAppearance.Default.Foundation with { Style = 1, Amount = .20f, Concealer = .40f },
            Eyes = new(6, new(.046f, .027f, .062f), new(.17f, .085f, .18f), .82f, .52f, .11f),
            Blush = new(1, new(.36f, .074f, .12f), Vector3.Zero, .32f, .67f),
            Lips = new(3, new(.26f, .031f, .079f), Vector3.Zero, .81f, .42f)
        }, LashStyle.LongThickCurl, new(.018f, .012f, .019f), .31f)
    ];

    internal MaterialEditLook Apply(MaterialEditLook current) => new(current.Surface with { Makeup = Makeup },
        current.Mouth with { LashStyle = Lashes, LashesEnabled = true, LashStyleOverride = true,
            LashDyeColor = Dye, LashRoughness = Roughness, LashMelanin = 0, LashRedness = 0 }, current.Maps);
}
