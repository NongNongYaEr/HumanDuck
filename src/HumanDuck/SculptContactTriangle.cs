using System.Numerics;

namespace HumanDuck;

internal readonly struct SculptContactTriangle(int a, int b, int c, Vector3 first, Vector3 second, Vector3 third)
{
    private readonly int a = a, b = b, c = c;
    private readonly Vector3 first = first, second = second, third = third;
    internal Vector3 Min { get; } = Vector3.Min(first, Vector3.Min(second, third));
    internal Vector3 Max { get; } = Vector3.Max(first, Vector3.Max(second, third));

    internal SculptContactTriangle(int a, int b, int c, Scene scene) :
        this(a, b, c, scene.Vertices[a].Position, scene.Vertices[b].Position, scene.Vertices[c].Position) { }

    internal bool SharesVertex(SculptContactTriangle other) => HasVertex(other.a) || HasVertex(other.b) || HasVertex(other.c);
    private bool HasVertex(int id) => a == id || b == id || c == id;

    internal bool Crosses(SculptContactTriangle other, out float length)
    {
        length = 0;
        var min = Vector3.Max(Min, other.Min);
        var max = Vector3.Min(Max, other.Max);
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            return false;
        Span<Vector3> intersections = stackalloc Vector3[6];
        int count = 0;
        CollectHit(this, other.first, other.second, intersections, ref count);
        CollectHit(this, other.second, other.third, intersections, ref count);
        CollectHit(this, other.third, other.first, intersections, ref count);
        CollectHit(other, first, second, intersections, ref count);
        CollectHit(other, second, third, intersections, ref count);
        CollectHit(other, third, first, intersections, ref count);
        for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
                length = MathF.Max(length, Vector3.DistanceSquared(intersections[i], intersections[j]));
        length = MathF.Sqrt(length);
        return count != 0;
    }

    private static void CollectHit(SculptContactTriangle face, Vector3 start, Vector3 end, Span<Vector3> hits, ref int count)
    {
        var direction = end - start;
        var ab = face.second - face.first;
        var ac = face.third - face.first;
        var p = Vector3.Cross(direction, ac);
        float determinant = Vector3.Dot(ab, p);
        if (MathF.Abs(determinant) < 1e-14f)
            return;
        var fromFirst = start - face.first;
        float u = Vector3.Dot(fromFirst, p) / determinant;
        var q = Vector3.Cross(fromFirst, ab);
        float v = Vector3.Dot(direction, q) / determinant;
        float t = Vector3.Dot(ac, q) / determinant;
        // Edge and vertex contact is expected along the closed lip seam.
        const float margin = .001f;
        if (u > margin && v > margin && u + v < 1 - margin && t > margin && t < 1 - margin)
            hits[count++] = start + direction * t;
    }
}
