using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Vertex(Vector3 Position, Vector3 Normal, Vector3 Color);

internal sealed record MeshPart(string Node, string Material, int FirstIndex, int IndexCount, float? FiberRoughness = null,
    NativeOutfitViewportMaterial? NativeOutfit = null, CreatorBrowDraw? CreatorBrow = null);
internal readonly record struct ViewportLashMaterial(int FirstIndex, float Roughness, int CardSlice = -1);
internal sealed record AnimatedFaceMapFrame(string[] Names, float[] Values)
{
    internal string[] BlendShapeNames { get; init; } = [];
    internal float[] BlendShapeValues { get; init; } = [];
}
internal sealed record SceneRigPose(WardrobeJoint[] Joints, Vector3[] Positions, int Lod, bool HasBlendShapes = false)
{
    internal Matrix4x4[]? SkinTransforms { get; init; }
}
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct LiveVertexIndex(uint Mesh, uint Position);
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptEyeDetail(LiveVertexIndex Index, Vector3 Rest, SculptLidLink Skin, int Side);
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptSalivaDetail(LiveVertexIndex Index, Vector3 Rest, Vector2 Dental);
internal sealed record LiveVertexLayout(int Lod, int VertexStart, LiveVertexIndex[] Indices, Vector3[] Rest, Vector3[] Normals)
{
    internal SculptEyeDetail[] EyeDetails { get; init; } = [];
    internal SculptSalivaDetail[] SalivaDetails { get; init; } = [];
}

internal sealed record Scene(Vertex[] Vertices, uint[] Indices, MeshPart[] Parts,
    Vector3 Minimum, Vector3 Maximum, string[] Warnings)
{
    internal GlbBaseColors? GlbColors { get; init; }
    internal ViewportLashMaterial? LashMaterial { get; init; }
    internal static Scene Empty { get; } = new([], [], [], Vector3.Zero, Vector3.Zero, []);
    internal Vector2[] DetailUvs { get; init; } = [];
    internal MouthAppearance? Appearance { get; init; }
    internal SurfaceAppearance? Surface { get; init; }
    internal MaterialOverrides? MaterialMaps { get; init; }
    internal AnimatedFaceMapFrame? AnimatedFaceMaps { get; init; }
    internal Vector2[] SurfaceUvs { get; init; } = [];
    internal Vector3[] RestPositions { get; init; } = [];
    internal Vector3[] SurfaceLandmarks { get; init; } = [];
    internal WardrobeAppearance? Wardrobe { get; init; }
    internal WardrobeLayer[] WardrobeLayers { get; init; } = [];
    internal PreparedCreatorBrow? CreatorBrowCards { get; init; }
    internal NativeOutfitViewportRequest? NativeOutfitRequest { get; init; }
    internal NativeOutfitViewportLayer? NativeOutfitLayer { get; init; }
    internal NativeOutfitVertexAttributes? NativeOutfitAttributes { get; init; }
    internal SceneRigPose? FaceRig { get; init; }
    internal SceneRigPose? BodyRig { get; init; }
    internal LiveVertexLayout? LiveFace { get; init; }
    internal LiveVertexLayout? LiveBody { get; init; }
    internal bool IsUnboundFusionPreview { get; init; }
}

internal readonly record struct ImportProgress(int Percent, string Stage);

internal sealed class MappedImportProgress(IProgress<ImportProgress> progress, int start, int end) : IProgress<ImportProgress>
{
    public void Report(ImportProgress value) => progress.Report(new(start + (end - start) * value.Percent / 100, value.Stage));
}
