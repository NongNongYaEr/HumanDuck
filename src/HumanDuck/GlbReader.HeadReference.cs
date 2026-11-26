using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HumanDuck;

internal static partial class GlbReader
{
    private sealed partial class Decoder
    {
        private readonly Dictionary<int, Matrix4x4[]> skinPalettes = [];
        private readonly record struct InfluenceSet(Accessor Joints, Accessor Weights);
        private readonly record struct Morph(Accessor? Position, Accessor? Normal, float Weight);

        private Matrix4x4[] JointMatrices(JsonElement skinId)
        {
            int id = skinId.GetInt32();
            if (skinPalettes.TryGetValue(id, out var cached)) return cached;
            var skin = Item(root.GetProperty("skins"), id);
            var jointNodes = skin.GetProperty("joints");
            int count = jointNodes.GetArrayLength();
            if (count is < 1 or > 65536)
                throw Invalid("头模的蒙皮骨骼数量超出范围。");
            Accessor? inverseBind = skin.TryGetProperty("inverseBindMatrices", out var matrices)
                ? ReadAccessor(matrices, "MAT4", 16, 5126) : null;
            if (inverseBind is { } accessor && (accessor.Normalized || accessor.Count < count))
                throw Invalid("头模的逆绑定矩阵与骨骼数量不匹配。");
            var palette = new Matrix4x4[count];
            int i = 0;
            foreach (var node in jointNodes.EnumerateArray())
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                if (!worlds.TryGetValue(node.GetInt32(), out var world))
                    throw Invalid("头模的蒙皮骨骼不在所选 GLB 场景内。");
                var bind = inverseBind is { } source
                    ? MemoryMarshal.Read<Matrix4x4>(binary.AsSpan(source.Start + i * source.Stride, 64))
                    : Matrix4x4.Identity;
                if (bind.M14 != 0 || bind.M24 != 0 || bind.M34 != 0 || bind.M44 != 1 || !float.IsFinite(bind.GetDeterminant()))
                    throw Invalid("头模的逆绑定矩阵无效。");
                // glTF skinning produces world-space positions. The mesh node transform is ignored.
                palette[i++] = bind * world;
            }
            skinPalettes.Add(id, palette);
            return palette;
        }

        private InfluenceSet[] ReadInfluences(JsonElement attributes, int vertices)
        {
            var sets = new List<InfluenceSet>();
            foreach (var property in attributes.EnumerateObject())
            {
                bool isJoint = property.Name.StartsWith("JOINTS_", StringComparison.Ordinal);
                if (!isJoint && !property.Name.StartsWith("WEIGHTS_", StringComparison.Ordinal)) continue;
                string suffix = property.Name[(isJoint ? 7 : 8)..];
                if (!int.TryParse(suffix, out int set) || set < 0 || set.ToString() != suffix ||
                    !attributes.TryGetProperty("JOINTS_" + suffix, out var jointId) ||
                    !attributes.TryGetProperty("WEIGHTS_" + suffix, out var weightId))
                    throw Invalid("头模的蒙皮关节索引和权重需要成对提供。");
                if (!isJoint) continue;
                var joints = ReadAccessor(jointId, "VEC4", 4, 5121, 5123);
                var weights = ReadAccessor(weightId, "VEC4", 4, 5121, 5123, 5126);
                if (joints.Count != vertices || weights.Count != vertices || joints.Normalized ||
                    weights.Normalized != (weights.Component != 5126))
                    throw Invalid("头模的蒙皮属性格式或顶点数无效。");
                sets.Add(new(joints, weights));
            }
            if (!attributes.TryGetProperty("JOINTS_0", out _))
                throw Invalid("头模缺少 JOINTS_0 蒙皮关节索引。");
            return [.. sets];
        }

        private Matrix4x4 BlendSkin(Matrix4x4[] palette, InfluenceSet[] sets, int vertex)
        {
            Matrix4x4 blend = default;
            float total = 0;
            foreach (var (joints, weights) in sets)
            {
                int j = joints.Start + vertex * joints.Stride;
                int w = weights.Start + vertex * weights.Stride;
                for (int lane = 0; lane < 4; lane++)
                {
                    int index = joints.Component == 5121 ? binary[j + lane] : UShort(j + 2 * lane);
                    float weight = weights.Component switch
                    {
                        5121 => binary[w + lane] / 255f,
                        5123 => UShort(w + 2 * lane) / 65535f,
                        _ => BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(w + 4 * lane))
                    };
                    if (index >= palette.Length || !float.IsFinite(weight) || weight < 0)
                        throw Invalid("头模的蒙皮关节索引或权重无效。");
                    if (weight == 0) continue;
                    blend += palette[index] * weight;
                    total += weight;
                }
            }
            if (!float.IsFinite(total) || total <= 0)
                throw Invalid("头模含没有有效蒙皮权重的顶点，请检查绑定后重新导出。");
            return blend * (1 / total);
        }

        private Morph[] ReadMorphs(JsonElement primitive, JsonElement weights, int vertices)
        {
            var targets = Get(primitive, "targets");
            if (!Has(weights)) return [];
            if (weights.GetArrayLength() != (Has(targets) ? targets.GetArrayLength() : 0))
                throw Invalid("头模的形态键数量与默认权重不一致。");
            var result = new List<Morph>();
            int index = 0;
            foreach (var item in weights.EnumerateArray())
            {
                var target = targets[index++];
                float weight = item.GetSingle();
                if (!float.IsFinite(weight)) throw Invalid("头模的形态键权重无效。");
                if (weight == 0) continue;
                var position = Attribute("POSITION");
                var normal = Attribute("NORMAL");
                foreach (var entry in target.EnumerateObject())
                    if (entry.Name is not ("POSITION" or "NORMAL" or "TANGENT"))
                        throw Invalid($"头模形态键的 {entry.Name} 属性暂不支持，请导出中性静态网格。");
                result.Add(new(position, normal, weight));

                Accessor? Attribute(string key)
                {
                    if (!target.TryGetProperty(key, out var id)) return null;
                    var delta = ReadAccessor(id, "VEC3", 3, 5126);
                    if (delta.Count != vertices || delta.Normalized)
                        throw Invalid("头模的形态键与基础网格不匹配。");
                    return delta;
                }
            }
            return [.. result];
        }
    }
}

