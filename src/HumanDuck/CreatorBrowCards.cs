using System.Numerics;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed record CreatorBrowAsset(Vertex[] Vertices, uint[] Indices, Vector2[] Uvs, NativeOutfitViewportTexture Coverage);
internal sealed record PreparedCreatorBrow(CreatorBrowAsset Asset, WardrobeWeights[] Skin);
internal sealed record CreatorBrowDraw(NativeOutfitViewportTexture Coverage, int VertexStart, Vector2[] Uvs);

internal static class CreatorBrowCards
{
    internal const string HeadSha256 = "A80FA193DCBE2AE2D8E17ACAD85095E58A80416001E985D6B4C6C90CBCBD7D5C";
    internal const string GeometrySha256 = "3730EDBDC40AC02592EC7C68800AB5C1FB67C6C37DB2EFB937E35E0A96822428";
    internal const string CoverageSha256 = "0CA719E93656FE95E75D7A0BD4EF87B144C5522C5E695BE78CA0EFC553DDF89E";
    private const int VertexCount = 56, IndexCount = 84, Width = 512, Height = 128;
    private static readonly string AssetDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorBrowCards");
    private static readonly Lazy<CreatorBrowAsset?> Local = new(() => Load(AssetDirectory));
    private static readonly Lazy<BrowSurfaceAnchors?> Anchors = new(() => BrowSurfaceAnchors.Read(
        Path.Combine(AssetDirectory, "BrowSurfaceAnchors.json")));
    internal static CreatorBrowAsset? Current => Local.Value;
    internal static BrowSurfaceAnchors? SurfaceAnchors => Anchors.Value;

    private static CreatorBrowAsset? Load(string directory)
    {
        try
        {
            byte[]? geometry = ReadExact(Path.Combine(directory, "group0-lod0.hdc1"), 12 + VertexCount * 60 + IndexCount * 4, GeometrySha256);
            byte[]? coverage = ReadExact(Path.Combine(directory, "group0-lod0.r8"), Width * Height, CoverageSha256);
            if (geometry is null || coverage is null)
                return null;
            using var input = new BinaryReader(new MemoryStream(geometry, writable: false));
            if (input.ReadUInt32() != 0x31434448 || input.ReadInt32() != VertexCount || input.ReadInt32() != IndexCount)
                return null;
            var vertices = new Vertex[VertexCount];
            var uvs = new Vector2[VertexCount];
            for (int i = 0; i < vertices.Length; i++)
            {
                var position = ReadVector(input);
                var normal = ReadVector(input);
                var tangent = ReadVector(input);
                var root = new Vector2(input.ReadSingle(), input.ReadSingle());
                var atlas = new Vector2(input.ReadSingle(), input.ReadSingle());
                input.ReadUInt32(); // Native guide vertex retained in HDC1 for provenance.
                input.ReadUInt32(); // Native guide interpolation is not a DNA skinning weight.
                if (!Finite(position) || !Finite(normal) || !Finite(tangent) || !float.IsFinite(root.X) || !float.IsFinite(root.Y) ||
                    atlas.X is not (>= 0 and <= 1) || atlas.Y is not (>= 0 and <= 1) || normal.LengthSquared() is not (> .5f and < 1.5f))
                    return null;
                vertices[i] = new(NativeOutfitPreview.MetaHumanPosition(position),
                    Vector3.Normalize(NativeOutfitPreview.MetaHumanNormal(normal)), Vector3.One);
                uvs[i] = atlas;
            }
            var indices = new uint[IndexCount];
            for (int i = 0; i < indices.Length; i++)
                if ((indices[i] = input.ReadUInt32()) >= VertexCount)
                    return null;
            var rgba = new byte[coverage.Length * 4];
            for (int i = 0; i < coverage.Length; i++)
            {
                rgba[i * 4] = coverage[i];
                rgba[i * 4 + 3] = 255;
            }
            return new(vertices, indices, uvs, new(Width, Height, Srgb: false, rgba));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[]? ReadExact(string path, int length, string sha256)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != length)
            return null;
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return Convert.ToHexString(SHA256.HashData(bytes)) == sha256 ? bytes : null;
    }

    private static Vector3 ReadVector(BinaryReader input) => new(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
