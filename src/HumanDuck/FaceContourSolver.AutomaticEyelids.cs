using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    private sealed record AutomaticEyePath(string Name, int[] Vertices, Vector2[] Before, Vector2[] Target)
    {
        internal bool IsUpper => Name.StartsWith("crv_eyelid_upper_", StringComparison.Ordinal);
    }

    private sealed record AutomaticEyeGlobe(string Name, Scene Scene, WardrobeSurface Surface, Vector3 Center);

    private static (FaceContourCurveError[] Curves, float PinMm)? TryFitAutomaticEyelids(string oralPath,
        WholeCharacter? whole, AutomaticRegistration registration, IReadOnlyCollection<FitAnchor>? manualAnchors,
        CancellationToken token, IProgress<ImportProgress>? progress, bool lower = false)
    {
        using var head = DnaDocument.Open(oralPath);
        var before = head.EvaluateNeutralWithoutWardrobe();
        var topology = ReadTopology(head, before, manualAnchors, token);
        var paths = ReadAutomaticEyePaths(topology, registration);
        if (paths is null)
            return null;
        var plan = lower ? BuildLowerEyelidPlan(head, before, topology, registration, paths, token) :
            BuildUpperEyelidPlan(topology, registration, paths, token);
        if (plan is null)
            return null;

        var oldExpressions = CheckExpressions.Select(expression => EvaluateExpression(head, whole, expression, token)).ToArray();
        float[] oldCollars = whole is null ? [] : MeasureCollars(head, whole, token);
        var blinkWitness = lower ? EyeBlinkChecks.Select(check => (check, Pose: EvaluateEyeBlink(head, whole, check, token))).ToArray() : [];
        progress?.Report(lower ? new(91, "核对下眼睑和分侧闭眼动作") : new(88, "核对上眼睑、闭眼动作和眼球接触"));
        float maximum = lower ? 1 : .13931409f;
        while (maximum >= .045f)
        {
            token.ThrowIfCancellationRequested();
            string candidate = Path.Combine(Path.GetDirectoryName(oralPath)!, $".humanduck-eyelids-{Guid.NewGuid():N}.tmp");
            try
            {
                float accepted = head.WriteFaceContourCandidate(candidate, plan.Constraints, maximum, token, progress: null);
                if (!(accepted is > 0 and <= 1))
                    return null;
                var check = ValidateCandidate(candidate, head, before, whole, plan, oldExpressions, oldCollars, token);
                if (check.Passed)
                {
                    bool passed;
                    using (var validated = DnaDocument.Open(candidate))
                    {
                        passed = !lower || blinkWitness.All(witness => PreservesEyeBlink(witness.Pose,
                            EvaluateEyeBlink(validated, whole, witness.check, token), plan, token));
                        if (passed)
                            head.ValidateFusionWith(validated, token);
                    }
                    if (passed)
                    {
                        token.ThrowIfCancellationRequested();
                        File.Move(candidate, oralPath, overwrite: true);
                        return (check.Curves, check.PinMm);
                    }
                }
                maximum = accepted * .72f;
            }
            catch (InvalidDataException)
            {
                maximum *= .72f;
            }
            finally { DnaDocument.DeleteScratch(candidate); }
        }
        return null;
    }

    private static AutomaticEyePath[]? ReadAutomaticEyePaths(RawTopology topology, AutomaticRegistration registration)
    {
        var (raw, _, _, edges, _) = topology;
        var eyes = registration.Paths.Where(path => IsEyelid(path.Curve.Name)).Select(path =>
            new AutomaticEyePath(path.Curve.Name, path.Vertices,
                path.Vertices.Select(id => Project(raw[id], registration.Projection)).ToArray(),
                Enumerable.Range(0, 97).Select(i => path.Curve.Source(path.Curve.Length * i / 96)).ToArray())).ToArray();
        if (eyes.Length != 4 || eyes.Any(path => path.Before.Any(point => !FaceTrackingFrame.InImage(point)) ||
            path.Vertices.Zip(path.Vertices.Skip(1)).Any(pair => !edges.Contains(Edge(pair.First, pair.Second)))))
            return null;
        var pairs = eyes.GroupBy(path => path.Name[^1]).Select(group => group.OrderByDescending(path => path.IsUpper).ToArray()).ToArray();
        if (pairs.Length != 2 || pairs.Any(pair => pair.Length != 2 || !pair[0].IsUpper || pair[1].IsUpper ||
            pair[0].Vertices[0] != pair[1].Vertices[0] || pair[0].Vertices[^1] != pair[1].Vertices[^1]))
            return null;
        return [.. pairs.SelectMany(pair => pair)];
    }

    private static Plan? BuildUpperEyelidPlan(RawTopology topology, AutomaticRegistration registration, AutomaticEyePath[] eyes,
        CancellationToken token)
    {
        var (raw, map, skin, _, oldPins) = topology;
        var pins = oldPins.Concat(registration.Paths.Where(path => !IsEyelid(path.Curve.Name)).SelectMany(path => path.Vertices))
            .Concat(eyes.Where(path => !path.IsUpper).SelectMany(path => path.Vertices)).ToHashSet();
        var positions = pins.Select(id => raw[id]).ToArray();
        var movement = new List<FaceContourConstraint>();
        foreach (var path in eyes.Where(path => path.IsUpper))
        {
            float[] parameters = Arc(path.Before, 1);
            for (int index = 1; index < path.Vertices.Length - 1; index++)
            {
                token.ThrowIfCancellationRequested();
                int id = path.Vertices[index];
                if (pins.Contains(id))
                    continue;
                float at = parameters[index];
                int start = Math.Max(0, (int)((at - .17f) * 96));
                int end = Math.Min(96, Math.Max(start + 1, (int)MathF.Ceiling((at + .17f) * 96)));
                Vector2 pixel = path.Before[index];
                var nearest = NearestEyeSegment(pixel, path.Target, start, end);
                var offset = nearest.Normal * Vector2.Dot(nearest.Point - pixel, nearest.Normal);
                var point = raw[id];
                var delta = UnprojectOffset(point, offset, registration.Projection, registration.Inverse) - point;
                float clearance = MathF.Sqrt(positions.Min(pin => Vector3.DistanceSquared(pin, point)));
                float cap = MathF.Min(.0016f, clearance * .42f);
                float fraction = Math.Clamp(MathF.Min(at, 1 - at) / .17f, 0, 1);
                float feather = fraction * fraction * (3 - 2 * fraction);
                movement.Add(new(id, delta * (feather * MathF.Min(1, cap / MathF.Max(1e-8f, delta.Length())))));
            }
        }
        if (movement.Count < 40 || movement.Count + pins.Count > 512 ||
            movement.Any(item => !float.IsFinite(item.Displacement.LengthSquared())))
            return null;
        return new(raw, map, skin, registration.Projection, [], [.. pins], [.. oldPins],
            [.. movement, .. pins.Select(id => new FaceContourConstraint(id, default))], AutomaticEyes: eyes);
    }

    private static float EyeError(Vector2[] observed, Vector2[] target) =>
        MathF.Sqrt((MeanDistance(observed, target) + MeanDistance(target, observed)) / 2);

    private static float MeanDistance(Vector2[] points, Vector2[] track) =>
        points.Average(point => NearestEyeSegment(point, track, 0, track.Length - 1).DistanceSquared);

    private static (Vector2 Point, Vector2 Normal, float DistanceSquared) NearestEyeSegment(Vector2 point, Vector2[] path, int start, int end)
    {
        Vector2 nearest = default, normal = default;
        float best = float.PositiveInfinity;
        for (int index = start; index < end; index++)
        {
            var segment = path[index + 1] - path[index];
            float length = segment.LengthSquared();
            if (length <= 1e-8f)
                continue;
            var projected = path[index] + segment * Math.Clamp(Vector2.Dot(point - path[index], segment) / length, 0, 1);
            float distance = Vector2.DistanceSquared(point, projected);
            if (distance >= best)
                continue;
            best = distance;
            nearest = projected;
            normal = new Vector2(-segment.Y, segment.X) / MathF.Sqrt(length);
        }
        return (nearest, normal, best);
    }

    private static bool PreservesEyes(Scene before, Scene after, Plan plan, CancellationToken token)
    {
        if (before.Vertices.Length != after.Vertices.Length || !before.Indices.SequenceEqual(after.Indices))
            return false;
        var renderByRaw = new int[RawVertexCount];
        for (int index = 0; index < plan.RenderToRaw.Length; index++)
        {
            if (plan.RenderToRaw[index] is { } raw)
                renderByRaw[raw] = index;
            else if (before.Vertices[index].Position != after.Vertices[index].Position)
                return false;
        }
        var globes = ReadEyeGlobes(before, token);
        if (globes.Length != 2)
            return false;

        foreach (var pair in plan.AutomaticEyes!.Chunk(2))
        {
            token.ThrowIfCancellationRequested();
            var oldGap = MeasureGap(before, pair[0], pair[1]);
            var newGap = MeasureGap(after, pair[0], pair[1]);
            if (newGap.Samples < 17 || newGap.Crossings > oldGap.Crossings ||
                newGap.Minimum < MathF.Min(0, oldGap.Minimum - .25f) ||
                oldGap.Signed.Zip(newGap.Signed).Any(sample => float.IsFinite(sample.First) &&
                    (!float.IsFinite(sample.Second) || sample.Second < (sample.First >= -.25f ? -.30f : sample.First - .25f))))
                return false;

            int[] ring = pair.SelectMany(path => path.Vertices).Distinct().Select(id => renderByRaw[id]).ToArray();
            var center = ring.Select(index => before.Vertices[index].Position).Aggregate(Vector3.Zero, (sum, point) => sum + point) / ring.Length;
            var globe = globes.MinBy(item => Vector3.DistanceSquared(item.Center, center))!;
            foreach (int index in ring)
            {
                float oldDistance = EyeSignedDistance(globe, before.Vertices[index].Position);
                float newDistance = EyeSignedDistance(globe, after.Vertices[index].Position);
                if (!float.IsFinite(oldDistance) || !float.IsFinite(newDistance) ||
                    MathF.Max(0, -newDistance) - MathF.Max(0, -oldDistance) > .00005f ||
                    oldDistance >= -.00005f && newDistance < -.00015f)
                    return false;
            }
        }
        return true;

        (int Samples, int Crossings, float Minimum, float[] Signed) MeasureGap(Scene scene, AutomaticEyePath upper, AutomaticEyePath lower)
        {
            var top = upper.Vertices.Select(id => Project(scene.Vertices[renderByRaw[id]].Position, plan.Projection)).ToArray();
            var bottom = lower.Vertices.Select(id => Project(scene.Vertices[renderByRaw[id]].Position, plan.Projection)).ToArray();
            var signed = Enumerable.Range(1, 19).Select(index =>
            {
                float x = top[0].X + (top[^1].X - top[0].X) * index / 20;
                return VerticalAt(bottom, x) - VerticalAt(top, x);
            }).ToArray();
            var gaps = signed.Where(float.IsFinite).ToArray();
            return (gaps.Length, gaps.Count(gap => gap < -.25f), gaps.DefaultIfEmpty(0).Min(), signed);
        }
    }

    private static AutomaticEyeGlobe[] ReadEyeGlobes(Scene scene, CancellationToken token) =>
        scene.Parts.Where(part => part.Node.StartsWith("eyeLeft_", StringComparison.Ordinal) ||
            part.Node.StartsWith("eyeRight_", StringComparison.Ordinal)).Select(part =>
        {
            var points = Enumerable.Range(part.FirstIndex, part.IndexCount).Select(index => scene.Vertices[scene.Indices[index]].Position);
            var bounds = points.Aggregate((Min: new Vector3(float.PositiveInfinity), Max: new Vector3(float.NegativeInfinity)),
                (sum, point) => (Vector3.Min(sum.Min, point), Vector3.Max(sum.Max, point)));
            return new AutomaticEyeGlobe(part.Node, scene, new WardrobeSurface(scene, part, token), (bounds.Min + bounds.Max) / 2);
        }).ToArray();

    private static float EyeSignedDistance(AutomaticEyeGlobe globe, Vector3 point)
    {
        var hit = globe.Surface.Closest(point);
        var vertices = globe.Scene.Vertices;
        var a = vertices[hit.A].Position;
        var normal = Vector3.Cross(vertices[hit.B].Position - a, vertices[hit.C].Position - a);
        float facing = Vector3.Dot(normal, hit.Position - globe.Center) * Vector3.Dot(normal, point - hit.Position);
        return float.IsFinite(facing) && float.IsFinite(hit.DistanceSquared) ? MathF.Sqrt(hit.DistanceSquared) * MathF.Sign(facing) : float.NaN;
    }

    private static float VerticalAt(Vector2[] path, float x)
    {
        for (int index = 1; index < path.Length; index++)
        {
            var a = path[index - 1];
            var b = path[index];
            if (x >= MathF.Min(a.X, b.X) && x <= MathF.Max(a.X, b.X) && MathF.Abs(a.X - b.X) > .001f)
                return a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X);
        }
        return float.NaN;
    }
}
