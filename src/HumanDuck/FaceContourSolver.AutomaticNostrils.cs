using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    private const float NostrilGridStep = .0005f;
    private const float NostrilPlacementWidthLimit = .001f;
    private const int NostrilGridWidth = 117, NostrilGridHeight = 100;
    private static readonly int[] NostrilFitPitches = [42, 46, 50, 56];
    private static readonly int[] NostrilScorePitches = [44, 52];
    private static readonly Vector2[] NostrilDirections = Enumerable.Range(0, 24).Select(index =>
    {
        float angle = index * (2 * MathF.PI / 24);
        return new Vector2(MathF.Cos(angle), MathF.Sin(angle));
    }).ToArray();
    private static readonly NostrilWindow[] NostrilWindows = MakeNostrilWindows();

    internal enum NostrilFitMode { Width, Placement }

    internal readonly record struct AutomaticNostrilScore(int Samples, float Width, float TargetWidth, float WidthError, float Rms,
        float HeightRms, float DepthRms, float PlacementRms);

    internal sealed class AutomaticNostrilPlan(FaceContourConstraint[] constraints, int[] pins, AutomaticNostrilScore baseline,
        NostrilFitMode mode, Func<Scene, CancellationToken, AutomaticNostrilScore?> measure)
    {
        internal FaceContourConstraint[] Constraints { get; } = constraints;
        internal int[] Pins { get; } = pins;
        internal AutomaticNostrilScore Baseline { get; } = baseline;
        internal NostrilFitMode Mode { get; } = mode;
        internal AutomaticNostrilScore? Score(Scene candidate, CancellationToken token) => measure(candidate, token);
    }

    private readonly record struct NostrilWindow((int X, int Y)[] Ring, int[] Reach);
    private readonly record struct NostrilRay(bool Hit, float Depth, float Facing, WardrobeSurface.Hit Sample)
    {
        internal Vector3 Point => Sample.Position;
    }
    private readonly record struct NostrilRim(Vector3 Cavity, Vector3 Outer, WardrobeSurface.Hit CavityWitness = default,
        WardrobeSurface.Hit[]? OuterWitnesses = null);
    private readonly record struct NostrilPair(NostrilRim Left, NostrilRim Right);

    internal static AutomaticNostrilPlan? BuildAutomaticNostrilPlan(DnaDocument head, Scene fitted, Scene source,
        string curveConfig, CancellationToken token, IReadOnlyCollection<FitAnchor>? manualAnchors, NostrilFitMode? requiredMode = null)
    {
        var topology = ReadTopology(head, fitted, manualAnchors, token);
        if (CreateNoseFrame(topology.Raw) is not { } frame || NoseSourceTriangles(source, frame, token) is not { } sourceSkin ||
            HasNoseSourceOcclusion(sourceSkin, frame, token) ||
            NoseSourceTriangles(fitted, frame, token) is not { } fittedSkin ||
            ReadNostrilLoops(curveConfig, topology, frame, token) is not { } loops)
            return null;
        var fittedSurface = NostrilSurface(fittedSkin, token);
        var sourceSurface = NostrilSurface(sourceSkin, token);
        if (FindNosePeak(fittedSurface, frame, token) is not { } fittedPeak || FindNosePeak(sourceSurface, frame, token) is not { } sourcePeak)
            return null;
        var fittedOrigin = NosePeakPoint(frame, fittedPeak);
        var sourceOrigin = NosePeakPoint(frame, sourcePeak);
        var before = ObserveNostrils(fittedSurface, frame, fittedOrigin, NostrilFitPitches, token);
        var target = ObserveNostrils(sourceSurface, frame, sourceOrigin, NostrilFitPitches, token);
        if (before is null || target is null || CommonNostrilViews(before, target) is not { } common)
            return null;
        var fittedRims = AverageNostrils(common.Fitted);
        var sourceRims = AverageNostrils(common.Source);
        var fittedWitness = ObserveNostrils(fittedSurface, frame, fittedOrigin, NostrilScorePitches, token);
        var targetWitness = ObserveNostrils(sourceSurface, frame, sourceOrigin, NostrilScorePitches, token);
        if (fittedWitness is null || targetWitness is null || !StableNostrils(fittedWitness) || !StableNostrils(targetWitness))
            return null;
        var baseline = CompareNostrils(fittedWitness, targetWitness, frame);
        if (baseline.WidthError < .0007f && baseline.Rms < .0012f)
            return null;
        var mode = requiredMode ?? (baseline.WidthError <= NostrilPlacementWidthLimit ? NostrilFitMode.Placement : NostrilFitMode.Width);
        if (mode == NostrilFitMode.Placement && (baseline.WidthError > NostrilPlacementWidthLimit || baseline.PlacementRms < .0012f))
            return null;

        var pins = topology.ManualPins.Concat(NoseFrameVertices.Take(4)).Append(NoseHandle).ToHashSet();
        Dictionary<string, int[]> curves;
        try { curves = ReadPaths(curveConfig); }
        catch (InvalidDataException) { return null; }
        foreach (var curve in curves)
            if (IsEyelid(curve.Key) || curve.Key.StartsWith("crv_lip_", StringComparison.Ordinal))
                pins.UnionWith(curve.Value);
        var constraints = new List<FaceContourConstraint>();
        if (mode == NostrilFitMode.Width)
        {
            AddLoop(loops.Left, fittedRims.Left, sourceRims.Left, -1);
            AddLoop(loops.Right, fittedRims.Right, sourceRims.Right, 1);
        }
        else
        {
            var pairs = common.Fitted.Zip(common.Source).ToArray();
            var placement = new Dictionary<int, Vector3>();
            if (!AddNostrilPlacement(loops.Left, -1, pairs.Select(pair => (pair.First.Left, pair.Second.Left)).ToArray(),
                    frame, topology, pins, placement) ||
                !AddNostrilPlacement(loops.Right, 1, pairs.Select(pair => (pair.First.Right, pair.Second.Right)).ToArray(),
                    frame, topology, pins, placement))
                return null;
            foreach (var (id, movement) in placement.OrderBy(item => item.Key))
            {
                constraints.Add(new(id, movement));
                if (movement == Vector3.Zero)
                    pins.Add(id);
            }
        }
        var pinned = pins.Order().ToArray();
        var alreadyConstrained = constraints.Select(item => item.RawVertex).ToHashSet();
        constraints.AddRange(pinned.Where(id => !alreadyConstrained.Contains(id)).Select(id => new FaceContourConstraint(id, Vector3.Zero)));
        if (alreadyConstrained.Count < 14 || constraints.Count > 512)
            return null;
        return new([.. constraints], pinned, baseline, mode, Score);

        void AddLoop(int[] ids, NostrilRim old, NostrilRim next, int side)
        {
            var originalCenter = frame.Local(old.Cavity);
            var targetCenter = frame.Local(next.Cavity);
            var originalOuter = frame.Local(old.Outer);
            var targetOuter = frame.Local(next.Outer);
            float scale = Math.Clamp((targetOuter.X - targetCenter.X) / (originalOuter.X - originalCenter.X), .62f, 1.55f);
            float dy = Math.Clamp(targetOuter.Y - originalOuter.Y, -.007f, .007f) * .26f;
            float dz = Math.Clamp(targetOuter.Z - originalOuter.Z, -.014f, .014f) * .38f;
            for (int i = 0; i < ids.Length; i += 2)
            {
                int id = ids[i];
                var point = frame.Local(topology.Raw[id]);
                if (pins.Contains(id) || point.X * side <= 0)
                    continue;
                float dx = Math.Clamp(targetCenter.X + (point.X - originalCenter.X) * scale - point.X, -.009f, .009f) * .55f;
                var offset = frame.Side * dx + frame.Up * dy + frame.Front * dz;
                float length = offset.Length();
                if (length >= .00015f)
                    constraints.Add(new(id, offset * MathF.Min(1, .005f / length)));
            }
        }

        AutomaticNostrilScore? Score(Scene candidate, CancellationToken cancellation)
        {
            if (candidate.Vertices.Length != fitted.Vertices.Length || !candidate.Indices.AsSpan().SequenceEqual(fitted.Indices) ||
                NoseSourceTriangles(candidate, frame, cancellation) is not { } skin)
                return null;
            var transported = fittedWitness.Select(view => new NostrilPair(Transport(view.Left), Transport(view.Right))).ToArray();
            // The score follows the original measured surface points. Recast separately to check that both cavities remain visible.
            var observed = ObserveNostrils(NostrilSurface(skin, cancellation), frame, fittedOrigin, NostrilScorePitches, cancellation);
            if (observed is null || !StableNostrils(observed) || observed.Zip(transported).Any(pair =>
                Vector3.DistanceSquared(pair.First.Left.Outer, pair.Second.Left.Outer) > .007f * .007f ||
                Vector3.DistanceSquared(pair.First.Right.Outer, pair.Second.Right.Outer) > .007f * .007f))
                return null;
            return CompareNostrils(transported, targetWitness, frame);

            NostrilRim Transport(NostrilRim witness)
            {
                var outer = witness.OuterWitnesses!;
                return new(Point(witness.CavityWitness), outer.Aggregate(Vector3.Zero, (sum, hit) => sum + Point(hit)) / outer.Length);
            }

            Vector3 Point(WardrobeSurface.Hit hit) => candidate.Vertices[hit.A].Position * hit.Barycentric.X +
                candidate.Vertices[hit.B].Position * hit.Barycentric.Y + candidate.Vertices[hit.C].Position * hit.Barycentric.Z;
        }
    }

    private static bool AddNostrilPlacement(int[] ring, int side, (NostrilRim Fitted, NostrilRim Source)[] samples,
        NoseFrame frame, RawTopology topology, HashSet<int> pins, Dictionary<int, Vector3> constraints)
    {
        var cavityOffsets = samples.Select(pair => pair.Source.Cavity - pair.Fitted.Cavity).ToArray();
        float height = ConsistentNostrilAxis(cavityOffsets.Select(offset => Vector3.Dot(offset, frame.Up)));
        float depth = ConsistentNostrilAxis(cavityOffsets.Select(offset => Vector3.Dot(offset, frame.Front)));
        var cavityMove = frame.Up * (Math.Clamp(height, -.004f, .004f) * .65f) +
            frame.Front * (Math.Clamp(depth, -.006f, .006f) * .85f);
        float length = cavityMove.Length();
        if (length < .00045f)
            return false;
        cavityMove *= MathF.Min(1, .0045f / length);

        // Anchor the displacement on the fitted triangles actually hit inside the recess.
        var weights = new Dictionary<int, float>();
        foreach (var (fitted, _) in samples)
        {
            var hit = fitted.CavityWitness;
            AddWeight(hit.A, hit.Barycentric.X);
            AddWeight(hit.B, hit.Barycentric.Y);
            AddWeight(hit.C, hit.Barycentric.Z);
        }
        var interior = new List<int>(4);
        foreach (var (id, weight) in weights.OrderByDescending(item => item.Value))
        {
            if (weight < .30f || interior.Count == 4)
                break;
            if (!interior.Any(previous => Vector3.DistanceSquared(topology.Raw[id], topology.Raw[previous]) < .0014f * .0014f))
                interior.Add(id);
        }
        if (interior.Count < 2)
            return false;

        // Keep the front rim's height fixed and fade the depth correction away from the cavity floor.
        float rimDepth = ConsistentNostrilAxis(samples.Select((pair, index) =>
            Vector3.Dot(cavityOffsets[index] * .76f + (pair.Source.Outer - pair.Fitted.Outer) * .24f, frame.Front)));
        var rimMove = frame.Front * (Math.Clamp(rimDepth, -.006f, .006f) * .74f * .35f);
        for (int i = 0; i < ring.Length; i += 2)
        {
            int id = ring[i];
            if (!pins.Contains(id) && frame.Local(topology.Raw[id]).X * side > 0)
                constraints[id] = rimMove;
        }
        foreach (int id in interior)
            constraints[id] = cavityMove;
        return true;

        void AddWeight(int render, float weight)
        {
            if (weight > .06f && topology.Map[render] is { } id && !pins.Contains(id) && frame.Local(topology.Raw[id]).X * side > 0)
                weights[id] = weights.GetValueOrDefault(id) + weight;
        }
    }

    private static float ConsistentNostrilAxis(IEnumerable<float> samples)
    {
        var sorted = samples.Order().ToArray();
        float median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) * .5f;
        if (MathF.Abs(median) < .00045f)
            return 0;
        var supported = sorted.Where(value => MathF.Sign(value) == MathF.Sign(median) && MathF.Abs(value - median) <= .0022f).ToArray();
        return supported.Length >= 3 ? supported.Average() : 0;
    }

    private static NoseSurface NostrilSurface(Scene skin, CancellationToken token) =>
        new(skin, new("鼻孔源", "", 0, skin.Indices.Length), token);

    private static (int[] Left, int[] Right)? ReadNostrilLoops(string path, RawTopology topology, NoseFrame frame, CancellationToken token)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 2 or > 1024 * 1024)
                return null;
            using var json = JsonDocument.Parse(file, new() { MaxDepth = 12 });
            var data = json.RootElement.GetProperty("data");
            var left = Loop(data, "crv_nostril_l", -1);
            var right = Loop(data, "crv_nostril_r", 1);
            return left is not null && right is not null ? (left, right) : null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or
            FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        int[]? Loop(JsonElement data, string name, int side)
        {
            token.ThrowIfCancellationRequested();
            int[] closed = data.GetProperty(name).GetProperty("vIDs").EnumerateArray().Select(id => id.GetInt32()).ToArray();
            if (closed.Length is < 9 or > 97 || closed[0] != closed[^1] || closed.Any(id => (uint)id >= RawVertexCount) ||
                closed.Zip(closed.Skip(1)).Any(pair => !topology.Edges.Contains(Edge(pair.First, pair.Second))))
                return null;
            var ring = closed[..^1];
            if (ring.Distinct().Count() != ring.Length || ring.Average(id => frame.Local(topology.Raw[id]).X) * side <= .002f)
                return null;
            return ring;
        }
    }

    private static NostrilPair[]? ObserveNostrils(NoseSurface surface, NoseFrame frame, Vector3 peak, int[] pitches, CancellationToken token)
    {
        var result = new NostrilPair[pitches.Length];
        for (int view = 0; view < pitches.Length; view++)
        {
            float angle = pitches[view] * MathF.PI / 180;
            var toward = frame.Front * MathF.Cos(angle) - frame.Up * MathF.Sin(angle);
            var up = frame.Up * MathF.Cos(angle) + frame.Front * MathF.Sin(angle);
            var raster = new NostrilRay[NostrilGridWidth, NostrilGridHeight];
            for (int y = 0; y < NostrilGridHeight; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < NostrilGridWidth; x++)
                {
                    var ray = peak + frame.Side * ((x - NostrilGridWidth / 2) * NostrilGridStep) +
                        up * (-.043f + y * NostrilGridStep) + toward * .082f;
                    if (surface.Surface.Raycast(ray, -toward, .14f, out var hit) <= 0)
                        continue;
                    var a = surface.Vertices[hit.A].Position;
                    var normal = Vector3.Cross(surface.Vertices[hit.B].Position - a, surface.Vertices[hit.C].Position - a);
                    raster[x, y] = new(true, Vector3.Dot(hit.Position - peak, toward),
                        MathF.Abs(Vector3.Dot(Vector3.Normalize(normal), toward)), hit);
                }
            }
            if (FindNostrilRim(raster, frame, peak, -1, token) is not { } left ||
                FindNostrilRim(raster, frame, peak, 1, token) is not { } right)
                return null;
            float leftWidth = Vector3.Dot(left.Cavity - left.Outer, frame.Side);
            float rightWidth = Vector3.Dot(right.Outer - right.Cavity, frame.Side);
            float span = Vector3.Dot(right.Outer - left.Outer, frame.Side);
            if (leftWidth is < .0013f or > .011f || rightWidth is < .0013f or > .011f || span is < .010f or > .055f)
                return null;
            result[view] = new(left, right);
        }
        return result;
    }

    private static NostrilRim? FindNostrilRim(NostrilRay[,] raster, NoseFrame frame, Vector3 peak, int side, CancellationToken token)
    {
        float best = .00055f;
        NostrilRim? rim = null;
        Span<float> depths = stackalloc float[24];
        for (int y = 17; y < NostrilGridHeight - 18; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 15; x < NostrilGridWidth - 15; x++)
            {
                int lateral = (x - NostrilGridWidth / 2) * side;
                var sample = raster[x, y];
                if (lateral is < 5 or > 43 || !sample.Hit)
                    continue;
                var relative = sample.Point - peak;
                float height = Vector3.Dot(relative, frame.Up), depth = Vector3.Dot(relative, frame.Front);
                if (height is > -.0018f or < -.022f || depth is > -.004f or < -.044f)
                    continue;
                foreach (var window in NostrilWindows)
                {
                    int count = 0, surrounded = 0;
                    foreach (var offset in window.Ring)
                    {
                        var other = raster[x + offset.X, y + offset.Y];
                        if (!other.Hit) continue;
                        float difference = other.Depth - sample.Depth;
                        depths[count++] = difference;
                        if (difference > .00065f) surrounded++;
                    }
                    if (count < 22 || surrounded < 20)
                        continue;
                    depths[..count].Sort();
                    float prominence = depths[count / 2];
                    float score = .75f * depths[count / 5] + .25f * prominence;
                    if (score <= best || OuterNostrilRim(raster, x, y, sample, frame, peak, window,
                        MathF.Max(.00075f, prominence * .50f), side) is not { } outer)
                        continue;
                    best = score;
                    rim = new(sample.Point, outer.Aggregate(Vector3.Zero, (sum, hit) => sum + hit.Position) / outer.Length,
                        sample.Sample, outer);
                }
            }
        }
        return rim;
    }

    private static WardrobeSurface.Hit[]? OuterNostrilRim(NostrilRay[,] raster, int x, int y, NostrilRay sample, NoseFrame frame, Vector3 peak,
        NostrilWindow window, float threshold, int side)
    {
        int covered = 0;
        var outward = new List<WardrobeSurface.Hit>(8);
        for (int sector = 0; sector < NostrilDirections.Length; sector++)
        {
            var direction = NostrilDirections[sector];
            for (int distance = 1; distance <= window.Reach[sector]; distance++)
            {
                int column = x + (int)MathF.Round(distance * direction.X), row = y + (int)MathF.Round(distance * direction.Y);
                var edge = raster[column, row];
                if (!edge.Hit || edge.Depth - sample.Depth <= threshold)
                    continue;
                if (edge.Facing > .08f && Vector3.Dot(edge.Point - peak, frame.Up) < .003f)
                {
                    covered++;
                    if (direction.X * side > .55f)
                        outward.Add(edge.Sample);
                }
                break;
            }
        }
        if (covered < 16 || outward.Count < 3)
            return null;
        return outward.OrderByDescending(hit => Vector3.Dot(hit.Position, frame.Side) * side).Take(3).ToArray();
    }

    private static bool StableNostrils(NostrilPair[] views)
    {
        var center = AverageNostrils(views);
        return views.All(view => Stable(view.Left, center.Left) && Stable(view.Right, center.Right));

        static bool Stable(NostrilRim view, NostrilRim center) => Vector3.DistanceSquared(view.Outer, center.Outer) < .0038f * .0038f &&
            Vector3.DistanceSquared(view.Cavity, center.Cavity) < .0055f * .0055f;
    }

    private static (NostrilPair[] Fitted, NostrilPair[] Source)? CommonNostrilViews(NostrilPair[] fitted, NostrilPair[] source)
    {
        if (StableNostrils(fitted) && StableNostrils(source))
            return (fitted, source);
        // One view can see the opposite inner wall. Require three matching views of both rims.
        for (int skip = 0; skip < fitted.Length; skip++)
        {
            var before = fitted.Where((_, index) => index != skip).ToArray();
            var target = source.Where((_, index) => index != skip).ToArray();
            if (before.Length >= 3 && StableNostrils(before) && StableNostrils(target))
                return (before, target);
        }
        return null;
    }

    private static NostrilPair AverageNostrils(NostrilPair[] views) => new(Average(views.Select(view => view.Left)),
        Average(views.Select(view => view.Right)));

    private static NostrilRim Average(IEnumerable<NostrilRim> rims)
    {
        Vector3 cavity = default, outer = default;
        int count = 0;
        foreach (var rim in rims)
        {
            cavity += rim.Cavity;
            outer += rim.Outer;
            count++;
        }
        return new(cavity / count, outer / count);
    }

    private static AutomaticNostrilScore CompareNostrils(NostrilPair[] observed, NostrilPair[] target, NoseFrame frame)
    {
        float width = observed.Average(view => Vector3.Dot(view.Right.Outer - view.Left.Outer, frame.Side));
        float targetWidth = target.Average(view => Vector3.Dot(view.Right.Outer - view.Left.Outer, frame.Side));
        float square = 0, height = 0, depth = 0;
        foreach (var (view, goal) in observed.Zip(target))
        {
            square += Square(view.Left, goal.Left);
            square += Square(view.Right, goal.Right);
            AddPlacement(view.Left.Outer - goal.Left.Outer);
            AddPlacement(view.Left.Cavity - goal.Left.Cavity);
            AddPlacement(view.Right.Outer - goal.Right.Outer);
            AddPlacement(view.Right.Cavity - goal.Right.Cavity);
        }
        int count = observed.Length * 4;
        return new(count, width, targetWidth, MathF.Abs(width - targetWidth), MathF.Sqrt(square / count),
            MathF.Sqrt(height / count), MathF.Sqrt(depth / count), MathF.Sqrt((height + depth) / count));

        void AddPlacement(Vector3 difference)
        {
            float y = Vector3.Dot(difference, frame.Up), z = Vector3.Dot(difference, frame.Front);
            height += y * y;
            depth += z * z;
        }

        static float Square(NostrilRim view, NostrilRim goal) => Vector3.DistanceSquared(view.Outer, goal.Outer) +
            Vector3.DistanceSquared(view.Cavity, goal.Cavity);
    }

    private static Vector3 NosePeakPoint(NoseFrame frame, NosePeak peak) =>
        frame.Origin + frame.Side * peak.Pixel.X + frame.Up * peak.Pixel.Y + frame.Front * peak.Depth;

    private static NostrilWindow[] MakeNostrilWindows()
    {
        var windows = new List<NostrilWindow>();
        for (int rx = 4; rx <= 12; rx += 2)
            for (int ry = 4; ry <= 14; ry += 2)
            {
                var ring = NostrilDirections.Select(direction => ((int)MathF.Round(rx * direction.X),
                    (int)MathF.Round(ry * direction.Y))).ToArray();
                var reach = NostrilDirections.Select(direction => (int)MathF.Ceiling(new Vector2(rx * direction.X,
                    ry * direction.Y).Length()) + 2).ToArray();
                windows.Add(new(ring, reach));
            }
        return [.. windows];
    }
}
