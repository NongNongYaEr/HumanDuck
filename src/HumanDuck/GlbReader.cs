using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal static partial class GlbReader
{
    private const int FileLimit = 256 * 1024 * 1024;
    private const int JsonLimit = 16 * 1024 * 1024;
    private const int VertexLimit = 2_000_000;
    private const int IndexLimit = 6_000_000;
    private const int PartLimit = 10_000;
    private const uint JsonChunk = 0x4e4f534a;
    private const uint BinaryChunk = 0x004e4942;

    internal static Scene Read(string path, CancellationToken token, IProgress<ImportProgress>? progress = null,
        bool readBaseColor = false, bool headReference = false)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 28 or > FileLimit)
            throw Invalid("文件大小超出 GLB 导入范围（上限 256 MiB）。");

        Span<byte> header = stackalloc byte[12];
        file.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x46546c67 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != file.Length)
            throw Invalid("文件头无效，需要完整的 glTF 2.0 GLB。");

        progress?.Report(new(5, "读取 GLB"));
        byte[]? json = null;
        byte[]? binary = null;
        Span<byte> chunk = stackalloc byte[8];
        while (file.Position < file.Length)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(chunk);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (length % 4 != 0 || length > file.Length - file.Position)
                throw Invalid("GLB 数据分块越界或未对齐。");
            if (json is null && type != JsonChunk)
                throw Invalid("GLB 首个分块必须是 JSON。");

            if (type == JsonChunk)
            {
                if (json is not null || length > JsonLimit)
                    throw Invalid("GLB JSON 分块重复或超过 16 MiB。");
                json = ReadChunk(file, (int)length, token);
            }
            else if (type == BinaryChunk)
            {
                if (binary is not null)
                    throw Invalid("GLB 包含多个二进制分块。");
                binary = ReadChunk(file, (int)length, token);
            }
            else
            {
                file.Seek(length, SeekOrigin.Current);
            }
        }

        if (json is null || binary is null)
            throw Invalid("GLB 缺少 JSON 或内嵌网格数据。");
        progress?.Report(new(30, "验证场景"));
        try
        {
            using var document = JsonDocument.Parse(json);
            return new Decoder(document.RootElement, binary, token, progress, readBaseColor, headReference).Decode();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("GLB 场景结构或数值无效。", error);
        }
    }

    private static byte[] ReadChunk(Stream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        for (int offset = 0; offset < length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(length - offset, 1024 * 1024);
            stream.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        return bytes;
    }

    private static InvalidDataException Invalid(string message) => new(message);

    private static JsonElement Get(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : default;

    private static bool Has(JsonElement value) => value.ValueKind != JsonValueKind.Undefined;

    private static int Int(JsonElement element, string name, int fallback = 0) =>
        element.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;

    private static string Name(JsonElement element, string fallback) =>
        element.TryGetProperty("name", out var name) ? name.GetString() ?? fallback : fallback;

    private static JsonElement Item(JsonElement array, int index)
    {
        if (array.ValueKind != JsonValueKind.Array || (uint)index >= (uint)array.GetArrayLength())
            throw Invalid("GLB 引用了不存在的场景数据。");
        return array[index];
    }

    private static void Values(JsonElement array, Span<float> values)
    {
        if (array.GetArrayLength() != values.Length)
            throw Invalid("GLB 矩阵、向量或颜色的长度无效。");
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = array[i].GetSingle();
            if (!float.IsFinite(values[i]))
                throw Invalid("GLB 含非有限数值。");
        }
    }

    private static Matrix4x4 Transform(JsonElement node)
    {
        Span<float> values = stackalloc float[16];
        if (node.TryGetProperty("matrix", out var matrix))
        {
            Values(matrix, values);
            if (values[3] != 0 || values[7] != 0 || values[11] != 0 || values[15] != 1)
                throw Invalid("GLB 节点矩阵需要为仿射变换。");
            // glTF stores column-vector matrices in column order. Numerics uses row vectors.
            return new Matrix4x4(values[0], values[1], values[2], values[3],
                values[4], values[5], values[6], values[7], values[8], values[9],
                values[10], values[11], values[12], values[13], values[14], values[15]);
        }

        var scale = Vector3.One;
        var rotation = Quaternion.Identity;
        var translation = Vector3.Zero;
        if (node.TryGetProperty("scale", out var s))
        {
            Values(s, values[..3]);
            scale = new(values[0], values[1], values[2]);
        }
        if (node.TryGetProperty("rotation", out var r))
        {
            Values(r, values[..4]);
            rotation = new(values[0], values[1], values[2], values[3]);
            float length = rotation.Length();
            if (!float.IsFinite(length) || length < 0.000001f)
                throw Invalid("GLB 节点旋转四元数无效。");
            rotation = Quaternion.Normalize(rotation);
        }
        if (node.TryGetProperty("translation", out var t))
        {
            Values(t, values[..3]);
            translation = new(values[0], values[1], values[2]);
        }
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) *
            Matrix4x4.CreateTranslation(translation);
    }

    private readonly record struct Accessor(int Start, int Stride, int Count, int Component, bool Normalized);

    private sealed partial class Decoder(JsonElement root, byte[] binary, CancellationToken token,
        IProgress<ImportProgress>? progress, bool readBaseColor, bool headReference)
    {
        private readonly List<Vertex> vertices = [];
        private readonly List<uint> indices = [];
        private readonly List<MeshPart> parts = [];
        private readonly HashSet<string> warnings = [];
        private readonly Dictionary<int, Matrix4x4> worlds = [];
        private readonly List<int> meshNodes = [];
        private Vector3 minimum = new(float.PositiveInfinity);
        private Vector3 maximum = new(float.NegativeInfinity);
        private int bufferLength;

        internal Scene Decode()
        {
            if (root.GetProperty("asset").GetProperty("version").GetString() != "2.0")
                throw Invalid("需要 glTF 2.0 场景。");
            if (root.TryGetProperty("extensionsRequired", out var required) && required.GetArrayLength() != 0)
                throw Invalid($"暂不支持 GLB 必需扩展 {required[0].GetString()}。请导出未压缩的静态 GLB。");
            var buffers = root.GetProperty("buffers");
            var buffer = Item(buffers, 0);
            bufferLength = buffer.GetProperty("byteLength").GetInt32();
            if (buffers.GetArrayLength() != 1 || Has(Get(buffer, "uri")) ||
                bufferLength <= 0 || binary.Length - (long)bufferLength is < 0 or > 3)
                throw Invalid("需要单个内嵌二进制缓冲区。");

            var scene = Item(root.GetProperty("scenes"), Int(root, "scene"));
            progress?.Report(new(55, "展开节点与三角网格"));
            foreach (var node in scene.GetProperty("nodes").EnumerateArray())
                Visit(node.GetInt32(), Matrix4x4.Identity, 0);
            foreach (int id in meshNodes)
                AddMesh(id);
            if (indices.Count == 0)
                throw Invalid("场景里没有可预览的三角网格。");
            token.ThrowIfCancellationRequested();
            progress?.Report(new(85, "整理预览网格"));
            return new(vertices.ToArray(), indices.ToArray(), parts.ToArray(), minimum, maximum, [.. warnings])
            {
                GlbColors = layers is { Count: > 0 } ? new([.. colorUvs!], [.. layers]) : null
            };
        }

        private void Visit(int id, Matrix4x4 parent, int depth)
        {
            token.ThrowIfCancellationRequested();
            var node = Item(root.GetProperty("nodes"), id);
            var world = Transform(node) * parent;
            if (depth >= 128 || !worlds.TryAdd(id, world))
                throw Invalid("GLB 节点层级过深，或有循环或重复父节点。");
            if (!headReference && (Has(Get(node, "skin")) || Has(Get(node, "weights"))))
                throw Invalid("此入口需要静态 GLB。带绑定的头模可使用「从头模自动还原」。");
            if (Has(Get(node, "mesh")))
                meshNodes.Add(id);
            if (node.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray())
                    Visit(child.GetInt32(), world, depth + 1);
        }

        private void AddMesh(int id)
        {
            token.ThrowIfCancellationRequested();
            var node = Item(root.GetProperty("nodes"), id);
            var mesh = Item(root.GetProperty("meshes"), node.GetProperty("mesh").GetInt32());
            string name = Name(node, Name(mesh, $"对象 {id + 1}"));
            Matrix4x4[]? joints = node.TryGetProperty("skin", out var skin) ? JointMatrices(skin) : null;
            var world = joints is null ? worlds[id] : Matrix4x4.Identity;
            float determinant = world.GetDeterminant();
            if (!float.IsFinite(determinant) || !Matrix4x4.Invert(world, out var inverse))
                throw Invalid($"对象「{name}」的变换不可逆。");
            var weights = node.TryGetProperty("weights", out var values) ? values : Get(mesh, "weights");
            foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
                AddPrimitive(primitive, name, world, Matrix4x4.Transpose(inverse), determinant < 0, joints, weights);
        }

        private Accessor ReadAccessor(JsonElement id, string type, int width, params int[] allowed)
        {
            var accessor = Item(root.GetProperty("accessors"), id.GetInt32());
            int component = accessor.GetProperty("componentType").GetInt32();
            if (accessor.GetProperty("type").GetString() != type || !allowed.Contains(component) ||
                Has(Get(accessor, "sparse")))
                throw Invalid("顶点属性或索引格式暂不支持，包括稀疏 accessor。");
            int count = accessor.GetProperty("count").GetInt32();
            if (count <= 0 || count > IndexLimit)
                throw Invalid("GLB accessor 的元素数无效或超过预算。");

            var view = Item(root.GetProperty("bufferViews"), accessor.GetProperty("bufferView").GetInt32());
            int viewOffset = Int(view, "byteOffset");
            int length = view.GetProperty("byteLength").GetInt32();
            int offset = Int(accessor, "byteOffset");
            int componentSize = component switch { 5121 => 1, 5123 => 2, _ => 4 };
            int size = width * componentSize;
            int stride = Int(view, "byteStride", size);
            if (Int(view, "buffer", -1) != 0 || viewOffset < 0 || length < 0 ||
                (long)viewOffset + length > bufferLength || offset < 0 || stride < size ||
                stride > 252 || stride % componentSize != 0 ||
                offset + (long)(count - 1) * stride + size > length)
                throw Invalid("GLB 顶点或索引访问越界。");
            bool normalized = accessor.TryGetProperty("normalized", out var value) && value.GetBoolean();
            return new(viewOffset + offset, stride, count, component, normalized);
        }

        private Vector3 Vector(Accessor source, int index)
        {
            int offset = source.Start + index * source.Stride;
            return source.Component switch
            {
                5121 => new Vector3(binary[offset], binary[offset + 1], binary[offset + 2]) / 255f,
                5123 => new Vector3(UShort(offset), UShort(offset + 2), UShort(offset + 4)) / 65535f,
                _ => new(BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(offset)),
                    BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(offset + 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(offset + 8)))
            };
        }

        private ushort UShort(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(binary.AsSpan(offset));

        private uint Index(Accessor source, int i)
        {
            int offset = source.Start + i * source.Stride;
            return source.Component switch
            {
                5121 => binary[offset],
                5123 => UShort(offset),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(offset))
            };
        }

        private (Vector3 Color, string Name) Material(JsonElement primitive)
        {
            if (!primitive.TryGetProperty("material", out var id))
                return (Vector3.One, "默认材质");
            var material = Item(Get(root, "materials"), id.GetInt32());
            var pbr = Get(material, "pbrMetallicRoughness");
            Vector3 color = Vector3.One;
            if (Has(pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var factor))
                {
                    Span<float> rgba = stackalloc float[4];
                    Values(factor, rgba);
                    color = Vector3.Clamp(new(rgba[0], rgba[1], rgba[2]), Vector3.Zero, Vector3.One);
                }
                if (!readBaseColor && Has(Get(pbr, "baseColorTexture")) || Has(Get(pbr, "metallicRoughnessTexture")))
                    warnings.Add("当前预览使用材质底色，源贴图保留在原 GLB 中。");
            }
            if (Has(Get(material, "normalTexture")) || Has(Get(material, "occlusionTexture")) ||
                Has(Get(material, "emissiveTexture")))
                warnings.Add("当前预览使用材质底色，源贴图保留在原 GLB 中。");
            if (material.TryGetProperty("alphaMode", out var alpha) && alpha.GetString() != "OPAQUE")
                warnings.Add("当前预览将透明材质显示为不透明。");
            return (color, Name(material, $"材质 {id.GetInt32() + 1}"));
        }

        private void AddPrimitive(JsonElement primitive, string name, Matrix4x4 world,
            Matrix4x4 normalTransform, bool mirrored, Matrix4x4[]? joints, JsonElement morphWeights)
        {
            if (Int(primitive, "mode", 4) != 4 || !headReference && Has(Get(primitive, "targets")))
                throw Invalid($"对象「{name}」需要无形态键的三角网格。");
            if (parts.Count >= PartLimit)
                throw Invalid("GLB 网格部件超过 10,000 个。");
            var attributes = primitive.GetProperty("attributes");
            var positions = ReadAccessor(attributes.GetProperty("POSITION"), "VEC3", 3, 5126);
            Accessor? normals = attributes.TryGetProperty("NORMAL", out var n)
                ? ReadAccessor(n, "VEC3", 3, 5126) : null;
            Accessor? colors = null;
            if (attributes.TryGetProperty("COLOR_0", out var c))
            {
                var type = Item(root.GetProperty("accessors"), c.GetInt32()).GetProperty("type").GetString();
                colors = type == "VEC4" ? ReadAccessor(c, "VEC4", 4, 5121, 5123, 5126)
                    : ReadAccessor(c, "VEC3", 3, 5121, 5123, 5126);
                if (colors.Value.Component != 5126 && !colors.Value.Normalized)
                    throw Invalid("GLB 整数顶点颜色必须归一化。");
            }
            Accessor? sourceIndices = primitive.TryGetProperty("indices", out var s)
                ? ReadAccessor(s, "SCALAR", 1, 5121, 5123, 5125) : null;
            int count = sourceIndices?.Count ?? positions.Count;
            if (count % 3 != 0 || (normals.HasValue && normals.Value.Count != positions.Count) ||
                (colors.HasValue && colors.Value.Count != positions.Count) || sourceIndices?.Normalized == true)
                throw Invalid($"对象「{name}」的顶点属性或三角索引数量不匹配。");
            if (vertices.Count + positions.Count > VertexLimit || indices.Count + count > IndexLimit)
                throw Invalid("场景超过 200 万顶点或 200 万三角面的预览预算。");

            var morphs = headReference ? ReadMorphs(primitive, morphWeights, positions.Count) : [];
            var influences = joints is null ? [] : ReadInfluences(attributes, positions.Count);
            bool[]? reversed = joints is null ? null : new bool[positions.Count];
            var (baseColor, material) = Material(primitive);
            int firstVertex = vertices.Count;
            int firstIndex = indices.Count;
            vertices.EnsureCapacity(firstVertex + positions.Count);
            indices.EnsureCapacity(firstIndex + count);
            for (int i = 0; i < positions.Count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                Vector3 position = Vector(positions, i);
                Vector3 normal = normals is { } authored ? Vector(authored, i) : Vector3.Zero;
                foreach (var morph in morphs)
                {
                    if (morph.Position is { } delta) position += Vector(delta, i) * morph.Weight;
                    if (morph.Normal is { } deltaNormal) normal += Vector(deltaNormal, i) * morph.Weight;
                }
                if (joints is not null)
                {
                    world = BlendSkin(joints, influences, i);
                    float orientation = world.GetDeterminant();
                    if (!float.IsFinite(orientation) || !Matrix4x4.Invert(world, out var inverse))
                        throw Invalid($"对象「{name}」的蒙皮在默认姿势下退化，请导出中性静态网格。");
                    normalTransform = Matrix4x4.Transpose(inverse);
                    reversed![i] = orientation < 0;
                }
                position = Vector3.Transform(position, world);
                normal = Vector3.TransformNormal(normal, normalTransform);
                if (!Finite(position) || Vector3.Abs(position).LengthSquared() > 1e12f)
                    throw Invalid($"对象「{name}」的顶点坐标超出范围。");
                if (!Finite(normal))
                    throw Invalid($"对象「{name}」的法线包含非有限数值。");
                Vector3 color = colors is { } attribute ? Vector(attribute, i) * baseColor : baseColor;
                if (!Finite(color))
                    throw Invalid($"对象「{name}」的颜色包含非有限数值。");
                minimum = Vector3.Min(minimum, position);
                maximum = Vector3.Max(maximum, position);
                vertices.Add(new(position, normal, Vector3.Clamp(color, Vector3.Zero, Vector3.One)));
            }

            uint LocalIndex(int i)
            {
                uint result = sourceIndices is { } source ? Index(source, i) : (uint)i;
                if (result >= positions.Count)
                    throw Invalid($"对象「{name}」的三角索引越界。");
                return (uint)firstVertex + result;
            }

            for (int i = 0; i < count; i += 3)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                uint a = LocalIndex(i), b = LocalIndex(i + 1), cIndex = LocalIndex(i + 2);
                if (reversed is not null)
                {
                    mirrored = reversed[(int)a - firstVertex];
                    if (reversed[(int)b - firstVertex] != mirrored || reversed[(int)cIndex - firstVertex] != mirrored)
                        throw Invalid($"对象「{name}」的骨骼镜像方向跨面不一致，请导出中性静态网格。");
                }
                if (mirrored)
                    (b, cIndex) = (cIndex, b);
                indices.Add(a);
                indices.Add(b);
                indices.Add(cIndex);
                if (!normals.HasValue)
                {
                    Vector3 face = Vector3.Cross(vertices[(int)b].Position - vertices[(int)a].Position,
                        vertices[(int)cIndex].Position - vertices[(int)a].Position);
                    Accumulate((int)a, face);
                    Accumulate((int)b, face);
                    Accumulate((int)cIndex, face);
                }
            }
            for (int i = firstVertex; i < vertices.Count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                var vertex = vertices[i];
                var normal = vertex.Normal;
                float largest = Math.Max(Math.Abs(normal.X), Math.Max(Math.Abs(normal.Y), Math.Abs(normal.Z)));
                vertices[i] = vertex with { Normal = largest > 0 ? Vector3.Normalize(normal / largest) : Vector3.UnitY };
            }
            if (readBaseColor)
                ReadColorLayer(primitive, attributes, firstVertex, positions.Count);
            parts.Add(new(name, material, firstIndex, count));
        }

        private void Accumulate(int index, Vector3 face)
        {
            var vertex = vertices[index];
            vertices[index] = vertex with { Normal = vertex.Normal + face };
        }

        private static bool Finite(Vector3 value) =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }
}
