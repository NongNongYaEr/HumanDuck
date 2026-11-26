using System.Numerics;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record SurfaceAppearance(SkinAppearance? Skin = null, EyeAppearance? LeftEye = null,
    EyeAppearance? RightEye = null, MakeupAppearance? Makeup = null)
{
    internal static SurfaceAppearance Default { get; } = new();
    internal bool IsValid => (Skin?.IsValid ?? true) && (LeftEye?.IsValid ?? true) &&
        (RightEye?.IsValid ?? true) && (Makeup?.IsValid ?? true);
}

internal sealed record FreckleAppearance(int Style = 0, float Density = .5f, float Strength = .2f,
    float Saturation = .6f, float ToneShift = .65f)
{
    internal bool IsValid => Style is >= 0 and <= 3 && SurfaceValues.Unit(Density, Strength, Saturation, ToneShift);
}

internal sealed record SkinAccents(Vector3 Scalp, Vector3 Forehead, Vector3 Nose, Vector3 UnderEye,
    Vector3 Cheeks, Vector3 Lips, Vector3 Chin, Vector3 Ears)
{
    internal static SkinAccents Default { get; } = new(new(.5f), new(.5f), new(.5f), new(.5f),
        new(.5f), new(.5f), new(.5f), new(.5f));
    internal bool IsValid => SurfaceValues.Colors(Scalp, Forehead, Nose, UnderEye, Cheeks, Lips, Chin, Ears);
}

internal sealed record NailAppearance(Vector3 Color, float Amount = 0, float Roughness = .5f, float Metallic = 0)
{
    internal static NailAppearance Default { get; } = new(new Vector3(.083333f, 0, .004665f));
    internal bool IsValid => SurfaceValues.Colors(Color) && SurfaceValues.Unit(Amount, Roughness, Metallic);
}

internal sealed record SkinAppearance
{
    internal static SkinAppearance Default { get; } = new();
    public float ToneU { get; init; } = .5f;
    public float ToneV { get; init; } = .5f;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CalibratedTone { get; init; }
    public float Roughness { get; init; } = 1.06f;
    public int FaceDetail { get; init; }
    public int BodyDetail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CreatorBodyTextureIndex { get; init; }
    public FreckleAppearance Freckles { get; init; } = new();
    public SkinAccents Accents { get; init; } = SkinAccents.Default;
    public float PalmLightness { get; init; } = .75f;
    public float PalmTint { get; init; } = .5f;
    public float PalmCavityDarkness { get; init; } = .15f;
    public NailAppearance Fingernails { get; init; } = NailAppearance.Default;
    public NailAppearance Toenails { get; init; } = NailAppearance.Default;

    [JsonIgnore]
    public Vector3 ToneColor
    {
        get
        {
            var deep = new Vector3(.175f, .077f, .048f);
            var natural = new Vector3(.56f, .36f, .29f);
            var fair = new Vector3(.89f, .68f, .57f);
            var shade = ToneU < .5f ? Vector3.Lerp(deep, natural, ToneU * 2) :
                Vector3.Lerp(natural, fair, (ToneU - .5f) * 2);
            var undertone = Vector3.Lerp(new(1.04f, .88f, 1.05f), new(1.04f, 1.12f, .82f), ToneV);
            return Vector3.Min(shade * undertone / new Vector3(1.04f, 1, .935f), Vector3.One);
        }
    }

    internal Vector3 ToneMultiplier => ToneColor / Default.ToneColor;
    internal Vector3? CreatorTargetTone => CreatorSkinTonePalette.Sample(ToneU, ToneV);
    internal Vector3 PaletteTone => CreatorTargetTone ?? ToneColor;

    internal bool IsValid => SurfaceValues.Unit(ToneU, ToneV, PalmLightness, PalmTint, PalmCavityDarkness) &&
        Roughness is >= .85f and <= 1.15f && FaceDetail is >= 0 and <= 3 && BodyDetail is >= 0 and <= 3 &&
        (CreatorBodyTextureIndex is null or (>= 0 and <= 8)) &&
        Freckles?.IsValid == true && Accents?.IsValid == true && Fingernails?.IsValid == true && Toenails?.IsValid == true;
}

internal sealed record EyeAppearance
{
    internal static EyeAppearance Default { get; } = new();
    public int Pattern { get; init; }
    public bool Structural { get; init; } = true;
    public float Rotation { get; init; }
    public Vector3 Primary { get; init; } = new(.21f, .105f, .045f);
    public Vector3 Secondary { get; init; } = new(.40f, .25f, .075f);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Vector2? PrimaryPaletteUv { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Vector2? SecondaryPaletteUv { get; init; }
    public float Blend { get; init; } = .5f;
    public float BlendSoftness { get; init; } = .5f;
    public float Shadow { get; init; } = .5f;
    public float RingSize { get; init; } = .725f;
    public float RingSoftness { get; init; } = .085f;
    public Vector3 RingColor { get; init; } = new(.024f, .017f, .014f);
    public float Saturation { get; init; } = 1;
    public Vector3 Tint { get; init; } = Vector3.One;
    public float Dilation { get; init; } = .95f;
    public float Feather { get; init; } = .45f;
    public float CorneaSize { get; init; } = .165f;
    public float LimbusSoftness { get; init; } = .09f;
    public Vector3 LimbusColor { get; init; } = Vector3.One;
    public float ScleraRotation { get; init; }
    public bool CustomScleraTint { get; init; }
    public Vector3 ScleraTint { get; init; } = Vector3.One;
    public float TransmissionSpread { get; init; } = .115f;
    public Vector3 TransmissionColor { get; init; } = new(1, .75f, .7f);
    public float Vascularity { get; init; } = 1;
    public float VascularityCoverage { get; init; } = .2f;

    internal bool IsValid => Pattern is >= 0 and <= 8 && Rotation is >= -180 and <= 180 &&
        Saturation is >= 0 and <= 2 && Dilation is >= .85f and <= 1.2f && CorneaSize is >= .145f and <= .185f &&
        LimbusSoftness is >= .03f and <= .15f && TransmissionSpread is >= .03f and <= .2f &&
        Vascularity is >= 0 and <= 2 && VascularityCoverage is >= .1f and <= .4f &&
        SurfaceValues.Unit(Blend, BlendSoftness, Shadow, RingSize, RingSoftness, Feather, ScleraRotation) &&
        ValidPaletteUv(PrimaryPaletteUv) && ValidPaletteUv(SecondaryPaletteUv) &&
        Tint.X is >= 0 and <= 2 && Tint.Y is >= 0 and <= 2 && Tint.Z is >= 0 and <= 2 &&
        SurfaceValues.Colors(Primary, Secondary, RingColor, LimbusColor, ScleraTint, TransmissionColor);

    private static bool ValidPaletteUv(Vector2? uv) => uv is null or { X: >= 0 and <= 1, Y: >= 0 and <= 1 };
}

internal sealed record MakeupLayer(int Style, Vector3 Color, Vector3 Secondary, float Amount, float Roughness,
    float Metallic = 0, float Concealer = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hidden = false)
{
    internal MakeupLayer VisibleLayer => Hidden ? this with { Style = 0, Hidden = false } : this;
    internal bool IsValid(int maxStyle) => Style >= 0 && Style <= maxStyle && SurfaceValues.Colors(Color, Secondary) &&
        SurfaceValues.Unit(Amount, Roughness, Metallic, Concealer);
}

internal sealed record MakeupAppearance
{
    internal static MakeupAppearance Default { get; } = new();
    public MakeupLayer Foundation { get; init; } = new(0, new(.6f, .36f, .28f), Vector3.Zero, .5f, .65f, Concealer: .57f);
    public MakeupLayer Eyes { get; init; } = new(0, new(.086f, .013f, .004f), Vector3.Zero, .85f, .75f);
    public MakeupLayer Blush { get; init; } = new(0, new(.224f, .011f, .02f), Vector3.Zero, .4f, .6f);
    public MakeupLayer Lips { get; init; } = new(0, new(.22f, .01f, .008f), Vector3.Zero, .7f, .25f, 1);

    internal MakeupAppearance VisibleLayers => Foundation.Hidden || Eyes.Hidden || Blush.Hidden || Lips.Hidden
        ? this with { Foundation = Foundation.VisibleLayer, Eyes = Eyes.VisibleLayer,
            Blush = Blush.VisibleLayer, Lips = Lips.VisibleLayer } : this;

    internal bool IsValid => Foundation?.IsValid(1) == true && Eyes?.IsValid(8) == true &&
        Blush?.IsValid(4) == true && Lips?.IsValid(3) == true;
}

internal static class SurfaceValues
{
    internal static bool Unit(params float[] values) => values.All(value => value is >= 0 and <= 1);
    internal static bool Colors(params Vector3[] colors) => colors.All(Color);
    internal static bool Color(Vector3 value) => value.X is >= 0 and <= 1 && value.Y is >= 0 and <= 1 &&
        value.Z is >= 0 and <= 1;
}
