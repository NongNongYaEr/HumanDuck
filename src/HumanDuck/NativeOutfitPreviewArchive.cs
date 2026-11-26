using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record NativeOutfitPreviewFitKey(
    [property: JsonRequired] string Outfit,
    [property: JsonRequired] string? SourceSize,
    [property: JsonRequired] string WardrobeItem,
    [property: JsonRequired] UnrealOutfitFitting GeometryFitting)
{
    // The controlled v1 producer baked the default fitter twice, with only ResizeUVs changed.
    internal static NativeOutfitPreviewFitKey? For(UnrealOutfitAsset? selection)
    {
        if (selection is not { IsValid: true, AuthoredCloth: false, Palette: { } palette })
            return null;
        var geometry = (selection.Fitting ?? new()) with { ResizeUVs = null, PruneSkinWeights = selection.PruneOverride };
        return new(selection.Asset, selection.SourceSize, palette.WardrobeItem, geometry);
    }

    internal bool IsValid => Outfit is not null && UnrealAssetReference.IsValid(Outfit) &&
        (SourceSize is null || UnrealOutfitAsset.IsValidSourceSize(SourceSize)) &&
        WardrobeItem is not null && UnrealAssetReference.IsValid(WardrobeItem) && GeometryFitting is { ResizeUVs: null };

    internal bool Matches(NativeOutfitPreviewFitKey? other) => other is not null &&
        Outfit.Equals(other.Outfit, StringComparison.OrdinalIgnoreCase) && SourceSize == other.SourceSize &&
        WardrobeItem.Equals(other.WardrobeItem, StringComparison.OrdinalIgnoreCase) && GeometryFitting == other.GeometryFitting;
}

internal sealed class NativeOutfitPreviewArchive
{
    internal const string FileName = "outfit-preview.v1.json";
    internal const int SizeLimit = NativeOutfitPreview.MaximumFileBytes;
    internal static readonly JsonSerializerOptions FittingJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Link(
        [property: JsonRequired] int Version,
        [property: JsonRequired] int Length,
        [property: JsonRequired] string Sha256,
        [property: JsonRequired] string HeadSha256,
        [property: JsonRequired] string BodySha256,
        [property: JsonRequired] NativeOutfitPreviewFitKey Fit);

    private readonly byte[] bytes;
    internal Link Descriptor { get; }
    internal NativeOutfitPreview Manifest { get; }
    internal string? AutomaticSize { get; }
    internal string FittedSize => Manifest.Cases.Span[0].SourceSize;

    private NativeOutfitPreviewArchive(byte[] bytes, Link link, NativeOutfitPreview manifest, string? automaticSize) =>
        (this.bytes, Descriptor, Manifest, AutomaticSize) = (bytes, link, manifest, automaticSize);

    internal static NativeOutfitPreviewArchive ReadGenerated(string path, NativeOutfitPreviewFitKey fit,
        string headHash, string bodyHash, CancellationToken token, bool? resizeUvs = null)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = ReadBytes(input, input.Length, token);
        using (var json = JsonDocument.Parse(bytes, new() { MaxDepth = 16 }))
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success))
                throw new InvalidDataException("UE 未返回有效的套装拟合报告。");
            if (success.ValueKind == JsonValueKind.False)
            {
                string? reason = Text(root, "error");
                throw new InvalidDataException(reason is { Length: > 0 and <= 2048 } ? reason : "本机 UE 未能拟合当前套装。");
            }
            if (success.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("UE 返回的套装预览与当前衣橱处方不一致。");
        }
        var manifest = NativeOutfitPreview.Read(bytes, token);
        var link = new Link(manifest.Version, bytes.Length, Hash(bytes), headHash, bodyHash, fit);
        var automaticSize = CheckPayload(link, manifest, bytes);
        if (manifest.Version != 2 || manifest.Cases.Span[0].Id != CaseId(resizeUvs))
            throw new InvalidDataException("UE 返回的套装预览未使用本次指定的 UV 设置。");
        return new(bytes, link, manifest, automaticSize);
    }

    internal static bool ValidEntry(ZipArchiveEntry? entry, Link link) =>
        link is { Version: 1 or 2, Length: >= 2 and <= SizeLimit, Fit.IsValid: true } &&
        ValidHash(link.Sha256) && ValidHash(link.HeadSha256) && ValidHash(link.BodySha256) &&
        entry is { FullName: FileName } && entry.Length == link.Length;

    internal static NativeOutfitPreviewArchive Read(ZipArchiveEntry entry, Link link, CancellationToken token)
    {
        if (!ValidEntry(entry, link))
            throw new InvalidDataException("人物库原生 Outfit 缓存的长度或索引无效。");
        using var input = entry.Open();
        var bytes = ReadBytes(input, link.Length, token);
        if (!Hash(bytes).Equals(link.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("人物库原生 Outfit 缓存的内容校验失败。");
        var manifest = NativeOutfitPreview.Read(bytes, token);
        return new(bytes, link, manifest, CheckPayload(link, manifest, bytes));
    }

    internal bool Matches(UnrealOutfitAsset? selection, string headSha256, string bodySha256) =>
        Descriptor.Fit.Matches(NativeOutfitPreviewFitKey.For(selection)) &&
        Descriptor.HeadSha256.Equals(headSha256, StringComparison.OrdinalIgnoreCase) &&
        Descriptor.BodySha256.Equals(bodySha256, StringComparison.OrdinalIgnoreCase);

    internal void Write(ZipArchive archive, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var output = archive.CreateEntry(FileName, CompressionLevel.Fastest).Open();
        FitProject.Copy(input, output, bytes.Length, token);
    }

    internal static NativeOutfitPreviewCaseId CaseId(bool? resizeUvs) => resizeUvs switch
    {
        true => NativeOutfitPreviewCaseId.On, false => NativeOutfitPreviewCaseId.Off, null => NativeOutfitPreviewCaseId.Default
    };

    private static string? CheckPayload(Link link, NativeOutfitPreview manifest, byte[] bytes)
    {
        var rows = manifest.Cases.ToArray();
        string? automaticSize = null;
        if (link.Version != manifest.Version)
            throw Mismatch();
        if (link.Version == 2)
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (!root.TryGetProperty("provenance", out var proof) || proof.ValueKind != JsonValueKind.Object ||
                !proof.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int number) || number != 2 || Text(proof, "source") != "HumanDuckOffline.FitOutfit" ||
                !link.Fit.WardrobeItem.Equals(Text(proof, "wardrobe_item"), StringComparison.OrdinalIgnoreCase) ||
                !ReadSize(proof, "source_size", out var requestedSize) || requestedSize != link.Fit.SourceSize ||
                !ReadSize(proof, "automatic_size", out automaticSize) ||
                !proof.TryGetProperty("fitting", out var fitting) || fitting.ValueKind != JsonValueKind.Object ||
                ReadFitting(fitting) is not { } options ||
                (options with { ResizeUVs = null }) != link.Fit.GeometryFitting || rows[0].Id != CaseId(options.ResizeUVs) ||
                (options.ResizeUVs is null ? rows.Length != 1 : rows.Any(row => row.Id == NativeOutfitPreviewCaseId.Default)))
                throw Mismatch();
        }
        else if (link.Fit.GeometryFitting != new UnrealOutfitFitting() || link.Fit.SourceSize is null ||
            !rows.Any(row => row.Id == NativeOutfitPreviewCaseId.Off) || !rows.Any(row => row.Id == NativeOutfitPreviewCaseId.On))
            throw Mismatch();

        string? fittedSize = link.Fit.SourceSize ?? automaticSize;
        if (fittedSize is null || rows.Any(row => !row.Outfit.Equals(link.Fit.Outfit, StringComparison.OrdinalIgnoreCase) ||
            row.SourceSize != fittedSize || !row.HeadSha256.Equals(link.HeadSha256, StringComparison.OrdinalIgnoreCase) ||
            !row.BodySha256.Equals(link.BodySha256, StringComparison.OrdinalIgnoreCase)))
            throw Mismatch();
        return automaticSize;
    }

    private static InvalidDataException Mismatch() =>
        new("原生 Outfit 缓存的源资产、尺码、拟合设置或头身绑定与索引不匹配。");

    private static UnrealOutfitFitting? ReadFitting(JsonElement value)
    {
        try { return value.Deserialize<UnrealOutfitFitting>(FittingJson); }
        catch (JsonException error) { throw new InvalidDataException("原生 Outfit 缓存包含无效的拟合设置。", error); }
    }

    private static string? Text(JsonElement node, string key) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadSize(JsonElement node, string key, out string? size)
    {
        size = null;
        if (!node.TryGetProperty(key, out var value))
            return false;
        if (value.ValueKind == JsonValueKind.Null)
            return true;
        return value.ValueKind == JsonValueKind.String && (size = value.GetString()) is not null && UnrealOutfitAsset.IsValidSourceSize(size);
    }

    private static byte[] ReadBytes(Stream input, long length, CancellationToken token)
    {
        if (length is < 2 or > SizeLimit)
            throw new InvalidDataException("原生 Outfit 缓存文件大小超出限制。");
        var bytes = new byte[(int)length];
        using var target = new MemoryStream(bytes, writable: true);
        FitProject.Copy(input, target, length, token);
        return bytes;
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
