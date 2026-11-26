using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ViewportBoneVertex(Vector3 Position, uint Color);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ViewportBoneSegment(ViewportBoneVertex First, ViewportBoneVertex Last);

internal static class ViewportBoneGeometry
{
    private const int SegmentLimit = 65536;
    private const int CircleSides = 10;
    private const int DetailSegmentsPerJoint = CircleSides * 3 + 8;
    private static readonly Vector2[] Circle = Enumerable.Range(0, CircleSides).Select(index =>
    {
        var (sin, cos) = MathF.SinCos(index * (MathF.Tau / CircleSides));
        return new Vector2(cos, sin);
    }).ToArray();

    internal static void Append(List<ViewportBoneSegment> segments, SceneRigPose? face, SceneRigPose? body,
        ViewportBoneOptions options)
    {
        var faceOrdinals = ActiveOrdinals(options.Face ? face : null, out int faceCount);
        var bodyOrdinals = ActiveOrdinals(options.Body ? body : null, out int bodyCount);
        int total = faceCount + bodyCount;
        if (total == 0)
            return;

        // A very large rig can still show the hierarchy without constructing a glyph for each joint.
        bool detailed = total <= SegmentLimit / DetailSegmentsPerJoint;
        int faceLimit = Math.Min(faceCount, SegmentLimit - Math.Min(bodyCount, SegmentLimit / 2));
        segments.EnsureCapacity(Math.Min(SegmentLimit, total * (detailed ? DetailSegmentsPerJoint : 1)));
        if (faceCount > 0)
            AddRig(segments, face!, faceOrdinals, Radius(options.FaceSize), detailed, faceLimit);
        if (bodyCount > 0)
            AddRig(segments, body!, bodyOrdinals, Radius(options.BodySize), detailed, SegmentLimit - faceLimit);
    }

    private static int[] ActiveOrdinals(SceneRigPose? rig, out int count)
    {
        count = 0;
        if (rig is null || rig.Lod is < 0 or >= 64)
            return [];

        ulong level = 1UL << rig.Lod;
        var ordinals = new int[Math.Min(rig.Joints.Length, rig.Positions.Length)];
        Array.Fill(ordinals, -1);
        for (int index = 0; index < ordinals.Length; index++)
            if ((rig.Joints[index].LodMask & level) != 0 && Finite(rig.Positions[index]))
                ordinals[index] = count++;
        return ordinals;
    }

    private static void AddRig(List<ViewportBoneSegment> segments, SceneRigPose rig, int[] ordinals, float radius,
        bool detailed, int limit)
    {
        for (int index = 0; index < ordinals.Length; index++)
        {
            int ordinal = ordinals[index];
            if (ordinal < 0 || ordinal >= limit)
                continue;
            var center = rig.Positions[index];
            if (detailed && radius > 0)
            {
                uint color = Color(ordinal);
                AddCircle(segments, center, Vector3.UnitX * radius, Vector3.UnitY * radius, color);
                AddCircle(segments, center, Vector3.UnitY * radius, Vector3.UnitZ * radius, color);
                AddCircle(segments, center, Vector3.UnitZ * radius, Vector3.UnitX * radius, color);
            }

            int parent = rig.Joints[index].Parent;
            if ((uint)parent < (uint)ordinals.Length && ordinals[parent] >= 0)
                AddConnection(segments, rig.Positions[parent], center, detailed ? radius : 0, Color(ordinals[parent]));
        }
    }

    private static void AddCircle(List<ViewportBoneSegment> segments, Vector3 center, Vector3 first, Vector3 second, uint color)
    {
        Vector3 previous = center + first;
        for (int side = 1; side <= CircleSides; side++)
        {
            var direction = Circle[side % CircleSides];
            Vector3 next = center + first * direction.X + second * direction.Y;
            AddSegment(segments, previous, next, color);
            previous = next;
        }
    }

    private static void AddConnection(List<ViewportBoneSegment> segments, Vector3 parent, Vector3 child, float radius, uint color)
    {
        var delta = child - parent;
        float length = delta.Length();
        if (!float.IsFinite(length) || length <= 1e-6f)
            return;
        if (radius == 0 || length <= 2 * radius)
        {
            AddSegment(segments, parent, child, color);
            return;
        }

        var direction = delta / length;
        var first = Vector3.Normalize(Vector3.Cross(direction, MathF.Abs(direction.Y) < .9f ? Vector3.UnitY : Vector3.UnitX));
        var second = Vector3.Cross(direction, first);
        var center = parent + direction * radius;
        var tip = child - direction * radius;
        Span<Vector3> basePoints = [center + radius * first, center + radius * second,
            center - radius * first, center - radius * second];
        for (int side = 0; side < basePoints.Length; side++)
        {
            AddSegment(segments, basePoints[side], basePoints[(side + 1) % basePoints.Length], color);
            AddSegment(segments, basePoints[side], tip, color);
        }
    }

    private static void AddSegment(List<ViewportBoneSegment> segments, Vector3 first, Vector3 last, uint color) =>
        segments.Add(new(new(first, color), new(last, color)));

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static float Radius(float centimeters) => float.IsFinite(centimeters) ? Math.Clamp(centimeters, 0, 1) * .01f : 0;

    private static uint Color(int index)
    {
        float sector = (index * 1.618033988749895f * 90 % 360) / 60;
        int interval = (int)sector;
        float fraction = sector - interval;
        float down = 1 - .75f * fraction;
        float up = .25f + .75f * fraction;
        var rgb = interval switch
        {
            0 => new Vector3(1, up, .25f),
            1 => new Vector3(down, 1, .25f),
            2 => new Vector3(.25f, 1, up),
            3 => new Vector3(.25f, down, 1),
            4 => new Vector3(up, .25f, 1),
            _ => new Vector3(1, .25f, down)
        };
        return 0xff000000u | Byte(rgb.X) | (Byte(rgb.Y) << 8) | (Byte(rgb.Z) << 16);
    }

    private static uint Byte(float channel) => (uint)MathF.Round(255 * channel);
}
