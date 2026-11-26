using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private Vector3[]? smoothBufferA, smoothBufferB;

    private readonly struct FairingEdge(int vertex, float length)
    {
        internal readonly int Vertex = vertex;
        internal readonly float Length = length;
        internal readonly float Weight = 1 / MathF.Max(length, .0001f);
    }

    private sealed class FairingStroke(Vector3[]? surfaceAtStart)
    {
        internal readonly Vector3[]? SurfaceAtStart = surfaceAtStart;
        internal readonly Dictionary<int, int> EditIndices = [];
        internal readonly HashSet<int> Triangles = [];
        internal readonly HashSet<int> InvalidEdits = [];
        internal readonly List<FairingConstraint> Constraints = [];
    }

    private readonly record struct FairingConstraint(int A, int B, int C, Vector3 Before, Vector3 Rest,
        float MinimumArea, float MinimumQuality);

    private Vector3 FairingNormal(int vertex)
    {
        var geometric = Vector3.Zero;
        foreach (int triangle in incident[vertex])
            geometric += FaceNormal(positions, basis.Triangles[triangle], basis.Triangles[triangle + 1], basis.Triangles[triangle + 2]);
        if (Vector3.Dot(geometric, authoredNormals[vertex]) < 0)
            geometric = -geometric;
        return Unit(geometric, authoredNormals[vertex]);
    }

    private Vector3[] PrepareSmoothedOffsets(GrabWeight[] weights, float radius)
    {
        float totalLength = 0, totalWeight = 0;
        foreach (var weight in weights)
        {
            int vertex = weight.Vertex;
            if (mask[vertex] >= 1 || protection[vertex] <= 0)
                continue;
            float influence = MathF.Max(weight.Direct, weight.Mirror);
            foreach (var edge in fairingEdges[vertex])
            {
                totalLength += MathF.Max(edge.Length, .0001f) * influence;
                totalWeight += influence;
            }
        }
        float spacing = totalWeight > 0 ? totalLength / totalWeight : radius;
        // The distance sampled by repeated averages grows with the square root of the pass count.
        // A wider brush can reach across multiple rows of the original polygon edges.
        float scale = .37f * radius / spacing;
        int passes = Math.Max(1, (int)MathF.Round(MathF.Min(scale * scale, 24)));

        var source = offsets;
        var target = smoothBufferA ??= new Vector3[positions.Length];
        var alternate = smoothBufferB ??= new Vector3[positions.Length];
        if (passes > 1)
        {
            offsets.CopyTo(target, 0);
            offsets.CopyTo(alternate, 0);
        }
        float step = passes == 1 ? 1 : .75f;
        for (int pass = 0; pass < passes; pass++)
        {
            foreach (var weight in weights)
            {
                int vertex = weight.Vertex;
                var edges = fairingEdges[vertex];
                if (mask[vertex] >= 1 || protection[vertex] <= 0 || edges.Length == 0)
                    continue;
                var from = source[vertex];
                Vector3 sum = default;
                float edgeWeight = 0;
                foreach (var edge in edges)
                {
                    sum += (source[edge.Vertex] - from) * edge.Weight;
                    edgeWeight += edge.Weight;
                }
                target[vertex] = from + sum * (step / edgeWeight);
            }
            source = target;
            (target, alternate) = (alternate, target);
        }
        return source;
    }

    private Vector3 FairingDelta(FairingStroke fairing, int vertex, float influence, Vector3[]? smoothedOffsets)
    {
        var adjacent = fairingEdges[vertex];
        if (adjacent.Length == 0)
            return Vector3.Zero;
        var from = positions[vertex];
        var normal = FairingNormal(vertex);
        Vector3 delta = default;
        float shortest = float.PositiveInfinity;
        float strength = Math.Clamp(influence, 0, 1);
        if (smoothedOffsets is not null)
        {
            var origin = basis.Positions[vertex];
            Vector3 baseDelta = default;
            float totalWeight = 0;
            foreach (var edge in adjacent)
            {
                shortest = MathF.Min(shortest, MathF.Max(edge.Length, .0001f));
                baseDelta += (basis.Positions[edge.Vertex] - origin) * edge.Weight;
                totalWeight += edge.Weight;
            }
            // Smooth both the polygon-level relief and the wider sculpted displacement.
            // Widening the displacement sample avoids flattening the underlying silhouette.
            var relief = baseDelta / totalWeight + (smoothedOffsets[vertex] - offsets[vertex]);
            delta = normal * (Vector3.Dot(relief, normal) * .42f * strength);
        }
        else
        {
            float startLength = 0, edgeLength = 0;
            foreach (var edge in adjacent)
            {
                float length = edge.Length;
                if (length < 1e-7f)
                    continue;
                startLength += length;
                edgeLength += Vector3.Distance(from, positions[edge.Vertex]);
                shortest = MathF.Min(shortest, length);
            }
            if (startLength < 1e-7f)
                return Vector3.Zero;
            // Equalize the stretch of the original polygon edges. Authored density and
            // uniform enlargement have zero residual.
            float stretch = edgeLength / startLength;
            foreach (var edge in adjacent)
            {
                var vector = positions[edge.Vertex] - from;
                float length = vector.Length();
                float restLength = edge.Length;
                if (length >= 1e-7f && restLength >= 1e-7f)
                    delta += vector * (1 - stretch * restLength / length);
            }
            delta = (delta - normal * Vector3.Dot(delta, normal)) * (.96f * strength / adjacent.Length);
        }

        float limit = shortest * .24f;
        float magnitude = delta.Length();
        if (magnitude < 1e-8f)
            return Vector3.Zero;
        if (magnitude > limit)
            delta *= limit / magnitude;

        if (fairing.SurfaceAtStart is not { } surface)
            return delta;
        // Project onto the connected skin around the original vertex. Restricting the search to
        // its incident triangles keeps a point from jumping onto the opposite lip or eyelid.
        var wanted = from + delta;
        var closest = surface[vertex];
        float best = Vector3.DistanceSquared(wanted, closest);
        foreach (int triangle in incident[vertex])
        {
            var point = ClosestPointOnTriangle(wanted, surface[basis.Triangles[triangle]],
                surface[basis.Triangles[triangle + 1]], surface[basis.Triangles[triangle + 2]], out _);
            float distance = Vector3.DistanceSquared(wanted, point);
            if (distance < best)
            {
                best = distance;
                closest = point;
            }
        }
        return closest - from;
    }

    private bool ConstrainFairing(FairingStroke fairing, List<BrushEdit> edits)
    {
        var indices = fairing.EditIndices;
        var triangles = fairing.Triangles;
        var constraints = fairing.Constraints;
        var invalid = fairing.InvalidEdits;
        indices.Clear();
        triangles.Clear();
        constraints.Clear();
        for (int i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            if (edit.Offset == offsets[edit.Vertex])
                continue;
            indices.Add(edit.Vertex, i);
            foreach (int triangle in incident[edit.Vertex])
                triangles.Add(triangle);
        }
        foreach (int triangle in triangles)
        {
            int a = basis.Triangles[triangle], b = basis.Triangles[triangle + 1], c = basis.Triangles[triangle + 2];
            var before = TriangleQuality(positions[a], positions[b], positions[c], out float currentQuality);
            var rest = TriangleQuality(basis.Positions[a], basis.Positions[b], basis.Positions[c], out float restQuality);
            constraints.Add(new(a, b, c, before, rest, MathF.Min(before.Length(), rest.Length() * .42f),
                MathF.Min(currentQuality, restQuality * .5f)));
        }

        bool limited = false;
        for (int pass = 0; ; pass++)
        {
            invalid.Clear();
            foreach (var triangle in constraints)
            {
                var candidate = TriangleQuality(Candidate(triangle.A), Candidate(triangle.B), Candidate(triangle.C), out float quality);
                if (candidate.Length() + 1e-12f < triangle.MinimumArea ||
                    quality + .00001f < triangle.MinimumQuality ||
                    triangle.Before.LengthSquared() > 1e-18f && Vector3.Dot(triangle.Before, candidate) <= 0 ||
                    Vector3.Dot(triangle.Before, triangle.Rest) > 0 && Vector3.Dot(candidate, triangle.Rest) <= 0)
                {
                    AddMoving(triangle.A);
                    AddMoving(triangle.B);
                    AddMoving(triangle.C);
                }
            }
            if (invalid.Count == 0)
                return limited;
            limited = true;
            // Reduce only the steps touching a failing face. After the small line search,
            // returning those steps to their previous positions guarantees termination.
            foreach (int i in invalid)
            {
                var edit = edits[i];
                var previous = offsets[edit.Vertex];
                edits[i] = edit with { Offset = pass < 6 ? Vector3.Lerp(previous, edit.Offset, .5f) : previous };
            }
        }

        Vector3 Candidate(int vertex) => indices.TryGetValue(vertex, out int i)
            ? basis.Positions[vertex] + edits[i].Offset : positions[vertex];

        void AddMoving(int vertex)
        {
            if (indices.TryGetValue(vertex, out int i) && edits[i].Offset != offsets[vertex])
                invalid.Add(i);
        }

        static Vector3 TriangleQuality(Vector3 a, Vector3 b, Vector3 c, out float quality)
        {
            var ab = b - a;
            var ac = c - a;
            var normal = Vector3.Cross(ab, ac);
            quality = normal.Length() / MathF.Max(ab.LengthSquared() + ac.LengthSquared() + (c - b).LengthSquared(), 1e-20f);
            return normal;
        }
    }
}
