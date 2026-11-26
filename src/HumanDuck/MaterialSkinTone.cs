using System.Numerics;
using System.Runtime.CompilerServices;

namespace HumanDuck;

internal static class MaterialSkinTone
{
    private sealed record Calibration(Vector3? Color);
    private static readonly ConditionalWeakTable<MaterialTexture, Calibration> Calibrations = new();

    internal static (Vector3? Target, Vector3? Source) Read(SkinAppearance? skin, MaterialOverrides? maps)
    {
        if (skin is not { CalibratedTone: true } || skin.CreatorTargetTone is not { } target)
            return default;

        var source = Reference(maps);
        return source.HasValue ? (target, source) : default;
    }

    internal static bool HasReference(MaterialOverrides? maps) => Reference(maps).HasValue;

    internal static Vector3 PreviewGain(SkinAppearance? skin, MaterialOverrides? maps)
    {
        if (Read(skin, maps) is ({ } target, { } source))
        {
            // Match FHumanDuckSurfaceAppearance's single calibrated gain across the neck seam.
            return Vector3.Clamp(target / Vector3.Max(source, new(.015f)), new(.10f), new(8f));
        }
        return skin?.ToneMultiplier ?? Vector3.One;
    }

    private static readonly float[] LinearChannels = Enumerable.Range(0, 256).Select(i => Linear((byte)i)).ToArray();

    internal static Vector3 SampleBaseColor(MaterialTexture texture, Vector2 uv)
    {
        float x = Math.Clamp(uv.X * texture.Width - .5f, 0, texture.Width - 1);
        float y = Math.Clamp((1 - uv.Y) * texture.Height - .5f, 0, texture.Height - 1);
        int left = (int)x, top = (int)y;
        int right = Math.Min(left + 1, texture.Width - 1), bottom = Math.Min(top + 1, texture.Height - 1);
        return Vector3.Lerp(Vector3.Lerp(Pixel(left, top), Pixel(right, top), x - left),
            Vector3.Lerp(Pixel(left, bottom), Pixel(right, bottom), x - left), y - top);

        Vector3 Pixel(int column, int row)
        {
            return LinearPixel(texture, column, row);
        }
    }

    internal static Vector3 LinearPixel(MaterialTexture texture, int x, int y)
    {
        int i = (y * texture.Width + x) * 4;
        var rgba = texture.Rgba;
        return new(LinearChannels[rgba[i]], LinearChannels[rgba[i + 1]], LinearChannels[rgba[i + 2]]);
    }

    internal static Vector3? Reference(MaterialOverrides? maps)
    {
        // Use one reference for both materials to retain the relationship across the neck seam.
        if (maps is not { Enabled: true } || (maps.Face?.BaseColor ?? maps.Body?.BaseColor) is not { } texture)
            return null;
        return Calibrations.GetValue(texture, static map => new(Estimate(map))).Color;
    }

    private static Vector3? Estimate(MaterialTexture texture)
    {
        var pixels = texture.Rgba;
        Span<int> red = stackalloc int[256], green = stackalloc int[256], blue = stackalloc int[256];
        red.Clear();
        green.Clear();
        blue.Clear();
        int count = 0;
        int stride = Math.Max(1, texture.Width * texture.Height / 18000);
        for (int i = 0; i < pixels.Length; i += stride * 4)
        {
            int r = pixels[i], g = pixels[i + 1], b = pixels[i + 2];
            // Skip padding and colors outside the skin range, such as the mouth cavity and eye area.
            if (pixels[i + 3] < 192 || r < 18 || g < 6 || b < 3 || r < g || r < b || r - g > 140)
                continue;
            red[r]++;
            green[g]++;
            blue[b]++;
            count++;
        }
        if (count < 48)
            return null;
        return new(Linear(Median(red, count)), Linear(Median(green, count)), Linear(Median(blue, count)));
    }

    private static byte Median(ReadOnlySpan<int> histogram, int count)
    {
        int remaining = (count + 1) / 2;
        for (int index = 0; index < histogram.Length; index++)
        {
            remaining -= histogram[index];
            if (remaining <= 0)
                return (byte)index;
        }
        return byte.MaxValue;
    }

    private static float Linear(byte value)
    {
        float srgb = value / 255f;
        return srgb <= .04045f ? srgb / 12.92f : MathF.Pow((srgb + .055f) / 1.055f, 2.4f);
    }
}
