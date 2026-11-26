using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal enum NativeOutfitPreviewCaseId { Off, On, Color, Default }
internal enum NativeOutfitPreviewBasis { UnrealComponentCentimeters }
internal enum NativeOutfitPreviewUvOrigin { TopLeft }
internal enum NativeOutfitPreviewAddress { Wrap }

internal readonly record struct NativeOutfitPreviewVertex(Vector3 PositionCm, Vector3 Normal);
internal readonly record struct NativeOutfitPreviewInfluence(ushort BoneIndex, ushort RawWeight);
internal sealed record NativeOutfitPreviewBone(string Name, int Parent, Matrix4x4 OutfitBindCm, Matrix4x4? BodyBindCm);
internal sealed record NativeOutfitPreviewTexture(string Asset, int Width, int Height, bool Srgb,
    NativeOutfitPreviewAddress AddressU, NativeOutfitPreviewAddress AddressV, ReadOnlyMemory<byte> Rgba8);
internal sealed record NativeOutfitPreviewSection(int FirstIndex, int IndexCount, string CanonicalSlot, string SourceMaterial,
    string Material, int UvChannel, string TintId, string TintParameter, Vector4 TintLinear, NativeOutfitPreviewTexture Texture);
internal sealed record NativeOutfitPreviewCase(NativeOutfitPreviewCaseId Id, string Outfit, string SourceSize, string Mesh,
    string BodyMesh, string HeadSha256, string BodySha256, int UvCount, ReadOnlyMemory<NativeOutfitPreviewVertex> Vertices,
    ReadOnlyMemory<Vector2> Uvs, ReadOnlyMemory<uint> Indices, ReadOnlyMemory<int> SkinOffsets,
    ReadOnlyMemory<NativeOutfitPreviewInfluence> SkinInfluences, ReadOnlyMemory<NativeOutfitPreviewBone> Bones,
    ReadOnlyMemory<NativeOutfitPreviewSection> Sections);

internal sealed partial record NativeOutfitPreview(NativeOutfitPreviewBasis Basis, NativeOutfitPreviewUvOrigin UvOrigin, int Lod,
    ReadOnlyMemory<NativeOutfitPreviewCase> Cases)
{
    internal int Version { get; init; } = 1;
    internal const int MaximumFileBytes = 16 * 1024 * 1024;
    internal const int MaximumVertices = 200_000;
    internal const int MaximumIndices = 600_000;
    internal const int MaximumSections = 128;
    internal const int MaximumBones = 1_024;
    internal const int MaximumTextureEdge = 4_096;
    internal const int MaximumInfluences = 12;

    internal static NativeOutfitPreview Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 2 or > MaximumFileBytes)
            throw Invalid("文件大小超出套装预览限制。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Read(bytes, token);
    }

    internal static NativeOutfitPreview Read(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 2 or > MaximumFileBytes)
            throw Invalid("文件大小超出套装预览限制。");
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            RequireUniqueProperties(root, token);
            int version = Int(root, "version");
            if (Text(root, "format", 64) != "HumanDuck.OutfitPreview" || version is not (1 or 2) ||
                Text(root, "coordinates", 64) != "UE-component-cm" || Text(root, "uv_origin", 32) != "top-left" || Int(root, "lod") != 0)
                throw Invalid("不支持的格式、坐标、UV 原点或 LOD。");
            var rows = Array(root, "cases", 1, 3);
            var cases = rows.EnumerateArray().Select(row => ReadCase(row, token)).ToArray();
            if (cases.Select(row => row.Id).Distinct().Count() != cases.Length)
                throw Invalid("预览包含重复的变体。");
            if (version == 1)
            {
                if (cases.Any(row => row.Id == NativeOutfitPreviewCaseId.Default))
                    throw Invalid("旧套装预览不能包含默认 UV 变体。");
                for (int i = 1; i < cases.Length; i++)
                    RequireSameSource(cases[0], cases[i]);
            }
            else if (cases.Any(row => row.Id == NativeOutfitPreviewCaseId.Color) || cases.Length > 2)
                throw Invalid("当前套装预览包含不支持的变体组合。");
            var on = cases.FirstOrDefault(row => row.Id == NativeOutfitPreviewCaseId.On);
            var color = cases.FirstOrDefault(row => row.Id == NativeOutfitPreviewCaseId.Color);
            if (on is not null && color is not null)
                RequireColorUvs(on, color);
            return new(NativeOutfitPreviewBasis.UnrealComponentCentimeters, NativeOutfitPreviewUvOrigin.TopLeft, 0, cases) { Version = version };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or FormatException or
            InvalidOperationException or OverflowException)
        {
            throw Invalid("文件包含缺失字段或无效数据。", error);
        }
    }

    private static NativeOutfitPreviewCase ReadCase(JsonElement row, CancellationToken token)
    {
        var id = Text(row, "id", 16) switch
        {
            "off" => NativeOutfitPreviewCaseId.Off,
            "on" => NativeOutfitPreviewCaseId.On,
            "color" => NativeOutfitPreviewCaseId.Color,
            "default" => NativeOutfitPreviewCaseId.Default,
            _ => throw Invalid("未知的预览变体。")
        };
        string outfit = Asset(row, "outfit");
        string sourceSize = Text(row, "source_size", 128);
        string mesh = Asset(row, "mesh");
        string bodyMesh = Asset(row, "body_mesh");
        string headHash = Hash(row, "head_sha256");
        string bodyHash = Hash(row, "body_sha256");
        int count = Int(row, "vertex_count", 3, MaximumVertices);
        int indexCount = Int(row, "index_count", 3, MaximumIndices);
        int uvCount = Int(row, "uv_count", 1, 8);
        if (indexCount % 3 != 0)
            throw Invalid("索引数量不是三角形。");

        var vertices = new NativeOutfitPreviewVertex[count];
        var vertexBytes = Binary(row, "vertices_f32le", checked(count * 24));
        for (int i = 0; i < count; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            Vector3 position = Vector(vertexBytes, i * 24);
            Vector3 normal = Vector(vertexBytes, i * 24 + 12);
            if (!Finite(position, 10_000) || !Finite(normal, 2) || normal.LengthSquared() is < .5f or > 1.5f)
                throw Invalid("顶点位置或法线无效。");
            vertices[i] = new(position, normal);
        }
        var uvs = new Vector2[checked(count * uvCount)];
        var uvBytes = Binary(row, "uvs_f32le", checked(uvs.Length * 8));
        for (int i = 0; i < uvs.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            uvs[i] = new(Float(uvBytes, i * 8), Float(uvBytes, i * 8 + 4));
            if (!Finite(uvs[i].X, 10_000) || !Finite(uvs[i].Y, 10_000))
                throw Invalid("UV 超出有效范围。");
        }
        var indices = new uint[indexCount];
        var indexBytes = Binary(row, "indices_u32le", checked(indexCount * 4));
        for (int i = 0; i < indices.Length; i += 3)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            uint a = UInt(indexBytes, i * 4), b = UInt(indexBytes, i * 4 + 4), c = UInt(indexBytes, i * 4 + 8);
            if (a >= count || b >= count || c >= count || a == b || b == c || a == c)
                throw Invalid("三角形索引重复或越界。");
            indices[i] = a;
            indices[i + 1] = b;
            indices[i + 2] = c;
        }
        var bones = ReadBones(row);
        var (offsets, influences) = ReadSkin(row, count, bones, token);
        var sections = ReadSections(row, indexCount, uvCount);
        return new(id, outfit, sourceSize, mesh, bodyMesh, headHash, bodyHash, uvCount, vertices, uvs, indices, offsets, influences, bones, sections);
    }

    private static NativeOutfitPreviewBone[] ReadBones(JsonElement row)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var data = Array(row, "bones", 1, MaximumBones);
        var bones = new NativeOutfitPreviewBone[data.GetArrayLength()];
        int index = 0;
        foreach (var bone in data.EnumerateArray())
        {
            string name = Text(bone, "name", 128);
            int parent = Int(bone, "parent");
            if (!names.Add(name) || (index == 0 ? parent != -1 : parent < 0 || parent >= index))
                throw Invalid("骨名重复或参考骨的父级顺序无效。");
            var source = Matrix(bone.GetProperty("outfit_bind"));
            var leader = bone.GetProperty("body_bind");
            bones[index++] = new(name, parent, source, leader.ValueKind == JsonValueKind.Null ? null : Matrix(leader));
        }
        return bones;
    }

    private static (int[] Offsets, NativeOutfitPreviewInfluence[] Influences) ReadSkin(JsonElement row, int count,
        NativeOutfitPreviewBone[] bones, CancellationToken token)
    {
        var offsets = new int[count + 1];
        var offsetBytes = Binary(row, "skin_offsets_u32le", checked(offsets.Length * 4));
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = checked((int)UInt(offsetBytes, i * 4));
            if (i == 0 ? offsets[0] != 0 : offsets[i] - offsets[i - 1] is < 1 or > MaximumInfluences)
                throw Invalid("蒙皮影响偏移不连续或单点影响数量超限。");
        }
        var influences = new NativeOutfitPreviewInfluence[offsets[^1]];
        var pairs = Binary(row, "skin_pairs_u16le", checked(influences.Length * 4));
        Span<ushort> seen = stackalloc ushort[MaximumInfluences];
        for (int vertex = 0; vertex < count; vertex++)
        {
            if ((vertex & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int start = offsets[vertex];
            int sum = 0;
            for (int i = start; i < offsets[vertex + 1]; i++)
            {
                ushort bone = BinaryPrimitives.ReadUInt16LittleEndian(pairs.AsSpan(i * 4, 2));
                ushort weight = BinaryPrimitives.ReadUInt16LittleEndian(pairs.AsSpan(i * 4 + 2, 2));
                if (bone >= bones.Length || bones[bone].BodyBindCm is null || weight == 0 || seen[..(i - start)].Contains(bone))
                    throw Invalid("蒙皮使用了缺失、重复或零权重的骨。");
                seen[i - start] = bone;
                influences[i] = new(bone, weight);
                sum += weight;
            }
            if (sum is < 65528 or > 65542)
                throw Invalid("蒙皮权重不满足原始 16 位归一范围。");
        }
        return (offsets, influences);
    }

    private static NativeOutfitPreviewSection[] ReadSections(JsonElement row, int indexCount, int uvCount)
    {
        var data = Array(row, "sections", 1, MaximumSections);
        var sections = new List<NativeOutfitPreviewSection>(data.GetArrayLength());
        int end = 0;
        foreach (var section in data.EnumerateArray())
        {
            int start = Int(section, "first_index", 0, indexCount);
            int count = Int(section, "index_count", 3, indexCount);
            int uv = Int(section, "uv_channel", 0, uvCount - 1);
            if (start != end || count % 3 != 0 || count > indexCount - start)
                throw Invalid("材质段存在重叠、空隙或无效的三角范围。");
            end += count;
            var color = Array(section, "tint_linear", 4, 4).EnumerateArray().Select(item => item.GetSingle()).ToArray();
            if (color.Any(value => !float.IsFinite(value) || value is < 0 or > 65504) || color[3] > 1)
                throw Invalid("线性颜色超出范围。");
            var texture = section.GetProperty("texture");
            int width = Int(texture, "width", 1, MaximumTextureEdge), height = Int(texture, "height", 1, MaximumTextureEdge);
            if (Text(texture, "format", 16) != "rgba8" || Text(texture, "address_u", 16) != "wrap" || Text(texture, "address_v", 16) != "wrap")
                throw Invalid("不支持的贴图格式或采样寻址。");
            var image = new NativeOutfitPreviewTexture(Asset(texture, "asset"), width, height, texture.GetProperty("srgb").GetBoolean(),
                NativeOutfitPreviewAddress.Wrap, NativeOutfitPreviewAddress.Wrap, Binary(texture, "rgba8", checked(width * height * 4)));
            sections.Add(new(start, count, Text(section, "canonical_slot", 128), Asset(section, "source_material"),
                Asset(section, "material"), uv, Text(section, "tint_id", 128), Text(section, "tint_parameter", 128),
                new Vector4(color[0], color[1], color[2], color[3]), image));
        }
        if (end != indexCount)
            throw Invalid("材质段没有覆盖整个索引缓冲。");
        return sections.ToArray();
    }

    private static void RequireSameSource(NativeOutfitPreviewCase first, NativeOutfitPreviewCase next)
    {
        if (!first.Outfit.Equals(next.Outfit, StringComparison.OrdinalIgnoreCase) || first.SourceSize != next.SourceSize ||
            !first.HeadSha256.Equals(next.HeadSha256, StringComparison.OrdinalIgnoreCase) ||
            !first.BodySha256.Equals(next.BodySha256, StringComparison.OrdinalIgnoreCase) ||
            !first.Vertices.Span.SequenceEqual(next.Vertices.Span) || !first.Indices.Span.SequenceEqual(next.Indices.Span) ||
            !first.SkinOffsets.Span.SequenceEqual(next.SkinOffsets.Span) || !first.SkinInfluences.Span.SequenceEqual(next.SkinInfluences.Span) ||
            !first.Bones.Span.SequenceEqual(next.Bones.Span) || first.Sections.Length != next.Sections.Length)
            throw Invalid("同组预览的来源、几何、蒙皮或参考绑定不一致。");
        for (int i = 0; i < first.Vertices.Length; i++)
            if (first.Uvs.Span[i * first.UvCount] != next.Uvs.Span[i * next.UvCount])
                throw Invalid("同组预览的基础 UV 发生变化。");
        for (int i = 0; i < first.Sections.Length; i++)
        {
            var a = first.Sections.Span[i];
            var b = next.Sections.Span[i];
            if (a.FirstIndex != b.FirstIndex || a.IndexCount != b.IndexCount || a.CanonicalSlot != b.CanonicalSlot ||
                a.SourceMaterial != b.SourceMaterial || a.TintId != b.TintId || a.TintParameter != b.TintParameter ||
                a.Texture.Asset != b.Texture.Asset || a.Texture.Width != b.Texture.Width || a.Texture.Height != b.Texture.Height ||
                a.Texture.Srgb != b.Texture.Srgb || !a.Texture.Rgba8.Span.SequenceEqual(b.Texture.Rgba8.Span))
                throw Invalid("同组预览的材质来源或纹理不一致。");
        }
    }

    private static void RequireColorUvs(NativeOutfitPreviewCase on, NativeOutfitPreviewCase color)
    {
        if (on.UvCount != color.UvCount)
            throw Invalid("颜色变体改变了 UV 通道布局。");
        for (int i = 0; i < on.Sections.Length; i++)
            if (on.Sections.Span[i].UvChannel != color.Sections.Span[i].UvChannel)
                throw Invalid("颜色变体改变了材质的有效 UV 通道。");
        for (int i = 0; i < on.Uvs.Length; i++)
            if (Vector2.DistanceSquared(on.Uvs.Span[i], color.Uvs.Span[i]) > 1e-12f)
                throw Invalid("颜色变体改变了有效 UV。");
    }

    private static void RequireUniqueProperties(JsonElement item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (property.Name.Length > 128 || names.Count >= 128 || !names.Add(property.Name))
                    throw Invalid("字段名称重复或超出限制。");
                RequireUniqueProperties(property.Value, token);
            }
        }
        else if (item.ValueKind == JsonValueKind.Array)
            foreach (var child in item.EnumerateArray())
                RequireUniqueProperties(child, token);
    }

    private static Matrix4x4 Matrix(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16)
            throw Invalid("参考矩阵必须有 16 个数。");
        var v = value.EnumerateArray().Select(item => item.GetSingle()).ToArray();
        if (v.Any(x => !Finite(x, 10_000)) || MathF.Abs(v[3]) > 1e-5f || MathF.Abs(v[7]) > 1e-5f ||
            MathF.Abs(v[11]) > 1e-5f || MathF.Abs(v[15] - 1) > 1e-5f)
            throw Invalid("参考矩阵必须是有限仿射矩阵。");
        var matrix = new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
            v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
        float determinant = MathF.Abs(matrix.GetDeterminant());
        if (!float.IsFinite(determinant) || determinant is < 1e-6f or > 1e6f || !Matrix4x4.Invert(matrix, out _))
            throw Invalid("参考矩阵不可逆。");
        return matrix;
    }

    private static string Asset(JsonElement row, string field)
    {
        string value = Text(row, field, 512);
        int dot = value.LastIndexOf('.');
        if (!value.StartsWith('/') || dot <= value.LastIndexOf('/') || dot == value.Length - 1 ||
            value.Count(ch => ch == '.') != 1 || value.Any(ch => char.IsWhiteSpace(ch) || ch is '\\' or ':' or '"' or '?') ||
            value.Contains("//", StringComparison.Ordinal))
            throw Invalid("UE 对象路径无效。");
        return value;
    }

    private static string Hash(JsonElement row, string field)
    {
        string value = Text(row, field, 64);
        if (value.Length != 64 || !value.All(Uri.IsHexDigit))
            throw Invalid("DNA SHA-256 无效。");
        return value;
    }

    private static string Text(JsonElement row, string field, int max)
    {
        string? value = row.GetProperty(field).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl))
            throw Invalid($"字段 {field} 超出范围。");
        return value;
    }

    private static int Int(JsonElement row, string field, int min = int.MinValue, int max = int.MaxValue)
    {
        int value = row.GetProperty(field).GetInt32();
        if (value < min || value > max)
            throw Invalid($"字段 {field} 超出范围。");
        return value;
    }

    private static JsonElement Array(JsonElement row, string field, int min, int max)
    {
        var value = row.GetProperty(field);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < min || value.GetArrayLength() > max)
            throw Invalid($"数组 {field} 的长度无效。");
        return value;
    }

    private static byte[] Binary(JsonElement row, string field, int length)
    {
        string? value = row.GetProperty(field).GetString();
        if (length < 1 || length > MaximumFileBytes || value is null || value.Length != (length + 2) / 3 * 4)
            throw Invalid($"缓冲 {field} 的编码长度无效。");
        var bytes = new byte[length];
        if (!Convert.TryFromBase64String(value, bytes, out int written) || written != length)
            throw Invalid($"缓冲 {field} 的 Base64 数据无效。");
        return bytes;
    }

    private static Vector3 Vector(byte[] buffer, int offset) => new(Float(buffer, offset), Float(buffer, offset + 4), Float(buffer, offset + 8));
    private static float Float(byte[] buffer, int offset) => BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(offset, 4));
    private static uint UInt(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, 4));
    private static bool Finite(Vector3 v, float max) => Finite(v.X, max) && Finite(v.Y, max) && Finite(v.Z, max);
    private static bool Finite(float value, float max) => float.IsFinite(value) && MathF.Abs(value) <= max;
    private static InvalidDataException Invalid(string text, Exception? inner = null) => new("原生 Outfit 预览无效。 " + text, inner);
}
