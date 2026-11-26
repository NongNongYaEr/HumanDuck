using System.Numerics;
using System.Text.Json.Serialization;

namespace HumanDuck;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UnrealOutfitPalette(string WardrobeItem, UnrealOutfitColor[] Colors)
{
    internal const int ColorLimit = 64;
    internal bool IsValid => UnrealAssetReference.IsValid(WardrobeItem) &&
        Colors is { Length: > 0 and <= ColorLimit } && Colors.All(row => row is { IsValid: true }) &&
        Colors.Select(row => row.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Colors.Length &&
        Colors.Select(row => row.Slot + "\0" + row.Parameter).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Colors.Length;

    internal UnrealOutfitPalette WithColor(string id, Vector4? value)
    {
        int index = Array.FindIndex(Colors, color => color.Id == id);
        if (index < 0 || Colors[index].Override == value)
            return this;
        var next = (UnrealOutfitColor[])Colors.Clone();
        next[index] = next[index] with { Override = value };
        return this with { Colors = next };
    }

    internal UnrealOutfitPalette KeepOverrides(UnrealOutfitPalette? previous)
    {
        if (previous is null || !WardrobeItem.Equals(previous.WardrobeItem, StringComparison.OrdinalIgnoreCase))
            return this;
        var colors = Colors.Select(row => row with
        {
            Override = previous.Colors.FirstOrDefault(prior => row.Matches(prior))?.Override
        }).ToArray();
        return colors.SequenceEqual(previous.Colors) ? previous : this with { Colors = colors };
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UnrealOutfitColor(string Id, string Slot, string Parameter, string Label, Vector4 Default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector4? Override = null)
{
    internal bool IsValid => Key(Id) && Key(Slot) && Key(Parameter) && Key(Label) &&
        ValidColor(Default) && (Override is null || ValidColor(Override.Value));

    internal bool Matches(UnrealOutfitColor other) => Id.Equals(other.Id, StringComparison.OrdinalIgnoreCase) &&
        Slot.Equals(other.Slot, StringComparison.OrdinalIgnoreCase) && Parameter.Equals(other.Parameter, StringComparison.OrdinalIgnoreCase);

    private static bool Key(string? name) => name is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(name) &&
        !name.Equals("None", StringComparison.OrdinalIgnoreCase) && !name.Any(char.IsControl);

    private static bool ValidColor(Vector4 value) => value.X is >= 0 and <= 65504 && value.Y is >= 0 and <= 65504 &&
        value.Z is >= 0 and <= 65504 && value.W is >= 0 and <= 1;
}
