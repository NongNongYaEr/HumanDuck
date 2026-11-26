using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record BodySemanticDragBasis(Vector3[] Deltas);

    private static void ValidateSemanticPreview(BodyEditor editor, Vector3[] before, Vector3[] after, CancellationToken token)
    {
        if (editor.Neutral.LiveBody is not { Lod: 0 } layout)
            return;
        CheckNeckPreviewTriangles(editor.Neutral, "body_lod0_mesh", layout, before, after, token, .10f, float.PositiveInfinity,
            rejection: "当前体型会使网格翻面或塌陷。");
    }

    private static void AddBodySemanticDragDelta(BodyEditor editor, BodyEditTarget target, BodyEditTarget previous,
        Vector3[] source, ref Vector3[]? positions, CancellationToken token)
    {
        float type = target.TypeTendency - previous.TypeTendency;
        float muscle = target.Muscularity - previous.Muscularity;
        float fat = target.Fat - previous.Fat;
        if (type == 0 && muscle == 0 && fat == 0)
            return;
        var basis = editor.SemanticDragBasis ??= ReadBodySemanticDragBasis(
            editor.BaselineDragSource?.BodyMesh ?? editor.Character.Body.ReadMeasurementMesh(), token);
        int count = source.Length;
        positions ??= (Vector3[])source.Clone();
        for (int index = 0; index < count; index++)
        {
            positions[index] += basis.Deltas[index] * type + basis.Deltas[count + index] * muscle +
                basis.Deltas[2 * count + index] * fat;
        }
        token.ThrowIfCancellationRequested();
    }

    private static BodySemanticDragBasis ReadBodySemanticDragBasis(RawDnaMeasurementMesh mesh, CancellationToken token)
    {
        string directory = BodyParametersPanel.BodySemanticModelDirectory;
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "index.json")));
        var root = manifest.RootElement;
        var lod = root.GetProperty("lods")[0];
        var topology = lod.GetProperty("body_topology");
        int count = mesh.Positions.Length;
        if (root.GetProperty("schema").GetString() != "HumanDuck.SemanticDifferentialCandidate" ||
            root.GetProperty("version").GetInt32() != 1 || lod.GetProperty("body_lod").GetInt32() != 0 ||
            count != topology.GetProperty("vertex_count").GetInt32() ||
            mesh.PolygonCount != topology.GetProperty("polygon_count").GetUInt32() ||
            !ulong.TryParse(topology.GetProperty("ordered_fnv1a_u64").GetString(), out ulong signature) ||
            mesh.TopologySignature != signature)
            throw new InvalidDataException("本地体型数据与当前人物的网格不匹配。");
        var deltas = MemoryMarshal.Cast<byte, Vector3>(ReadBuffer("untapered_body_delta", count * 9 * sizeof(float))).ToArray();
        var collarBytes = ReadBuffer("collar_indices", -1);
        var collar = MemoryMarshal.Cast<byte, int>(collarBytes);
        if (collar.Length is < 3 or > 256 || collarBytes.Length != collar.Length * sizeof(int))
            throw new InvalidDataException("本地体型数据缺少有效的颈口索引。");
        var ring = new Vector3[collar.Length];
        for (int index = 0; index < collar.Length; index++)
        {
            if ((uint)collar[index] >= count)
                throw new InvalidDataException("本地体型数据的颈口索引越界。");
            ring[index] = mesh.Positions[collar[index]];
        }
        for (int index = 0; index < count; index++)
        {
            if ((index & 1023) == 0)
                token.ThrowIfCancellationRequested();
            float squared = 64;
            foreach (var point in ring)
                squared = Math.Min(squared, Vector3.DistanceSquared(mesh.Positions[index], point));
            float t = Math.Clamp((MathF.Sqrt(squared) - .2f) / 7.8f, 0, 1);
            float weight = t * t * (3 - 2 * t);
            deltas[index] *= weight;
            deltas[count + index] *= weight;
            deltas[2 * count + index] *= weight;
        }
        return new(deltas);

        byte[] ReadBuffer(string key, int expectedLength)
        {
            var field = lod.GetProperty(key);
            string name = field.GetProperty("file").GetString() ?? "";
            var file = new FileInfo(Path.Combine(directory, Path.GetFileName(name)));
            int length = field.GetProperty("bytes").GetInt32();
            if (file.Length != length || (expectedLength >= 0 ? length != expectedLength : length is < 12 or > 1024))
                throw new InvalidDataException("本地体型数据长度不符。");
            byte[] data = File.ReadAllBytes(file.FullName);
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(field.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("本地体型数据校验失败。");
            return data;
        }
    }
}
