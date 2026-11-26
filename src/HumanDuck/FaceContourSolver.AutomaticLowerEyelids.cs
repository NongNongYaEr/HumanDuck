using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    private readonly record struct EyeBlinkCheck(int Side, float Strength);

    private static readonly EyeBlinkCheck[] EyeBlinkChecks = (from side in Enumerable.Range(0, 3)
        from strength in new[] { .25f, .5f, .75f, 1f }
        select new EyeBlinkCheck(side, strength)).ToArray();

    private static (FaceContourCurveError[] Curves, float PinMm)? TryFitAutomaticLowerEyelids(string path, WholeCharacter? whole,
        AutomaticRegistration registration, IReadOnlyCollection<FitAnchor>? manualAnchors, CancellationToken token, IProgress<ImportProgress>? progress)
    {
        try
        {
            return TryFitAutomaticEyelids(path, whole, registration, manualAnchors, token, progress, lower: true);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static Plan? BuildLowerEyelidPlan(DnaDocument head, Scene neutral, RawTopology topology,
        AutomaticRegistration registration, AutomaticEyePath[] eyes, CancellationToken token)
    {
        var (raw, map, skin, _, oldPins) = topology;
        var globes = ReadEyeGlobes(neutral, token);
        if (globes.Length != 2 || neutral.FaceRig is null)
            return null;

        var renderByRaw = new int[RawVertexCount];
        Array.Fill(renderByRaw, -1);
        for (int index = 0; index < map.Length; index++)
            if (map[index] is { } id && renderByRaw[id] < 0)
                renderByRaw[id] = index;

        var depthWitnesses = EyeBlinkChecks.Prepend(new(0, 0)).Select(check =>
        {
            var (face, _) = EvaluateEyeBlink(head, null, check, token);
            return (Face: face, Globes: ReadEyeGlobes(face, token));
        }).ToArray();
        if (depthWitnesses.Any(witness => witness.Globes.Length != 2 || witness.Face.FaceRig is null))
            return null;

        var pins = eyes.SelectMany(path => new[] { path.Vertices[0], path.Vertices[^1] }).Distinct()
            .Concat(registration.Paths.Where(path => !IsEyelid(path.Curve.Name)).SelectMany(path => path.Vertices))
            .Concat(oldPins).ToHashSet();
        var pinPositions = pins.Select(id => raw[id]).ToArray();
        var movements = new List<FaceContourConstraint>();
        foreach (var pair in eyes.Chunk(2))
        {
            var upper = pair[0];
            var lower = pair[1];
            var ring = upper.Vertices.Concat(lower.Vertices).Distinct().ToArray();
            var middle = ring.Select(id => raw[id]).Aggregate(Vector3.Zero, (sum, point) => sum + point) / ring.Length;
            var ball = globes.MinBy(globe => Vector3.DistanceSquared(globe.Center, middle))!;
            string jointName = ball.Name.StartsWith("eyeLeft_", StringComparison.Ordinal) ? "FACIAL_L_Eye" : "FACIAL_R_Eye";
            int joint = Array.FindIndex(neutral.FaceRig.Joints, value => value.Name == jointName);
            Vector3 pivot = EyePivot(ball, joint);
            Vector3 across = raw[upper.Vertices[0]] - raw[upper.Vertices[^1]];
            float width = upper.Before[^1].X - upper.Before[0].X;
            if (!(across.LengthSquared() > 1e-6f) || !(MathF.Abs(width) > 8))
                return null;
            Vector3 axis = Vector3.Normalize(across);
            var posedBalls = depthWitnesses.Select(witness => witness.Globes.Single(globe => globe.Name == ball.Name)).ToArray();
            foreach (int id in ring.Where(id => !pins.Contains(id)))
            {
                token.ThrowIfCancellationRequested();
                Vector3 point = raw[id];
                float x = Project(point, registration.Projection).X;
                float at = Math.Clamp((x - upper.Before[0].X) / width, 0, 1);
                float top = VerticalAt(upper.Before, x), bottom = VerticalAt(lower.Before, x);
                if (!float.IsFinite(top + bottom))
                {
                    movements.Add(new(id, Vector3.Zero));
                    continue;
                }

                int start = Math.Max(0, (int)((at - .17f) * 96));
                int end = Math.Min(96, Math.Max(start + 1, (int)MathF.Ceiling((at + .17f) * 96)));
                var lowerPixel = new Vector2(x, bottom);
                var nearest = NearestEyeSegment(lowerPixel, lower.Target, start, end);
                float targetY = nearest.Normal.Y * Vector2.Dot(nearest.Point - lowerPixel, nearest.Normal);
                Vector3 center = EyePointAtDepth(middle, new Vector2(x, (top + bottom) / 2), registration);
                const float step = .005f;
                var sampled = pivot + Vector3.Transform(center - pivot, Quaternion.CreateFromAxisAngle(axis, step));
                float derivative = (Project(sampled, registration.Projection).Y - Project(center, registration.Projection).Y) / step;
                float angle = MathF.Abs(derivative) > 4 ? Math.Clamp(targetY / derivative, -.12f, .12f) : 0;
                float feather = Math.Clamp(MathF.Min(at, 1 - at) / .22f, 0, 1);
                angle *= feather * feather * (3 - 2 * feather);
                var rotation = Quaternion.CreateFromAxisAngle(axis, angle);
                Vector3 moved = pivot + Vector3.Transform(point - pivot, rotation);
                if (MathF.Abs(angle) > 1e-5f)
                    moved += Vector3.Normalize(moved - pivot) * MinimumEyeClearance(posedBalls, joint, renderByRaw[id], rotation);
                var shift = moved - point;
                float clearance = MathF.Sqrt(pinPositions.Min(pin => Vector3.DistanceSquared(point, pin)));
                float cap = MathF.Min(.0016f, clearance * .42f);
                movements.Add(new(id, shift * MathF.Min(1, cap / MathF.Max(1e-8f, shift.Length()))));
            }
        }
        if (movements.Count < 80 || movements.Count + pins.Count > 512 ||
            movements.Any(item => !float.IsFinite(item.Displacement.LengthSquared())))
            return null;
        return new(raw, map, skin, registration.Projection, [], [.. pins], [.. oldPins],
            [.. movements, .. pins.Select(id => new FaceContourConstraint(id, default))], AutomaticEyes: eyes, LowerEyelids: true);
    }

    private static Vector3 EyePivot(AutomaticEyeGlobe globe, int joint)
    {
        var pivot = joint >= 0 ? globe.Scene.FaceRig!.Positions[joint] : globe.Center;
        return Vector3.Distance(pivot, globe.Center) <= .008f ? pivot : globe.Center;
    }

    private static float MinimumEyeClearance(AutomaticEyeGlobe[] posedBalls, int joint, int index, Quaternion rotation)
    {
        float outward = 0;
        foreach (var ball in posedBalls)
        {
            Vector3 point = ball.Scene.Vertices[index].Position;
            Vector3 pivot = EyePivot(ball, joint);
            Vector3 offset = Vector3.Transform(point - pivot, rotation);
            Vector3 moved = pivot + offset;
            Vector3 direction = Vector3.Normalize(offset);
            float limit = MathF.Min(0, EyeSignedDistance(ball, point)) - .000006f;
            if (EyeSignedDistance(ball, moved + direction * outward) >= limit)
                continue;
            float minimum = outward, maximum = .00085f;
            for (int iteration = 0; iteration < 11; iteration++)
            {
                float middle = (minimum + maximum) / 2;
                if (EyeSignedDistance(ball, moved + direction * middle) < limit)
                    minimum = middle;
                else
                    maximum = middle;
            }
            outward = maximum;
        }
        return outward;
    }

    private static Vector3 EyePointAtDepth(Vector3 point, Vector2 pixel, AutomaticRegistration registration)
    {
        var clip = Vector4.Transform(new Vector4(point, 1), registration.Projection);
        var world = Vector4.Transform(new Vector4(2 * pixel.X / FaceTrackingFrame.Edge - 1, 1 - 2 * pixel.Y / FaceTrackingFrame.Edge,
            clip.Z / clip.W, 1), registration.Inverse);
        return new(world.X / world.W, world.Y / world.W, world.Z / world.W);
    }

    private static (Scene Face, float Gap) EvaluateEyeBlink(DnaDocument head, WholeCharacter? whole, EyeBlinkCheck check, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pose = new FusionPreviewPose(FitCheckPose.Blink, 22);
        var controls = pose.Controls(head);
        for (int i = 0; i < controls.Length; i++)
        {
            string name = head.Metadata.Controls[i].Name;
            if (name == "CTRL_L_eye_blink.ty")
                controls[i] *= check.Side is 0 or 1 ? check.Strength : 0;
            else if (name == "CTRL_R_eye_blink.ty")
                controls[i] *= check.Side is 0 or 2 ? check.Strength : 0;
        }
        if (whole is null)
            return (head.EvaluateWardrobe(controls, null, token), 0);
        var (face, body) = head.EvaluateCharacterWardrobe(whole.Body, controls, pose.Body, null, token);
        return (face, WholeCharacter.SeamGapMm(body, face, token));
    }

    private static bool PreservesEyeBlink((Scene Face, float Gap) before, (Scene Face, float Gap) after, Plan plan,
        CancellationToken token) => SameRig(before.Face.FaceRig, after.Face.FaceRig) &&
        MathF.Abs(before.Gap - after.Gap) < .001f && PreservesEyes(before.Face, after.Face, plan, token) &&
        PreservesPosedTriangles(before.Face, after.Face, plan.Skin, token, checkArea: true);
}
