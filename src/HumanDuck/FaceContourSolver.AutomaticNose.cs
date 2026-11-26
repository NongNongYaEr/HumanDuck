using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    // Authored MetaHuman 5.8 head vertices, used only to locate and protect the template region.
    private const int NoseHandle = 2931;
    private static readonly int[] NoseFrameVertices = [4009, 938, 12104, 2904, 3650, 579, 3613, 542];
    private const float NoseGridStep = .0032f;
    private const float NoseRayFront = .064f;
    private const float NoseRayLength = .114f;
    private static readonly Vector2[] NoseRayNeighbors = [new(-.0009f, 0), new(.0009f, 0), new(0, -.0009f), new(0, .0009f)];

    internal readonly record struct AutomaticNoseScore(int Samples, float Rms, float CenterRms, float SideRms, float MeanSignedDepth);
    internal sealed class AutomaticNosePlan
    {
        private readonly Func<Scene, CancellationToken, AutomaticNoseScore?> score;

        internal AutomaticNosePlan(FaceContourConstraint[] constraints, int[] pins, AutomaticNoseScore baseline,
            Func<Scene, CancellationToken, AutomaticNoseScore?> score)
        {
            Constraints = constraints;
            Pins = pins;
            Baseline = baseline;
            this.score = score;
        }

        internal FaceContourConstraint[] Constraints { get; }
        internal int[] Pins { get; }
        internal AutomaticNoseScore Baseline { get; }
        internal AutomaticNoseScore? Score(Scene candidate, CancellationToken token) => score(candidate, token);
    }

    private readonly record struct NoseFrame(Vector3 Origin, Vector3 Side, Vector3 Up, Vector3 Front,
        float Bottom, float Top, float Width, float LipHeight)
    {
        internal Vector3 Local(Vector3 point)
        {
            var relative = point - Origin;
            return new(Vector3.Dot(relative, Side), Vector3.Dot(relative, Up), Vector3.Dot(relative, Front));
        }

        internal float WidthAt(float y) => Width * (.56f + .44f * (1 - NoseSmooth(0, 1, (y - Bottom) / (Top - Bottom))));
    }

    private readonly record struct NosePeak(Vector2 Pixel, float Depth, float LeftWidth, float RightWidth);
    private readonly record struct NoseSample(Vector2 Pixel, float Target, bool Center);
    private sealed class NoseSurface(Scene scene, MeshPart skin, CancellationToken token)
    {
        internal WardrobeSurface Surface { get; } = new(scene, skin, token);
        internal Vertex[] Vertices { get; } = scene.Vertices;
    }

    internal static AutomaticNosePlan? BuildAutomaticNosePlan(DnaDocument fittedHead, Scene fittedNeutral,
        Scene alignedSource, CancellationToken token, IReadOnlyCollection<FitAnchor>? manualAnchors = null)
    {
        var topology = ReadTopology(fittedHead, fittedNeutral, manualAnchors, token);
        if (CreateNoseFrame(topology.Raw) is not { } frame || NoseSourceTriangles(alignedSource, frame, token) is not { } faceSource ||
            HasNoseSourceOcclusion(faceSource, frame, token))
            return null;
        var before = new NoseSurface(fittedNeutral, topology.Skin, token);
        var target = new NoseSurface(faceSource, new MeshPart("鼻部源", "", 0, faceSource.Indices.Length), token);
        if (FindNosePeak(before, frame, token) is not { } templatePeak || FindNosePeak(target, frame, token) is not { } sourcePeak ||
            MathF.Abs(sourcePeak.Depth - templatePeak.Depth) > .036f)
            return null;

        var rawLocal = topology.Raw.Select(frame.Local).ToArray();
        var candidates = new Dictionary<(int X, int Y), (int Id, float Distance)>();
        for (int id = 0; id < rawLocal.Length; id++)
        {
            if ((id & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var p = rawLocal[id];
            if (!InNose(p, frame) || topology.ManualPins.Contains(id) ||
                NoseDepth(before, frame, new(p.X, p.Y)) is not { } visible || MathF.Abs(visible - p.Z) > .0012f)
                continue;
            int x = (int)MathF.Round(p.X / NoseGridStep), y = (int)MathF.Round(p.Y / NoseGridStep);
            float distance = Vector2.DistanceSquared(new(p.X, p.Y), new(x * NoseGridStep, y * NoseGridStep));
            if (!candidates.TryGetValue((x, y), out var current) || distance < current.Distance)
                candidates[(x, y)] = (id, distance);
        }

        var choices = candidates.Values.Select(sample => sample.Id).Append(NoseHandle).Distinct().Order().ToArray();
        var fixedPins = topology.ManualPins.Concat(NoseFrameVertices.Take(4)).ToHashSet();
        var moving = new List<FaceContourConstraint>();
        foreach (int id in choices)
        {
            token.ThrowIfCancellationRequested();
            if (fixedPins.Contains(id))
                continue;
            var point = rawLocal[id];
            var pixel = new Vector2(point.X, point.Y);
            if (NoseDepth(before, frame, pixel) is not { } front || MathF.Abs(front - point.Z) > .0012f)
                continue;

            float width = frame.WidthAt(point.Y);
            float edge = 1 - NoseSmooth(.63f, 1, MathF.Abs(point.X) / width);
            float vertical = NoseSmooth(frame.Bottom, frame.Bottom + .004f, point.Y) *
                (1 - NoseSmooth(frame.Top - .007f, frame.Top, point.Y));
            float feather = edge * vertical;
            float lobe = 1 - NoseSmooth(.003f, .018f, MathF.Abs(point.Y - templatePeak.Pixel.Y));
            float ratio = point.X < templatePeak.Pixel.X ? sourcePeak.LeftWidth / templatePeak.LeftWidth :
                sourcePeak.RightWidth / templatePeak.RightWidth;
            float horizontal = (Math.Clamp(ratio, .67f, 1.36f) - 1) * (point.X - templatePeak.Pixel.X) +
                Math.Clamp(sourcePeak.Pixel.X - templatePeak.Pixel.X, -.003f, .003f);
            float dx = Math.Clamp(horizontal, -.0045f, .0045f) * lobe * feather;
            float dy = Math.Clamp(sourcePeak.Pixel.Y - templatePeak.Pixel.Y, -.006f, .006f) * lobe * feather * .50f;
            var correspondence = pixel + new Vector2(dx, dy);
            if (CoherentNoseDepth(target, frame, correspondence) is not { } depth || MathF.Abs(depth - front) > .036f)
                continue;
            float clearance = MathF.Sqrt(fixedPins.Min(pin => Vector3.DistanceSquared(topology.Raw[id], topology.Raw[pin])));
            float limit = MathF.Min(.0065f, clearance * .38f);
            var delta = frame.Side * (dx * .56f) + frame.Up * (dy * .56f) + frame.Front * ((depth - front) * feather * .48f);
            float distance = delta.Length();
            if (distance >= .00018f && limit >= .00018f)
                moving.Add(new(id, delta * MathF.Min(1, limit / distance)));
        }
        if (moving.Count < 12)
            return null;

        var protectedPoints = new Dictionary<(int X, int Y, int Z), int>();
        var centers = moving.Select(item => rawLocal[item.RawVertex]).ToArray();
        for (int id = 0; id < rawLocal.Length; id++)
        {
            if ((id & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var p = rawLocal[id];
            if (p.Y > frame.LipHeight + .003f && (p.Y < frame.Top + .001f || MathF.Abs(p.X) < frame.Width * .43f))
                continue;
            if (centers.Any(center => Vector3.DistanceSquared(center, p) < SupportRadius * SupportRadius))
                protectedPoints.TryAdd(((int)MathF.Round(p.X / .0012f), (int)MathF.Round(p.Y / .0012f),
                    (int)MathF.Round(p.Z / .0012f)), id);
        }
        var movingIds = moving.Select(item => item.RawVertex).ToHashSet();
        int[] pins = fixedPins.Concat(protectedPoints.Values).Where(id => !movingIds.Contains(id)).Distinct().Order().ToArray();
        if (pins.Length + moving.Count > 512)
            return null;

        var witness = ReadNoseWitness(before, target, frame, moving.Select(item => rawLocal[item.RawVertex]).ToArray(), token);
        if (witness.Length < 36 || MeasureNose(before, frame, witness, token) is not { } baseline || baseline.Rms < .00075f)
            return null;
        var constraints = moving.Concat(pins.Select(id => new FaceContourConstraint(id, Vector3.Zero))).ToArray();
        return new(constraints, pins, baseline, Score);

        AutomaticNoseScore? Score(Scene candidate, CancellationToken cancellation)
        {
            var part = candidate.Parts.SingleOrDefault(part => part.Node == "head_lod0_mesh");
            return part is null ? null : MeasureNose(new NoseSurface(candidate, part, cancellation), frame, witness, cancellation);
        }
    }

    private static NoseFrame? CreateNoseFrame(Vector3[] raw)
    {
        var origin = raw[NoseHandle];
        var left = raw[NoseFrameVertices[0]];
        var right = raw[NoseFrameVertices[1]];
        var eye = right - left;
        if (eye.Length() is < .019f or > .064f)
            return null;
        var side = Vector3.Normalize(eye);
        if (Vector3.Dot(side, Vector3.UnitX) < .67f)
            return null;
        var up = Vector3.Normalize(Vector3.UnitY - side * side.Y);
        var front = Vector3.Cross(side, up);
        float top = MathF.Min(Height(left), Height(right)) - .0015f;
        float lip = Height(raw[NoseFrameVertices[2]]);
        float bottom = MathF.Max(lip + .0055f, MathF.Min(Height(raw[NoseFrameVertices[6]]), Height(raw[NoseFrameVertices[7]])) - .0055f);
        float width = .48f * Vector3.Dot(raw[NoseFrameVertices[5]] - raw[NoseFrameVertices[4]], side);
        return top is > .006f and < .030f && bottom is < -.008f and > -.042f && width is > .010f and < .032f
            ? new(origin, side, up, front, bottom, top, width, lip) : null;

        float Height(Vector3 point) => Vector3.Dot(point - origin, up);
    }

    private static Scene? NoseSourceTriangles(Scene source, NoseFrame frame, CancellationToken token, List<int>? sourceOrdinals = null)
    {
        if (source.Indices.Length < 27)
            return null;
        var local = new Vector3[source.Vertices.Length];
        for (int i = 0; i < local.Length; i++)
        {
            if ((i & 2047) == 0)
                token.ThrowIfCancellationRequested();
            local[i] = frame.Local(source.Vertices[i].Position);
        }
        var indices = new List<uint>();
        List<int>? croppedOrdinals = sourceOrdinals is null ? null : [];
        var low = new Vector3(-frame.Width - .015f, frame.Bottom - .008f, NoseRayFront - NoseRayLength);
        var high = new Vector3(frame.Width + .015f, frame.Top + .005f, NoseRayFront);
        for (int i = 0; i < source.Indices.Length; i += 3)
        {
            if ((i & 3071) == 0)
                token.ThrowIfCancellationRequested();
            uint a = source.Indices[i], b = source.Indices[i + 1], c = source.Indices[i + 2];
            var minimum = Vector3.Min(local[a], Vector3.Min(local[b], local[c]));
            var maximum = Vector3.Max(local[a], Vector3.Max(local[b], local[c]));
            if (minimum.X > high.X || maximum.X < low.X || minimum.Y > high.Y || maximum.Y < low.Y ||
                minimum.Z > high.Z || maximum.Z < low.Z)
                continue;
            if (!(Vector3.Cross(local[b] - local[a], local[c] - local[a]).LengthSquared() > 1e-19f))
                continue;
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
            croppedOrdinals?.Add(i / 3);
        }
        if (indices.Count < 27 || ConnectedNoseSkin(indices, local, frame, token, croppedOrdinals, sourceOrdinals) is not { } skin)
            return null;
        return source with { Indices = skin };
    }

    private static uint[]? ConnectedNoseSkin(List<uint> indices, Vector3[] local, NoseFrame frame, CancellationToken token,
        List<int>? croppedOrdinals, List<int>? sourceOrdinals)
    {
        // Match shared edges by position so UV splits do not break the source skin.
        const float weldDistance = .000025f;
        var welded = new Dictionary<uint, int>();
        var buckets = new Dictionary<(int X, int Y, int Z), List<int>>();
        var points = new List<Vector3>();
        var edgeOwner = new Dictionary<(int, int), int>();
        int count = indices.Count / 3;
        var parents = Enumerable.Range(0, count).ToArray();
        var sizes = new int[count];
        Array.Fill(sizes, 1);
        for (int face = 0; face < count; face++)
        {
            if ((face & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int start = face * 3;
            int a = Weld(indices[start]), b = Weld(indices[start + 1]), c = Weld(indices[start + 2]);
            JoinEdge(a, b, face);
            JoinEdge(b, c, face);
            JoinEdge(c, a, face);
        }

        float cheek = frame.Width + .005f;
        var samples = new Vector2[9];
        float[] heights = [frame.Bottom + .003f, (frame.Bottom + frame.Top) * .5f, frame.Top - .003f];
        for (int row = 0; row < heights.Length; row++)
            for (int column = 0; column < 3; column++)
                samples[row * 3 + column] = new((column - 1) * cheek, heights[row]);
        var coverage = new int[count];
        for (int face = 0; face < count; face++)
        {
            if ((face & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int start = face * 3;
            int root = Root(face);
            coverage[root] = AddNoseCoverage(coverage[root], local[indices[start]], local[indices[start + 1]],
                local[indices[start + 2]], samples);
        }

        int selected = -1;
        for (int face = 0; face < count; face++)
        {
            uint support = (uint)coverage[face];
            if (BitOperations.PopCount(support & 0b001_001_001u) < 2 || BitOperations.PopCount(support & 0b010_010_010u) < 2 ||
                BitOperations.PopCount(support & 0b100_100_100u) < 2 || (support & 0b111_000_000u) == 0 || (support & 0b111u) == 0)
                continue;
            if (selected >= 0)
                return null; // Two complete surfaces make foreground depth ambiguous.
            selected = face;
        }
        if (selected < 0)
            return null;
        var skin = new List<uint>(sizes[selected] * 3);
        for (int face = 0; face < count; face++)
            if (Root(face) == selected)
            {
                int start = face * 3;
                skin.Add(indices[start]);
                skin.Add(indices[start + 1]);
                skin.Add(indices[start + 2]);
                if (croppedOrdinals is not null)
                    sourceOrdinals!.Add(croppedOrdinals[face]);
            }
        return [.. skin];

        int Weld(uint index)
        {
            if (welded.TryGetValue(index, out int existing))
                return existing;
            var point = local[index];
            var bucket = ((int)MathF.Floor(point.X / weldDistance), (int)MathF.Floor(point.Y / weldDistance),
                (int)MathF.Floor(point.Z / weldDistance));
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (buckets.TryGetValue((bucket.Item1 + x, bucket.Item2 + y, bucket.Item3 + z), out var nearby))
                            foreach (int candidate in nearby)
                                if (Vector3.DistanceSquared(point, points[candidate]) <= weldDistance * weldDistance)
                                {
                                    welded.Add(index, candidate);
                                    return candidate;
                                }
            int id = points.Count;
            points.Add(point);
            if (!buckets.TryGetValue(bucket, out var cell))
                buckets.Add(bucket, cell = []);
            cell.Add(id);
            welded.Add(index, id);
            return id;
        }

        int Root(int face)
        {
            while (parents[face] != face)
            {
                parents[face] = parents[parents[face]];
                face = parents[face];
            }
            return face;
        }

        void JoinEdge(int a, int b, int face)
        {
            if (a == b)
                return;
            var key = a < b ? (a, b) : (b, a);
            if (edgeOwner.TryAdd(key, face))
                return;
            int first = Root(face), second = Root(edgeOwner[key]);
            if (first == second)
                return;
            if (sizes[first] < sizes[second])
                (first, second) = (second, first);
            parents[second] = first;
            sizes[first] += sizes[second];
        }
    }

    private static int AddNoseCoverage(int coverage, Vector3 a, Vector3 b, Vector3 c, Vector2[] samples)
    {
        if (coverage == 0b111_111_111)
            return coverage;
        Vector3 normal = Vector3.Cross(b - a, c - a);
        float determinant = normal.Z;
        if (determinant * determinant < .06f * .06f * normal.LengthSquared())
            return coverage;
        var origin = new Vector2(a.X, a.Y);
        var u = new Vector2(b.X - a.X, b.Y - a.Y);
        var v = new Vector2(c.X - a.X, c.Y - a.Y);
        for (int i = 0; i < samples.Length; i++)
        {
            if ((coverage & (1 << i)) != 0)
                continue;
            var offset = samples[i] - origin;
            float first = (offset.X * v.Y - offset.Y * v.X) / determinant;
            float second = (u.X * offset.Y - u.Y * offset.X) / determinant;
            if (first >= -.0001f && second >= -.0001f && first + second <= 1.0001f)
                coverage |= 1 << i;
        }
        return coverage;
    }

    private static NosePeak? FindNosePeak(NoseSurface surface, NoseFrame frame, CancellationToken token)
    {
        var peak = new Vector2();
        float front = float.NegativeInfinity;
        for (float y = frame.Bottom + .003f; y < .006f; y += .00125f)
        {
            token.ThrowIfCancellationRequested();
            for (float x = -frame.Width * .30f; x < frame.Width * .30f; x += .00125f)
                if (CoherentNoseDepth(surface, frame, new(x, y)) is { } depth && depth > front)
                {
                    peak = new(x, y);
                    front = depth;
                }
        }
        if (!float.IsFinite(front) || MathF.Abs(peak.X) >= frame.Width * .25f || peak.Y < frame.Bottom + .004f || peak.Y > .004f ||
            Width(-1) is not { } left || Width(1) is not { } right)
            return null;
        return new(peak, front, left, right);

        float? Width(int direction)
        {
            float outer = frame.Width + .006f;
            if (NoseDepth(surface, frame, peak + new Vector2(outer * direction, 0)) is not { } cheek || front - cheek < .006f)
                return null;
            float level = cheek + (front - cheek) * .50f;
            float last = front;
            for (float at = .001f; at < outer; at += .001f)
            {
                if (NoseDepth(surface, frame, peak + new Vector2(at * direction, 0)) is not { } current)
                    return null;
                if (current <= level)
                    return MathF.Max(.003f, at - .001f + .001f * (last - level) / MathF.Max(last - current, 1e-6f));
                last = current;
            }
            return null;
        }
    }

    private static NoseSample[] ReadNoseWitness(NoseSurface before, NoseSurface target, NoseFrame frame,
        Vector3[] controls, CancellationToken token)
    {
        const float step = NoseGridStep / 2;
        var samples = new List<NoseSample>();
        int possible = 0;
        for (float y = frame.Bottom + .0027f; y < frame.Top - .002f; y += step)
        {
            token.ThrowIfCancellationRequested();
            float width = frame.WidthAt(y);
            for (float x = -width * .76f + step * .43f; x < width * .76f; x += step)
            {
                var pixel = new Vector2(x, y);
                if (controls.Any(point => Vector2.DistanceSquared(new(point.X, point.Y), pixel) < .00085f * .00085f) ||
                    CoherentNoseDepth(before, frame, pixel) is not { } original)
                    continue;
                possible++;
                if (CoherentNoseDepth(target, frame, pixel) is { } actual && MathF.Abs(actual - original) <= .036f)
                    samples.Add(new(pixel, actual, MathF.Abs(x) <= .005f));
            }
        }
        return samples.Count >= possible * .83f ? [.. samples] : [];
    }

    private static AutomaticNoseScore? MeasureNose(NoseSurface surface, NoseFrame frame, NoseSample[] samples,
        CancellationToken token)
    {
        float squared = 0, center = 0, side = 0, signed = 0;
        int central = 0;
        foreach (var sample in samples)
        {
            token.ThrowIfCancellationRequested();
            if (NoseDepth(surface, frame, sample.Pixel) is not { } depth)
                return null;
            float error = depth - sample.Target;
            squared += error * error;
            signed += error;
            if (sample.Center)
            {
                center += error * error;
                central++;
            }
            else
                side += error * error;
        }
        if (central < 8 || samples.Length - central < 8)
            return null;
        return new(samples.Length, MathF.Sqrt(squared / samples.Length), MathF.Sqrt(center / central),
            MathF.Sqrt(side / (samples.Length - central)), signed / samples.Length);
    }

    private static bool InNose(Vector3 point, NoseFrame frame) => point.Y > frame.Bottom && point.Y < frame.Top &&
        MathF.Abs(point.X) < frame.WidthAt(point.Y) && point.Z > -.037f && point.Z < .027f;

    private static float? NoseDepth(NoseSurface surface, NoseFrame frame, Vector2 pixel, bool requireFrontSupport = false)
    {
        Vector3 start = frame.Origin + frame.Side * pixel.X + frame.Up * pixel.Y + frame.Front * NoseRayFront;
        float distance = surface.Surface.Raycast(start, -frame.Front, NoseRayLength, out var hit);
        if (!(distance > 0))
            return null;
        if (requireFrontSupport)
        {
            var a = surface.Vertices[hit.A].Position;
            var normal = Vector3.Cross(surface.Vertices[hit.B].Position - a, surface.Vertices[hit.C].Position - a);
            float facing = Vector3.Dot(normal, frame.Front);
            if (facing * facing < .06f * .06f * normal.LengthSquared())
                return null;
        }
        return NoseRayFront - distance;
    }

    private static float? CoherentNoseDepth(NoseSurface surface, NoseFrame frame, Vector2 pixel)
    {
        if (NoseDepth(surface, frame, pixel, requireFrontSupport: true) is not { } center)
            return null;
        int support = 0;
        foreach (var offset in NoseRayNeighbors)
            if (NoseDepth(surface, frame, pixel + offset) is { } neighbor && MathF.Abs(neighbor - center) < .0042f)
                support++;
        return support >= 3 ? center : null;
    }

    private static float NoseSmooth(float low, float high, float value)
    {
        float t = Math.Clamp((value - low) / (high - low), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
