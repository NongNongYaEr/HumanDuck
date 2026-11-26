using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal Scene EvaluateRawAnimation(float[] controls, WardrobeAppearance? wardrobe, CancellationToken token = default)
    {
        Matrix4x4[]? palette = wardrobe?.HasFacePieces == true ? new Matrix4x4[Metadata.JointCount] : null;
        var scene = EvaluateFaceScene(controls, palette, rawAnimation: true);
        return AttachFaceWardrobe(scene, wardrobe, palette, token);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateRawAnimation(nint face, float* values, uint count, Vertex* vertices,
        uint vertexCount, Matrix4x4* facePalette, uint faceJoints, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterRawAnimation(nint face, nint body, in BodyPose pose, float* values,
        uint count, Vertex* faceVertices, uint faceCount, Vertex* bodyVertices, uint bodyCount,
        Matrix4x4* facePalette, uint faceJoints, Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterRawHeadTilt(nint face, nint body, in BodyPose pose,
        in LiveHeadTilt tilt, float* values, uint count, Vertex* faceVertices, uint faceCount, Vertex* bodyVertices, uint bodyCount,
        Matrix4x4* facePalette, uint faceJoints, Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluateCharacterBodyAnimation(nint face, nint body, Matrix4x4* animation,
        uint animationJoints, int rawFace, float* values, uint count, Vertex* faceVertices, uint faceCount,
        Vertex* bodyVertices, uint bodyCount, Matrix4x4* facePalette, uint faceJoints,
        Matrix4x4* bodyPalette, uint bodyJoints, byte* error, uint capacity);
}
