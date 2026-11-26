using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    private sealed record AutomaticPath(ContourDraft.Curve Curve, int[] Vertices, Vector2[] Target);
    private sealed record AutomaticRegistration(RawTopology Topology, Matrix4x4 Projection, Matrix4x4 Inverse,
        AutomaticPath[] Paths, Vector3 Translation);
    private sealed class AutomaticCurveFitRejectedException(string message) : Exception(message);

    internal static FaceContourSolveResult SolveAutomatic(DnaDocument current, WholeCharacter? whole, FitComparison fit,
        string installedCurveConfig, string output, CancellationToken token, IProgress<ImportProgress>? progress = null,
        IReadOnlyCollection<FitAnchor>? manualAnchors = null) =>
        SolveCore(current, whole, fit, installedCurveConfig, output, token, progress, manualAnchors, automatic: true);

    private static AutomaticRegistration PrepareAutomatic(DnaDocument current, Scene neutral, Scene source, FaceTrackingArchive tracking,
        string config, IReadOnlyCollection<FitAnchor>? anchors, CancellationToken token)
    {
        var topology = ReadTopology(current, neutral, anchors, token);
        var projection = tracking.Frame.Camera.Matrix(FaceTrackingFrame.ImageSize);
        if (!Matrix4x4.Invert(projection, out var inverse))
            throw new InvalidDataException("追踪相机不能投影到当前头部。");

        var configured = ReadPaths(config);
        var draft = new ContourDraft(tracking.Curves);
        float same = SideError(false), opposite = SideError(true);
        // Determine handedness separately from each curve's absolute match below.
        if (!(MathF.Min(same, opposite) < MathF.Max(same, opposite) * .45f))
            throw new AutomaticCurveFitRejectedException("当前源与头部取景无法可靠对应。请从正面重新追踪。");
        bool swapped = opposite < same;
        var target = new WardrobeSurface(source, new MeshPart("追踪源", "", 0, source.Indices.Length), token);
        var paths = new List<AutomaticPath>();
        var rays = new List<(int Group, Vector3[] Differences)>();
        foreach (var curve in draft.Curves)
        {
            token.ThrowIfCancellationRequested();
            var ids = configured[swapped ? Opposite(curve.Name) : curve.Name];
            var pixels = ids.Select(id => Project(topology.Raw[id], projection)).ToArray();
            var targets = Arc(pixels, curve.Length).Select(curve.Source).ToArray();
            paths.Add(new(curve, ids, targets));
            if (IsInnerLip(curve.Name))
                continue;

            float direct = EndpointError(curve, pixels[0], pixels[^1]);
            float reverse = EndpointError(curve, pixels[^1], pixels[0]);
            if (!(direct < reverse && direct < 90) || pixels.Any(point => !FaceTrackingFrame.InImage(point)) ||
                ids.Zip(ids.Skip(1)).Any(pair => !topology.Edges.Contains(Edge(pair.First, pair.Second))))
                throw new AutomaticCurveFitRejectedException("自动求解的曲线方向或头部拓扑无法可靠对应。");
            var hits = targets.Select((pixel, i) => Ray(pixel) is { } point ? (Vector3?)(point - topology.Raw[ids[i]]) : null)
                .OfType<Vector3>().Where(point => point.LengthSquared() < .0025f).ToArray();
            if (hits.Length < ids.Length * .8f)
                throw new AutomaticCurveFitRejectedException("源面部曲线缺少足够的真实网格命中，请检查遮挡和源文件。");
            int group = IsEyelid(curve.Name) ? 0 : curve.Name.StartsWith("crv_lip_", StringComparison.Ordinal) ? 1 : 2;
            rays.Add((group, hits));
        }
        var pairs = rays.GroupBy(item => item.Group).SelectMany(group => group.SelectMany(curve =>
            curve.Differences.Select(delta => (Delta: delta, Weight: (group.Key == 0 ? 2f : 1f) / (group.Count() * curve.Differences.Length))))).ToArray();
        Vector3 translation = default;
        for (int iteration = 0; iteration < 9; iteration++)
        {
            token.ThrowIfCancellationRequested();
            Vector3 sum = default;
            float total = 0;
            foreach (var pair in pairs)
            {
                float weight = pair.Weight * MathF.Min(1, .006f / MathF.Max(1e-8f, Vector3.Distance(translation, pair.Delta)));
                sum += pair.Delta * weight;
                total += weight;
            }
            translation = sum / total;
        }
        var open = paths.Where(path => !IsInnerLip(path.Curve.Name)).ToArray();
        float before = Error(default), after = Error(translation);
        if (!(translation.Length() <= .025f) || !(after < before * .9f))
            translation = default;
        return new(topology, projection, inverse, [.. paths], translation);

        float Error(Vector3 offset) => Rms(open.SelectMany(path => path.Vertices.Zip(path.Target).Select(pair =>
            Vector2.Distance(Project(topology.Raw[pair.First] + offset, projection), pair.Second))));

        float SideError(bool swap) => draft.Curves.Take(4).Sum(curve =>
        {
            var ids = configured[swap ? Opposite(curve.Name) : curve.Name];
            return EndpointError(curve, Project(topology.Raw[ids[0]], projection), Project(topology.Raw[ids[^1]], projection));
        });

        Vector3? Ray(Vector2 pixel) => RayOnTrackedSurface(pixel, inverse, target);
    }

    private static Vector3? RayOnTrackedSurface(Vector2 pixel, Matrix4x4 inverse, WardrobeSurface target)
    {
        float x = 2 * pixel.X / FaceTrackingFrame.Edge - 1, y = 1 - 2 * pixel.Y / FaceTrackingFrame.Edge;
        Vector3 start = At(0), end = At(1), ray = end - start;
        float length = ray.Length();
        return target.Raycast(start, ray / length, length, out var hit) > 0 ? hit.Position : null;

        Vector3 At(float depth)
        {
            var point = Vector4.Transform(new Vector4(x, y, depth, 1), inverse);
            return new Vector3(point.X, point.Y, point.Z) / point.W;
        }
    }

    private static Plan BuildAutomaticPlan(RawTopology topology, AutomaticRegistration registration, CancellationToken token)
    {
        var (raw, map, skin, _, oldPins) = topology;
        var protectedPaths = registration.Paths.Where(path => IsInnerLip(path.Curve.Name) || IsEyelid(path.Curve.Name));
        var pins = oldPins.Concat(protectedPaths.SelectMany(path => path.Vertices)).ToHashSet();
        var pinPositions = pins.Select(id => raw[id]).ToArray();
        var witness = registration.Paths.Where(path => !IsInnerLip(path.Curve.Name)).Select(path =>
        {
            var pixels = path.Vertices.Select(id => Project(raw[id], registration.Projection)).ToArray();
            return new CurvePath(path.Curve, path.Vertices, pixels, path.Target.Zip(pixels).Select(pair => pair.First - pair.Second).ToArray());
        }).ToArray();
        var targets = witness.Where(path => !IsEyelid(path.Curve.Name)).ToArray();
        if (targets.Any(path => Rms(path.Deltas.Select(delta => delta.Length())) > 30))
            throw new AutomaticCurveFitRejectedException("原始追踪线与当前口周距离过大，请重新取景或调整拟合输入。");

        var movements = targets.SelectMany(path => path.Vertices.Zip(path.Deltas)).Where(pair => !pins.Contains(pair.First))
            .GroupBy(pair => pair.First).Select(group =>
            {
                token.ThrowIfCancellationRequested();
                var point = raw[group.Key];
                var movement = group.Select(pair => UnprojectOffset(point, pair.Second, registration.Projection, registration.Inverse) - point)
                    .Aggregate(Vector3.Zero, (sum, next) => sum + next) / group.Count();
                float clearance = MathF.Sqrt(pinPositions.Min(pin => Vector3.DistanceSquared(pin, point)));
                float permitted = MathF.Min(.006f, clearance * .42f);
                return new FaceContourConstraint(group.Key, movement * MathF.Min(1, permitted / MathF.Max(1e-8f, movement.Length())));
            }).ToArray();
        var constraints = movements.Concat(pins.Select(id => new FaceContourConstraint(id, default))).ToArray();
        if (movements.Length < 80 || constraints.Length > 512 || constraints.Any(item => !float.IsFinite(item.Displacement.LengthSquared())))
            throw new AutomaticCurveFitRejectedException("当前口周曲线缺少完整的密集几何约束。");
        return new(raw, map, skin, registration.Projection, targets, [.. pins], [.. oldPins], constraints, witness);
    }

    private static void ValidatePlacement(DnaDocument original, DnaDocument placed, Vector3 offset, CancellationToken token)
    {
        original.ValidateFusionWith(placed, token);
        foreach (var expression in CheckExpressions.Prepend(FitCheckPose.Neutral))
        {
            token.ThrowIfCancellationRequested();
            var pose = new FusionPreviewPose(expression, 0);
            var before = original.EvaluateWardrobe(pose.Controls(original), null, token);
            var after = placed.EvaluateWardrobe(pose.Controls(placed), null, token);
            if (before.Vertices.Length != after.Vertices.Length || !before.Indices.SequenceEqual(after.Indices) ||
                !before.Vertices.Zip(after.Vertices).All(pair => Vector3.DistanceSquared(pair.First.Position + offset, pair.Second.Position) < 4e-10f))
                throw new InvalidDataException("单头预对齐没有保留原来的绑定动作。");
        }
    }

    private static bool IsEyelid(string name) => name.StartsWith("crv_eyelid_", StringComparison.Ordinal);

    private sealed class PlacementProgress(IProgress<ImportProgress>? parent) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => parent?.Report(new(3 + value.Percent * 5 / 100, "按原追踪对齐独立头部"));
    }
}
