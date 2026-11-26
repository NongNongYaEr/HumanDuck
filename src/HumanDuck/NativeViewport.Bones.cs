using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private SceneRigPose? faceBonePose;
    private SceneRigPose? bodyBonePose;
    private ViewportBoneOptions? displayedBones;
    private bool bonePoseChanged;
    private bool hasBoneOverlay;
    private readonly List<ViewportBoneSegment> boneSegments = [];

    private void SetBoneScene(Scene scene)
    {
        bonePoseChanged |= !ReferenceEquals(faceBonePose, scene.FaceRig) || !ReferenceEquals(bodyBonePose, scene.BodyRig);
        faceBonePose = scene.FaceRig;
        bodyBonePose = scene.BodyRig;
    }

    private void UpdateBoneOverlay(ViewportBoneOptions? options)
    {
        if (options is { Face: false, Body: false })
            options = null;
        if (options == displayedBones && (!bonePoseChanged || options is null))
            return;

        boneSegments.Clear();
        if (options is { } value)
            ViewportBoneGeometry.Append(boneSegments, faceBonePose, bodyBonePose, value);
        if (boneSegments.Count > 0 || hasBoneOverlay)
        {
            byte* error = stackalloc byte[ErrorSize];
            fixed (ViewportBoneSegment* data = CollectionsMarshal.AsSpan(boneSegments))
                if (HdSetBoneOverlay(handle, data, (uint)boneSegments.Count, error, ErrorSize) == 0)
                    throw Failure("骨骼叠加上传失败", error);
        }
        hasBoneOverlay = boneSegments.Count > 0;
        displayedBones = options;
        bonePoseChanged = false;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetBoneOverlay(nint view, ViewportBoneSegment* segments, uint count,
        byte* error, uint capacity);
}
