using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal static class GlbWriter
{
    // Match GlbReader's import limits, including its sum of per-primitive vertex counts.
    private const int FileLimit = 256 * 1024 * 1024;
    private const int JsonLimit = 16 * 1024 * 1024;
    private const int VertexLimit = 2_000_000;
    private const int IndexLimit = 6_000_000;
    private const int PartLimit = 10_000;
    private const int Float = 5126;
    private const int UnsignedInt = 5125;
    private const int VertexBuffer = 34962;
    private const int IndexBuffer = 34963;
    private const uint JsonChunk = 0x4e4f534a;
    private const uint BinaryChunk = 0x004e4942;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record PartWindow(MeshPart Part, int Start, int Count, bool HasUvs);
    private sealed record Layout(List<int> Sources, int[] Indices, List<PartWindow> Parts);
    private sealed record BufferView(int Buffer, int ByteOffset, int ByteLength, int Target, int? ByteStride = null);
    private sealed record Accessor(int BufferView, int ByteOffset, int ComponentType, int Count, string Type,
        float[]? Min = null, float[]? Max = null);
    private sealed record Primitive(Dictionary<string, int> Attributes, int Indices, int Material);
    private sealed record Mesh(string Name, Primitive[] Primitives);

    internal static void Write(Scene scene, string path, CancellationToken token, IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(8, "检查静态网格与部件"));
        var parts = MeshRanges(scene);
        var layout = Plan(scene, parts, shareVertices: true, token) ?? Plan(scene, parts, shareVertices: false, token)
            ?? throw new InvalidDataException("GLB 部件展开后超过 200 万顶点的导入预算。");
        bool hasUvs = layout.Parts.Any(part => part.HasUvs);
        int stride = hasUvs ? 44 : 36;
        int vertexBytes = layout.Sources.Count * stride;
        int binaryBytes = vertexBytes + scene.Indices.Length * sizeof(uint);
        progress.Report(new(32, "生成 GLB 场景与材质索引"));
        byte[] json = Metadata(scene, layout, stride, vertexBytes, binaryBytes, token);
        int jsonBytes = (json.Length + 3) & ~3;
        int fileBytes = 28 + jsonBytes + binaryBytes;
        if (jsonBytes > JsonLimit || fileBytes > FileLimit)
            throw new InvalidDataException("GLB 超过 256 MiB 文件或 16 MiB 场景描述的导入预算。");

        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x46546c67u);
                writer.Write(2u);
                writer.Write(fileBytes);
                writer.Write(jsonBytes);
                writer.Write(JsonChunk);
                writer.Write(json);
                for (int i = json.Length; i < jsonBytes; i++)
                    writer.Write((byte)0x20);
                writer.Write(binaryBytes);
                writer.Write(BinaryChunk);

                progress.Report(new(50, "写入顶点、法线、颜色和 UV"));
                WriteVertices(writer, scene, layout.Sources, hasUvs, token);
                progress.Report(new(78, "写入三角索引"));
                foreach (var window in layout.Parts)
                {
                    var part = window.Part;
                    for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
                    {
                        if ((i & 4095) == 0)
                            token.ThrowIfCancellationRequested();
                        writer.Write((uint)(layout.Indices[i] - window.Start));
                    }
                }
                token.ThrowIfCancellationRequested();
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            progress.Report(new(96, "提交 GLB 文件"));
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            DnaDocument.DeleteScratch(temporary);
        }
    }

    private static MeshPart[] MeshRanges(Scene scene)
    {
        if (scene.Indices.Length == 0 || scene.Indices.Length % 3 != 0 || scene.Indices.Length > IndexLimit)
            throw new InvalidDataException("静态 GLB 需要有效的三角网格，最多支持 200 万三角面。");
        if (scene.Parts.Length > PartLimit)
            throw new InvalidDataException("GLB 网格部件超过 10,000 个。");
        var parts = new List<MeshPart>(scene.Parts.Length);
        int offset = 0;
        foreach (var part in scene.Parts.OrderBy(part => part.FirstIndex))
        {
            if (part.FirstIndex < 0 || part.FirstIndex % 3 != 0 || part.IndexCount < 0 || part.IndexCount % 3 != 0 ||
                part.FirstIndex + (long)part.IndexCount > scene.Indices.Length)
                throw new InvalidDataException($"部件「{part.Node}」的三角索引范围无效。");
            if (part.IndexCount == 0)
                continue;
            if (part.FirstIndex < offset)
                throw new InvalidDataException($"部件「{part.Node}」的三角索引与其他部件重叠。");
            if (part.FirstIndex > offset)
                parts.Add(new("网格", "默认材质", offset, part.FirstIndex - offset));
            parts.Add(part);
            offset = part.FirstIndex + part.IndexCount;
        }
        if (offset < scene.Indices.Length)
            parts.Add(new("网格", "默认材质", offset, scene.Indices.Length - offset));
        if (parts.Count > PartLimit)
            throw new InvalidDataException("GLB 网格部件超过 10,000 个。");
        return [.. parts];
    }

    private static Layout? Plan(Scene scene, MeshPart[] parts, bool shareVertices, CancellationToken token)
    {
        var packedBySource = new int[scene.Vertices.Length];
        Array.Fill(packedBySource, -1);
        var layout = new Layout([], new int[scene.Indices.Length], new(parts.Length));
        int expanded = 0;
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            int firstNew = layout.Sources.Count;
            int minimum = int.MaxValue, maximum = -1;
            bool hasUvs = false;
            for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                uint source = scene.Indices[i];
                if (source >= (uint)scene.Vertices.Length)
                    throw new InvalidDataException($"部件「{part.Node}」的三角索引越界。");
                int packed = packedBySource[(int)source];
                if (packed < 0 || (!shareVertices && packed < firstNew))
                {
                    if (layout.Sources.Count == VertexLimit)
                        return null;
                    packed = layout.Sources.Count;
                    layout.Sources.Add((int)source);
                    packedBySource[(int)source] = packed;
                }
                layout.Indices[i] = packed;
                minimum = Math.Min(minimum, packed);
                maximum = Math.Max(maximum, packed);
                hasUvs |= source < (uint)scene.SurfaceUvs.Length;
            }
            int count = maximum - minimum + 1;
            expanded += count;
            // A sparse shared range can overflow the reader's budget despite using few vertices.
            // Retry with a compact range per part, copying only vertices actually used by that part.
            if (expanded > VertexLimit)
                return null;
            layout.Parts.Add(new(part, minimum, count, hasUvs));
        }
        return layout;
    }

    private static byte[] Metadata(Scene scene, Layout layout, int stride, int vertexBytes, int binaryBytes,
        CancellationToken token)
    {
        var views = new List<BufferView> { new(0, 0, vertexBytes, VertexBuffer, stride) };
        var accessors = new List<Accessor>();
        var meshes = new List<Mesh>(layout.Parts.Count);
        var materials = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var window in layout.Parts)
        {
            token.ThrowIfCancellationRequested();
            var part = window.Part;
            Vector3 minimum = new(float.PositiveInfinity), maximum = new(float.NegativeInfinity);
            for (int i = window.Start; i < window.Start + window.Count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                var position = scene.Vertices[layout.Sources[i]].Position;
                if (!Finite(position) || position.LengthSquared() > 1e12f)
                    throw new InvalidDataException($"部件「{part.Node}」的顶点坐标超出 GLB 导入范围。");
                minimum = Vector3.Min(minimum, position);
                maximum = Vector3.Max(maximum, position);
            }
            int start = window.Start * stride;
            var attributes = new Dictionary<string, int>
            {
                ["POSITION"] = Add(new(0, start, Float, window.Count, "VEC3", Values(minimum), Values(maximum))),
                ["NORMAL"] = Add(new(0, start + 12, Float, window.Count, "VEC3")),
                ["COLOR_0"] = Add(new(0, start + 24, Float, window.Count, "VEC3"))
            };
            if (window.HasUvs)
                attributes["TEXCOORD_0"] = Add(new(0, start + 36, Float, window.Count, "VEC2"));
            int indices = Add(new(views.Count, 0, UnsignedInt, part.IndexCount, "SCALAR"));
            views.Add(new(0, vertexBytes + part.FirstIndex * sizeof(uint), part.IndexCount * sizeof(uint), IndexBuffer));
            if (!materials.TryGetValue(part.Material, out int material))
                materials.Add(part.Material, material = materials.Count);
            meshes.Add(new(part.Node, [new(attributes, indices, material)]));
        }
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            asset = new { version = "2.0", generator = "HumanDuck" },
            scene = 0,
            scenes = new[] { new { nodes = Enumerable.Range(0, meshes.Count) } },
            nodes = meshes.Select((mesh, index) => new { name = mesh.Name, mesh = index }),
            meshes,
            materials = materials.Keys.Select(name => new { name, pbrMetallicRoughness = new { metallicFactor = 0 } }),
            buffers = new[] { new { byteLength = binaryBytes } },
            bufferViews = views,
            accessors
        }, JsonOptions);

        int Add(Accessor accessor)
        {
            int index = accessors.Count;
            accessors.Add(accessor);
            return index;
        }
    }

    private static void WriteVertices(BinaryWriter writer, Scene scene, List<int> sources, bool hasUvs,
        CancellationToken token)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            int source = sources[i];
            var vertex = scene.Vertices[source];
            if (!Finite(vertex.Normal) || !Finite(vertex.Color))
                throw new InvalidDataException("静态网格的法线或顶点颜色包含非有限数值。");
            var abs = Vector3.Abs(vertex.Normal);
            float largest = Math.Max(abs.X, Math.Max(abs.Y, abs.Z));
            Vector(writer, vertex.Position);
            Vector(writer, largest > 0 ? Vector3.Normalize(vertex.Normal / largest) : Vector3.UnitY);
            Vector(writer, Vector3.Clamp(vertex.Color, Vector3.Zero, Vector3.One));
            if (!hasUvs)
                continue;
            Vector2 uv = source < scene.SurfaceUvs.Length ? scene.SurfaceUvs[source] : new(0, 1);
            if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y))
                throw new InvalidDataException("静态网格的 UV 包含非有限数值。");
            writer.Write(uv.X);
            writer.Write(1f - uv.Y);
        }
    }

    private static void Vector(BinaryWriter writer, Vector3 vector)
    {
        writer.Write(vector.X);
        writer.Write(vector.Y);
        writer.Write(vector.Z);
    }

    private static float[] Values(Vector3 vector) => [vector.X, vector.Y, vector.Z];
    private static bool Finite(Vector3 vector) => float.IsFinite(vector.X) && float.IsFinite(vector.Y) && float.IsFinite(vector.Z);
}
