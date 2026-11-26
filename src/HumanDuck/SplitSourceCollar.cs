using System.Numerics;

namespace HumanDuck;

internal sealed record SplitCollarMetrics(int HeadPoints, int BodyPoints, int HeadCandidates, int BodyCandidates,
    float MaximumMm, float RmsMm);

internal static class SplitSourceCollar
{
    internal const float MaximumGapMm = 8, RmsGapMm = 3;
    private const float WeldMetres = .00001f;
    private const int EdgeBudget = 600_000, CandidateLimit = 8, RingLimit = 4096, ArcSamples = 256;
    private const long DistanceBudget = 32_000_000;

    internal static Vector3[] ReadBodySourceCollar(Scene body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var size = body.Maximum - body.Minimum;
        if (size.Y is < .65f or > 2.6f || size.X is < .30f or > 2.8f || size.Z is < .06f or > 1.5f)
            throw new InvalidDataException("身体源 GLB 的角色、米制尺寸或 +Y 朝向无效。");
        var rings = FindCandidates(body, body.Maximum.Y - Math.Clamp(size.Y * .16f, .08f, .30f), upper: true, token);
        if (rings.Count != 1 || rings[0].Points.Length > 512)
            throw new InvalidDataException("身体源 GLB 需要一个可识别的开放领口，且领口点数须为 8 至 512。");
        return rings[0].Points;
    }

    internal static SplitCollarMetrics Validate(Scene head, Scene body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((long)head.Vertices.Length + body.Vertices.Length > 2_000_000 ||
            (long)head.Indices.Length + body.Indices.Length > 6_000_000 ||
            (long)head.Parts.Length + body.Parts.Length > 10_000)
            throw new InvalidDataException("头身源 GLB 合计超出整人预览的几何预算。");

        var headSize = head.Maximum - head.Minimum;
        var bodySize = body.Maximum - body.Minimum;
        if (headSize.Y is < .15f or > .70f || bodySize.Y is < .65f or > 2.6f ||
            headSize.X is < .08f or > .65f || bodySize.X is < .30f or > 2.8f ||
            headSize.Z is < .04f or > .65f || bodySize.Z is < .06f or > 1.5f ||
            bodySize.Y < headSize.Y * 1.5f || bodySize.X < headSize.X * 1.15f ||
            head.Maximum.Y < body.Maximum.Y + .04f || head.Minimum.Y < body.Minimum.Y + bodySize.Y * .45f)
            throw new InvalidDataException("头部与身体源 GLB 的角色、米制尺寸或共同 +Y 朝向无效。");

        var heads = FindCandidates(head, head.Minimum.Y + Math.Clamp(headSize.Y * .43f, .07f, .20f), upper: false, token);
        var bodies = FindCandidates(body, body.Maximum.Y - Math.Clamp(bodySize.Y * .16f, .08f, .30f), upper: true, token);
        SplitCollarMetrics? best = null, accepted = null;
        long operations = 0;
        foreach (var a in heads)
            foreach (var b in bodies)
            {
                token.ThrowIfCancellationRequested();
                if (Vector3.DistanceSquared(a.Center, b.Center) > .12f * .12f ||
                    a.Perimeter < b.Perimeter * .65f || b.Perimeter < a.Perimeter * .65f)
                    continue;
                operations += (long)(a.Points.Length + ArcSamples) * b.Points.Length +
                    (long)(b.Points.Length + ArcSamples) * a.Points.Length;
                if (operations > DistanceBudget)
                    throw new InvalidDataException("候选领口的距离比较超出预算。");
                float maximum = 0;
                double squared = 0;
                Measure(a, b.Points);
                Measure(b, a.Points);
                var result = new SplitCollarMetrics(a.Points.Length, b.Points.Length, heads.Count, bodies.Count,
                    maximum * 1000, (float)Math.Sqrt(squared / (2 * ArcSamples)) * 1000);
                if (best is null || result.RmsMm < best.RmsMm)
                    best = result;
                if (result.MaximumMm > MaximumGapMm || result.RmsMm > RmsGapMm)
                    continue;
                if (accepted is not null)
                    throw new InvalidDataException("存在多对重合领口边界，请保留唯一的头颈切口。");
                accepted = result;

                void Measure(Ring source, Vector3[] target)
                {
                    int segment = 0;
                    for (int sample = 0; sample < ArcSamples; sample++)
                    {
                        if ((sample & 31) == 0)
                            token.ThrowIfCancellationRequested();
                        float distance = source.Perimeter * ((sample + .5f) / ArcSamples);
                        while (source.Arc[segment + 1] < distance)
                            segment++;
                        float t = (distance - source.Arc[segment]) / (source.Arc[segment + 1] - source.Arc[segment]);
                        float gapSquared = DistanceSquared(Vector3.Lerp(source.Points[segment],
                            source.Points[(segment + 1) % source.Points.Length], t), target);
                        squared += gapSquared;
                        maximum = Math.Max(maximum, MathF.Sqrt(gapSquared));
                    }
                    // Include the original points so an isolated spike between uniform arc samples cannot be missed.
                    for (int index = 0; index < source.Points.Length; index++)
                    {
                        if ((index & 127) == 0)
                            token.ThrowIfCancellationRequested();
                        maximum = Math.Max(maximum, MathF.Sqrt(DistanceSquared(source.Points[index], target)));
                    }
                }
            }
        if (accepted is not null)
            return accepted;
        if (best is not null)
            throw new InvalidDataException($"头身源领口未对齐 · 最大 {best.MaximumMm:0.00} mm，均方根 {best.RmsMm:0.00} mm。");
        throw new InvalidDataException("头身源 GLB 缺少能在共同坐标中匹配的闭合领口边界。");
    }

    private static List<Ring> FindCandidates(Scene scene, float cut, bool upper, CancellationToken token)
    {
        var remap = new int[scene.Vertices.Length];
        Array.Fill(remap, -1);
        var vertices = new List<Vector3>();
        var cells = new Dictionary<(int X, int Y, int Z), List<int>>();
        var edges = new Dictionary<(int, int), int>();
        for (int offset = 0; offset < scene.Indices.Length; offset += 3)
        {
            if (offset % 4095 == 0)
                token.ThrowIfCancellationRequested();
            int a = Weld(scene.Indices[offset]), b = Weld(scene.Indices[offset + 1]), c = Weld(scene.Indices[offset + 2]);
            if ((a >= 0 && (a == b || a == c)) || (b >= 0 && b == c))
                continue;
            AddEdge(a, b);
            AddEdge(b, c);
            AddEdge(c, a);
        }
        var neighbors = new Dictionary<int, List<int>>();
        foreach (var (edge, count) in edges)
            if (count == 1)
            {
                AddNeighbor(edge.Item1, edge.Item2);
                AddNeighbor(edge.Item2, edge.Item1);
            }
        var visited = new HashSet<int>();
        var rings = new List<Ring>();
        var component = new List<int>();
        var frontier = new Stack<int>();
        foreach (int start in neighbors.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(start))
                continue;
            component.Clear();
            frontier.Push(start);
            while (frontier.TryPop(out int next))
            {
                if ((component.Count & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                component.Add(next);
                foreach (int adjacent in neighbors[next])
                    if (visited.Add(adjacent))
                        frontier.Push(adjacent);
            }
            if (component.Count < 8 || component.Any(point => neighbors[point].Count != 2))
                continue;
            if (component.Count > RingLimit)
                throw new InvalidDataException("领口边界的顶点超出验证预算。");
            var points = new Vector3[component.Count];
            int current = start, previous = -1;
            for (int index = 0; index < points.Length; index++)
            {
                points[index] = vertices[current];
                var adjacent = neighbors[current];
                (previous, current) = (current, adjacent[0] == previous ? adjacent[1] : adjacent[0]);
            }
            var minimum = points.Aggregate(Vector3.Min);
            var maximum = points.Aggregate(Vector3.Max);
            var size = maximum - minimum;
            if (size.X is < .05f or > .60f || size.Z is < .035f or > .50f || size.Y > .22f)
                continue;
            var arc = new float[points.Length + 1];
            for (int index = 0; index < points.Length; index++)
                arc[index + 1] = arc[index] + Vector3.Distance(points[index], points[(index + 1) % points.Length]);
            if (arc[^1] is < .14f or > 2)
                continue;
            rings.Add(new(points, arc, (minimum + maximum) * .5f));
            if (rings.Count > CandidateLimit)
                throw new InvalidDataException("源 GLB 有过多候选领口边界。");
        }
        return rings;

        int Weld(uint index)
        {
            if (remap[index] != -1)
                return remap[index];
            var point = scene.Vertices[index].Position;
            if (upper ? point.Y < cut : point.Y > cut)
                return remap[index] = -2;
            var relative = (point - scene.Minimum) / WeldMetres;
            int x = (int)MathF.Floor(relative.X), y = (int)MathF.Floor(relative.Y), z = (int)MathF.Floor(relative.Z);
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                        if (cells.TryGetValue((x + dx, y + dy, z + dz), out var nearby))
                            foreach (int candidate in nearby)
                                if (Vector3.DistanceSquared(point, vertices[candidate]) <= WeldMetres * WeldMetres)
                                    return remap[index] = candidate;
            if (!cells.TryGetValue((x, y, z), out var bucket))
                cells.Add((x, y, z), bucket = []);
            int id = vertices.Count;
            bucket.Add(id);
            vertices.Add(point);
            return remap[index] = id;
        }

        void AddEdge(int a, int b)
        {
            // Count both incident triangles even when their third vertex lies outside the collar band.
            if (a < 0 || b < 0 || a == b)
                return;
            var edge = (Math.Min(a, b), Math.Max(a, b));
            edges[edge] = edges.GetValueOrDefault(edge) + 1;
            if (edges.Count > EdgeBudget)
                throw new InvalidDataException("源 GLB 的领口带超出边界计算预算。");
        }

        void AddNeighbor(int a, int b)
        {
            if (!neighbors.TryGetValue(a, out var adjacent))
                neighbors.Add(a, adjacent = []);
            adjacent.Add(b);
        }
    }

    private static float DistanceSquared(Vector3 point, Vector3[] target)
    {
        float best = float.PositiveInfinity;
        for (int index = 0; index < target.Length; index++)
        {
            var start = target[index];
            var edge = target[(index + 1) % target.Length] - start;
            float along = Math.Clamp(Vector3.Dot(point - start, edge) / edge.LengthSquared(), 0, 1);
            best = Math.Min(best, Vector3.DistanceSquared(point, start + edge * along));
        }
        return best;
    }

    private sealed record Ring(Vector3[] Points, float[] Arc, Vector3 Center)
    {
        internal float Perimeter => Arc[^1];
    }
}
