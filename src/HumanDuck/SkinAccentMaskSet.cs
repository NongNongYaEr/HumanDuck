using System.Text.Json;

namespace HumanDuck;

internal sealed record SkinAccentMaskSet(MaterialTexture First, MaterialTexture Second)
{
    private const string StockGraphSha256 = "A61EAC459D1E0F4AF8936B6E7B62BA0B3AB936345E2D73AAC05207AC1F764E11";
    private static readonly Lazy<SkinAccentMaskSet?> Local = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Assets", "SkinAccentMasks")));

    internal static SkinAccentMaskSet? Current => Local.Value;

    private sealed record Index(string Schema, int Version, string GraphSha256, string FirstSha256, string SecondSha256);

    internal static SkinAccentMaskSet? Load(string directory)
    {
        try
        {
            using var manifest = File.OpenRead(Path.Combine(directory, "index.json"));
            if (manifest.Length is < 16 or > 4096)
                return null;
            var index = JsonSerializer.Deserialize<Index>(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (index is not { Schema: "HumanDuck.StockSkinAccentMasks", Version: 1, FirstSha256.Length: 64, SecondSha256.Length: 64 } ||
                !StockGraphSha256.Equals(index.GraphSha256, StringComparison.OrdinalIgnoreCase))
                return null;
            var first = LocalSkinPreviewPng.Read(directory, "Accent-mask-1.png", index.FirstSha256);
            var second = LocalSkinPreviewPng.Read(directory, "Accent-mask-2.png", index.SecondSha256);
            return first is not null && second is not null ? new(first, second) : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
