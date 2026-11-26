using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    private sealed record PreviewLodMetadata(int VertexCount, int IndexCount, MeshPart[] Parts);
    private sealed record PreviewLodLayout(int Lod, MeshPart[] Parts, uint[] Indices, Vector2[] DetailUvs, SurfaceLayout Surface);
    private readonly Dictionary<ushort, PreviewLodLayout> previewLods = [];
    private Vector3[]? previewLandmarks;

    internal Scene EvaluatePreviewLod(float[] controls, int lod, CancellationToken token = default, bool rawAnimation = false)
    {
        token.ThrowIfCancellationRequested();
        if (lod == 0)
            return rawAnimation ? EvaluateRawAnimation(controls, WardrobeAppearance, token) :
                EvaluateWardrobe(controls, WardrobeAppearance, token);
        ushort level = PreviewLod(lod);
        var wardrobe = WardrobeAppearance;
        var palette = new Matrix4x4[Metadata.JointCount];
        var animatedMaps = NewAnimatedMapFrame();
        PreviewLodLayout layout;
        Vertex[] vertices;
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            layout = GetPreviewLodLocked(level, error);
            vertices = EvaluatePreviewVerticesLocked(level, controls, layout.Surface.Rest.Length, palette, error, rawAnimation);
            ReadAnimatedMapsLocked(animatedMaps, error);
        }
        var scene = WithRigPose(BuildPreviewLodScene(layout, vertices, animatedMaps), palette, lod);
        return AttachFaceWardrobe(scene, wardrobe, palette, token);
    }

    internal (Scene Face, Scene Body) EvaluateCharacterPreviewLod(DnaDocument body, float[] controls, BodyPose pose,
        int headLod, int bodyLod, CancellationToken token, bool rawAnimation = false,
        Matrix4x4[]? bodyAnimation = null, LiveHeadTilt headTilt = default)
    {
        if (headLod == 0 && bodyLod == 0)
            return EvaluateCharacterWardrobe(body, controls, pose, WardrobeAppearance, token, rawAnimation, bodyAnimation, headTilt);
        token.ThrowIfCancellationRequested();
        ushort headLevel = PreviewLod(headLod), bodyLevel = body.PreviewLod(bodyLod);
        var wardrobe = WardrobeAppearance;
        var facePalette = new Matrix4x4[Metadata.JointCount];
        var bodyPalette = new Matrix4x4[body.Metadata.JointCount];
        var animatedMaps = NewAnimatedMapFrame();
        PreviewLodLayout faceLayout, bodyLayout;
        Vertex[] faceVertices, bodyVertices;
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        lock (body.gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            ObjectDisposedException.ThrowIf(body.handle == 0, body);
            faceLayout = GetPreviewLodLocked(headLevel, error);
            bodyLayout = body.GetPreviewLodLocked(bodyLevel, error);
            faceVertices = new Vertex[faceLayout.Surface.Rest.Length];
            bodyVertices = new Vertex[bodyLayout.Surface.Rest.Length];
            fixed (float* values = controls)
            fixed (Vertex* face = faceVertices, figure = bodyVertices)
            fixed (Matrix4x4* faceSkin = facePalette, bodySkin = bodyPalette)
            fixed (Matrix4x4* animation = bodyAnimation)
            {
                int evaluated = rawAnimation || bodyAnimation is not null || headTilt != default
                    ? HdDnaEvaluateCharacterAnimationPreviewLod(handle, body.handle, headLevel, bodyLevel, pose,
                        headTilt, rawAnimation ? 1 : 0, animation, (uint)(bodyAnimation?.Length ?? 0), values,
                        (uint)controls.Length, face, (uint)faceVertices.Length, figure, (uint)bodyVertices.Length,
                        faceSkin, (uint)facePalette.Length, bodySkin, (uint)bodyPalette.Length, error, ErrorSize)
                    : HdDnaEvaluateCharacterPreviewLod(handle, body.handle, headLevel, bodyLevel, pose, values,
                        (uint)controls.Length, face, (uint)faceVertices.Length, figure, (uint)bodyVertices.Length,
                        faceSkin, (uint)facePalette.Length, bodySkin, (uint)bodyPalette.Length, error, ErrorSize);
                if (evaluated == 0)
                    throw Failure("头身预览 LOD 变形计算失败", error);
            }
            ReadAnimatedMapsLocked(animatedMaps, error);
        }
        var headScene = WithRigPose(BuildPreviewLodScene(faceLayout, faceVertices, animatedMaps), facePalette, headLod);
        var bodyScene = body.WithRigPose(body.BuildPreviewLodScene(bodyLayout, bodyVertices), bodyPalette, bodyLod);
        var dressedHead = AttachFaceWardrobe(headScene, wardrobe, facePalette, token);
        return (dressedHead, body.AttachBodyWardrobe(bodyScene, wardrobe, bodyPalette, token, dressedHead.NativeOutfitRequest));
    }

    private ushort PreviewLod(int lod) => lod >= 0 && lod < Metadata.LodCount ? (ushort)lod :
        throw new ArgumentOutOfRangeException(nameof(lod), "预览 LOD 超出 DNA 的范围。");

    private PreviewLodLayout GetPreviewLodLocked(ushort lod, byte* error)
    {
        if (previewLods.TryGetValue(lod, out var cached))
            return cached;
        if (lod == 0)
            return previewLods[lod] = new(lod, Metadata.Parts, this.indices, this.detailUvs, surfaceLayout ??= ReadSurfaceLayout());

        uint length = HdDnaPreviewLodMetadata(handle, lod, null, 0, error, ErrorSize);
        if (length is 0 or > 4 * 1024 * 1024)
            throw Failure("预览 LOD 信息读取失败", error);
        var json = new byte[length];
        fixed (byte* data = json)
            if (HdDnaPreviewLodMetadata(handle, lod, data, length, error, ErrorSize) != length)
                throw Failure("预览 LOD 信息读取失败", error);
        var metadata = JsonSerializer.Deserialize<PreviewLodMetadata>(json) ??
            throw new InvalidDataException("预览 LOD 信息无法读取。");
        var indices = new uint[metadata.IndexCount];
        var surfaceUvs = new Vector2[metadata.VertexCount];
        Vector2[] detailUvs = metadata.Parts.Any(part => part.Node.StartsWith("eyelashes_", StringComparison.OrdinalIgnoreCase) ||
            part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase)) ? new Vector2[metadata.VertexCount] : [];
        fixed (uint* indexData = indices)
        fixed (Vector2* surface = surfaceUvs, detail = detailUvs)
            if (HdDnaPreviewLodGeometry(handle, lod, indexData, (uint)indices.Length, surface, detail,
                    (uint)surfaceUvs.Length, error, ErrorSize) == 0)
                throw Failure("预览 LOD 网格读取失败", error);

        var neutral = EvaluatePreviewVerticesLocked(lod, NeutralControls(), metadata.VertexCount, null, error);
        var rest = new Vector3[neutral.Length];
        var normals = new Vector3[neutral.Length];
        for (int i = 0; i < rest.Length; i++)
        {
            rest[i] = neutral[i].Position;
            normals[i] = neutral[i].Normal;
        }
        var landmarks = previewLandmarks ??= surfaceLayout?.Landmarks ?? ReadSurfaceLandmarks(error);
        return previewLods[lod] = new(lod, metadata.Parts, indices, detailUvs, new(surfaceUvs, rest, landmarks, normals));
    }

    private Vertex[] EvaluatePreviewVerticesLocked(ushort lod, float[] controls, int vertexCount, Matrix4x4[]? palette,
        byte* error, bool rawAnimation = false)
    {
        var vertices = new Vertex[vertexCount];
        fixed (float* values = controls)
        fixed (Vertex* data = vertices)
        fixed (Matrix4x4* skin = palette)
        {
            uint joints = (uint)(palette?.Length ?? 0);
            int evaluated = rawAnimation
                ? HdDnaEvaluateRawAnimationPreviewLod(handle, lod, values, (uint)controls.Length, data, (uint)vertexCount,
                    skin, joints, error, ErrorSize)
                : HdDnaEvaluatePreviewLod(handle, lod, values, (uint)controls.Length, data, (uint)vertexCount,
                    skin, joints, error, ErrorSize);
            if (evaluated == 0)
                throw Failure("预览 LOD 变形计算失败", error);
        }
        return vertices;
    }

    private Scene BuildPreviewLodScene(PreviewLodLayout layout, Vertex[] vertices, AnimatedFaceMapFrame? animatedMaps = null) =>
        WithLiveVertexLayout(MakeScene(vertices, layout.Indices, layout.Parts), layout.Lod) with
        {
            DetailUvs = layout.DetailUvs, Appearance = Appearance,
            Surface = SurfaceAppearance == HumanDuck.SurfaceAppearance.Default ? null : SurfaceAppearance,
            MaterialMaps = MaterialMaps is { IsActive: true } ? MaterialMaps : null, AnimatedFaceMaps = animatedMaps,
            SurfaceUvs = layout.Surface.Uvs, RestPositions = layout.Surface.Rest, SurfaceLandmarks = layout.Surface.Landmarks
        };

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaPreviewLodMetadata(nint document, ushort lod, byte* output, uint outputCapacity,
        byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPreviewLodGeometry(nint document, ushort lod, uint* indices, uint indexCount,
        Vector2* surfaceUvs, Vector2* detailUvs, uint vertexCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluatePreviewLod(nint document, ushort lod, float* values, uint count, Vertex* vertices,
        uint vertexCount, Matrix4x4* palette, uint jointCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterPreviewLod(nint face, nint body, ushort faceLod, ushort bodyLod,
        in BodyPose pose, float* values, uint count, Vertex* faceVertices, uint faceCount, Vertex* bodyVertices, uint bodyCount,
        Matrix4x4* facePalette, uint faceJoints, Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateRawAnimationPreviewLod(nint face, ushort lod, float* values, uint count,
        Vertex* vertices, uint vertexCount, Matrix4x4* palette, uint jointCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterAnimationPreviewLod(nint face, nint body, ushort faceLod, ushort bodyLod,
        in BodyPose pose, in LiveHeadTilt tilt, int rawFace, Matrix4x4* animation, uint animationJoints, float* values, uint count,
        Vertex* faceVertices, uint faceCount, Vertex* bodyVertices, uint bodyCount, Matrix4x4* facePalette, uint faceJoints,
        Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);
}
