using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal static class WardrobeRecipeArchive
{
    internal const string FileName = "wardrobe.json";
    internal const int SizeLimit = 48 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };

    internal sealed record Encoded(byte[] Data, string Sha256);
    private sealed record Recipe([property: JsonRequired] int Version,
        [property: JsonRequired] WardrobeAppearance Appearance);

    internal static Encoded? Encode(WardrobeAppearance? appearance, CancellationToken token)
    {
        if (appearance is null || appearance.IsEmpty)
            return null;
        appearance.ValidateAssets(token);
        int version = Version(appearance);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Recipe(version, appearance), JsonOptions);
        if (data.Length > SizeLimit)
            throw new InvalidDataException("衣橱记录超出大小上限。");
        token.ThrowIfCancellationRequested();
        return new(data, Convert.ToHexString(SHA256.HashData(data)));
    }

    internal static void Write(ZipArchive archive, Encoded recipe, CancellationToken token)
    {
        using var input = new MemoryStream(recipe.Data, writable: false);
        using var output = archive.CreateEntry(FileName, CompressionLevel.Fastest).Open();
        FitProject.Copy(input, output, recipe.Data.Length, token);
    }

    internal static bool ValidEntry(ZipArchiveEntry? entry, string hash) => hash.Length == 64 &&
        hash.All(Uri.IsHexDigit) && entry is { Length: >= 2 and <= SizeLimit };

    internal static WardrobeAppearance Read(ZipArchiveEntry entry, string hash, CancellationToken token)
    {
        if (!ValidEntry(entry, hash))
            throw new InvalidDataException("衣橱记录的配置无效。");
        var data = new byte[(int)entry.Length];
        using var input = entry.Open();
        using var target = new MemoryStream(data, writable: true);
        FitProject.Copy(input, target, data.Length, token);
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("衣橱数据校验失败。");
        var recipe = JsonSerializer.Deserialize<Recipe>(data, JsonOptions);
        if (recipe is not { Appearance.IsEmpty: false } || recipe.Version != Version(recipe.Appearance))
            throw new InvalidDataException("衣橱版本或款式无效。");
        recipe.Appearance.ValidateAssets(token);
        return recipe.Appearance;
    }

    private static int Version(WardrobeAppearance appearance) => appearance.AuthoredGrooms is { IsEmpty: false } ? 15 :
        appearance.UnrealOutfitRemoved ? 14 :
        appearance.UnrealOutfit?.Palette is not null ? 13 :
        appearance.UnrealOutfit?.Fitting?.NormalizeSkinWeights is not null ? 12 :
        appearance.UnrealOutfit?.Fitting?.ResizeUVs is not null ? 11 :
        appearance.UnrealOutfit?.Fitting?.CustomRegionResizing is not null ? 10 :
        appearance.UnrealOutfit?.Fitting?.ClampSkinWeights is not null ? 9 :
        appearance.UnrealOutfit?.Fitting?.HammerSkinWeights is not null ? 8 :
        appearance.UnrealOutfit?.Fitting is not null ? 7 :
        appearance.UnrealOutfit?.PruneSkinWeights is not null ? 6 :
        appearance.HasClothTrim ? 5 :
        appearance.HasHairBase ? 4 : appearance.HasFacialFibers ? 3 :
        appearance.Hair?.Highlights is null ? 1 : 2;
}
