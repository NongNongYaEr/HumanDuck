using System.Numerics;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal static class DccRiggedGlbWriter
{
    private const string HeadSkin = "head_lod0_mesh", BodySkin = "body_lod0_mesh";

    private sealed record Joint(string Name, int Parent, Matrix4x4 World, Matrix4x4 Local);
    private readonly record struct Influence(ushort Joint, float Weight);
    private sealed record SkinMesh(string Name, Scene Scene, uint[] Indices, int[] Source,
        int[] Offsets, Influence[] Influences, int MaxInfluences);

    internal static void Write(string path, DnaDocument head, DnaDocument body, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        if (!string.Equals(Path.GetExtension(path), ".glb", StringComparison.OrdinalIgnoreCase))
            throw new IOException("骨骼网格文件名需要以 .glb 结尾。");
        token.ThrowIfCancellationRequested();
        progress.Report(new(10, "读取头身中性网格、UV 和骨骼"));
        var neutral = head.EvaluateCharacterWardrobe(body, head.NeutralControls(), default, null, token);
        var headJoints = head.ReadWardrobeSkeleton();
        var bodyJoints = body.ReadWardrobeSkeleton();
        var joints = BuildSkeleton(headJoints, bodyJoints);

        progress.Report(new(35, "读取完整蒙皮权重"));
        var omitted = new List<string>();
        var headScene = head.WithSurfaceLayout(neutral.Face);
        var bodyScene = body.WithSurfaceLayout(neutral.Body);
        var meshes = BuildMeshes(headScene, head.ReadDccSkinWeights(token), HeadSkin, bodyJoints.Length,
            headJoints.Length, omitted, token).Concat(
            BuildMeshes(bodyScene, body.ReadDccSkinWeights(token), BodySkin, 0, bodyJoints.Length, omitted, token)).ToArray();

        progress.Report(new(65, "写入带骨骼的 GLB"));
        using var buffer = new GlbBuffer(token);
        var nodes = new List<Dictionary<string, object>> { new() { ["name"] = "HumanDuck_Skeleton" } };
        foreach (var joint in joints)
            nodes.Add(BoneNode(joint));

        var children = Enumerable.Range(0, joints.Length + 1).Select(_ => new List<int>()).ToArray();
        for (int index = 0; index < joints.Length; index++)
            children[joints[index].Parent + 1].Add(index + 1);
        for (int parent = 0; parent < children.Length; parent++)
            if (children[parent].Count != 0)
                nodes[parent]["children"] = children[parent];

        var roots = new List<int> { 0 };
        var meshNodes = new List<object>();
        foreach (var mesh in meshes)
        {
            roots.Add(nodes.Count);
            nodes.Add(new() { ["name"] = mesh.Name, ["mesh"] = meshNodes.Count, ["skin"] = 0 });
            meshNodes.Add(new { name = mesh.Name, primitives = new[] { buffer.BuildMesh(mesh) } });
        }

        var inverseBind = buffer.Floats("MAT4", joints.Length, joints.SelectMany(joint => Values(Inverse(joint.World))));
        var metadata = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0", generator = "HumanDuck" },
            ["scene"] = 0,
            ["scenes"] = new[] { new { nodes = roots } },
            ["nodes"] = nodes,
            ["meshes"] = meshNodes,
            ["skins"] = new[] { new
            {
                name = "HumanDuck head and body", skeleton = 0,
                joints = Enumerable.Range(1, joints.Length), inverseBindMatrices = inverseBind
            } }
        };
        if (omitted.Count != 0)
            metadata["extras"] = new { omittedUnweightedParts = omitted };

        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            buffer.Write(temporary, metadata);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: false);
            progress.Report(new(100, "带骨骼的 GLB 已写入"));
        }
        finally
        {
            DnaDocument.DeleteScratch(temporary);
        }
    }

    private static Joint[] BuildSkeleton(WardrobeJoint[] head, WardrobeJoint[] body)
    {
        if (head.Length == 0 || body.Length == 0 || head.Length + body.Length > ushort.MaxValue)
            throw new InvalidDataException("头身骨骼数量超出 GLB 支持范围。");
        var bodyByName = body.Select((joint, index) => (joint.Name, index)).ToDictionary(item => item.Name, item => item.index,
            StringComparer.Ordinal);
        var headNames = head.Select(joint => joint.Name).ToHashSet(StringComparer.Ordinal);
        if (new[] { "neck_01", "neck_02", "head" }.Any(name => !bodyByName.ContainsKey(name) || !headNames.Contains(name)))
            throw new InvalidDataException("头身 DNA 缺少可连接的颈部和头部骨骼。");
        var world = body.Concat(head).Select(joint => FromValues(joint.NeutralWorld)).ToArray();
        var result = new Joint[world.Length];
        for (int index = 0; index < world.Length; index++)
        {
            bool facial = index >= body.Length;
            var source = facial ? head[index - body.Length] : body[index];
            int parent = source.Parent < 0 ? -1 : source.Parent + (facial ? body.Length : 0);
            // Keep the facial bind pose but let each shared facial joint follow
            // the identically named body joint, as in native character preview.
            if (facial && bodyByName.TryGetValue(source.Name, out int shared))
                parent = shared;
            var local = parent < 0 ? world[index] : world[index] * Inverse(world[parent]);
            result[index] = new(facial ? "Face__" + source.Name : source.Name, parent, world[index], local);
        }
        if (result.Select(joint => joint.Name).Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new InvalidDataException("导出的头身骨骼存在重名。");
        return result;
    }

    private static Dictionary<string, object> BoneNode(Joint joint)
    {
        if (!Matrix4x4.Decompose(joint.Local, out var scale, out var orientation, out var translation))
            throw new InvalidDataException("骨骼绑定矩阵无法转换为 GLB 节点。");
        orientation = Quaternion.Normalize(orientation);
        var rebuilt = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(orientation) *
            Matrix4x4.CreateTranslation(translation);
        if (Values(rebuilt).Zip(Values(joint.Local)).Any(pair => !float.IsFinite(pair.First) ||
            !float.IsFinite(pair.Second) || MathF.Abs(pair.First - pair.Second) > .00001f))
            throw new InvalidDataException("骨骼局部变换包含 GLB 无法保存的剪切。");
        return new()
        {
            ["name"] = joint.Name,
            ["translation"] = new[] { translation.X, translation.Y, translation.Z },
            ["rotation"] = new[] { orientation.X, orientation.Y, orientation.Z, orientation.W },
            ["scale"] = new[] { scale.X, scale.Y, scale.Z }
        };
    }

    private static List<SkinMesh> BuildMeshes(Scene scene, DccSkinWeights weights, string primary, int jointOffset,
        int jointCount, List<string> omitted, CancellationToken token)
    {
        if (scene.SurfaceUvs.Length != scene.Vertices.Length || weights.Offsets.Length != scene.Vertices.Length + 1)
            throw new InvalidDataException("网格 UV 和蒙皮数据无法对应。");
        var result = new List<SkinMesh>();
        foreach (var part in scene.Parts)
        {
            token.ThrowIfCancellationRequested();
            var indices = scene.Indices.AsSpan(part.FirstIndex, part.IndexCount).ToArray();
            if (indices.Length == 0 || indices.Length % 3 != 0 || indices.Any(index => index >= scene.Vertices.Length))
                throw new InvalidDataException("GLB 网格三角形索引无效。");
            int[] source = indices.Distinct().Order().Select(index => (int)index).ToArray();
            int bound = source.Count(index => weights.Offsets[index] < weights.Offsets[index + 1]);
            if (bound == 0 && part.Node != primary)
            {
                omitted.Add(part.Node);
                continue;
            }
            if (bound != source.Length)
                throw new InvalidDataException("网格存在未绑定顶点，无法导出 " + part.Node);

            var remap = source.Select((vertex, index) => (vertex, index)).ToDictionary(item => item.vertex, item => item.index);
            for (int index = 0; index < indices.Length; index++)
                indices[index] = (uint)remap[(int)indices[index]];
            var (offsets, influences, maxInfluences) = PackSkin(source, weights, jointOffset, jointCount, token);
            result.Add(new(part.Node, scene, indices, source, offsets, influences, maxInfluences));
        }
        if (!result.Any(mesh => mesh.Name == primary))
            throw new InvalidDataException("DNA 缺少可导出的主要蒙皮网格 " + primary);
        return result;
    }

    private static (int[] Offsets, Influence[] Influences, int MaxInfluences) PackSkin(int[] source,
        DccSkinWeights weights, int jointOffset, int jointCount, CancellationToken token)
    {
        var offsets = new int[source.Length + 1];
        var packed = new List<Influence>();
        int maximum = 0;
        Span<DccSkinInfluence> scratch = stackalloc DccSkinInfluence[64];
        for (int vertex = 0; vertex < source.Length; vertex++)
        {
            if ((vertex & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var authored = weights.At(source[vertex]);
            if (authored.Length is 0 or > 64)
                throw new InvalidDataException("网格单个顶点的蒙皮影响数量无效。");
            var ordered = scratch[..authored.Length];
            authored.CopyTo(ordered);
            ordered.Sort(static (left, right) => left.Joint.CompareTo(right.Joint));

            double total = 0;
            foreach (var influence in ordered)
            {
                if (influence.Joint >= jointCount || !float.IsFinite(influence.Weight) || influence.Weight <= 0)
                    throw new InvalidDataException("网格蒙皮权重或骨骼索引无效。");
                total += influence.Weight;
            }
            for (int i = 0; i < ordered.Length;)
            {
                var first = ordered[i++];
                double weight = first.Weight;
                while (i < ordered.Length && ordered[i].Joint == first.Joint)
                    weight += ordered[i++].Weight;
                float normalized = (float)(weight / total);
                if (normalized <= 0)
                    throw new InvalidDataException("蒙皮权重超出 GLB 浮点范围。");
                packed.Add(new(checked((ushort)(jointOffset + first.Joint)), normalized));
            }
            offsets[vertex + 1] = packed.Count;
            maximum = Math.Max(maximum, offsets[vertex + 1] - offsets[vertex]);
        }
        return (offsets, packed.ToArray(), maximum);
    }

    private static Matrix4x4 Inverse(Matrix4x4 matrix) => Matrix4x4.Invert(matrix, out var inverse) ? inverse :
        throw new InvalidDataException("骨骼绑定矩阵不可逆。");

    private static Matrix4x4 FromValues(float[] v) => new(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
        v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);

    // Row-vector System.Numerics matrices serialize in the equivalent glTF
    // column-vector layout, including translation in the final column.
    private static float[] Values(Matrix4x4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24,
        m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    private static float[] Values(Vector3 point) => [point.X, point.Y, point.Z];

    private sealed class GlbBuffer(CancellationToken token) : IDisposable
    {
        private const int Float = 5126, UnsignedShort = 5123, UnsignedInt = 5125;
        private const int VertexBuffer = 34962, IndexBuffer = 34963;
        private const int DataLimit = 256 * 1024 * 1024;
        private readonly MemoryStream data = new();
        private readonly List<object> views = [], accessors = [];

        internal object BuildMesh(SkinMesh mesh)
        {
            var points = mesh.Source.Select(index => mesh.Scene.Vertices[index].Position).ToArray();
            var attributes = new Dictionary<string, int>
            {
                ["POSITION"] = Floats("VEC3", points.Length, points.SelectMany(Values),
                    Values(points.Aggregate(Vector3.Min)), Values(points.Aggregate(Vector3.Max)), VertexBuffer),
                ["NORMAL"] = Floats("VEC3", points.Length, mesh.Source.SelectMany(index =>
                    Values(Vector3.Normalize(mesh.Scene.Vertices[index].Normal))), target: VertexBuffer),
                ["TEXCOORD_0"] = Floats("VEC2", points.Length, mesh.Source.SelectMany(index => new[]
                    { mesh.Scene.SurfaceUvs[index].X, mesh.Scene.SurfaceUvs[index].Y }), target: VertexBuffer)
            };
            for (int first = 0; first < mesh.MaxInfluences; first += 4)
            {
                int set = first / 4;
                attributes["JOINTS_" + set] = Add("VEC4", UnsignedShort, points.Length, VertexBuffer,
                    writer => WriteSkin(writer, mesh, first, writeWeight: false));
                attributes["WEIGHTS_" + set] = Add("VEC4", Float, points.Length, VertexBuffer,
                    writer => WriteSkin(writer, mesh, first, writeWeight: true));
            }
            int indices = Add("SCALAR", UnsignedInt, mesh.Indices.Length, IndexBuffer, writer =>
            {
                for (int i = 0; i < mesh.Indices.Length; i++)
                {
                    if ((i & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    writer.Write(mesh.Indices[i]);
                }
            });
            return new { attributes, indices, mode = 4 };
        }

        private void WriteSkin(BinaryWriter writer, SkinMesh mesh, int first, bool writeWeight)
        {
            for (int vertex = 0; vertex < mesh.Source.Length; vertex++)
            {
                if ((vertex & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                int start = mesh.Offsets[vertex] + first, end = mesh.Offsets[vertex + 1];
                for (int index = start; index < start + 4; index++)
                {
                    var value = index < end ? mesh.Influences[index] : default;
                    if (writeWeight)
                        writer.Write(value.Weight);
                    else
                        writer.Write(value.Joint);
                }
            }
        }

        internal int Floats(string type, int count, IEnumerable<float> values, float[]? min = null,
            float[]? max = null, int? target = null) => Add(type, Float, count, target, writer =>
            {
                int index = 0;
                foreach (float value in values)
                {
                    if ((index++ & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    if (!float.IsFinite(value))
                        throw new InvalidDataException("GLB 网格或矩阵包含无效数值。");
                    writer.Write(value);
                }
            }, min, max);

        private int Add(string type, int component, int count, int? target, Action<BinaryWriter> write,
            float[]? min = null, float[]? max = null)
        {
            int elements = type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16,
                _ => throw new InvalidDataException("GLB 数据类型无效。") };
            long length = (long)count * elements * (component == UnsignedShort ? 2 : 4);
            Align(data, 0);
            int offset = (int)data.Position;
            if (count <= 0 || length + offset > DataLimit)
                throw new InvalidDataException("带骨骼的 GLB 超出 256 MiB 数据上限。");
            using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
                write(writer);
            if (data.Position != offset + length)
                throw new InvalidDataException("GLB 数据字节数不符。");

            var view = new Dictionary<string, object> { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = length };
            if (target.HasValue)
                view["target"] = target.Value;
            var accessor = new Dictionary<string, object>
            {
                ["bufferView"] = views.Count, ["componentType"] = component, ["count"] = count, ["type"] = type
            };
            if (min is not null)
                accessor["min"] = min;
            if (max is not null)
                accessor["max"] = max;
            views.Add(view);
            accessors.Add(accessor);
            return accessors.Count - 1;
        }

        internal void Write(string path, Dictionary<string, object> json)
        {
            token.ThrowIfCancellationRequested();
            Align(data, 0);
            json["buffers"] = new[] { new { byteLength = data.Length } };
            json["bufferViews"] = views;
            json["accessors"] = accessors;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(json);
            int jsonLength = checked((bytes.Length + 3) & ~3);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var output = new BinaryWriter(stream);
            output.Write(0x46546C67u);
            output.Write(2u);
            output.Write(checked((uint)(28 + jsonLength + data.Length)));
            output.Write(jsonLength);
            output.Write(0x4E4F534Au);
            output.Write(bytes);
            Align(stream, 0x20);
            output.Write((uint)data.Length);
            output.Write(0x004E4942u);
            data.WriteTo(stream);
        }

        private static void Align(Stream stream, byte padding)
        {
            while ((stream.Position & 3) != 0)
                stream.WriteByte(padding);
        }

        public void Dispose() => data.Dispose();
    }
}
