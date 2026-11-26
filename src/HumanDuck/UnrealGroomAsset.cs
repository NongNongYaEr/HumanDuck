using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record UnrealGroomAsset(string Groom, string? SourceMesh = null, int MatchingSection = 0)
{
    internal const string LocalLongStraight =
        "/MetaHumanCharacter/Optional/Grooms/GroomAssets/Hair/Hair_L_Straight/Hair_L_Straight.Hair_L_Straight";
    internal const string LocalLongStraightBinding =
        "/MetaHumanCharacter/Optional/Grooms/Bindings/Hair/Hair_L_Straight_Binding.Hair_L_Straight_Binding";
    internal const string LocalGroomSourceHead =
        "/MetaHumanCharacter/Optional/Grooms/GroomMesh/SKM_Groom_Head_Legacy01.SKM_Groom_Head_Legacy01";
    internal const int MaximumSection = 63;
    internal bool IsValid => UnrealAssetReference.IsValid(Groom) &&
        (SourceMesh is null || UnrealAssetReference.IsValid(SourceMesh)) && MatchingSection is >= 0 and <= MaximumSection;
}

internal enum AuthoredGroomSlot { Hair = 1, Eyebrows, Eyelashes, Beard, PeachFuzz, Mustache }

internal static class AuthoredGroomSlots
{
    internal static string Label(this AuthoredGroomSlot slot) => slot switch
    {
        AuthoredGroomSlot.Hair => "头发", AuthoredGroomSlot.Eyebrows => "眉毛",
        AuthoredGroomSlot.Eyelashes => "睫毛", AuthoredGroomSlot.Beard => "胡须",
        AuthoredGroomSlot.PeachFuzz => "毳毛", AuthoredGroomSlot.Mustache => "上唇须",
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}

internal sealed record UnrealAuthoredGroom(string Groom,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceMesh = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MatchingSection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Binding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?[]? Materials = null)
{
    internal bool IsValid => UnrealAssetReference.IsValid(Groom) &&
        (SourceMesh is null || UnrealAssetReference.IsValid(SourceMesh)) &&
        (Binding is null || UnrealAssetReference.IsValid(Binding)) &&
        MatchingSection is null or >= 0 and <= UnrealGroomAsset.MaximumSection &&
        (Materials is null || Materials.Length is >= 1 and <= 32 &&
            Materials.All(path => path is null || UnrealAssetReference.IsValid(path)));
}

internal sealed record AuthoredGroomWardrobe(UnrealAuthoredGroom? Hair = null, UnrealAuthoredGroom? Eyebrows = null,
    UnrealAuthoredGroom? Eyelashes = null, UnrealAuthoredGroom? Beard = null, UnrealAuthoredGroom? PeachFuzz = null,
    UnrealAuthoredGroom? Mustache = null)
{
    internal static AuthoredGroomWardrobe Empty { get; } = new();
    internal bool IsEmpty => !Items().Any();
    internal bool IsValid => Items().All(item => item.Link.IsValid);

    internal IEnumerable<(AuthoredGroomSlot Slot, UnrealAuthoredGroom Link)> Items()
    {
        foreach (var slot in Enum.GetValues<AuthoredGroomSlot>())
            if (this[slot] is { } link)
                yield return (slot, link);
    }

    internal UnrealAuthoredGroom? this[AuthoredGroomSlot slot] => slot switch
    {
        AuthoredGroomSlot.Hair => Hair, AuthoredGroomSlot.Eyebrows => Eyebrows,
        AuthoredGroomSlot.Eyelashes => Eyelashes, AuthoredGroomSlot.Beard => Beard,
        AuthoredGroomSlot.PeachFuzz => PeachFuzz, AuthoredGroomSlot.Mustache => Mustache,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal bool Replaces(WardrobeSlot slot) => slot switch
    {
        WardrobeSlot.Hair => Hair is not null, WardrobeSlot.Eyebrows => Eyebrows is not null,
        WardrobeSlot.Beard => Beard is not null, WardrobeSlot.PeachFuzz => PeachFuzz is not null,
        _ => false
    };

    internal AuthoredGroomWardrobe With(AuthoredGroomSlot slot, UnrealAuthoredGroom? link) => slot switch
    {
        AuthoredGroomSlot.Hair => this with { Hair = link }, AuthoredGroomSlot.Eyebrows => this with { Eyebrows = link },
        AuthoredGroomSlot.Eyelashes => this with { Eyelashes = link }, AuthoredGroomSlot.Beard => this with { Beard = link },
        AuthoredGroomSlot.PeachFuzz => this with { PeachFuzz = link }, AuthoredGroomSlot.Mustache => this with { Mustache = link },
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}

internal static class UnrealAssetReference
{
    private static readonly Regex ObjectPath = new(@"\A/[\p{L}\p{N}_-]+(?:/[\p{L}\p{N}_-]+)+\.[\p{L}\p{N}_-]+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? Normalize(string text)
    {
        var path = text.Trim();
        // Content Browser's Copy Reference can prefix the object path with its class name.
        int quote = path.IndexOf('\'');
        if (quote >= 0 && path.EndsWith('\'') && path.Length > quote + 2)
            path = path[(quote + 1)..^1];
        return IsValid(path) ? path : null;
    }

    internal static bool IsValid(string? path) => path is { Length: > 0 and <= 512 } && ObjectPath.IsMatch(path);
}
