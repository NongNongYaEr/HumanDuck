using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

[Flags]
internal enum MakeupParts { None = 0, Foundation = 1, Eyes = 2, Lashes = 4, Blush = 8, Lips = 16, All = 31 }

internal sealed record PresetLashes(LashStyle Style, bool Enabled, Vector3 Dye, float Roughness, float Melanin, float Redness)
{
    internal MouthAppearance Apply(MouthAppearance target) => target with
    {
        LashStyleOverride = true, LashStyle = Style, LashesEnabled = Enabled, LashDyeColor = Dye,
        LashRoughness = Roughness, LashMelanin = Melanin, LashRedness = Redness
    };
}

internal sealed record PersonalMakeupPreset(int Version, Guid Id, string Name, DateTimeOffset Created, bool Favorite,
    MakeupLayer? Foundation, MakeupLayer? Eyes, PresetLashes? Lashes, MakeupLayer? Blush, MakeupLayer? Lips)
{
    internal static readonly (MakeupParts Part, string Title)[] Layers =
        [(MakeupParts.Foundation, "粉底"), (MakeupParts.Eyes, "眼妆"), (MakeupParts.Lashes, "睫毛"),
         (MakeupParts.Blush, "腮红"), (MakeupParts.Lips, "唇妆")];

    internal MakeupParts Parts => (Foundation is null ? 0 : MakeupParts.Foundation) |
        (Eyes is null ? 0 : MakeupParts.Eyes) | (Lashes is null ? 0 : MakeupParts.Lashes) |
        (Blush is null ? 0 : MakeupParts.Blush) | (Lips is null ? 0 : MakeupParts.Lips);
    internal string LayerNames => string.Join(" · ", Layers.Where(layer => Parts.HasFlag(layer.Part)).Select(layer => layer.Title));
    internal bool Valid => Version == 1 && Id != Guid.Empty && !string.IsNullOrWhiteSpace(Name) &&
        Name.Length <= 60 && !Name.Any(char.IsControl) && Parts != MakeupParts.None &&
        Foundation?.IsValid(1) != false && Eyes?.IsValid(8) != false && Blush?.IsValid(4) != false &&
        Lips?.IsValid(3) != false && Lashes?.Apply(MouthAppearance.Default).IsValid != false;

    internal static PersonalMakeupPreset Capture(string name, MaterialEditLook look, LashStyle authored, MakeupParts parts)
    {
        var m = look.Surface.Makeup ?? MakeupAppearance.Default;
        var lash = look.Mouth;
        var style = !lash.LashStyleOverride && authored != LashStyle.None ? authored : lash.LashStyle;
        var preset = new PersonalMakeupPreset(1, Guid.NewGuid(), name.Trim(), DateTimeOffset.UtcNow, false,
            parts.HasFlag(MakeupParts.Foundation) ? m.Foundation : null,
            parts.HasFlag(MakeupParts.Eyes) ? m.Eyes : null,
            parts.HasFlag(MakeupParts.Lashes) ? new(style, lash.LashesEnabled, lash.LashDyeColor, lash.LashRoughness,
                lash.LashMelanin, lash.LashRedness) : null,
            parts.HasFlag(MakeupParts.Blush) ? m.Blush : null, parts.HasFlag(MakeupParts.Lips) ? m.Lips : null);
        if (!preset.Valid || (parts & ~MakeupParts.All) != 0)
            throw new InvalidDataException("请填写妆容名称，并至少选择一个有效图层。");
        return preset;
    }

    internal MaterialEditLook Apply(MaterialEditLook target)
    {
        var current = target.Surface.Makeup ?? MakeupAppearance.Default;
        var merged = current with { Foundation = Foundation ?? current.Foundation, Eyes = Eyes ?? current.Eyes,
            Blush = Blush ?? current.Blush, Lips = Lips ?? current.Lips };
        return new(merged == current ? target.Surface : target.Surface with { Makeup = merged },
            Lashes?.Apply(target.Mouth) ?? target.Mouth, target.Maps);
    }
}

internal sealed partial class CharacterLibrary
{
    internal PersonalMakeupLibrary MakeupPresets => new(Path.Combine(directory, "MakeupPresets"));
}

internal sealed class PersonalMakeupLibrary(string directory)
{
    private static readonly JsonSerializerOptions Options = new()
        { IncludeFields = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal IReadOnlyList<PersonalMakeupPreset> Read(out int skipped)
    {
        skipped = 0;
        var presets = new List<PersonalMakeupPreset>();
        if (Directory.Exists(directory))
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
                try
                {
                    if (new FileInfo(file).Length > 64 * 1024)
                        throw new InvalidDataException();
                    var preset = JsonSerializer.Deserialize<PersonalMakeupPreset>(File.ReadAllBytes(file), Options);
                    if (preset?.Valid != true || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) || id != preset.Id)
                        throw new InvalidDataException();
                    presets.Add(preset);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                { skipped++; }
        return presets.OrderByDescending(p => p.Created).ThenBy(p => p.Id).ToArray();
    }

    internal void Save(PersonalMakeupPreset preset) => Write(preset, replace: false);
    internal void SetFavorite(PersonalMakeupPreset preset, bool favorite) => Write(preset with { Favorite = favorite }, replace: true);

    private void Write(PersonalMakeupPreset preset, bool replace)
    {
        if (!preset.Valid)
            throw new InvalidDataException("这份妆容预设的数据无效。");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, preset.Id.ToString("N") + ".json");
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(preset, Options));
            if (replace) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }
}
