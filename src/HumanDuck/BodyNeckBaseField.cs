using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyNeckBaseFrame(Vector3 Reference, Vector3 Center, Vector3 Normal, Vector3 LengthLower, float UpperY)
{
    internal BodyNeckBaseFrame Canonical => new(MirrorX(Reference), MirrorX(Center), MirrorX(Normal), MirrorX(LengthLower), UpperY);

    internal static Vector3 MirrorX(Vector3 point) => new(-point.X, point.Y, point.Z);
}

internal sealed class BodyNeckBaseField
{
    internal const string Measurement = "Neck Base";

    private readonly BodyNeckBaseFrame frame;
    private readonly Vector3[] protectedPoints;

    private BodyNeckBaseField(BodyNeckBaseFrame frame, Vector3[] protectedPoints)
    {
        this.frame = frame;
        this.protectedPoints = protectedPoints;
    }

    internal BodyNeckBaseFrame NativeFrame => frame.Canonical;
    internal Vector3[] CanonicalProtectedPoints() => Array.ConvertAll(protectedPoints, BodyNeckBaseFrame.MirrorX);

    internal static BodyNeckBaseField Create(BodyMeasurementAtlas atlas, BodyMeasurementSnapshot snapshot,
        ReadOnlySpan<Vector3> headRaw, float jawYcm)
    {
        var definition = atlas.Contours.Single(line => line.Name == Measurement);
        var basePoints = snapshot.Contours[Measurement].Points;
        var length = atlas.Contours.Single(line => line.Name == "Neck Length").Vertices.Span;
        var waist = atlas.Contours.Single(line => line.Name == "Neck to Waist").Vertices.Span;
        int shoulder = atlas.Contours.Single(line => line.Name == "Shoulder Height").Vertices.Span[1];
        var anchor = definition.Vertices.Span[0];
        if (basePoints.Length < 3 || anchor != waist[0] || !float.IsFinite(jawYcm) ||
            (uint)anchor >= (uint)headRaw.Length || (uint)shoulder >= (uint)headRaw.Length ||
            (uint)length[0] >= (uint)headRaw.Length || (uint)length[1] >= (uint)headRaw.Length ||
            (uint)waist[1] >= (uint)headRaw.Length || (uint)waist[2] >= (uint)headRaw.Length)
            throw new InvalidDataException("当前人物缺少颈根围形变所需的头部测量锚点。");

        var reference = headRaw[anchor];
        Vector3 center = Vector3.Zero;
        foreach (var point in basePoints)
            center += point;
        center = (center / basePoints.Length) with { X = reference.X };
        var normal = Vector3.Normalize(definition.Normal);
        var protectedPoints = snapshot.Contours["Shoulder to Apex"].Points.ToList();
        protectedPoints.AddRange([headRaw[shoulder], headRaw[length[0]], headRaw[waist[1]], headRaw[waist[2]]]);
        if (jawYcm - .5f <= basePoints.Min(point => point.Y) + 1f)
            throw new InvalidDataException("颈根围与下颌之间没有足够空间。");
        return new(new(reference, center, normal, headRaw[length[1]], jawYcm - .5f), [.. protectedPoints]);
    }

    // Keep this map in sync with neckbasefit::Frame::Offset.
    internal Vector3 Warp(Vector3 rawPoint, float scale)
    {
        if (scale == 0 || rawPoint.Y >= frame.UpperY)
            return Vector3.Zero;
        float planeOffset = Vector3.Dot(rawPoint - frame.Reference, frame.Normal);
        float band = 1 - Smooth(.40f, 2.65f, MathF.Abs(planeOffset));
        if (band == 0)
            return Vector3.Zero;
        float distance = float.PositiveInfinity;
        foreach (var point in protectedPoints)
            distance = MathF.Min(distance, Vector3.Distance(rawPoint, point));
        float front = Smooth(.60f, 2.25f, Vector3.Distance(rawPoint, frame.Reference));
        float length = Smooth(.50f, 1.65f, Vector3.Distance(rawPoint, frame.LengthLower));
        float landmarks = Smooth(.65f, 1.55f, distance);
        var radius = rawPoint - frame.Center;
        radius -= Vector3.Dot(radius, frame.Normal) * frame.Normal;
        float width = 1 - Smooth(6.5f, 8.2f, radius.Length());
        float face = 1 - Smooth(frame.UpperY - .9f, frame.UpperY, rawPoint.Y);
        return radius * (scale * band * front * length * landmarks * width * face);
    }

    private static float Smooth(float first, float last, float value)
    {
        float t = Math.Clamp((value - first) / (last - first), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
