using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    private WardrobeJoint[]? wardrobeSkeleton;
    private WardrobeWeights[]? wardrobeWeights;
    internal sealed record NativeOutfitState(PreparedNativeOutfitViewport Prepared, NativeOutfitPreviewArchive Archive)
    {
        internal bool Matches(DnaDocument? body, UnrealOutfitAsset? selection) => Prepared.IsForBody(body) &&
            Prepared.Select(selection) is not null;
    }
    private NativeOutfitState? nativeOutfitPreview;
    internal WardrobeAppearance? WardrobeAppearance { get; set; }
    internal bool IsBody => isBody;
    internal NativeOutfitState? NativeOutfitPreview
    {
        get => Volatile.Read(ref nativeOutfitPreview);
        set => Volatile.Write(ref nativeOutfitPreview, value);
    }

    internal NativeOutfitPreviewArchive? OutfitCacheForSave(UnrealOutfitAsset? selection)
    {
        var state = NativeOutfitPreview;
        return state?.Prepared.Select(selection) is not null ? state.Archive : null;
    }

    internal void PrepareNativeOutfitPreview(DnaDocument body, UnrealOutfitAsset selection, NativeOutfitPreviewArchive archive, CancellationToken token)
        => NativeOutfitPreview = CreateNativeOutfitPreview(body, selection, archive, token);

    internal NativeOutfitState CreateNativeOutfitPreview(DnaDocument body, UnrealOutfitAsset selection,
        NativeOutfitPreviewArchive archive, CancellationToken token)
    {
        if (!archive.Descriptor.Fit.Matches(NativeOutfitPreviewFitKey.For(selection)))
            throw new InvalidDataException("原生 Outfit 缓存的衣橱资产、尺码或拟合设置与当前处方不匹配。");
        var prepared = PreparedNativeOutfitViewport.Prepare(this, body, selection, archive.Manifest, token);
        token.ThrowIfCancellationRequested();
        return new(prepared, archive);
    }

    internal Scene EvaluateNeutralWithoutWardrobe() => EvaluateFaceScene(NeutralControls());

    internal Scene EvaluateWardrobe(float[] controls, WardrobeAppearance? wardrobe, CancellationToken token)
    {
        Matrix4x4[]? palette = wardrobe?.HasFacePieces == true ? new Matrix4x4[Metadata.JointCount] : null;
        var scene = EvaluateFaceScene(controls, palette);
        return AttachFaceWardrobe(scene, wardrobe, palette, token);
    }

    private Scene AttachFaceWardrobe(Scene scene, WardrobeAppearance? wardrobe, Matrix4x4[]? palette, CancellationToken token)
    {
        if (wardrobe is null || wardrobe.IsEmpty)
            return scene;
        return scene with { Wardrobe = wardrobe,
            WardrobeLayers = WardrobeBuild.Face(this, wardrobe, token).Select(piece => new WardrobeLayer(piece, palette)).ToArray(),
            CreatorBrowCards = scene.FaceRig is { Lod: 0 }
                ? WardrobeBuild.CreatorBrow(this, wardrobe.Eyebrows, token) : null,
            NativeOutfitRequest = NativeOutfitPreview?.Prepared.Select(wardrobe.WornUnrealOutfit) };
    }

    internal Scene AttachBodyWardrobe(Scene scene, WardrobeAppearance? wardrobe, Matrix4x4[]? palette, CancellationToken token,
        NativeOutfitViewportRequest? outfit = null)
    {
        if (outfit is { } request && request.Prepared.Attach(this, request, palette) is { } layer)
            return scene with { NativeOutfitLayer = layer, WardrobeLayers = [] };
        if (wardrobe?.Top is null && wardrobe?.Bottom is null)
            return scene;
        return scene with { WardrobeLayers = WardrobeBuild.Body(this, wardrobe, token)
            .Select(piece => new WardrobeLayer(piece, palette)).ToArray() };
    }

    internal WardrobeJoint[] ReadWardrobeSkeleton()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (wardrobeSkeleton is { } cached)
                return cached;
            byte* error = stackalloc byte[ErrorSize];
            uint bytes = HdDnaWardrobeSkeleton(handle, null, 0, error, ErrorSize);
            if (bytes is 0 or > 8 * 1024 * 1024)
                throw Failure("衣橱无法读取 DNA 骨骼", error);
            var json = new byte[bytes];
            fixed (byte* output = json)
                if (HdDnaWardrobeSkeleton(handle, output, bytes, error, ErrorSize) != bytes)
                    throw Failure("衣橱无法读取 DNA 骨骼", error);
            var result = JsonSerializer.Deserialize<WardrobeJoint[]>(json);
            if (result is null || result.Length != Metadata.JointCount || result.Any(joint => joint is null ||
                string.IsNullOrWhiteSpace(joint.Name) || joint.NeutralWorld is not { Length: 16 }))
                throw new InvalidDataException("衣橱骨骼与 DNA 布局不一致。");
            return wardrobeSkeleton = result;
        }
    }

    internal WardrobeWeights[] ReadWardrobeWeights()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (wardrobeWeights is { } cached)
                return cached;
            byte* error = stackalloc byte[ErrorSize];
            var weights = new WardrobeWeights[Metadata.VertexCount];
            fixed (WardrobeWeights* output = weights)
                if (HdDnaWardrobeSkinWeights(handle, output, (uint)weights.Length, error, ErrorSize) == 0)
                    throw Failure("衣橱无法读取 DNA 蒙皮权重", error);
            return wardrobeWeights = weights;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaWardrobeSkeleton(nint document, byte* output, uint bufferBytes, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaWardrobeSkinWeights(nint document, WardrobeWeights* output, uint count,
        byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateWithSkin(nint document, float* values, uint count, Vertex* vertices,
        uint vertexCount, Matrix4x4* palette, uint jointCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterWithSkin(nint face, nint body, in BodyPose pose, float* values,
        uint count, Vertex* faceVertices, uint faceCount, Vertex* bodyVertices, uint bodyCount,
        Matrix4x4* facePalette, uint faceJoints, Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);
}
