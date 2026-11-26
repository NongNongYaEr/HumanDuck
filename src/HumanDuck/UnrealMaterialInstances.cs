using System.Text.Json.Serialization;

namespace HumanDuck;

internal enum UnrealMaterialGroup { Skin, Face, Body }

internal sealed record UnrealMaterialInstances(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool InheritUiAndSource,
    [property: JsonRequired] IReadOnlyDictionary<string, string> Slots)
{
    internal static readonly (string Key, string Label, UnrealMaterialGroup Group)[] Definitions =
    [
        ("head_lod0", "面部皮肤 LOD 0", UnrealMaterialGroup.Skin),
        ("head_lod1", "面部皮肤 LOD 1", UnrealMaterialGroup.Skin),
        ("head_lod2", "面部皮肤 LOD 2", UnrealMaterialGroup.Skin),
        ("head_lod3", "面部皮肤 LOD 3", UnrealMaterialGroup.Skin),
        ("head_lod4", "面部皮肤 LOD 4", UnrealMaterialGroup.Skin),
        ("head_lod57", "面部皮肤 LOD 5–7", UnrealMaterialGroup.Skin),
        ("eye_left", "左眼", UnrealMaterialGroup.Face),
        ("eye_right", "右眼", UnrealMaterialGroup.Face),
        ("eye_shell", "眼球遮蔽层", UnrealMaterialGroup.Face),
        ("lacrimal_fluid", "泪线", UnrealMaterialGroup.Face),
        ("teeth", "牙齿和牙龈", UnrealMaterialGroup.Face),
        ("eyelashes", "睫毛 · 近景", UnrealMaterialGroup.Face),
        ("eyelashes_hi_lods", "睫毛 · 远景", UnrealMaterialGroup.Face),
        ("body", "身体皮肤", UnrealMaterialGroup.Body)
    ];

    internal bool IsValid => Slots is not null && Slots.Count <= Definitions.Length &&
        Slots.All(pair => Definitions.Any(definition => definition.Key == pair.Key) &&
            UnrealAssetReference.IsValid(pair.Value));

    internal bool IsDefault => !Enabled && !InheritUiAndSource && Slots.Count == 0;

    internal bool Matches(UnrealMaterialInstances? other) => other is not null && Enabled == other.Enabled &&
        InheritUiAndSource == other.InheritUiAndSource && Slots.Count == other.Slots.Count &&
        Slots.All(pair => other.Slots.TryGetValue(pair.Key, out string? path) && pair.Value == path);
}
