using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct LiveHeadTilt(float Pitch, float Roll)
{
    internal const float Limit = 45;

    internal static LiveHeadTilt From(AppleArkitLiveLinkFrame frame) => new(
        Math.Clamp(frame.Rotations[1] * 180f, -Limit, Limit),
        Math.Clamp(frame.Rotations[2] * 180f, -Limit, Limit));
}
