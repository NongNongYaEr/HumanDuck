using System.Numerics;

namespace HumanDuck;

internal static class HairHighlightMask
{
    private const int Size = 1024;
    private static readonly Lazy<byte[]?> LocalAtlas = new(LoadLocalAtlas);
    private static readonly float[] LinearLevels = Enumerable.Range(0, 256).Select(value =>
    {
        float srgb = value / 255f;
        return srgb <= .04045f ? srgb / 12.92f : MathF.Pow((srgb + .055f) / 1.055f, 2.4f);
    }).ToArray();

    internal static Vector4 ForRoot(float angle, float depth)
    {
        if (LocalAtlas.Value is { } pixels)
        {
            // Stock root U wraps at the back of the scalp. Root V increases toward the crown,
            // while the imported texture rows run downwards. The proxy uses its own scalp chart.
            float u = .5f + angle / MathF.Tau;
            u -= MathF.Floor(u);
            float v = .31f - .28f * MathF.Cos(1.95f * depth);
            return new(Sample(pixels, u, v, 3), Sample(pixels, u, v, 2),
                Sample(pixels, u, v, 1), Sample(pixels, u, v, 0));
        }

        // Smooth repeated bundles follow the comb direction and do not depend on pose or fit.
        float shift = depth * .9f;
        return new(Band(angle * 7 + shift, .52f), .27f + .68f * Band(angle * 9 - shift + .4f, .39f),
            .86f * Band(angle * 11 + shift + .8f, .66f), .77f * Band(angle * 17 - shift + 1.1f, .82f));
    }

    private static float Band(float phase, float threshold)
    {
        float value = Math.Clamp((.5f + .5f * MathF.Cos(phase) - threshold) / (1 - threshold), 0, 1);
        return value * value * (3 - 2 * value);
    }

    private static float Sample(byte[] pixels, float u, float v, int quadrant)
    {
        const int half = Size / 2;
        int left = (quadrant % 2) * half, top = (quadrant / 2) * half;
        float x = Math.Clamp(u * half - .5f, 0, half - 1), y = Math.Clamp(v * half - .5f, 0, half - 1);
        int ix = (int)x, iy = (int)y;
        int right = Math.Min(ix + 1, half - 1), bottom = Math.Min(iy + 1, half - 1);
        float a = Interpolate(LinearLevels[pixels[(top + iy) * Size + left + ix]],
            LinearLevels[pixels[(top + iy) * Size + left + right]], x - ix);
        float b = Interpolate(LinearLevels[pixels[(top + bottom) * Size + left + ix]],
            LinearLevels[pixels[(top + bottom) * Size + left + right]], x - ix);
        return Interpolate(a, b, y - iy);

        static float Interpolate(float from, float to, float fraction) => from + (to - from) * fraction;
    }

    private static byte[]? LoadLocalAtlas()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "HairHighlights", "HighlightMask_medium.png");
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 33 or > 4 * 1024 * 1024)
                return null;
            var png = new byte[(int)file.Length];
            file.ReadExactly(png);
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != Size ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != Size)
                return null;
            var texture = MaterialTexture.Decode(Path.GetFileName(path), png, default);
            if (texture is not { Format: MaterialTextureFormat.Png, Width: Size, Height: Size })
                return null;
            var pixels = new byte[Size * Size];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = texture.Rgba[i * 4];
            return pixels;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
