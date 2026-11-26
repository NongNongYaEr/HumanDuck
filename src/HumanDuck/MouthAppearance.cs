using System.Numerics;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal enum LashStyle { None, ShortSparse, ShortFine, ShortThin, LongSlightCurl, LongCurl, LongThickCurl }

internal sealed record MouthAppearance(
    [property: JsonRequired] Vector3 TeethColor,
    [property: JsonRequired] Vector3 GumColor,
    [property: JsonRequired] Vector3 PlaqueColor,
    [property: JsonRequired] float PlaqueAmount,
    [property: JsonRequired] LashStyle LashStyle,
    [property: JsonRequired] bool LashesEnabled,
    [property: JsonRequired] Vector3 LashDyeColor,
    [property: JsonRequired] float LashRoughness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] float LashMelanin = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] float LashRedness = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LashStyleOverride = false)
{
    internal static MouthAppearance Default { get; } = new(Vector3.One, Vector3.One, Vector3.One,
        0, LashStyle.None, true, new(.035f, .025f, .02f), .25f);

    internal bool IsValid => IsColor(TeethColor) && IsColor(GumColor) && IsColor(PlaqueColor) &&
        IsFraction(PlaqueAmount) && Enum.IsDefined(LashStyle) && IsColor(LashDyeColor) &&
        IsFraction(LashRoughness) && IsFraction(LashMelanin) && IsFraction(LashRedness);

    internal bool HasExplicitLashes => LashStyleOverride && LashesEnabled && LashStyle != LashStyle.None;

    internal MouthAppearance WithLashesFrom(MouthAppearance source) => this with
    {
        LashStyle = source.LashStyle, LashStyleOverride = source.LashStyleOverride, LashesEnabled = source.LashesEnabled,
        LashDyeColor = source.LashDyeColor, LashRoughness = source.LashRoughness,
        LashMelanin = source.LashMelanin, LashRedness = source.LashRedness
    };

    internal Vector3 EffectiveLashColor => LashMelanin == 0 ? LashDyeColor : HairPigment.Mix(LashDyeColor, LashMelanin, LashRedness);

    private static bool IsColor(Vector3 value) => IsFraction(value.X) && IsFraction(value.Y) && IsFraction(value.Z);
    private static bool IsFraction(float value) => value is >= 0 and <= 1;
}
