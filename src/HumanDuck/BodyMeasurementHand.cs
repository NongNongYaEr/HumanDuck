using System.Numerics;

namespace HumanDuck;

internal sealed partial class BodyMeasurementAtlas
{
    // Opposing anchors in the verified raw body topology, in the atlas's left tape order.
    private static ReadOnlySpan<int> RightHandTape => [12862, 6823, 12826, 6834, 12868, 12831, 12814, 6839, 6813, 12871, 6815, 6845, 6841];

    internal BodyHandFrame HandFrame(Vector3[] body, BodyMeasurementSnapshot source, WardrobeJoint[] skeleton, BodyArmFrame wrist)
    {
        if (!source.Contours.TryGetValue("Hand Circumference", out var contour) || !contour.Closed ||
            contour.Points.Length != RightHandTape.Length || body.Length != BodyTopology.Vertices)
            throw new InvalidDataException("当前人物缺少完整的双侧手围测量线或兼容的身体拓扑。");

        Span<Vector3> rightTape = stackalloc Vector3[RightHandTape.Length];
        for (int i = 0; i < rightTape.Length; i++)
            rightTape[i] = body[RightHandTape[i]];
        return new(FitSide("_l", contour.Points, wrist.Left), FitSide("_r", rightTape, wrist.Right));

        BodyHandBand FitSide(string side, ReadOnlySpan<Vector3> tape, BodyArmBand wristBand)
        {
            const float proximal = 2.4f, distal = 1.2f, fade = .85f;
            var pivot = Joint("hand" + side);
            var center = Vector3.Zero;
            foreach (var point in tape)
                center += point;
            center /= tape.Length;
            var axis = PalmNormal(tape, center, center - pivot);
            var forearm = Vector3.Normalize(pivot - Joint("lowerarm" + side));
            var width = Joint("index_01" + side) - Joint("pinky_01" + side);
            var across = Vector3.Normalize(width - axis * Vector3.Dot(width, axis));
            var thickness = Vector3.Normalize(Vector3.Cross(axis, across));
            var volarHint = Joint("middle_01_palm" + side) - Joint("middle_01_mcp" + side);
            float volar = Vector3.Dot(thickness, volarHint);
            if (!(Vector3.Dot(axis, forearm) >= .90f && MathF.Abs(volar) > .05f && Vector3.Dot(center - pivot, axis) > proximal))
                throw new InvalidDataException("手围量线方向与腕掌或手指绑定不匹配。");

            float minAcross = float.PositiveInfinity, maxAcross = float.NegativeInfinity;
            float minThickness = float.PositiveInfinity, maxThickness = float.NegativeInfinity;
            foreach (var point in tape)
            {
                var relative = point - center;
                float u = Vector3.Dot(relative, across), v = Vector3.Dot(relative, thickness);
                minAcross = MathF.Min(minAcross, u);
                maxAcross = MathF.Max(maxAcross, u);
                minThickness = MathF.Min(minThickness, v);
                maxThickness = MathF.Max(maxThickness, v);
            }

            var wristAxis = Reflect(wristBand.Normal);
            float clearance = Vector3.Dot(center - Reflect(wristBand.Distal), wristAxis) +
                ProjectMinimum(axis, -proximal, distal, wristAxis) +
                ProjectMinimum(across, minAcross - fade, maxAcross + fade, wristAxis) +
                ProjectMinimum(thickness, minThickness - fade, maxThickness + fade, wristAxis);
            if (!(clearance > .10f))
                throw new InvalidDataException("手围形变带与腕围形变范围过近。");

            var thumbBase = Joint("thumb_01" + side);
            var thumbJoint = Joint("thumb_02" + side);
            var thumbEnd = Joint("thumb_03" + side);
            var thumbTip = thumbEnd + 1.5f * Vector3.Normalize(thumbEnd - thumbJoint);
            return new(Reflect(center), Reflect(axis), Reflect(across), Reflect(thickness), minAcross, maxAcross,
                minThickness, maxThickness, Reflect(thumbBase), Reflect(thumbJoint), Reflect(thumbEnd), Reflect(thumbTip), MathF.Sign(volar));
        }

        Vector3 Joint(string name)
        {
            var joint = skeleton.FirstOrDefault(joint => joint.Name == name) ??
                throw new InvalidDataException($"当前身体 DNA 缺少 {name} 关节。");
            return 100 * new Vector3(-joint.NeutralWorld[12], joint.NeutralWorld[13], joint.NeutralWorld[14]);
        }

        static float ProjectMinimum(Vector3 axis, float low, float high, Vector3 direction)
        {
            float projection = Vector3.Dot(axis, direction);
            return MathF.Min(low * projection, high * projection);
        }
    }

    private static Vector3 PalmNormal(ReadOnlySpan<Vector3> points, Vector3 center, Vector3 forward)
    {
        var covariance = new Matrix4x4(.001f, 0, 0, 0, 0, .001f, 0, 0, 0, 0, .001f, 0, 0, 0, 0, 1);
        var area = Vector3.Zero;
        for (int i = 0; i < points.Length; ++i)
        {
            var p = points[i] - center;
            area += Vector3.Cross(p, points[(i + 1) % points.Length] - center);
            covariance.M11 += p.X * p.X;
            covariance.M12 += p.X * p.Y;
            covariance.M13 += p.X * p.Z;
            covariance.M22 += p.Y * p.Y;
            covariance.M23 += p.Y * p.Z;
            covariance.M33 += p.Z * p.Z;
        }
        covariance.M21 = covariance.M12;
        covariance.M31 = covariance.M13;
        covariance.M32 = covariance.M23;
        if (!(area.LengthSquared() > 1e-6f) || !Matrix4x4.Invert(covariance, out var inverse))
            throw new InvalidDataException("手围测量线无法确定稳定的掌面。");

        // Inverse iteration finds the least-variance axis of the non-planar tape.
        var normal = Vector3.Normalize(Vector3.Dot(area, forward) < 0 ? -area : area);
        for (int i = 0; i < 16; ++i)
            normal = Vector3.Normalize(Vector3.TransformNormal(normal, inverse));
        return Vector3.Dot(normal, forward) < 0 ? -normal : normal;
    }
}
