using System.Numerics;

namespace HumanDuck;

internal sealed partial class BodyMeasurementAtlas
{
    internal BodyArmFrame ArmFrame(BodyMeasure measure, Vector3[] head, Vector3[] body, BodyMeasurementSnapshot source,
        WardrobeJoint[] skeleton, CancellationToken token)
    {
        bool upperArm = measure == BodyMeasure.Bicep;
        bool wrist = measure == BodyMeasure.Wrist;
        string name = ExactBodyTargetSolver.Name(measure);
        string label = wrist ? "腕" : upperArm ? "上臂" : "前臂";
        string fromJoint = upperArm ? "upperarm" : "lowerarm";
        string toJoint = upperArm ? "lowerarm" : "hand";
        var combined = CombinePositions(head, body);
        var contours = source.Contours;
        var tape = contours[name].Points;
        var elbowTape = contours["Elbow"].Points;
        var distalTape = upperArm ? elbowTape : contours["Wrist"].Points;
        var lengthPath = contours[upperArm ? "Upper Arm Length" : "Lower Arm Length"].Points;
        if (tape.Length < 3 || elbowTape.Length < 3 || distalTape.Length < 3 || lengthPath.Length < 2)
            throw new InvalidDataException($"当前人物缺少建立{label}围形变所需的围度或长度测量线。");

        var normal = Vector3.Normalize(Contours.Single(contour => contour.Name == name).Normal);
        var leftStart = Joint(fromJoint + "_l");
        var leftEnd = Joint(toJoint + "_l");
        float tapeDepth = Vector3.Dot(tape[0], normal);
        float elbowDepth = float.NegativeInfinity, distalDepth = float.PositiveInfinity;
        foreach (var point in elbowTape)
            elbowDepth = MathF.Max(elbowDepth, Vector3.Dot(point, normal));
        foreach (var point in distalTape)
            distalDepth = MathF.Min(distalDepth, Vector3.Dot(point, normal));

        float rootDepth = Vector3.Dot(leftStart, normal);
        float armDepth = Vector3.Dot(leftEnd - leftStart, normal);
        // The upper-arm section approaches the axilla quickly. Stop at a short shoulder-side support.
        float proximal = tapeDepth - (upperArm ? 2.1f : .70f * (tapeDepth - elbowDepth));
        float distal = tapeDepth + .62f * (distalDepth - tapeDepth);
        float handClearance = 0, wristProximal = 0, wristDistal = 0;
        if (wrist)
        {
            var forearmTape = contours["Forearm"].Points;
            if (forearmTape.Length < 3)
                throw new InvalidDataException("腕围形变需要完整的前臂围测量线。");
            float forearmPlane = Vector3.Dot(forearmTape[0], normal);
            float forearmEnd = forearmPlane + .62f * (distalDepth - forearmPlane);
            handClearance = Vector3.Dot(leftEnd, normal) - tapeDepth;
            wristProximal = MathF.Min(2.4f, (tapeDepth - forearmEnd) * .55f);
            wristDistal = MathF.Min(1.35f, handClearance * .57f);
            if (!(wristProximal >= 1.4f && wristDistal >= .55f && handClearance - wristDistal >= .5f))
                throw new InvalidDataException("腕围测量线在前臂围与手部关节之间缺少可用的形变空间。");
            proximal = tapeDepth - wristProximal;
            distal = tapeDepth + wristDistal;
        }
        float before = (proximal - rootDepth) / armDepth, at = (tapeDepth - rootDepth) / armDepth, after = (distal - rootDepth) / armDepth;
        if (!(0 < before && before < at && at < after && after < 1 && (wrist || proximal < tapeDepth - 2 && distal > tapeDepth + 3)))
            throw new InvalidDataException($"当前{label}围测量线在相邻关节之间缺少可用的形变空间。");

        var left = FitSide(leftStart, leftEnd, normal);
        var right = FitSide(Joint(fromJoint + "_r"), Joint(toJoint + "_r"), Reflect(normal));
        var proximalGuard = ProtectedDirection(left.Proximal, normal, lengthPath, label, projectToPlane: wrist);
        var tapeGuard = ProtectedDirection(left.Tape, normal, lengthPath, label, projectToPlane: wrist);
        var distalGuard = ProtectedDirection(left.Distal, normal, lengthPath, label, projectToPlane: wrist, allowEndpoint: wrist);
        return new(Canonical(left, proximalGuard, tapeGuard, distalGuard),
            Canonical(right, Reflect(proximalGuard), Reflect(tapeGuard), Reflect(distalGuard)));

        Vector3 Joint(string name)
        {
            var joint = skeleton.FirstOrDefault(joint => joint.Name == name) ??
                throw new InvalidDataException($"当前身体 DNA 缺少 {name} 关节。");
            return 100 * new Vector3(-joint.NeutralWorld[12], joint.NeutralWorld[13], joint.NeutralWorld[14]);
        }

        (Vector3 Axis, Vector3 Proximal, Vector3 Tape, Vector3 Distal, float Radius) FitSide(Vector3 from, Vector3 to, Vector3 axis)
        {
            var bone = to - from;
            if (!(Vector3.Dot(Vector3.Normalize(bone), axis) >= .90f))
                throw new InvalidDataException($"{label}绑定方向与测量截面不匹配。");
            float start = before, middle = at, end = after;
            if (wrist)
            {
                // Keep the same physical distance to each hand pivot even when the two bone lengths differ.
                float depth = Vector3.Dot(bone, axis);
                middle = 1 - handClearance / depth;
                start = middle - wristProximal / depth;
                end = middle + wristDistal / depth;
                if (!(0 < start && start < middle && middle < end && end < 1))
                    throw new InvalidDataException("腕围形变截面超出肘腕绑定范围。");
            }
            float searchRadius = wrist ? 5 : bone.Length() * (upperArm ? .25f : .42f);
            var a = ArmSection(combined, from + bone * start, axis, searchRadius, token);
            var b = ArmSection(combined, from + bone * middle, axis, searchRadius, token);
            var c = ArmSection(combined, from + bone * end, axis, searchRadius, token);
            float radius = MathF.Max(a.Radius, MathF.Max(b.Radius, c.Radius)) + (wrist ? .23f : upperArm ? .35f : .6f);
            if (upperArm)
            {
                CheckClearance(before, at, a.Center, b.Center);
                CheckClearance(at, after, b.Center, c.Center);
            }
            return (axis, a.Center, b.Center, c.Center, radius);

            void CheckClearance(float low, float high, Vector3 first, Vector3 second)
            {
                for (int step = 0; step <= 4; ++step)
                {
                    float fraction = step / 4f;
                    var origin = from + bone * (low + fraction * (high - low));
                    var center = Vector3.Lerp(first, second, fraction);
                    var section = ArmSection(combined, origin, axis, searchRadius, token, center);
                    if (section.ForeignDistance <= radius + .65f)
                        throw new InvalidDataException("上臂围形变范围与腋下或躯干相交。");
                }
            }
        }

        static BodyArmBand Canonical((Vector3 Axis, Vector3 Proximal, Vector3 Tape, Vector3 Distal, float Radius) side,
            Vector3 proximalGuard, Vector3 tapeGuard, Vector3 distalGuard) =>
            new(Reflect(side.Axis), Reflect(side.Proximal), Reflect(side.Tape), Reflect(side.Distal), side.Radius,
                Reflect(proximalGuard), Reflect(tapeGuard), Reflect(distalGuard));
    }

    internal BodyElbowFrame ElbowFrame(Vector3[] head, Vector3[] body, BodyMeasurementSnapshot source,
        WardrobeJoint[] skeleton, BodyArmFrame bicep, BodyArmFrame forearm, BodyArmFrame wrist, CancellationToken token)
    {
        const float proximalSupport = 2.8f, distalSupport = 2.6f, searchRadius = 7.5f;
        var contours = source.Contours;
        var tape = contours["Elbow"].Points;
        var upperLength = contours["Upper Arm Length"].Points;
        var lowerLength = contours["Lower Arm Length"].Points;
        if (tape.Length < 3 || upperLength.Length < 2 || lowerLength.Length < 2)
            throw new InvalidDataException("当前人物缺少建立肘围形变所需的围度或长度测量线。");

        var combined = CombinePositions(head, body);
        var normal = Vector3.Normalize(Contours.Single(contour => contour.Name == "Elbow").Normal);
        var leftPivot = Joint("lowerarm_l");
        var rightPivot = Joint("lowerarm_r");
        float pivotOffset = Vector3.Dot(tape[0] - leftPivot, normal);
        Vector3[] lengthAnchors = [.. upperLength, .. lowerLength];
        return new(FitSide("l", leftPivot, normal, bicep.Left, forearm.Left, wrist.Left, lengthAnchors),
            FitSide("r", rightPivot, Reflect(normal), bicep.Right, forearm.Right, wrist.Right,
                lengthAnchors.Select(point => rightPivot + Reflect(point - leftPivot)).ToArray()));

        Vector3 Joint(string name)
        {
            var joint = skeleton.FirstOrDefault(joint => joint.Name == name) ??
                throw new InvalidDataException($"当前身体 DNA 缺少 {name} 关节。");
            return 100 * new Vector3(-joint.NeutralWorld[12], joint.NeutralWorld[13], joint.NeutralWorld[14]);
        }

        BodyElbowBand FitSide(string side, Vector3 pivot, Vector3 axis, BodyArmBand upperBand, BodyArmBand lowerBand,
            BodyArmBand wristBand, Vector3[] length)
        {
            var upper = Vector3.Normalize(pivot - Joint("upperarm_" + side));
            var lower = Vector3.Normalize(Joint("hand_" + side) - pivot);
            if (!(Vector3.Dot(axis, upper) >= .70f && Vector3.Dot(axis, lower) >= .70f && MathF.Abs(pivotOffset) <= 1))
                throw new InvalidDataException("肘部绑定方向与斜向测量截面不匹配。");

            var origin = pivot + axis * pivotOffset;
            var a = ArmSection(combined, origin - axis * proximalSupport, axis, searchRadius, token);
            var b = ArmSection(combined, origin, axis, searchRadius, token);
            var c = ArmSection(combined, origin + axis * distalSupport, axis, searchRadius, token);
            var front = Vector3.Normalize(Vector3.UnitZ - axis * axis.Z);
            var band = new BodyElbowBand
            {
                Normal = Reflect(axis), Proximal = Reflect(a.Center), Tape = Reflect(b.Center), Distal = Reflect(c.Center),
                Front = Reflect(front), BicepNormal = upperBand.Normal, BicepEnd = upperBand.Distal,
                ForearmNormal = lowerBand.Normal, ForearmStart = lowerBand.Proximal, WristStart = wristBand.Proximal,
                FullRadius = MathF.Max(a.Radius, MathF.Max(b.Radius, c.Radius)) + .28f
            };
            band.ProtectLength(length.Where(point => MathF.Abs(Vector3.Dot(point - origin, axis)) < proximalSupport + 1)
                .Select(Reflect).ToArray());
            return band;
        }
    }

    private (Vector3 Center, float Radius, float ForeignDistance) ArmSection(Vector3[] points, Vector3 origin, Vector3 normal,
        float radius, CancellationToken token, Vector3? clearanceCenter = null)
    {
        var segments = new List<(Vector3 First, Vector3 Second)>();
        Span<Vector3> cut = stackalloc Vector3[2];
        float radiusSquared = radius * radius;
        float foreignDistanceSquared = float.PositiveInfinity;
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        var distances = new float[points.Length];
        for (int i = 0; i < points.Length; ++i)
            distances[i] = Vector3.Dot(points[i] - origin, normal);
        for (int i = 0; i < triangles.Length; i += 3)
        {
            if (i % (3 * 1024) == 0)
                token.ThrowIfCancellationRequested();
            int count = 0;
            for (int edge = 0; edge < 3; ++edge)
            {
                int a = triangles[i + edge], b = triangles[i + (edge + 1) % 3];
                float da = distances[a], db = distances[b];
                if ((da <= 0 && db > 0) || (db <= 0 && da > 0))
                    cut[count++] = Vector3.Lerp(points[a], points[b], -da / (db - da));
            }
            if (count != 2 || Vector3.DistanceSquared(cut[0], cut[1]) < 1e-12f)
                continue;
            bool first = Vector3.DistanceSquared(cut[0], origin) <= radiusSquared;
            bool second = Vector3.DistanceSquared(cut[1], origin) <= radiusSquared;
            if (first != second)
                throw new InvalidDataException("手臂与邻近表面在测量截面无法分离。");
            if (!first)
            {
                if (clearanceCenter is { } centerPoint)
                {
                    var edge = cut[1] - cut[0];
                    float fraction = Math.Clamp(Vector3.Dot(centerPoint - cut[0], edge) / edge.LengthSquared(), 0, 1);
                    foreignDistanceSquared = MathF.Min(foreignDistanceSquared,
                        Vector3.DistanceSquared(centerPoint, cut[0] + fraction * edge));
                }
                continue;
            }
            minimum = Vector3.Min(minimum, Vector3.Min(cut[0], cut[1]));
            maximum = Vector3.Max(maximum, Vector3.Max(cut[0], cut[1]));
            segments.Add((cut[0], cut[1]));
        }
        if (segments.Count < 8)
            throw new InvalidDataException("手臂测量截面缺少完整的表面。");
        var center = (minimum + maximum) * .5f;
        center -= Vector3.Dot(center - origin, normal) * normal;
        float maximumRadius = 0;
        foreach (var (a, b) in segments)
            maximumRadius = MathF.Max(maximumRadius, MathF.Max(Vector3.Distance(a, center), Vector3.Distance(b, center)));
        return (center, maximumRadius, MathF.Sqrt(foreignDistanceSquared));
    }

    private static Vector3 ProtectedDirection(Vector3 center, Vector3 normal, ReadOnlySpan<Vector3> lengthPath, string label,
        bool projectToPlane = false, bool allowEndpoint = false)
    {
        for (int i = 1; i < lengthPath.Length; ++i)
        {
            float before = Vector3.Dot(lengthPath[i - 1] - center, normal), after = Vector3.Dot(lengthPath[i] - center, normal);
            if ((before <= 0 && after > 0) || (after <= 0 && before > 0))
            {
                var radial = Radial(Vector3.Lerp(lengthPath[i - 1], lengthPath[i], -before / (after - before)));
                if (radial.LengthSquared() > 1e-4f)
                    return Vector3.Normalize(radial);
            }
        }
        if (allowEndpoint)
        {
            // The wrist support can extend past the sampled lower-arm length curve.
            var nearest = lengthPath[0];
            float nearestDepth = MathF.Abs(Vector3.Dot(nearest - center, normal));
            foreach (var point in lengthPath[1..])
            {
                float depth = MathF.Abs(Vector3.Dot(point - center, normal));
                if (depth < nearestDepth)
                {
                    nearest = point;
                    nearestDepth = depth;
                }
            }
            var radial = Radial(nearest);
            if (radial.LengthSquared() > 1e-4f)
                return Vector3.Normalize(radial);
        }
        throw new InvalidDataException($"手臂长度测量线未与{label}围形变截面相交。");

        Vector3 Radial(Vector3 point)
        {
            var radial = point - center;
            return projectToPlane ? radial - normal * Vector3.Dot(radial, normal) : radial;
        }
    }

    private static Vector3 Reflect(Vector3 value) => value with { X = -value.X };
}
