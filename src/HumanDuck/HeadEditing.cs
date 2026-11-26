using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

// ABI shared with the native DNA writer. Distances are in scene metres.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct HeadEditOperation(Vector3 Center, Vector3 Radius, Vector3 Translation,
    Quaternion Rotation, float Scale, float MirrorX, uint Symmetric);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct HeadProportionFrame(Vector3 Pivot, float LockBelow, float FullAbove);

internal static class HeadEditing
{
    internal const int MaxOperations = 64;
    internal const float MinimumProportion = .90f;
    internal const float MaximumProportion = 1.10f;
    private const float CollarFade = .035f;
    private const float NormalSample = .0002f;

    internal static float LockBelow(Scene neutralFace, CancellationToken token = default, bool requireCollar = true)
    {
        try
        {
            return WholeCharacter.HeadCollar(neutralFace, token).Top;
        }
        catch (InvalidDataException) when (!requireCollar)
        {
            return neutralFace.Minimum.Y;
        }
    }

    internal static Vector3 UnscalePoint(Vector3 shown, float proportion, HeadProportionFrame frame)
    {
        if (proportion == 1 || shown.Y <= frame.LockBelow)
            return shown;
        float scaledFullAbove = frame.Pivot.Y + (frame.FullAbove - frame.Pivot.Y) * proportion;
        if (shown.Y >= scaledFullAbove)
            return frame.Pivot + (shown - frame.Pivot) / proportion;

        // In the transition only Y changes the scale. The authored frame guarantees a monotonic mapping.
        float low = frame.LockBelow;
        float high = frame.FullAbove;
        for (int i = 0; i < 24; i++)
        {
            float y = (low + high) * .5f;
            float scaledY = y + (y - frame.Pivot.Y) * ((proportion - 1) * ProportionWeight(y, frame));
            if (scaledY < shown.Y)
                low = y;
            else
                high = y;
        }
        float originalY = (low + high) * .5f;
        float scale = 1 + (proportion - 1) * ProportionWeight(originalY, frame);
        return (frame.Pivot + (shown - frame.Pivot) / scale) with { Y = originalY };
    }

    internal static Scene Preview(Scene baseline, ReadOnlySpan<HeadEditOperation> operations, float lockBelow,
        CancellationToken token, float proportion = 1, HeadProportionFrame? proportionFrame = null)
    {
        token.ThrowIfCancellationRequested();
        if ((operations.IsEmpty && proportion == 1) || baseline.Vertices.Length == 0)
            return baseline;
        if (operations.Length > MaxOperations || !InRange(lockBelow, -10, 10) ||
            !InRange(proportion, MinimumProportion, MaximumProportion))
            throw new InvalidDataException("头部编辑范围无效。");
        if (proportion != 1)
        {
            if (proportionFrame is not { } frame || !InRange(frame.Pivot, -10, 10) ||
                !InRange(frame.LockBelow, -10, 10) || !InRange(frame.FullAbove, -10, 10) || frame.FullAbove <= frame.LockBelow)
                throw new InvalidDataException("无法确定整体比例的头颈保护范围。");
            lockBelow = MathF.Max(lockBelow, frame.LockBelow);
        }
        else
            proportionFrame = null;

        var edits = operations.ToArray();
        for (int i = 0; i < edits.Length; i++)
        {
            var edit = edits[i];
            float rotationLength = edit.Rotation.LengthSquared();
            if (!InRange(edit.Center, -10, 10) || !InRange(edit.Radius, .002f, 1) ||
                !InRange(edit.Translation.LengthSquared(), 0, .25f * .25f) ||
                !InRange(rotationLength, .98f, 1.02f) ||
                !InRange(edit.Scale, .5f, 2) || !InRange(edit.MirrorX, -10, 10) || edit.Symmetric > 1)
                throw new InvalidDataException("头部变形参数超出可用范围。");
            edits[i] = edit with { Rotation = Quaternion.Normalize(edit.Rotation) };
        }

        var vertices = new Vertex[baseline.Vertices.Length];
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var vertex = baseline.Vertices[i];
            var position = Warp(vertex.Position, edits, lockBelow, proportion, proportionFrame, out bool affected);
            var normal = affected ? WarpNormal(vertex, position, edits, lockBelow, proportion, proportionFrame) : vertex.Normal;
            vertices[i] = vertex with { Position = position, Normal = normal };
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
        }
        // The direct vertex preview has not written and evaluated a new facial rig yet.
        return baseline with { Vertices = vertices, Minimum = minimum, Maximum = maximum, FaceRig = null };
    }

    private static Vector3 Warp(Vector3 point, ReadOnlySpan<HeadEditOperation> edits, float lockBelow,
        float proportion, HeadProportionFrame? proportionFrame, out bool affected)
    {
        affected = false;
        foreach (ref readonly var edit in edits)
        {
            float collar = Math.Clamp((point.Y - lockBelow) / CollarFade, 0, 1);
            if (collar == 0)
                break;
            var displacement = Offset(point, edit, out float weight);
            if (edit.Symmetric != 0)
            {
                var reflected = new Vector3(2 * edit.MirrorX - point.X, point.Y, point.Z);
                var mirror = Offset(reflected, edit, out float mirrorWeight);
                mirror.X = -mirror.X;
                displacement = (displacement + mirror) / MathF.Max(1, weight + mirrorWeight);
                weight += mirrorWeight;
            }
            point += displacement * (collar * collar * (3 - 2 * collar));
            affected |= weight > 0;
        }
        if (proportionFrame is { } frame)
        {
            float weight = ProportionWeight(point.Y, frame);
            point += (point - frame.Pivot) * ((proportion - 1) * weight);
            affected |= weight > 0;
        }
        return point;
    }

    private static float ProportionWeight(float y, HeadProportionFrame frame)
    {
        float t = Math.Clamp((y - frame.LockBelow) / (frame.FullAbove - frame.LockBelow), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static Vector3 Offset(Vector3 point, in HeadEditOperation edit, out float weight)
    {
        var local = point - edit.Center;
        var ellipsoid = local / edit.Radius;
        weight = MathF.Max(0, 1 - ellipsoid.LengthSquared());
        weight *= weight;
        return weight == 0 ? Vector3.Zero :
            (Vector3.Transform(local * edit.Scale, edit.Rotation) - local + edit.Translation) * weight;
    }

    private static Vector3 WarpNormal(Vertex vertex, Vector3 position, ReadOnlySpan<HeadEditOperation> edits,
        float lockBelow, float proportion, HeadProportionFrame? proportionFrame)
    {
        // Follow the local change of two surface tangents. Duplicate layouts
        // with a shared position and normal stay smooth across UV seams.
        var normal = vertex.Normal;
        var axis = MathF.Abs(normal.Y) < .9f ? Vector3.UnitY : Vector3.UnitZ;
        var tangent = Vector3.Normalize(Vector3.Cross(axis, normal));
        var bitangent = Vector3.Cross(normal, tangent);
        var u = (Warp(vertex.Position + tangent * NormalSample, edits, lockBelow, proportion, proportionFrame, out _) - position) / NormalSample;
        var v = (Warp(vertex.Position + bitangent * NormalSample, edits, lockBelow, proportion, proportionFrame, out _) - position) / NormalSample;
        var result = Vector3.Cross(u, v);
        float length = result.LengthSquared();
        return float.IsFinite(length) && length > 1e-10f ? result / MathF.Sqrt(length) : normal;
    }

    private static bool InRange(Vector3 value, float min, float max) =>
        InRange(value.X, min, max) && InRange(value.Y, min, max) && InRange(value.Z, min, max);

    private static bool InRange(float value, float min, float max) => value >= min && value <= max;
}
