using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal static class MaterialTextureArchive
{
    internal const string FileName = "material_textures.json";
    private const int ImageLimit = MaterialTexture.FileLimit;
    private const long DecodedLimit = MaterialOverrides.DecodedLimit;
    private const int ManifestLimit = 8 * 1024;
    private const int DimensionLimit = MaterialTexture.DimensionLimit;
    internal const long SizeLimit = (long)MaterialOverrides.SlotCount * ImageLimit + ManifestLimit;
    private static readonly Dictionary<string, (MaterialTextureRegion Region, MaterialTextureKind Kind)> Slots =
        MaterialOverrides.Slots.ToDictionary(slot => slot.Name, slot => (slot.Region, slot.Kind), StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal sealed record Item([property: JsonRequired] string Slot, [property: JsonRequired] string File,
        [property: JsonRequired] string Name, [property: JsonRequired] string Sha256,
        [property: JsonRequired] int Width, [property: JsonRequired] int Height,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MaterialCavityEncoding? CavityEncoding = null);
    internal sealed record Index([property: JsonRequired] int Version, [property: JsonRequired] bool Enabled,
        [property: JsonRequired] Item[] Items,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ExpressionEnabled = null)
    {
        internal IEnumerable<string> Files => Items.Select(item => item.File).Prepend(FileName);
    }

    internal static string? Write(ZipArchive archive, MaterialOverrides? appearance, CancellationToken token)
    {
        if (appearance is null || appearance.IsEmpty)
            return null;
        var items = new List<Item>();
        foreach (var (slot, region, kind) in MaterialOverrides.Slots)
        {
            if (appearance.Get(region, kind) is not { } image)
                continue;
            string file = EntryName(slot, image.Format);
            if (image.Encoded.Length is < 16 or > ImageLimit ||
                !Hash(image.Encoded, token).Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"本地贴图数据校验失败：{image.FileName}。");
            items.Add(new(slot, file, image.FileName, image.Sha256, image.Width, image.Height,
                image.CavityEncoding == MaterialCavityEncoding.Visibility ? null : image.CavityEncoding));
        }
        ValidateItems([.. items]);
        int version = IndexVersion(appearance.HasCavity, appearance.HasExpression, items.Any(item => item.CavityEncoding.HasValue));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Index(version, appearance.Enabled, [.. items],
            appearance.HasExpression ? appearance.ExpressionEnabled : null), JsonOptions);
        if (bytes.Length > ManifestLimit)
            throw new InvalidDataException("本地贴图配置超出大小上限。");
        WriteEntry(FileName, bytes);
        foreach (var item in items)
        {
            var (region, kind) = Slots[item.Slot];
            WriteEntry(item.File, appearance.Get(region, kind)!.Encoded);
        }
        return Hash(bytes, token);

        void WriteEntry(string name, byte[] data)
        {
            using var input = new MemoryStream(data, writable: false);
            using var output = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
            FitProject.Copy(input, output, data.Length, token);
        }
    }

    internal static Index? ReadIndex(ZipArchive archive, string? hash, CancellationToken token)
    {
        if (hash is null)
            return null;
        if (!IsHash(hash))
            throw new InvalidDataException("本地贴图配置校验值无效。");
        byte[] bytes = ReadEntry(archive, FileName, ManifestLimit, token);
        if (!Hash(bytes, token).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("本地贴图配置校验失败。");
        var index = JsonSerializer.Deserialize<Index>(bytes, JsonOptions);
        if (index is not { Version: 1 or 2 or 3 or 4, Items.Length: > 0 and <= MaterialOverrides.SlotCount })
            throw new InvalidDataException("本地贴图配置版本无效。");
        ValidateItems(index.Items);
        bool hasExpression = index.Items.Any(item => Slots[item.Slot].Region == MaterialTextureRegion.FaceExpression);
        bool hasCavity = index.Items.Any(item => Slots[item.Slot].Kind == MaterialTextureKind.Cavity);
        bool hasPackedCavity = index.Items.Any(item => item.CavityEncoding.HasValue);
        if (index.Version != IndexVersion(hasCavity, hasExpression, hasPackedCavity) || index.ExpressionEnabled.HasValue != hasExpression)
            throw new InvalidDataException("本地贴图配置版本或启用状态无效。");
        foreach (var item in index.Items)
            Require(archive, item.File, 16, ImageLimit);
        return index;
    }

    internal static MaterialOverrides? Read(ZipArchive archive, Index? index, CancellationToken token)
    {
        if (index is null)
            return null;
        var result = new MaterialOverrides(Enabled: index.Enabled, ExpressionEnabled: index.ExpressionEnabled ?? true);
        foreach (var item in index.Items)
        {
            byte[] data = ReadEntry(archive, item.File, ImageLimit, token);
            if (!Hash(data, token).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"本地贴图数据校验失败：{item.Name}。");
            var image = MaterialTexture.Decode(item.Name, data, token, item.CavityEncoding ?? MaterialCavityEncoding.Visibility);
            if (image.Width != item.Width || image.Height != item.Height || EntryName(item.Slot, image.Format) != item.File)
                throw new InvalidDataException($"本地贴图的格式或尺寸与记录不一致：{item.Name}。");
            var (region, kind) = Slots[item.Slot];
            result = result.With(region, kind, image);
        }
        return result;
    }

    private static void ValidateItems(Item[] items)
    {
        if (items.Length is < 1 or > MaterialOverrides.SlotCount || items.Any(item => item?.Slot is null || !Slots.ContainsKey(item.Slot) ||
                (item.CavityEncoding.HasValue && (item.CavityEncoding != MaterialCavityEncoding.CreatorPacked ||
                    Slots[item.Slot].Kind != MaterialTextureKind.Cavity)) ||
                (item.File != EntryName(item.Slot, MaterialTextureFormat.Png) && item.File != EntryName(item.Slot, MaterialTextureFormat.Jpeg)) ||
                string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 180 ||
                item.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !IsHash(item.Sha256) ||
                item.Width is < 1 or > DimensionLimit || item.Height is < 1 or > DimensionLimit) ||
            items.Select(item => item.Slot).Distinct().Count() != items.Length ||
            items.Sum(item => 4L * item.Width * item.Height) > DecodedLimit)
            throw new InvalidDataException("本地贴图的槽位、文件名或尺寸无效。");
    }

    private static int IndexVersion(bool hasCavity, bool hasExpression, bool hasPackedCavity) =>
        hasPackedCavity ? 4 : hasCavity ? 3 : hasExpression ? 2 : 1;

    private static string EntryName(string slot, MaterialTextureFormat format) => "material_textures/" + slot + (format switch
    {
        MaterialTextureFormat.Png => ".png",
        MaterialTextureFormat.Jpeg => ".jpg",
        _ => throw new InvalidDataException("本地贴图格式无效。")
    });

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string Hash(byte[] bytes, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < bytes.Length; offset += 128 * 1024)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(bytes.AsSpan(offset, Math.Min(128 * 1024, bytes.Length - offset)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ZipArchiveEntry Require(ZipArchive archive, string name, int min, int max)
    {
        var entry = archive.GetEntry(name);
        return entry is not null && entry.Length >= min && entry.Length <= max ? entry :
            throw new InvalidDataException($"本地贴图记录缺少有效的 {name}。");
    }

    private static byte[] ReadEntry(ZipArchive archive, string name, int max, CancellationToken token)
    {
        var entry = Require(archive, name, 8, max);
        var data = new byte[(int)entry.Length];
        using var input = entry.Open();
        using var target = new MemoryStream(data, writable: true);
        FitProject.Copy(input, target, data.Length, token);
        return data;
    }
}
