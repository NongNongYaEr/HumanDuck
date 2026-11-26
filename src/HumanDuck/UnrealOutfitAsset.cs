using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record UnrealOutfitAsset(string Asset, string? SourceSize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AuthoredCloth = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PruneSkinWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealOutfitFitting? Fitting = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealOutfitPalette? Palette = null)
{
    internal const string LocalDefaultGarment = "/MetaHumanCharacter/Optional/Clothing/OA_DefaultGarment.OA_DefaultGarment";
    internal const int MaximumSourceSizeLength = 64;
    internal bool IsValid => UnrealAssetReference.IsValid(Asset) &&
        (SourceSize is null || (!AuthoredCloth && IsValidSourceSize(SourceSize))) &&
        (Fitting is null || PruneSkinWeights is null && (Fitting.RelaxSkinWeights.HasValue ||
            Fitting.HammerSkinWeights.HasValue || Fitting.ClampSkinWeights.HasValue || Fitting.CustomRegionResizing.HasValue ||
            Fitting.ResizeUVs.HasValue || Fitting.NormalizeSkinWeights.HasValue)) &&
        (Palette is null || !AuthoredCloth && Palette.IsValid) &&
        (!AuthoredCloth || PruneSkinWeights is null && Fitting is null);
    internal bool? PruneOverride => Fitting?.PruneSkinWeights ?? PruneSkinWeights;

    internal static bool IsValidSourceSize(string size)
    {
        if (size.Length is 0 or > MaximumSourceSizeLength || size != size.Trim() ||
            size.Equals("None", StringComparison.OrdinalIgnoreCase) || size.AsSpan().IndexOfAny('/', '\\', ':') >= 0)
            return false;
        var remaining = size.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out int consumed) != OperationStatus.Done ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            remaining = remaining[consumed..];
        }
        return true;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UnrealOutfitFitting(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PruneSkinWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RelaxSkinWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HammerSkinWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ClampSkinWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CustomRegionResizing = null,
    [property: JsonPropertyName("resize_uvs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ResizeUVs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NormalizeSkinWeights = null);
