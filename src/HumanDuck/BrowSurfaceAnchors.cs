using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal sealed record BrowVertexAnchor(int A, int B, int C, Vector3 Barycentric, Vector3 Offset, Vector3 Normal,
    float EdgeLength, float Altitude);

internal sealed record BrowSurfaceAnchors(int Version, string SourceHeadSha256, string GeometrySha256,
    string FaceTopologySha256, BrowVertexAnchor[] Vertices)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };
    internal const string AnchorSha256 = "33E7C65230754DF6566D7FEFAF65A85A576B433606CC296B7E031B3703CEC065";
    private readonly record struct TriangleFrame(Vector3 Tangent, Vector3 Bitangent, Vector3 Normal, float EdgeLength, float Altitude)
    {
        internal Vector3 World(Vector3 value) => Tangent * value.X + Bitangent * value.Y + Normal * value.Z;
    }

    internal static BrowSurfaceAnchors? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is < 100 or > 64 * 1024 || Convert.ToHexString(SHA256.HashData(stream)) != AnchorSha256)
                return null;
            stream.Position = 0;
            var anchors = JsonSerializer.Deserialize<BrowSurfaceAnchors>(stream, JsonOptions);
            return anchors is { Version: 1, Vertices.Length: 56 } && anchors.SourceHeadSha256 == CreatorBrowCards.HeadSha256 &&
                anchors.GeometrySha256 == CreatorBrowCards.GeometrySha256 && anchors.FaceTopologySha256 is { Length: 64 }
                ? anchors : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal PreparedCreatorBrow? Rebind(CreatorBrowAsset asset, Scene neutral, WardrobeWeights[] weights, CancellationToken token)
    {
        var mesh = HeadPart(neutral);
        if (mesh is null || weights.Length != neutral.Vertices.Length || Vertices.Length != asset.Vertices.Length ||
            !FaceTopologySha256.Equals(Topology(neutral, mesh), StringComparison.OrdinalIgnoreCase))
            return null;

        var positions = new Vertex[Vertices.Length];
        var skin = new WardrobeWeights[Vertices.Length];
        for (int i = 0; i < Vertices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var anchor = Vertices[i];
            if ((uint)anchor.A >= (uint)weights.Length || (uint)anchor.B >= (uint)weights.Length ||
                (uint)anchor.C >= (uint)weights.Length || !ValidBarycentric(anchor.Barycentric) ||
                !(anchor.EdgeLength > 0 && anchor.Altitude > 0) || Frame(neutral, anchor.A, anchor.B, anchor.C) is not { } frame)
                return null;
            float scaleU = frame.EdgeLength / anchor.EdgeLength, scaleV = frame.Altitude / anchor.Altitude;
            if (scaleU is not (>= .4f and <= 2.5f) || scaleV is not (>= .4f and <= 2.5f))
                return null;
            var bary = anchor.Barycentric;
            var position = neutral.Vertices[anchor.A].Position * bary.X + neutral.Vertices[anchor.B].Position * bary.Y +
                neutral.Vertices[anchor.C].Position * bary.Z;
            var offset = frame.World(anchor.Offset * new Vector3(scaleU, scaleV, 1));
            var normal = frame.World(anchor.Normal);
            var source = asset.Vertices[i];
            if (offset.LengthSquared() is not (<= .012f * .012f) || normal.LengthSquared() is not (> .5f and < 1.5f) ||
                Vector3.Dot(normal, source.Normal) is not (>= .5f) ||
                Vector3.DistanceSquared(position + offset, source.Position) is not (<= .02f * .02f))
                return null;
            positions[i] = source with { Position = position + offset, Normal = Vector3.Normalize(normal) };
            skin[i] = WardrobeGeometry.BlendCreatorBrowWeights(weights[anchor.A], weights[anchor.B], weights[anchor.C], bary);
        }
        for (int i = 0; i < asset.Indices.Length; i += 3)
        {
            uint a = asset.Indices[i], b = asset.Indices[i + 1], c = asset.Indices[i + 2];
            var before = Vector3.Cross(asset.Vertices[b].Position - asset.Vertices[a].Position,
                asset.Vertices[c].Position - asset.Vertices[a].Position);
            var after = Vector3.Cross(positions[b].Position - positions[a].Position, positions[c].Position - positions[a].Position);
            float area = after.Length() / before.Length();
            float dot = Vector3.Dot(Vector3.Normalize(before), Vector3.Normalize(after));
            if (area is not (>= .3f and <= 3.3f) || dot is not (>= .25f))
                return null;
        }
        return new(asset with { Vertices = positions }, skin);
    }

    private static MeshPart? HeadPart(Scene neutral) => neutral.Parts.FirstOrDefault(part =>
        part.Node.Equals("head_lod0_mesh", StringComparison.OrdinalIgnoreCase));

    private static string Topology(Scene neutral, MeshPart mesh) => Convert.ToHexString(SHA256.HashData(
        MemoryMarshal.AsBytes(neutral.Indices.AsSpan(mesh.FirstIndex, mesh.IndexCount))));

    private static bool ValidBarycentric(Vector3 value) => value.X >= 0 && value.Y >= 0 && value.Z >= 0 &&
        MathF.Abs(value.X + value.Y + value.Z - 1) < .0001f;

    private static TriangleFrame? Frame(Scene neutral, int a, int b, int c)
    {
        var u = neutral.Vertices[b].Position - neutral.Vertices[a].Position;
        var v = neutral.Vertices[c].Position - neutral.Vertices[a].Position;
        float edge = u.Length();
        var normal = Vector3.Cross(u, v);
        if (!(edge > 1e-7f && normal.LengthSquared() > 1e-19f))
            return null;
        u /= edge;
        normal = Vector3.Normalize(normal);
        var bitangent = Vector3.Cross(normal, u);
        return new(u, bitangent, normal, edge, Vector3.Dot(v, bitangent));
    }
}

internal static partial class WardrobeGeometry
{
    internal static WardrobeWeights BlendCreatorBrowWeights(WardrobeWeights a, WardrobeWeights b, WardrobeWeights c,
        Vector3 barycentric) => BlendWeights(a, b, c, barycentric);
}
