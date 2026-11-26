using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Security.Cryptography;

namespace HumanDuck;

internal enum MaterialTextureFormat { Png, Jpeg }
internal enum MaterialCavityEncoding { Visibility, CreatorPacked }
internal enum MaterialTextureRegion { Face, Body, FaceExpression }
internal enum MaterialTextureKind { BaseColor, Normal, Roughness, DeltaColor1, DeltaColor2, DeltaColor3,
    DeltaNormal1, DeltaNormal2, DeltaNormal3, Cavity }

internal sealed record MaterialRegionMaps(MaterialTexture? BaseColor = null, MaterialTexture? Normal = null,
    MaterialTexture? Roughness = null, MaterialTexture? Cavity = null)
{
    internal bool IsEmpty => BaseColor is null && Normal is null && Roughness is null && Cavity is null;
    internal MaterialTexture? this[MaterialTextureKind kind] => kind switch
    {
        MaterialTextureKind.BaseColor => BaseColor,
        MaterialTextureKind.Normal => Normal,
        MaterialTextureKind.Roughness => Roughness,
        MaterialTextureKind.Cavity => Cavity,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal MaterialRegionMaps With(MaterialTextureKind kind, MaterialTexture? map) => kind switch
    {
        MaterialTextureKind.BaseColor => this with { BaseColor = map },
        MaterialTextureKind.Normal => this with { Normal = map },
        MaterialTextureKind.Roughness => this with { Roughness = map },
        MaterialTextureKind.Cavity => this with { Cavity = map },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal sealed record MaterialExpressionMaps(MaterialTexture? Color1 = null, MaterialTexture? Color2 = null,
    MaterialTexture? Color3 = null, MaterialTexture? Normal1 = null, MaterialTexture? Normal2 = null, MaterialTexture? Normal3 = null)
{
    internal bool IsEmpty => Color1 is null && Color2 is null && Color3 is null &&
        Normal1 is null && Normal2 is null && Normal3 is null;

    internal MaterialTexture? this[MaterialTextureKind kind] => kind switch
    {
        MaterialTextureKind.DeltaColor1 => Color1,
        MaterialTextureKind.DeltaColor2 => Color2,
        MaterialTextureKind.DeltaColor3 => Color3,
        MaterialTextureKind.DeltaNormal1 => Normal1,
        MaterialTextureKind.DeltaNormal2 => Normal2,
        MaterialTextureKind.DeltaNormal3 => Normal3,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal MaterialExpressionMaps With(MaterialTextureKind kind, MaterialTexture? map) => kind switch
    {
        MaterialTextureKind.DeltaColor1 => this with { Color1 = map },
        MaterialTextureKind.DeltaColor2 => this with { Color2 = map },
        MaterialTextureKind.DeltaColor3 => this with { Color3 = map },
        MaterialTextureKind.DeltaNormal1 => this with { Normal1 = map },
        MaterialTextureKind.DeltaNormal2 => this with { Normal2 = map },
        MaterialTextureKind.DeltaNormal3 => this with { Normal3 = map },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal sealed record MaterialOverrides(MaterialRegionMaps? Face = null, MaterialRegionMaps? Body = null,
    bool Enabled = true, MaterialExpressionMaps? Expression = null, bool ExpressionEnabled = true)
{
    internal const long DecodedLimit = 384L * 1024 * 1024;
    internal const int SlotCount = 14;
    internal static readonly (string Name, MaterialTextureRegion Region, MaterialTextureKind Kind)[] Slots =
    [
        ("face_base_color", MaterialTextureRegion.Face, MaterialTextureKind.BaseColor),
        ("face_normal", MaterialTextureRegion.Face, MaterialTextureKind.Normal),
        ("face_roughness", MaterialTextureRegion.Face, MaterialTextureKind.Roughness),
        ("body_base_color", MaterialTextureRegion.Body, MaterialTextureKind.BaseColor),
        ("body_normal", MaterialTextureRegion.Body, MaterialTextureKind.Normal),
        ("body_roughness", MaterialTextureRegion.Body, MaterialTextureKind.Roughness),
        ("face_delta_color_1", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaColor1),
        ("face_delta_color_2", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaColor2),
        ("face_delta_color_3", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaColor3),
        ("face_delta_normal_1", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaNormal1),
        ("face_delta_normal_2", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaNormal2),
        ("face_delta_normal_3", MaterialTextureRegion.FaceExpression, MaterialTextureKind.DeltaNormal3),
        ("face_cavity", MaterialTextureRegion.Face, MaterialTextureKind.Cavity),
        ("body_cavity", MaterialTextureRegion.Body, MaterialTextureKind.Cavity)
    ];
    internal static MaterialOverrides Empty { get; } = new();
    internal bool HasExpression => Expression is { IsEmpty: false };
    internal bool HasBase => Face is { IsEmpty: false } || Body is { IsEmpty: false };
    internal bool HasCavity => Face?.Cavity is not null || Body?.Cavity is not null;
    internal bool IsEmpty => !HasBase && !HasExpression;
    internal bool IsActive => (Enabled && HasBase) || (ExpressionEnabled && HasExpression);
    internal MaterialRegionMaps? this[MaterialTextureRegion region] => region switch
    {
        MaterialTextureRegion.Face => Face,
        MaterialTextureRegion.Body => Body,
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    internal MaterialTexture? Get(MaterialTextureRegion region, MaterialTextureKind kind) =>
        region == MaterialTextureRegion.FaceExpression ? Expression?[kind] : this[region]?[kind];

    internal MaterialOverrides With(MaterialTextureRegion region, MaterialTextureKind kind, MaterialTexture? map)
    {
        if (kind != MaterialTextureKind.Cavity && map?.CavityEncoding == MaterialCavityEncoding.CreatorPacked)
            throw new InvalidDataException("Creator RGB 凹隙格式只能用于凹隙贴图。");
        if (region == MaterialTextureRegion.FaceExpression)
        {
            var expression = (Expression ?? new()).With(kind, map);
            return this with { Expression = expression.IsEmpty ? null : expression };
        }
        var maps = (this[region] ?? new()).With(kind, map);
        return region == MaterialTextureRegion.Face ? this with { Face = maps.IsEmpty ? null : maps } :
            this with { Body = maps.IsEmpty ? null : maps };
    }

    internal IEnumerable<MaterialTexture> Textures()
    {
        foreach (var slot in Slots)
        {
            if (Get(slot.Region, slot.Kind) is { } texture)
                yield return texture;
        }
    }

    internal void ValidateBudget()
    {
        if (Textures().Sum(map => (long)map.Rgba.Length) > DecodedLimit)
            throw new InvalidDataException("当前人物的贴图解码后超过 384 MiB。请移除其他贴图或降低分辨率。");
    }
}

internal sealed class MaterialTexture
{
    internal const int FileLimit = 64 * 1024 * 1024;
    internal const int DimensionLimit = 8192;

    internal string FileName { get; }
    internal string Sha256 { get; }
    internal MaterialTextureFormat Format { get; }
    internal MaterialCavityEncoding CavityEncoding { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal byte[] Encoded { get; }
    internal byte[] Rgba { get; }

    private MaterialTexture(string name, MaterialTextureFormat format, int width, int height, byte[] encoded, byte[] rgba,
        MaterialCavityEncoding cavityEncoding)
    {
        FileName = name;
        Format = format;
        CavityEncoding = cavityEncoding;
        Width = width;
        Height = height;
        Encoded = encoded;
        Rgba = rgba;
        Sha256 = Convert.ToHexString(SHA256.HashData(encoded));
    }

    internal static MaterialTexture Load(string path, CancellationToken token, IProgress<ImportProgress> progress,
        MaterialCavityEncoding cavityEncoding = MaterialCavityEncoding.Visibility)
    {
        progress.Report(new(10, "读取本地贴图"));
        using var file = File.OpenRead(path);
        if (file.Length is < 16 or > FileLimit)
            throw new InvalidDataException("贴图文件大小无效，单张上限为 64 MiB。");
        var bytes = new byte[(int)file.Length];
        for (int offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(256 * 1024, bytes.Length - offset);
            file.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        progress.Report(new(36, "校验 PNG 或 JPEG 并解码像素"));
        var texture = Decode(Path.GetFileName(path), bytes, token, cavityEncoding);
        progress.Report(new(90, "贴图像素已就绪"));
        return texture;
    }

    internal static MaterialTexture Decode(string name, byte[] encoded, CancellationToken token,
        MaterialCavityEncoding cavityEncoding = MaterialCavityEncoding.Visibility)
    {
        token.ThrowIfCancellationRequested();
        if (cavityEncoding is not (MaterialCavityEncoding.Visibility or MaterialCavityEncoding.CreatorPacked))
            throw new InvalidDataException("凹隙贴图编码无效。");
        if (encoded.Length is < 16 or > FileLimit)
            throw new InvalidDataException("贴图文件大小无效，单张上限为 64 MiB。");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("贴图文件名无效。");
        var (format, width, height) = ReadHeader(encoded);
        if (width is < 1 or > DimensionLimit || height is < 1 or > DimensionLimit)
            throw new InvalidDataException("贴图宽高须在 1 到 8192 像素之间。");
        try
        {
            using var stream = new MemoryStream(encoded, writable: false);
            using var decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (decoded is not Bitmap bitmap || bitmap.Width != width || bitmap.Height != height ||
                bitmap.RawFormat.Guid != (format == MaterialTextureFormat.Png ? ImageFormat.Png.Guid : ImageFormat.Jpeg.Guid))
                throw new InvalidDataException("贴图文件头和像素数据不一致。");
            token.ThrowIfCancellationRequested();
            var rgba = ReadRgba(bitmap, width, height, token);
            return new(name, format, width, height, encoded, rgba, cavityEncoding);
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException("PNG 或 JPEG 贴图已损坏或无法解码。", error);
        }
    }

    internal static (MaterialTextureFormat Format, int Width, int Height) ReadHeader(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        if (data.StartsWith(png))
        {
            if (data.Length < 33 || !data.Slice(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(data[8..]) != 13)
                throw new InvalidDataException("PNG 缺少有效的图像头。");
            return (MaterialTextureFormat.Png, BinaryPrimitives.ReadInt32BigEndian(data[16..]),
                BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        }
        if (data.Length >= 2 && data[0] == 0xff && data[1] == 0xd8)
        {
            int position = 2;
            while (position < data.Length && data[position++] == 0xff)
            {
                while (position < data.Length && data[position] == 0xff)
                    position++;
                if (position + 2 >= data.Length)
                    break;
                byte marker = data[position++];
                if (marker is 0xda or 0xd9)
                    break;
                if (marker is 0x01 or >= 0xd0 and <= 0xd7)
                    continue;
                int length = BinaryPrimitives.ReadUInt16BigEndian(data[position..]);
                if (length < 2 || length > data.Length - position)
                    break;
                if ((marker is 0xc0 or 0xc1 or 0xc2) && length >= 8)
                    return (MaterialTextureFormat.Jpeg, BinaryPrimitives.ReadUInt16BigEndian(data[(position + 5)..]),
                        BinaryPrimitives.ReadUInt16BigEndian(data[(position + 3)..]));
                position += length;
            }
            throw new InvalidDataException("JPEG 缺少受支持的图像尺寸信息。");
        }
        throw new InvalidDataException("请选择有效的 PNG 或 JPEG 贴图。");
    }

    private static unsafe byte[] ReadRgba(Bitmap bitmap, int width, int height, CancellationToken token)
    {
        var rectangle = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rgba = new byte[checked(width * height * 4)];
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0)
                    token.ThrowIfCancellationRequested();
                var source = new ReadOnlySpan<byte>((byte*)data.Scan0 + y * data.Stride, width * 4);
                var row = rgba.AsSpan(y * width * 4, width * 4);
                for (int x = 0; x < row.Length; x += 4)
                {
                    row[x] = source[x + 2];
                    row[x + 1] = source[x + 1];
                    row[x + 2] = source[x];
                    row[x + 3] = source[x + 3];
                }
            }
            return rgba;
        }
        finally { bitmap.UnlockBits(data); }
    }
}
