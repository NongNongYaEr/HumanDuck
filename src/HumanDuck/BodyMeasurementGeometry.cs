using System.Numerics;

namespace HumanDuck;

internal sealed record BodyMeasurementContour(Vector3[] Points, bool Closed);
internal sealed record BodyMeasurementSnapshot(IReadOnlyDictionary<string, float> Values,
    IReadOnlyDictionary<string, BodyMeasurementContour> Contours);

internal sealed partial class BodyMeasurementAtlas
{
    private const float DegenerateSquared = 1e-16f;
    private const int WalkLimit = 1000;

    internal IReadOnlyDictionary<string, float> Measure(ReadOnlySpan<Vector3> headPositionsCm, BodyDnaTopology head,
        ReadOnlySpan<Vector3> bodyPositionsCm, BodyDnaTopology body, CancellationToken token = default,
        IReadOnlyCollection<string>? names = null) =>
        MeasureCore<IgnoreContour>(headPositionsCm, head, bodyPositionsCm, body, null, token, names);

    internal BodyMeasurementSnapshot MeasureWithContours(ReadOnlySpan<Vector3> headPositionsCm, BodyDnaTopology head,
        ReadOnlySpan<Vector3> bodyPositionsCm, BodyDnaTopology body, CancellationToken token = default,
        IReadOnlyCollection<string>? names = null)
    {
        var traces = new Dictionary<string, BodyMeasurementContour>(names?.Count ?? GeometricCount, StringComparer.Ordinal);
        var values = MeasureCore<StoreContour>(headPositionsCm, head, bodyPositionsCm, body, traces, token, names);
        return new(values, traces);
    }

    private IReadOnlyDictionary<string, float> MeasureCore<TCapture>(ReadOnlySpan<Vector3> headPositionsCm, BodyDnaTopology head,
        ReadOnlySpan<Vector3> bodyPositionsCm, BodyDnaTopology body, Dictionary<string, BodyMeasurementContour>? traces,
        CancellationToken token, IReadOnlyCollection<string>? names) where TCapture : struct, IContourCapture
    {
        if (head != HeadTopology || headPositionsCm.Length != head.Vertices)
            throw new ArgumentException("Face DNA LOD0 has an incompatible ordered topology.", nameof(head));
        if (body != BodyTopology || bodyPositionsCm.Length != body.Vertices)
            throw new ArgumentException("Body DNA LOD0 has an incompatible ordered topology.", nameof(body));
        token.ThrowIfCancellationRequested();

        var combined = CombinePositions(headPositionsCm, bodyPositionsCm);
        Vector3[]? normals = null;
        var values = new Dictionary<string, float>(names?.Count ?? GeometricCount, StringComparer.Ordinal);
        foreach (BodyMeasurementDefinition definition in Contours)
        {
            token.ThrowIfCancellationRequested();
            if (!definition.IsGeometric || (names is not null && !names.Contains(definition.Name)))
                continue;
            ReadOnlySpan<int> path = definition.Vertices.Span;
            bool closed = false;
            Vector3[]? points = null;
            if (TCapture.Enabled)
            {
                closed = definition.Operator == BodyMeasurementOperator.Circumference ||
                    (definition.Operator == BodyMeasurementOperator.IndexedLine && path[0] == path[^1]);
                int pointCount = definition.Operator == BodyMeasurementOperator.SampledLine
                    ? (SampleBudget / (path.Length - 1)) * (path.Length - 1)
                    : path.Length;
                if (closed && definition.Operator == BodyMeasurementOperator.IndexedLine)
                    pointCount--;
                points = new Vector3[pointCount];
            }

            float value = definition.Operator switch
            {
                BodyMeasurementOperator.Axis => AxisLength<TCapture>(combined, path, points),
                BodyMeasurementOperator.IndexedLine => IndexedLength<TCapture>(combined, path, points),
                BodyMeasurementOperator.Circumference => Circumference<TCapture>(combined, normals ??= GetAreaNormals(combined, token),
                    path, definition.Normal, points),
                BodyMeasurementOperator.SampledLine => SampledLength<TCapture>(combined, normals ??= GetAreaNormals(combined, token),
                    path, definition.Normal, points),
                _ => throw new InvalidDataException("Unexpected geometric contour operator.")
            };
            if (!float.IsFinite(value))
                throw new InvalidDataException($"Measurement {definition.Name} is not finite for this DNA.");
            values.Add(definition.Name, value);

            if (TCapture.Enabled)
            {
                Vector3[] contour = points!;
                if (definition.Operator == BodyMeasurementOperator.SampledLine)
                    contour = RemoveRepeatedPoints(contour);
                traces!.Add(definition.Name, new(contour, closed));
            }
        }
        return values;
    }

    internal (Vector3 Left, Vector3 Right)[] LegSectionCenters(ReadOnlySpan<Vector3> headPositionsCm,
        ReadOnlySpan<Vector3> bodyPositionsCm, ReadOnlySpan<float> heights, float middleX, CancellationToken token)
    {
        if (headPositionsCm.Length != HeadTopology.Vertices || bodyPositionsCm.Length != BodyTopology.Vertices)
            throw new InvalidDataException("腿部围度需要完整的头身测量网格。");
        var combined = CombinePositions(headPositionsCm, bodyPositionsCm);
        var centers = new (Vector3 Left, Vector3 Right)[heights.Length];
        Span<Vector3> intersections = stackalloc Vector3[2];
        for (int section = 0; section < heights.Length; section++)
        {
            float y = heights[section];
            var left = new LegSectionBounds();
            var right = new LegSectionBounds();
            for (int i = 0; i < triangles.Length; i += 3)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                int count = 0;
                for (int edge = 0; edge < 3; edge++)
                {
                    var a = combined[triangles[i + edge]];
                    var b = combined[triangles[i + (edge + 1) % 3]];
                    if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))
                        intersections[count++] = Vector3.Lerp(a, b, (y - a.Y) / (b.Y - a.Y));
                }
                if (count != 2)
                    continue;
                var (first, second) = (intersections[0], intersections[1]);
                if (first.X > middleX && second.X > middleX)
                    left.Include(first, second);
                else if (first.X < middleX && second.X < middleX)
                    right.Include(first, second);
                else
                    throw new InvalidDataException("腿部围度测量截面未能分离左右腿。");
            }
            centers[section] = (left.Center(), right.Center());
        }
        return centers;
    }

    private Vector3[] CombinePositions(ReadOnlySpan<Vector3> headPositionsCm, ReadOnlySpan<Vector3> bodyPositionsCm)
    {
        var combined = new Vector3[CombinedVertexCount];
        for (int i = 0; i < headPositionsCm.Length; i++)
            combined[i] = ValidatePosition(headPositionsCm[i]);
        for (int i = 0; i < bodyPositionsCm.Length; i++)
            combined[bodyMap[i]] = ValidatePosition(bodyPositionsCm[i]);
        return combined;
    }

    private struct LegSectionBounds()
    {
        private Vector3 minimum = new(float.PositiveInfinity);
        private Vector3 maximum = new(float.NegativeInfinity);
        private int segments;

        internal void Include(Vector3 a, Vector3 b)
        {
            if (a == b)
                return;
            minimum = Vector3.Min(minimum, Vector3.Min(a, b));
            maximum = Vector3.Max(maximum, Vector3.Max(a, b));
            segments++;
        }

        internal readonly Vector3 Center()
        {
            if (segments < 8)
                throw new InvalidDataException("大腿围测量截面缺少完整的腿部表面。");
            return (minimum + maximum) * .5f;
        }
    }

    private static Vector3[] RemoveRepeatedPoints(Vector3[] points)
    {
        int written = 1;
        for (int i = 1; i < points.Length; i++)
            if (points[i] != points[written - 1])
                points[written++] = points[i];
        return written == points.Length ? points : points[..written];
    }

    internal IReadOnlyDictionary<string, BodyMeasurementInterval> GetRanges(float actualHeightCm, float? activeHeightTargetCm,
        bool scaleByHeight = true, float bodyStateUniformScale = 1f)
    {
        float heightCm = activeHeightTargetCm ?? actualHeightCm;
        if (!float.IsFinite(heightCm) || heightCm <= 0)
            throw new ArgumentOutOfRangeException(nameof(actualHeightCm));
        if (!float.IsFinite(bodyStateUniformScale) || bodyStateUniformScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(bodyStateUniformScale));

        BodyMeasurementBounds heightBounds = Contours.First(row => row.Name == "Height").Bounds;
        float minimumHeight = heightBounds.ShortHeight.Minimum * bodyStateUniformScale;
        float maximumHeight = heightBounds.TallHeight.Maximum * bodyStateUniformScale;
        if (!float.IsFinite(maximumHeight) || maximumHeight <= minimumHeight)
            throw new ArgumentOutOfRangeException(nameof(bodyStateUniformScale));
        float ratio = scaleByHeight ? Math.Clamp((heightCm - minimumHeight) / (maximumHeight - minimumHeight), 0f, 1f) : 0f;

        var result = new Dictionary<string, BodyMeasurementInterval>(ContourCount, StringComparer.Ordinal);
        foreach (BodyMeasurementDefinition definition in Contours)
        {
            BodyMeasurementInterval range = definition.Bounds.Evaluate(scaleByHeight, ratio, bodyStateUniformScale);
            if (!float.IsFinite(range.Minimum) || !float.IsFinite(range.Maximum))
                throw new ArgumentOutOfRangeException(nameof(bodyStateUniformScale));
            result.Add(definition.Name, range);
        }
        return result;
    }

    private static Vector3 ValidatePosition(Vector3 value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new InvalidDataException("DNA geometry contains a non-finite position.");
        return value;
    }

    private Vector3[] GetAreaNormals(ReadOnlySpan<Vector3> vertices, CancellationToken token)
    {
        var normals = new Vector3[vertices.Length];
        for (int e = 0; e < triangles.Length; e += 3)
        {
            if ((e & 4095) == 0)
                token.ThrowIfCancellationRequested();
            int a = triangles[e];
            int b = triangles[e + 1];
            int c = triangles[e + 2];
            Vector3 faceNormal = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]);
            normals[a] += faceNormal;
            normals[b] += faceNormal;
            normals[c] += faceNormal;
        }
        for (int i = 0; i < normals.Length; i++)
            normals[i] = UnitOrZero(normals[i]);
        return normals;
    }

    private static float AxisLength<TCapture>(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> path, Span<Vector3> points)
        where TCapture : struct, IContourCapture
    {
        float lower = vertices[path[0]].Y;
        float upper = vertices[path[1]].Y;
        TCapture.Write(points, 0, new(0, lower, 0));
        TCapture.Write(points, 1, new(0, upper, 0));
        return upper - lower;
    }

    private static float IndexedLength<TCapture>(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> path, Span<Vector3> points)
        where TCapture : struct, IContourCapture
    {
        float length = 0;
        for (int i = 1; i < path.Length; i++)
            length += Vector3.Distance(vertices[path[i - 1]], vertices[path[i]]);
        if (TCapture.Enabled)
            for (int i = 0; i < points.Length; i++)
                points[i] = vertices[path[i]];
        return length;
    }

    private float Circumference<TCapture>(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<Vector3> normals,
        ReadOnlySpan<int> path, Vector3 planeNormal, Span<Vector3> points)
        where TCapture : struct, IContourCapture
    {
        Vector3 planePoint = vertices[path[0]];
        Vector3 first = default;
        Vector3 previous = default;
        float length = 0;
        for (int i = 0; i < path.Length; i++)
        {
            int vertex = path[i];
            Vector3 point = vertices[vertex];
            Vector3 onPlane = point - Vector3.Dot(point - planePoint, planeNormal) * planeNormal;
            Vector3 normal = normals[vertex];
            Vector3 direction = -(normal - Vector3.Dot(normal, planeNormal) * planeNormal);
            Vector3 nearest = FindClosest(vertices, vertex, onPlane, direction).Point;
            TCapture.Write(points, i, nearest);
            if (i == 0)
                first = nearest;
            else
                length += Vector3.Distance(previous, nearest);
            previous = nearest;
        }
        return length + Vector3.Distance(previous, first);
    }

    private float SampledLength<TCapture>(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<Vector3> normals,
        ReadOnlySpan<int> path, Vector3 authoredDirection, Span<Vector3> points)
        where TCapture : struct, IContourCapture
    {
        Vector3 direction = UnitOrZero(authoredDirection.LengthSquared() > 0
            ? authoredDirection : normals[path[0]] + normals[path[^1]]);
        int sampleCount = SampleBudget / (path.Length - 1);
        int seed = path[0];
        Vector3 previous = default;
        float length = 0;
        for (int i = 1; i < path.Length; i++)
        {
            Vector3 a = vertices[path[i - 1]];
            Vector3 delta = vertices[path[i]] - a;
            for (int j = 0; j < sampleCount; j++)
            {
                Vector3 origin = a + ((float)j / (sampleCount - 1)) * delta;
                LineHit closest = FindClosest(vertices, seed, origin, direction);
                TCapture.Write(points, (i - 1) * sampleCount + j, closest.Point);
                if (i != 1 || j != 0)
                    length += Vector3.Distance(previous, closest.Point);
                seed = closest.Vertex;
                previous = closest.Point;
            }
        }
        return length;
    }

    private LineHit FindClosest(ReadOnlySpan<Vector3> vertices, int seed, Vector3 origin, Vector3 direction)
    {
        direction = UnitOrZero(direction);
        Vector3 initial = vertices[seed];
        var current = new LineHit(seed, vertexEdges[seed], initial, false, PointToLineSquared(initial, origin, direction));
        for (int iteration = 0; iteration < WalkLimit; iteration++)
        {
            LineHit best = current;
            if (current.OnEdge)
            {
                SearchFaceEdges(vertices, current.Edge, origin, direction, ref best);
                int twin = twins[current.Edge];
                if (twin >= 0)
                    SearchFaceEdges(vertices, twin, origin, direction, ref best);
                if (best.SquareDistance == current.SquareDistance)
                {
                    TryHitFace(vertices, current.Edge, origin, direction, ref best);
                    if (twin >= 0)
                        TryHitFace(vertices, twin, origin, direction, ref best);
                    return best;
                }
            }
            else if (!SearchVertexEdges(vertices, current, origin, direction, ref best))
            {
                return current;
            }

            if (best.SquareDistance == current.SquareDistance)
                return current;
            current = best;
        }
        return current;
    }

    private bool SearchVertexEdges(ReadOnlySpan<Vector3> vertices, LineHit current, Vector3 origin,
        Vector3 direction, ref LineHit best)
    {
        int candidate = current.Edge;
        bool visitedBoundary = false;
        for (int fan = 0; fan < WalkLimit; fan++)
        {
            if (triangles[candidate] != current.Vertex ||
                !TrySegment(vertices, candidate, origin, direction, fromVertex: true, ref best))
                return false;
            int twin = twins[candidate];
            if (twin >= 0)
            {
                candidate = Next(twin);
            }
            else
            {
                if (visitedBoundary)
                    return true;
                visitedBoundary = true;
                candidate = current.Edge;
                for (int reverse = 0; reverse < WalkLimit; reverse++)
                {
                    int previousTwin = twins[Previous(candidate)];
                    if (previousTwin < 0)
                        break;
                    candidate = previousTwin;
                    if (reverse == WalkLimit - 1)
                        throw new InvalidDataException("Atlas has an invalid open vertex fan.");
                }
            }
            if (candidate == current.Edge)
                return true;
        }
        throw new InvalidDataException("Atlas has a non-converging vertex fan.");
    }

    private void SearchFaceEdges(ReadOnlySpan<Vector3> vertices, int face, Vector3 origin, Vector3 direction,
        ref LineHit best)
    {
        TrySegment(vertices, Next(face), origin, direction, fromVertex: false, ref best);
        TrySegment(vertices, Previous(face), origin, direction, fromVertex: false, ref best);
    }

    private bool TrySegment(ReadOnlySpan<Vector3> vertices, int edge, Vector3 origin, Vector3 direction,
        bool fromVertex, ref LineHit best)
    {
        int next = Next(edge);
        int a = triangles[edge];
        int b = triangles[next];
        (float t, Vector3 point) = SegmentToLine(vertices[a], vertices[b], origin, direction);
        float squareDistance = PointToLineSquared(point, origin, direction);
        if (!(squareDistance < best.SquareDistance) || !float.IsFinite(t))
            return true;
        if (fromVertex && t <= 0)
            return false;
        best = t >= 1
            ? new(b, next, point, false, squareDistance)
            : new(a, edge, point, t > 0, squareDistance);
        return true;
    }

    private void TryHitFace(ReadOnlySpan<Vector3> vertices, int face, Vector3 origin, Vector3 direction, ref LineHit best)
    {
        int a = triangles[face];
        Vector3 v0 = vertices[a];
        Vector3 v1 = vertices[triangles[Next(face)]];
        Vector3 v2 = vertices[triangles[Previous(face)]];
        Vector3 e0 = v1 - v0;
        Vector3 e1 = v2 - v0;
        Vector3 normal = Vector3.Cross(e0, e1);
        float square = normal.LengthSquared();
        float denominator = Vector3.Dot(normal, direction);
        if (square < DegenerateSquared || denominator < DegenerateSquared)
            return;

        Vector3 planePoint = origin + (Vector3.Dot(v0 - origin, normal) / denominator) * direction;
        Vector3 delta = planePoint - v0;
        float w2 = Vector3.Dot(Vector3.Cross(e0, delta), normal) / square;
        float w1 = Vector3.Dot(Vector3.Cross(delta, e1), normal) / square;
        float w0 = 1f - w1 - w2;
        if (w0 is < 0 or > 1 || w1 is < 0 or > 1 || w2 is < 0 or > 1)
            return;

        Vector3 point = w0 * v0 + w1 * v1 + w2 * v2;
        float squareDistance = PointToLineSquared(point, origin, direction);
        if (squareDistance < best.SquareDistance)
            best = new(a, face, point, false, squareDistance);
    }

    private static (float T, Vector3 Point) SegmentToLine(Vector3 a, Vector3 b, Vector3 origin, Vector3 direction)
    {
        Vector3 delta = b - a;
        if (delta.LengthSquared() < DegenerateSquared)
            return (.5f, .5f * (a + b));
        Vector3 normal = Vector3.Cross(direction, Vector3.Cross(delta, direction));
        float denominator = Vector3.Dot(delta, normal);
        if (denominator == 0)
            return (float.NaN, a);
        float length = delta.Length();
        Vector3 projected = a + (Vector3.Dot(origin - a, normal) / denominator / length) * delta;
        float t = Math.Clamp(Vector3.Dot(projected - a, delta) / length, 0f, 1f);
        return (t, a + t * delta);
    }

    private static float PointToLineSquared(Vector3 point, Vector3 origin, Vector3 direction)
    {
        Vector3 linePoint = origin + Vector3.Dot(point - origin, direction) * direction;
        return Vector3.DistanceSquared(point, linePoint);
    }

    private static Vector3 UnitOrZero(Vector3 value)
    {
        float length = value.Length();
        return length > 0 ? value / length : value;
    }

    // Specialization removes contour storage and point writes from numeric-only measurement.
    private interface IContourCapture
    {
        static abstract bool Enabled { get; }
        static abstract void Write(Span<Vector3> destination, int index, Vector3 point);
    }

    private readonly struct IgnoreContour : IContourCapture
    {
        public static bool Enabled => false;
        public static void Write(Span<Vector3> destination, int index, Vector3 point) { }
    }

    private readonly struct StoreContour : IContourCapture
    {
        public static bool Enabled => true;
        public static void Write(Span<Vector3> destination, int index, Vector3 point) => destination[index] = point;
    }

    private readonly record struct LineHit(int Vertex, int Edge, Vector3 Point, bool OnEdge, float SquareDistance);
}


