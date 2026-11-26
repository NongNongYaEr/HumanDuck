using System.Buffers.Binary;
using System.Text.Json;

namespace HumanDuck;

internal sealed record SkinMicroDetail(MaterialTexture Normal, float HeadTiling, float BodyTiling, float NormalStrength,
    MaterialTexture? Cavity = null)
{
    internal const int Size = 1024;
    private const string NormalFile = "Micro-normal.png";
    private static readonly Lazy<SkinMicroDetail?> Local = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Assets", "SkinMicroDetail")));

    internal static SkinMicroDetail? Current => Local.Value;

    private sealed record Index(string Schema, int Version, int Width, int Height, string NormalSha256,
        float HeadTiling, float BodyTiling, float NormalStrength);
    private sealed record CavityIndex(string Schema, int Version, string GraphSha256, string RulerSha256,
        string FallbackMaskPngSha256, string CavitySha256);

    internal static SkinMicroDetail? Load(string directory)
    {
        try
        {
            using var manifest = File.OpenRead(Path.Combine(directory, "index.json"));
            if (manifest.Length is < 16 or > 4096)
                return null;
            var index = JsonSerializer.Deserialize<Index>(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (index is not { Schema: "HumanDuck.StockSkinMicroDetail", Version: 1, Width: Size, Height: Size,
                NormalSha256.Length: 64, HeadTiling: >= 1 and <= 256, BodyTiling: >= 1 and <= 256, NormalStrength: > 0 and <= 1 })
                return null;

            var normal = LocalSkinPreviewPng.Read(directory, NormalFile, index.NormalSha256);
            return normal is null ? null : new(normal, index.HeadTiling, index.BodyTiling, index.NormalStrength,
                index is { HeadTiling: 44, BodyTiling: 70 } ? LoadCavity(directory) : null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static MaterialTexture? LoadCavity(string directory)
    {
        try
        {
            using var manifest = File.OpenRead(Path.Combine(directory, "cavity.json"));
            if (manifest.Length is < 16 or > 4096)
                return null;
            var index = JsonSerializer.Deserialize<CavityIndex>(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (index is not { Schema: "HumanDuck.StockSkinMicroCavity", Version: 1, CavitySha256.Length: 64 } ||
                !"404F7D8C7D87F26D00CE0A28CE19A824816B91CD01486E0644CD6C699B7AD712".Equals(index.GraphSha256, StringComparison.OrdinalIgnoreCase) ||
                !"AAF0F9FF9A4B4D2D2B4DD832B4EFD06B274BB87170CC77DD10364FBF4913E59D".Equals(index.RulerSha256, StringComparison.OrdinalIgnoreCase) ||
                !"C03F18E217BA40FADCDCB772D61C94E6324490212E88A01BDFAF7AD68A44E91C".Equals(index.FallbackMaskPngSha256, StringComparison.OrdinalIgnoreCase))
                return null;
            return LocalSkinPreviewPng.Read(directory, "Micro-cavity.png", index.CavitySha256);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

internal static class LocalSkinPreviewPng
{
    internal static MaterialTexture? Read(string directory, string name, string sha256)
    {
        const int size = SkinMicroDetail.Size;
        using var file = File.OpenRead(Path.Combine(directory, name));
        if (file.Length is < 33 or > 8 * 1024 * 1024)
            return null;
        var png = new byte[(int)file.Length];
        file.ReadExactly(png);
        if (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != size ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != size)
            return null;
        var texture = MaterialTexture.Decode(name, png, default);
        return texture is { Format: MaterialTextureFormat.Png, Width: size, Height: size } &&
            texture.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase) ? texture : null;
    }
}
