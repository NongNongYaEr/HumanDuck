using System.Numerics;

namespace HumanDuck;

internal static class CreatorSkinTonePalette
{
    private const int Columns = 257;
    private static readonly Lazy<Vector3[]?> Colors = new(Load);
    internal static bool IsAvailable => Colors.Value is not null;

    internal static Vector3? Sample(float lightness, float warmth)
    {
        if (Colors.Value is not { } colors)
            return null;

        // The saved controls increase to light and warm; Creator's raw UVs increase to dark and cool.
        float column = (1 - Math.Clamp(lightness, 0, 1)) * (Columns - 1);
        float coolness = 1 - Math.Clamp(warmth, 0, 1);
        int first = (int)column;
        int second = Math.Min(first + 1, Columns - 1);
        var srgb = Vector3.Lerp(Vector3.Lerp(colors[first * 2], colors[first * 2 + 1], coolness),
            Vector3.Lerp(colors[second * 2], colors[second * 2 + 1], coolness), column - first);
        return new(Linear(srgb.X), Linear(srgb.Y), Linear(srgb.Z));
    }

    private static float Linear(float encoded)
    {
        encoded = Math.Clamp(encoded, 0, 1);
        return encoded <= .04045f ? encoded / 12.92f : MathF.Pow((encoded + .055f) / 1.055f, 2.4f);
    }

    private static Vector3[]? Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorSkinTone", "swatch.bin");
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length != 8 + Columns * 2 * 3 * sizeof(float) ||
                reader.ReadUInt32() != 0x43534448 || reader.ReadUInt32() != 1) // HDSC
                return null;
            var colors = new Vector3[Columns * 2];
            for (int index = 0; index < colors.Length; index++)
            {
                var color = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                if (!SurfaceValues.Color(color))
                    return null;
                colors[index] = color;
            }
            return colors;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
