using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyPose(float LeftArm, float RightArm, float LeftElbow, float RightElbow,
    float LeftKnee, float RightKnee, float HeadTurn)
{
    internal static ReadOnlySpan<int> Maximums => [65, 65, 105, 105, 100, 100, 55];
    internal static int Minimum(int axis) => axis == 6 ? -55 : 0;

    internal void CopyAngles(Span<float> angles)
    {
        angles[0] = LeftArm;
        angles[1] = RightArm;
        angles[2] = LeftElbow;
        angles[3] = RightElbow;
        angles[4] = LeftKnee;
        angles[5] = RightKnee;
        angles[6] = HeadTurn;
    }

    internal bool IsSupported()
    {
        Span<float> angles = stackalloc float[7];
        CopyAngles(angles);
        for (int i = 0; i < angles.Length; i++)
            if (!float.IsFinite(angles[i]) || angles[i] != MathF.Round(angles[i]) ||
                angles[i] < Minimum(i) || angles[i] > Maximums[i])
                return false;
        return true;
    }
}
