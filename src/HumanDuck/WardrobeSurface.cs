using System.Numerics;

namespace HumanDuck;

// Reused by scalp fitting and transfer of a local garment to the fitted body.
internal sealed class WardrobeSurface
{
    internal readonly record struct Hit(int A, int B, int C, Vector3 Barycentric, Vector3 Position, float DistanceSquared, int Ordinal = -1);
    private readonly record struct Triangle(int A, int B, int C, Vector3 Min, Vector3 Max, Vector3 Center, int Ordinal);
    private readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count, int Left, int Right);
    private readonly Vertex[] vertices;
    private readonly Triangle[] triangles;
    private readonly List<Node> nodes = [];

    internal WardrobeSurface(Scene scene, MeshPart mesh, CancellationToken token)
    {
        vertices = scene.Vertices;
        var valid = new List<Triangle>(mesh.IndexCount / 3);
        for (int i = mesh.FirstIndex; i < mesh.FirstIndex + mesh.IndexCount; i += 3)
        {
            if ((i & 3071) == 0)
                token.ThrowIfCancellationRequested();
            int a = (int)scene.Indices[i], b = (int)scene.Indices[i + 1], c = (int)scene.Indices[i + 2];
            var p = vertices[a].Position;
            var q = vertices[b].Position;
            var r = vertices[c].Position;
            if (Vector3.Cross(q - p, r - p).LengthSquared() <= 1e-19f)
                continue;
            valid.Add(new(a, b, c, Vector3.Min(p, Vector3.Min(q, r)), Vector3.Max(p, Vector3.Max(q, r)), (p + q + r) / 3, i / 3));
        }
        triangles = valid.ToArray();
        if (triangles.Length == 0)
            throw new InvalidDataException("服饰绑定需要可用的中性表面三角形。");
        Build(0, triangles.Length, token);
    }

    private int Build(int start, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        Vector3 centerMin = min, centerMax = max;
        for (int i = start; i < start + count; i++)
        {
            var t = triangles[i];
            min = Vector3.Min(min, t.Min);
            max = Vector3.Max(max, t.Max);
            centerMin = Vector3.Min(centerMin, t.Center);
            centerMax = Vector3.Max(centerMax, t.Center);
        }
        int node = nodes.Count;
        nodes.Add(new(min, max, start, count, -1, -1));
        if (count <= 10)
            return node;
        var span = centerMax - centerMin;
        int axis = span.X > span.Y ? (span.X > span.Z ? 0 : 2) : (span.Y > span.Z ? 1 : 2);
        Array.Sort(triangles, start, count, Comparer<Triangle>.Create((a, b) => Axis(a.Center, axis).CompareTo(Axis(b.Center, axis))));
        int half = count / 2;
        int left = Build(start, half, token);
        int right = Build(start + half, count - half, token);
        nodes[node] = new(min, max, 0, 0, left, right);
        return node;
    }

    internal float Raycast(Vector3 origin, Vector3 direction, float maximum) => Raycast(origin, direction, maximum, out _);

    internal float Raycast(Vector3 origin, Vector3 direction, float maximum, out Hit hit)
    {
        hit = default;
        Span<int> stack = stackalloc int[64];
        stack[0] = 0;
        int size = 1;
        float best = maximum;
        while (size != 0)
        {
            var node = nodes[stack[--size]];
            if (!RayBox(origin, direction, node.Min, node.Max, best))
                continue;
            if (node.Count == 0)
            {
                stack[size++] = node.Left;
                stack[size++] = node.Right;
                continue;
            }
            for (int i = node.Start; i < node.Start + node.Count; i++)
            {
                var t = triangles[i];
                var a = vertices[t.A].Position;
                var u = vertices[t.B].Position - a;
                var v = vertices[t.C].Position - a;
                var across = Vector3.Cross(direction, v);
                float det = Vector3.Dot(u, across);
                if (Math.Abs(det) < 1e-12f)
                    continue;
                var offset = origin - a;
                float b = Vector3.Dot(offset, across) / det;
                if (b < 0 || b > 1)
                    continue;
                var cross = Vector3.Cross(offset, u);
                float c = Vector3.Dot(direction, cross) / det;
                if (c < 0 || b + c > 1)
                    continue;
                float d = Vector3.Dot(v, cross) / det;
                if (d > .0003f && d < best)
                {
                    best = d;
                    hit = new(t.A, t.B, t.C, new(1 - b - c, b, c), origin + direction * d, d * d, t.Ordinal);
                }
            }
        }
        return best < maximum ? best : 0;
    }

    internal Hit Closest(Vector3 point)
    {
        Span<int> stack = stackalloc int[64];
        stack[0] = 0;
        int size = 1;
        var best = new Hit(0, 0, 0, default, default, float.PositiveInfinity);
        while (size != 0)
        {
            var node = nodes[stack[--size]];
            if (BoxDistance(point, node) > best.DistanceSquared)
                continue;
            if (node.Count == 0)
            {
                bool leftFirst = BoxDistance(point, nodes[node.Left]) < BoxDistance(point, nodes[node.Right]);
                stack[size++] = leftFirst ? node.Right : node.Left;
                stack[size++] = leftFirst ? node.Left : node.Right;
                continue;
            }
            for (int i = node.Start; i < node.Start + node.Count; i++)
            {
                var t = triangles[i];
                var a = vertices[t.A].Position;
                var b = vertices[t.B].Position;
                var c = vertices[t.C].Position;
                var w = ClosestWeights(point, a, b, c);
                var q = a * w.X + b * w.Y + c * w.Z;
                float distance = Vector3.DistanceSquared(point, q);
                if (distance < best.DistanceSquared)
                    best = new(t.A, t.B, t.C, w, q, distance, t.Ordinal);
            }
        }
        return best;
    }

    private static Vector3 ClosestWeights(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
            return Vector3.UnitX;
        var bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
            return Vector3.UnitY;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            float v = d1 / (d1 - d3);
            return new(1 - v, v, 0);
        }
        var cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
            return Vector3.UnitZ;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            float w = d2 / (d2 - d6);
            return new(1 - w, 0, w);
        }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 >= d3 && d5 >= d6)
        {
            float w = (d4 - d3) / (d4 - d3 + d5 - d6);
            return new(0, 1 - w, w);
        }
        float area = va + vb + vc;
        return new(va / area, vb / area, vc / area);
    }

    private static float BoxDistance(Vector3 point, Node node) =>
        Vector3.DistanceSquared(point, Vector3.Clamp(point, node.Min, node.Max));

    private static bool RayBox(Vector3 p, Vector3 direction, Vector3 min, Vector3 max, float far)
    {
        float near = 0;
        for (int axis = 0; axis < 3; axis++)
        {
            float origin = Axis(p, axis), velocity = Axis(direction, axis);
            float lo = Axis(min, axis), hi = Axis(max, axis);
            if (Math.Abs(velocity) < 1e-8f)
            {
                if (origin < lo || origin > hi)
                    return false;
                continue;
            }
            float a = (lo - origin) / velocity, b = (hi - origin) / velocity;
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            if (near > far)
                return false;
        }
        return true;
    }

    private static float Axis(Vector3 p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;
}
