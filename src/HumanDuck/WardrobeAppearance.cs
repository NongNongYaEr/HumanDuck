using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal enum WardrobeSlot { Hair, Top, Bottom, Eyebrows, Beard, PeachFuzz }

internal static class WardrobeSlots
{
    internal static readonly WardrobeSlot[] Face = [WardrobeSlot.Hair, WardrobeSlot.Eyebrows, WardrobeSlot.Beard, WardrobeSlot.PeachFuzz];
    internal static readonly WardrobeSlot[] Body = [WardrobeSlot.Top, WardrobeSlot.Bottom];

    internal static bool UsesBody(this WardrobeSlot slot) => slot is WardrobeSlot.Top or WardrobeSlot.Bottom;
    internal static bool IsFacialFiber(this WardrobeSlot slot) => slot is WardrobeSlot.Eyebrows or WardrobeSlot.Beard or WardrobeSlot.PeachFuzz;

    internal static string Label(this WardrobeSlot slot) => slot switch
    {
        WardrobeSlot.Hair => "发型", WardrobeSlot.Top => "上装", WardrobeSlot.Bottom => "下装",
        WardrobeSlot.Eyebrows => "眉毛", WardrobeSlot.Beard => "胡须", WardrobeSlot.PeachFuzz => "毳毛",
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}

internal sealed record WardrobeAppearance(WardrobeChoice? Hair = null, WardrobeChoice? Top = null, WardrobeChoice? Bottom = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealOutfitAsset? UnrealOutfit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WardrobeChoice? Eyebrows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WardrobeChoice? Beard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WardrobeChoice? PeachFuzz = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UnrealOutfitRemoved = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthoredGroomWardrobe? AuthoredGrooms = null)
{
    internal static WardrobeAppearance Empty { get; } = new();
    internal UnrealOutfitAsset? WornUnrealOutfit => UnrealOutfitRemoved ? null : UnrealOutfit;
    internal bool HasFacialFibers => Eyebrows is not null || Beard is not null || PeachFuzz is not null;
    internal bool HasFacePieces => Hair is not null || HasFacialFibers;
    internal bool HasHairBase => WardrobeSlots.Face.Any(slot => this[slot]?.HairBase is not null);
    internal bool HasClothTrim => Top?.TrimColor is not null || Bottom?.TrimColor is not null;
    internal bool IsEmpty => !HasFacePieces && Top is null && Bottom is null && UnrealOutfit is null && !UnrealOutfitRemoved &&
        AuthoredGrooms is null or { IsEmpty: true };
    internal bool IsValid => (Hair?.IsValid(WardrobeSlot.Hair) ?? true) && (Top?.IsValid(WardrobeSlot.Top) ?? true) &&
        (Bottom?.IsValid(WardrobeSlot.Bottom) ?? true) && (UnrealOutfit?.IsValid ?? true) && (!UnrealOutfitRemoved || UnrealOutfit is not null) &&
        (Eyebrows?.IsValid(WardrobeSlot.Eyebrows) ?? true) && (Beard?.IsValid(WardrobeSlot.Beard) ?? true) &&
        (PeachFuzz?.IsValid(WardrobeSlot.PeachFuzz) ?? true) && (AuthoredGrooms?.IsValid ?? true);

    internal WardrobeChoice? this[WardrobeSlot slot] => slot switch
    {
        WardrobeSlot.Hair => Hair, WardrobeSlot.Top => Top, WardrobeSlot.Bottom => Bottom,
        WardrobeSlot.Eyebrows => Eyebrows, WardrobeSlot.Beard => Beard, WardrobeSlot.PeachFuzz => PeachFuzz,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal WardrobeAppearance With(WardrobeSlot slot, WardrobeChoice? choice) => slot switch
    {
        WardrobeSlot.Hair => this with { Hair = choice }, WardrobeSlot.Top => this with { Top = choice },
        WardrobeSlot.Bottom => this with { Bottom = choice }, WardrobeSlot.Eyebrows => this with { Eyebrows = choice },
        WardrobeSlot.Beard => this with { Beard = choice }, WardrobeSlot.PeachFuzz => this with { PeachFuzz = choice },
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal void ValidateAssets(CancellationToken token)
    {
        if (!IsValid)
            throw new InvalidDataException("衣橱设置或服饰大小无效。");
        Hair?.Local?.Validate(token);
        Top?.Local?.Validate(token);
        Bottom?.Local?.Validate(token);
    }
}

internal sealed record HairOmbreAppearance(bool Enabled, Vector3 Color, float Shift, float Contrast, float Intensity)
{
    internal static HairOmbreAppearance Default { get; } = new(false, new(.57f, .24f, .075f), .5f, 0, 1);

    internal bool IsValid => SurfaceValues.Color(Color) && Shift is >= 0 and <= 1 &&
        Contrast is >= 0 and <= 1 && Intensity is >= 0 and <= 1;
}

internal enum HairHighlightVariation { Bold, Blended, Traditional, Thin }

internal sealed record HairHighlightsAppearance(bool Enabled, Vector3 Color, float Melanin, float Redness,
    float Blending, float Intensity, HairHighlightVariation Variation)
{
    internal static HairHighlightsAppearance Default { get; } = new(false, Vector3.One, .2819f, .25f, .5f, .5f, HairHighlightVariation.Bold);

    internal bool IsValid => SurfaceValues.Color(Color) && SurfaceValues.Unit(Melanin, Redness, Blending, Intensity) &&
        Variation is >= HairHighlightVariation.Bold and <= HairHighlightVariation.Thin;
}

internal sealed record HairBaseAppearance(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Melanin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Redness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Roughness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Whiteness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Lightness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3? DyeColor = null)
{
    internal const float DefaultMelanin = .16f, DefaultRedness = 0, DefaultRoughness = .37f, DefaultLightness = .5f;
    internal static HairBaseAppearance Empty { get; } = new();

    internal bool IsEmpty => Melanin is null && Redness is null && Roughness is null &&
        Whiteness is null && Lightness is null && DyeColor is null;

    internal bool IsValid => !IsEmpty && Melanin.HasValue == Redness.HasValue &&
        SurfaceValues.Unit(Melanin ?? 0, Redness ?? 0, Roughness ?? 0, Whiteness ?? 0, Lightness ?? 0) &&
        (DyeColor is null || SurfaceValues.Color(DyeColor.Value));

    internal Vector3 NaturalColor(Vector3 legacyColor) =>
        Melanin is { } melanin ? HairPigment.Mix(Vector3.One, melanin, Redness.GetValueOrDefault()) : legacyColor;

    internal Vector3 BaseColor(Vector3 legacyColor)
    {
        var dye = DyeColor ?? Vector3.One;
        return Melanin is { } melanin ? HairPigment.Mix(dye, melanin, Redness.GetValueOrDefault()) : ApplyDye(legacyColor, dye);
    }

    internal Vector3 GrayColor => ApplyDye(new Vector3(.16f + .72f * (Lightness ?? DefaultLightness)), DyeColor ?? Vector3.One);

    internal bool IsGray(float strandSeed) => Whiteness is { } amount && (amount == 1 || strandSeed < amount);

    private static Vector3 ApplyDye(Vector3 color, Vector3 dye) => dye == Vector3.One ? color :
        new(Combine(color.X, dye.X), Combine(color.Y, dye.Y), Combine(color.Z, dye.Z));

    private static float Combine(float color, float dye)
    {
        if (color <= 0 || dye <= 0)
            return 0;
        // Recover the legacy RGB absorption so a new dye can mix with arbitrary saved colors.
        float colorDepth = MathF.Log(color), dyeDepth = MathF.Log(dye);
        return MathF.Exp(-MathF.Sqrt(colorDepth * colorDepth + dyeDepth * dyeDepth));
    }
}

internal sealed record WardrobeChoice(string Style, Vector3 Color, float Fit, WardrobeLocalAsset? Local = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HairOmbreAppearance? Ombre = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealGroomAsset? Groom = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HairHighlightsAppearance? Highlights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HairBaseAppearance? HairBase = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3? TrimColor = null)
{
    internal bool IsValid(WardrobeSlot slot) => SurfaceValues.Colors(Color) && Fit is >= -1 and <= 1 &&
        (Ombre is null || slot == WardrobeSlot.Hair && Local is null && Ombre.IsValid) &&
        (Highlights is null || slot == WardrobeSlot.Hair && Local is null && Highlights.IsValid) &&
        (Groom is null || slot == WardrobeSlot.Hair && Groom.IsValid) &&
        (HairBase is null || !slot.UsesBody() && Local is null && HairBase.IsValid) &&
        (TrimColor is null || slot.UsesBody() && Local is null && SurfaceValues.Color(TrimColor.Value)) &&
        (Style == "local" ? !slot.IsFacialFiber() && Local?.ValidShape == true :
            Local is null && WardrobeCatalog.For(slot).Any(x => x.Id == Style));
}

internal sealed record WardrobeLocalAsset(string Name, Vertex[] Vertices, uint[] Indices)
{
    internal const int VertexLimit = 60_000, IndexLimit = 240_000;

    internal bool ValidShape => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 100 &&
        Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Vertices is { Length: >= 3 and <= VertexLimit } &&
        Indices is { Length: >= 3 and <= IndexLimit } && Indices.Length % 3 == 0;

    internal void Validate(CancellationToken token)
    {
        if (!ValidShape)
            throw new InvalidDataException("本地服饰需要三角网格，最多 6 万顶点和 8 万个三角面。");
        for (int i = 0; i < Vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var vertex = Vertices[i];
            if (!float.IsFinite(vertex.Position.LengthSquared()) || vertex.Position.LengthSquared() > 100 ||
                !float.IsFinite(vertex.Normal.LengthSquared()) || !SurfaceValues.Colors(vertex.Color))
                throw new InvalidDataException("本地服饰包含无效位置、法线或颜色。");
        }
        if (Indices.Any(index => index >= Vertices.Length))
            throw new InvalidDataException("本地服饰的网格索引越界。");
    }
}

internal sealed record WardrobePreset(string Id, string Name, string Description, Vector3 Color)
{
    internal WardrobeChoice Choice => new(Id, Color, 0);
}

internal static class WardrobeCatalog
{
    private static readonly WardrobePreset[] Hair =
    [
        new("crop", "短碎", "贴近头皮的短发", new(.075f, .040f, .024f)),
        new("sweep", "侧分", "顶部向一侧梳理", new(.15f, .069f, .031f)),
        new("bob", "波波短发", "两侧顺垂的圆形轮廓", new(.058f, .034f, .029f)),
        new("bun", "束发髻", "贴头梳理，后侧盘髻", new(.088f, .044f, .029f)),
        new("long-straight", "长直发", "自然披肩，发梢沿颈侧和后背垂落", new(.063f, .036f, .025f))
    ];
    private static readonly WardrobePreset[] Tops =
    [
        new("tee", "圆领短袖", "贴合肩、躯干与上臂", new(.14f, .32f, .52f)),
        new("tank", "无袖上衣", "保留肩部与手臂活动空间", new(.52f, .18f, .16f)),
        new("long-sleeve", "长袖上衣", "袖口延伸至手腕", new(.17f, .31f, .24f))
    ];
    private static readonly WardrobePreset[] Bottoms =
    [
        new("shorts", "短裤", "腰部至大腿中段", new(.18f, .21f, .27f)),
        new("pants", "长裤", "裤腿延伸至脚踝", new(.16f, .22f, .34f))
    ];
    private static readonly WardrobePreset[] Eyebrows =
    [
        new("natural", "自然眉", "顺眉弓方向生长，随眉部动作", new(.068f, .035f, .022f))
    ];
    private static readonly WardrobePreset[] Beard =
    [
        new("stubble", "短胡茬", "沿下颌和下巴分布，随张嘴动作", new(.064f, .044f, .034f))
    ];
    private static readonly WardrobePreset[] PeachFuzz =
    [
        new("fine", "细面颊毳毛", "沿两侧脸颊分布的短软毛", new(.50f, .33f, .22f))
    ];

    internal static WardrobePreset[] For(WardrobeSlot slot) => slot switch
    {
        WardrobeSlot.Hair => Hair, WardrobeSlot.Top => Tops, WardrobeSlot.Bottom => Bottoms,
        WardrobeSlot.Eyebrows => Eyebrows, WardrobeSlot.Beard => Beard, WardrobeSlot.PeachFuzz => PeachFuzz,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal static string Name(WardrobeSlot slot, WardrobeChoice choice) => choice.Local?.Name ??
        For(slot).Single(item => item.Id == choice.Style).Name;
}

internal sealed record WardrobeJoint(string Name, int Parent, float[] NeutralWorld, ulong LodMask = ulong.MaxValue);

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WardrobeWeights
{
    internal const int Count = 8;
    private fixed ushort joints[Count];
    private fixed float weights[Count];

    internal ushort Joint(int index) { fixed (ushort* data = joints) return data[index]; }
    internal float Weight(int index) { fixed (float* data = weights) return data[index]; }
    internal void Set(int index, ushort joint, float weight)
    {
        fixed (ushort* ids = joints)
        fixed (float* values = weights)
        {
            ids[index] = joint;
            values[index] = weight;
        }
    }
}

internal sealed record WardrobePiece(WardrobeSlot Slot, string Name, Vertex[] Vertices, uint[] Indices,
    WardrobeWeights[] Weights, WardrobeJoint[] Skeleton)
{
    internal HairColorSample[] HairColorSamples { get; init; } = [];
    internal WardrobeGroomStrand[] GroomStrands { get; init; } = [];
    internal float? FiberRoughness { get; init; }
}

internal readonly record struct WardrobeGroomStrand(Vector3[] Points, float[] Widths, Vector3 Color);

internal readonly record struct HairColorSample(float RootToTip, float Variation, float Shade,
    Vector4 HighlightMasks, float RootDistanceCm, float StrandSeed);

internal sealed record WardrobeLayer(WardrobePiece Piece, Matrix4x4[]? Palette);
