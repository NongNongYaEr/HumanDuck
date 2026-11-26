using System.Text.Json;

namespace HumanDuck;

internal sealed record PresetOrganization(string Category, string[] Tags, bool Favorite)
{
    internal static readonly PresetOrganization Empty = new("", [], false);

    internal static PresetOrganization FromInput(string category, string tags, bool favorite) => new(
        category.Trim(), tags.Split([',', '，', '、', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray(), favorite);

    internal bool Matches(string name, string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return terms.All(term => name.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            Category.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            Tags.Any(tag => tag.Contains(term, StringComparison.CurrentCultureIgnoreCase)));
    }
}

internal sealed partial class CharacterLibrary
{
    private sealed record IndexedPreset(long Length, DateTime Modified, LibraryCharacter Entry);

    private readonly object indexGate = new();
    private Dictionary<Guid, IndexedPreset> presetIndex = [];
    private string OrganizationPath => Path.Combine(directory, "PresetOrganization.json");
    internal string PresetPreviewCache => Path.Combine(directory, ".previews", "portraits-v1");

    internal Dictionary<Guid, PresetOrganization> ReadPresetOrganization()
    {
        FileStream file;
        try { file = File.Open(OrganizationPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        using (file)
        {
            var entries = JsonSerializer.Deserialize<Dictionary<Guid, PresetOrganization>>(file) ??
                throw new InvalidDataException("预设分类数据格式无效。");
            if (entries.Values.Any(item => item is null || item.Category is null || item.Tags is null ||
                item.Tags.Any(tag => string.IsNullOrWhiteSpace(tag))))
                throw new InvalidDataException("预设分类数据格式无效。");
            return entries;
        }
    }

    internal Dictionary<Guid, PresetOrganization> UpdatePresetOrganization(Guid id,
        Func<PresetOrganization, PresetOrganization> update)
    {
        Directory.CreateDirectory(directory);
        using var guard = File.Open(OrganizationPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var entries = ReadPresetOrganization();
        var next = update(entries.GetValueOrDefault(id, PresetOrganization.Empty));
        if (next.Category.Length == 0 && next.Tags.Length == 0 && !next.Favorite)
            entries.Remove(id);
        else
            entries[id] = next;
        string temporary = OrganizationPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entries);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, OrganizationPath, overwrite: true);
            return entries;
        }
        finally { DnaDocument.DeleteScratch(temporary); }
    }
}
