using System.Text.Json;

namespace HumanDuck;

internal sealed record BodyRangePreferences(bool ScaleByHeight = true, bool Unlocked = false, decimal Multiplier = 2.5m)
{
    internal const decimal MinimumMultiplier = 1m;
    internal const decimal MaximumMultiplier = 5m;
    internal static string DefaultPath => Path.Combine(WorkspacePaths.UserData, "body-range-preferences.json");

    internal static BodyRangePreferences Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length <= 4096 && JsonSerializer.Deserialize<BodyRangePreferences>(File.ReadAllText(path)) is { } saved &&
                saved.Multiplier is >= MinimumMultiplier and <= MaximumMultiplier)
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal void Save(string path)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal BodyMeasurementInterval Track(BodyMeasurementInterval interval)
    {
        if (!Unlocked)
            return interval;
        float middle = (interval.Minimum + interval.Maximum) * .5f;
        float half = (interval.Maximum - interval.Minimum) * .5f * (float)Multiplier;
        return new(middle - half, middle + half);
    }
}
