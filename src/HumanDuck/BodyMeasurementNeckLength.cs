using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed partial class BodyMeasurementAtlas
{
    internal BodyNeckLengthFrame NeckLengthFrame(BodyMeasurementSnapshot source)
    {
        var definition = Contours.Single(row => row.Name == "Neck Length");
        if (definition.Operator != BodyMeasurementOperator.IndexedLine ||
            !definition.Vertices.Span.SequenceEqual([2982, 6021]) ||
            !source.Contours.TryGetValue(definition.Name, out var line) || line.Closed || line.Points.Length != 2)
            throw new InvalidDataException("当前人物缺少兼容的颈长测量线。");

        var upper = line.Points[0];
        var lower = line.Points[1];
        var axis = upper - lower;
        float length = axis.Length();
        if (!(length > 3 && axis.Y > .65f * length))
            throw new InvalidDataException("颈长锚点需要沿前颈纵向排列。");

        // Restrict the footprint before it reaches the neighbouring measurement lines.
        float radius = BodyNeckLengthFrame.MaximumRadiusCm;
        foreach (string name in new[] { "Neck", "Neck Base", "Neck to Waist", "Across Shoulder" })
        {
            if (!source.Contours.TryGetValue(name, out var other) || other.Points.Length < 2)
                throw new InvalidDataException("当前人物缺少保护颈长形变所需的颈部和肩部测量线。");
            foreach (Vector3 point in other.Points)
                radius = MathF.Min(radius, Vector3.Distance(point, lower) - .08f);
        }
        if (!(radius >= BodyNeckLengthFrame.MinimumRadiusCm))
            throw new ExactBodyCandidateRejectedException("颈长形变与相邻量线过近。");
        return new(lower, -axis / length, radius);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyNeckLengthFrame(Vector3 Lower, Vector3 Direction, float RadiusCm)
{
    internal const float MinimumRadiusCm = 1.45f;
    internal const float MaximumRadiusCm = 1.72f;
    private const float CoreRadiusCm = .40f;

    internal Vector3 Displacement(Vector3 point, float offsetCm)
    {
        float distanceSquared = Vector3.DistanceSquared(point, Lower);
        if (distanceSquared >= RadiusCm * RadiusCm)
            return Vector3.Zero;
        float t = Math.Clamp((MathF.Sqrt(distanceSquared) - CoreRadiusCm) / (RadiusCm - CoreRadiusCm), 0, 1);
        return Direction * (offsetCm * (1 - t * t * (3 - 2 * t)));
    }

    internal void Apply(Span<Vector3> positions, float offsetCm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!float.IsFinite(offsetCm))
            throw new ExactBodyCandidateRejectedException("颈长位移必须为有限数值。");
        if (offsetCm == 0)
            return;
        for (int i = 0; i < positions.Length; i++)
        {
            if ((i & 2047) == 0)
                token.ThrowIfCancellationRequested();
            positions[i] += Displacement(positions[i], offsetCm);
        }
    }
}
