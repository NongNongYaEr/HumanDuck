using System.Numerics;

namespace HumanDuck;

internal sealed partial class BodyMeasurementAtlas
{
    internal BodyShoulderApexFrame ShoulderApexFrame(BodyMeasurementSnapshot source)
    {
        const float radius = 4.5f;
        var contours = source.Contours;
        if (!contours.TryGetValue("Bust Span", out var bust) || bust.Closed || bust.Points.Length != 2 ||
            !contours.TryGetValue("Shoulder to Apex", out var shoulder) || shoulder.Points.Length < 2 ||
            !contours.TryGetValue("Chest", out var chest) || chest.Points.Length < 3 ||
            !contours.TryGetValue("Underbust", out var underbust) || underbust.Points.Length < 3 ||
            !contours.TryGetValue("Front Interscye Length", out var front) || front.Points.Length < 2)
            throw new InvalidDataException("当前人物缺少肩至胸点所需的肩端、胸点或周边测量线。");
        var first = bust.Points[0];
        var second = bust.Points[1];
        if (!(MathF.Abs(first.X - second.X) > 2 * radius &&
            Vector3.DistanceSquared(first, shoulder.Points[^1]) < 1e-6f &&
            Vector3.DistanceSquared(first, chest.Points[0]) < 1e-6f && Safe(first) && Safe(second)))
            throw new InvalidDataException("肩至胸点需要兼容的双胸点，并与肩端、下胸围和前腋测量线保持距离。");
        return new(Reflect(first), Reflect(second));

        bool Safe(Vector3 apex) => Vector3.Distance(apex, shoulder.Points[0]) > radius &&
            underbust.Points.Concat(front.Points).All(point => Vector3.Distance(point, apex) > radius);
    }

    internal BodyFrontInterscyeFrame FrontInterscyeFrame(Vector3[] body, BodyMeasurementSnapshot source)
    {
        const int positiveAnchor = 46742, negativeAnchor = 39124;
        const float protectedClearanceCm = 4;
        var definition = Contours.SingleOrDefault(row => row.Name == "Front Interscye Length");
        int positiveBody = Array.IndexOf(bodyMap, positiveAnchor), negativeBody = Array.IndexOf(bodyMap, negativeAnchor);
        if (definition?.Operator != BodyMeasurementOperator.SampledLine ||
            !definition.Vertices.Span.SequenceEqual([positiveAnchor, negativeAnchor]) ||
            body.Length != BodyTopology.Vertices || positiveBody < 0 || negativeBody < 0)
            throw new InvalidDataException("当前人物缺少建立前腋间长形变所需的左右腋前锚点。");

        var first = body[positiveBody];
        var second = body[negativeBody];
        var difference = first - second;
        if (!(difference.X > 2 * protectedClearanceCm && difference.X > .9f * difference.Length()))
            throw new InvalidDataException("当前人物的左右腋前锚点不适用于前腋间长调整。");

        foreach (string name in new[] { "Chest", "Bust Span", "Shoulder to Apex", "Upper Arm Length" })
        {
            if (!source.Contours.TryGetValue(name, out var contour) || contour.Points.Length < 2 ||
                contour.Points.Any(point => Vector3.Distance(point, first) <= protectedClearanceCm ||
                    Vector3.Distance(point, second) <= protectedClearanceCm))
                throw new InvalidDataException("前腋间长形变与胸部或上臂测量线过近。");
        }

        // The atlas has authored +X on the left and the native body profile has +X on the right.
        return new(Reflect(first), Reflect(second));
    }

    internal BodyBustSpanFrame BustSpanFrame(BodyMeasurementSnapshot source)
    {
        const float protectedClearanceCm = 4;
        var contours = source.Contours;
        if (!contours.TryGetValue("Bust Span", out var span) || span.Closed || span.Points.Length != 2 ||
            !contours.TryGetValue("Chest", out var chest) || chest.Points.Length < 3 ||
            !contours.TryGetValue("Underbust", out var underbust) || underbust.Points.Length < 3 ||
            !contours.TryGetValue("Shoulder to Apex", out var shoulder) || shoulder.Points.Length < 2)
            throw new InvalidDataException("当前人物缺少建立胸点间距形变所需的胸点或周边测量线。");

        var first = span.Points[0];
        var second = span.Points[1];
        var difference = first - second;
        if (!(MathF.Abs(difference.X) > 2 * protectedClearanceCm && MathF.Abs(difference.X) > .9f * difference.Length() &&
            Vector3.DistanceSquared(chest.Points[0], first) < 1e-6f &&
            Vector3.DistanceSquared(shoulder.Points[^1], first) < 1e-6f &&
            ClearOfProtectedLandmarks(first) && ClearOfProtectedLandmarks(second)))
            throw new InvalidDataException("胸点间距需要可识别的左右胸点，并与下胸围及肩部保有安全间距。");

        var a = Reflect(first);
        var b = Reflect(second);
        return a.X < b.X ? new(a, b) : new(b, a);

        bool ClearOfProtectedLandmarks(Vector3 point) =>
            Vector3.Distance(point, shoulder.Points[0]) > protectedClearanceCm &&
            underbust.Points.All(anchor => Vector3.Distance(point, anchor) > protectedClearanceCm);
    }

    internal BodyUnderbustFrame UnderbustFrame(Vector3[] head, Vector3[] body, BodyMeasurementSnapshot source, CancellationToken token)
    {
        const int sharedLengthAnchor = 24090;
        const float below = 2.7f, above = 2.6f;
        var contours = source.Contours;
        if (!contours.TryGetValue("Underbust", out var underbust) || !underbust.Closed || underbust.Points.Length != 13 ||
            !contours.TryGetValue("Chest", out var chest) || chest.Points.Length < 3 ||
            !contours.TryGetValue("Waist", out var waist) || waist.Points.Length < 3 ||
            !contours.TryGetValue("Neck to Waist", out var length) || length.Points.Length < 2 ||
            head.Length != HeadTopology.Vertices || body.Length != BodyTopology.Vertices)
            throw new InvalidDataException("当前人物缺少建立下胸围形变所需的量线或完整的头身测量网格。");

        float planeY = underbust.Points[0].Y;
        float lower = planeY - below, upper = planeY + above;
        float chestY = chest.Points.Min(point => point.Y), waistY = waist.Points.Max(point => point.Y);
        if (!(lower - waistY > 2 && chestY - upper > 2))
            throw new InvalidDataException("下胸围形变范围与胸围或腰围测量线过近。");

        float centerX = .5f * (underbust.Points.Min(point => point.X) + underbust.Points.Max(point => point.X));
        float centerZ = .5f * (underbust.Points.Min(point => point.Z) + underbust.Points.Max(point => point.Z));
        var combined = CombinePositions(head, body);
        var anchors = length.Points.Where(point => point.Y >= lower && point.Y <= upper).ToArray();
        if (anchors.Length != 1 || Vector3.DistanceSquared(anchors[0], combined[sharedLengthAnchor]) > 1e-6f)
            throw new InvalidDataException("下胸围形变需要兼容的颈至腰长测量锚点。");

        float halfX = 0, halfZ = 0, armClearance = float.PositiveInfinity;
        for (int i = 0; i <= 10; ++i)
        {
            var section = TorsoSection(combined, lower + (upper - lower) * i / 10, centerX, centerZ, token);
            halfX = MathF.Max(halfX, section.HalfX);
            halfZ = MathF.Max(halfZ, section.HalfZ);
            armClearance = MathF.Min(armClearance, section.ArmClearance);
        }
        float innerX = halfX + .22f, innerZ = halfZ + .22f;
        float outerX = MathF.Min(innerX + 1.5f, armClearance - .25f);
        if (!(outerX - innerX >= .65f))
            throw new InvalidDataException("下胸围形变无法在手臂与躯干之间建立安全范围。");
        return new(-centerX, centerZ, planeY, innerX, outerX, innerZ, innerZ + 1.5f, chestY, waistY, Reflect(anchors[0]));
    }

    private (float HalfX, float HalfZ, float ArmClearance) TorsoSection(Vector3[] mesh, float y, float centerX, float centerZ,
        CancellationToken token)
    {
        var nodeIndices = new Dictionary<(int X, int Z), List<int>>();
        var nodes = new List<(Vector3 Point, HashSet<int> Neighbors)>();
        Span<Vector3> cut = stackalloc Vector3[2];
        for (int i = 0; i < triangles.Length; i += 3)
        {
            if (i % (3 * 1024) == 0) token.ThrowIfCancellationRequested();
            int count = 0;
            for (int edge = 0; edge < 3; ++edge)
            {
                var a = mesh[triangles[i + edge]];
                var b = mesh[triangles[i + (edge + 1) % 3]];
                // Shared edges must calculate the same intersection regardless of triangle winding.
                if (b.Y < a.Y)
                    (a, b) = (b, a);
                if (a.Y <= y && b.Y > y)
                    cut[count++] = Vector3.Lerp(a, b, (y - a.Y) / (b.Y - a.Y));
            }
            if (count != 2 || Vector3.DistanceSquared(cut[0], cut[1]) < 1e-10f) continue;
            int first = Index(cut[0]), second = Index(cut[1]);
            if (first == second) continue;
            nodes[first].Neighbors.Add(second);
            nodes[second].Neighbors.Add(first);
        }

        (Vector3 Min, Vector3 Max)? torso = null;
        float leftArm = float.PositiveInfinity, rightArm = float.PositiveInfinity;
        var visited = new bool[nodes.Count];
        var pending = new Stack<int>();
        for (int i = 0; i < nodes.Count; ++i)
        {
            if (visited[i]) continue;
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            int points = 0;
            pending.Push(i);
            while (pending.TryPop(out int next))
            {
                if (visited[next]) continue;
                visited[next] = true;
                var (point, neighbors) = nodes[next];
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
                ++points;
                foreach (int neighbor in neighbors) pending.Push(neighbor);
            }
            if (points <= 4) continue;
            if (max.X < centerX)
                leftArm = MathF.Min(leftArm, centerX - max.X);
            else if (min.X > centerX)
                rightArm = MathF.Min(rightArm, min.X - centerX);
            else if (torso is null && min.Z < centerZ && max.Z > centerZ)
                torso = (min, max);
            else
                throw new InvalidDataException("下胸围测量截面无法分离手臂与躯干。");
        }
        if (torso is not { } section || !float.IsFinite(leftArm) || !float.IsFinite(rightArm))
            throw new InvalidDataException("下胸围测量截面缺少独立的躯干或手臂表面。");
        return (MathF.Max(centerX - section.Min.X, section.Max.X - centerX),
            MathF.Max(centerZ - section.Min.Z, section.Max.Z - centerZ), MathF.Min(leftArm, rightArm));

        int Index(Vector3 point)
        {
            const float toleranceCm = .001f;
            int x = (int)MathF.Floor(point.X / toleranceCm), z = (int)MathF.Floor(point.Z / toleranceCm);
            // Check adjacent cells so two intersections from a UV split also weld across a cell boundary.
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    if (nodeIndices.TryGetValue((x + dx, z + dz), out var candidates))
                        foreach (int prior in candidates)
                            if (Vector3.DistanceSquared(point, nodes[prior].Point) <= toleranceCm * toleranceCm)
                                return prior;
            int index = nodes.Count;
            if (!nodeIndices.TryGetValue((x, z), out var cell))
                nodeIndices.Add((x, z), cell = []);
            cell.Add(index);
            nodes.Add((point, []));
            return index;
        }
    }
}
