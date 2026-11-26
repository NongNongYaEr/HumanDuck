using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private static Vector3 RestrictDirection(Vector3 move, SculptDirection direction, Vector3 normal)
    {
        var axis = DirectionAxis(direction, normal);
        return axis == Vector3.Zero ? move : axis * Vector3.Dot(move, axis);
    }

    private static Vector3 DirectionAxis(SculptDirection direction, Vector3 normal) => direction switch
    {
        SculptDirection.X => Vector3.UnitX,
        SculptDirection.Y => Vector3.UnitY,
        SculptDirection.Z => Vector3.UnitZ,
        SculptDirection.Normal => normal,
        _ => Vector3.Zero
    };

    private Vector3 AnchoredMove(Stroke active, int vertex, Point drag, Vector3 displacement, bool mirrored)
    {
        var settings = active.Settings;
        var centre = mirrored && active.MirroredDab is { } other ? other : active.Hit;
        if (settings.Brush == SculptBrush.Nudge)
        {
            var normal = active.NudgeNormals![vertex];
            var move = mirrored ? Reflect(displacement) : displacement;
            return (move - normal * Vector3.Dot(move, normal)) * (settings.Invert ? -1 : 1);
        }
        var basePosition = basis.Positions[vertex] + active.Prior[vertex].Offset;
        var radial = basePosition - centre.Position;
        if (settings.Brush == SculptBrush.ElasticGrab)
            return ElasticGrab(radial, mirrored ? Reflect(displacement) : displacement, settings.RadiusMetres);
        if (settings.Brush is not (SculptBrush.Scale or SculptBrush.Rotate))
            return mirrored ? Reflect(displacement) : displacement;
        var axis = DirectionAxis(settings.Direction, centre.Normal);
        float radius = MathF.Max(6, active.Camera.ProjectRadius(centre.Position, settings.RadiusMetres, active.Size));
        float sign = settings.Invert ? -1 : 1;
        if (settings.Brush == SculptBrush.Rotate)
        {
            var rotationAxis = axis == Vector3.Zero ? centre.Normal : axis;
            float radians = Math.Clamp(drag.X / radius * settings.Strength * sign, -MathF.PI, MathF.PI);
            radians *= mirrored ? -1 : 1;
            return Vector3.Transform(radial, Quaternion.CreateFromAxisAngle(rotationAxis, radians)) - radial;
        }
        float expansion = MathF.Exp(Math.Clamp(-drag.Y / radius * settings.Strength * sign, -1.25f, 1.25f)) - 1;
        return RestrictDirection(radial, settings.Direction, centre.Normal) * expansion;
    }

    private static Vector3 ElasticGrab(Vector3 fromCentre, Vector3 displacement, float radius)
    {
        // Normalized regularized Kelvinlet, de Goes and James (2017), Eq. 5.
        // Measure in kernel radii so a unit drag yields a unit displacement at the center.
        const float poisson = .45f;
        const float b = 1 / (4 * (1 - poisson));
        var radial = fromCentre / (radius * .4f);
        float inverse = 1 / MathF.Sqrt(1 + radial.LengthSquared());
        float inverseCubed = inverse * inverse * inverse;
        return (displacement * ((1 - b) * inverse + .5f * inverseCubed) +
            radial * (b * inverseCubed * Vector3.Dot(radial, displacement))) / (1.5f - b);
    }

    private readonly record struct GrabPatchPoint(float Weight, float Falloff);

    private void FollowGrabPatch(Dictionary<int, GrabPatchPoint> patch, Vector3[] points, float radius)
    {
        // Visibility locates contact. Adjacent faces inside the brush follow it through
        // the fold, with a gradual loss of influence along the connected skin.
        float gradient = 1.6f / radius;
        var queue = new PriorityQueue<int, float>();
        foreach (var (vertex, point) in patch)
            if (point.Weight > 0)
                queue.Enqueue(vertex, -point.Weight);
        while (queue.TryDequeue(out int vertex, out float priority))
        {
            if (patch[vertex].Weight != -priority)
                continue;
            foreach (int neighbour in neighbours[vertex])
            {
                if (!patch.TryGetValue(neighbour, out var next))
                    continue;
                // The authored edge keeps an already stretched fold following its neighbour.
                float distance = MathF.Min(Vector3.Distance(points[vertex], points[neighbour]),
                    Vector3.Distance(basis.Positions[vertex], basis.Positions[neighbour]));
                float weight = MathF.Min(next.Falloff, -priority - gradient * distance);
                if (weight <= next.Weight)
                    continue;
                patch[neighbour] = next with { Weight = weight };
                queue.Enqueue(neighbour, -weight);
            }
        }
    }

    private void FeatherFaceGrab(GrabWeight[] weights, float radius)
    {
        var support = new byte[positions.Length];
        foreach (var weight in weights)
            support[weight.Vertex] = (byte)((weight.Direct > 0 ? 1 : 0) | (weight.Mirror > 0 ? 2 : 0));
        float fade = Math.Clamp(radius * .18f, .0035f, .012f);
        var direct = ScaleFromBoundary(1);
        var mirror = ScaleFromBoundary(2);
        for (int i = 0; i < weights.Length; i++)
        {
            var weight = weights[i];
            // A coincident authored edge can have zero length. Keep the weight
            // positive so the anchored brush can still blend its two sides.
            weights[i] = weight with
            {
                Direct = weight.Direct * Feather(direct[weight.Vertex]),
                Mirror = weight.Mirror * Feather(mirror[weight.Vertex])
            };
        }

        float Feather(float distance) => MathF.Max(.0001f, SmoothStep(distance / fade));

        float[] ScaleFromBoundary(byte side)
        {
            var boundary = new HashSet<int>();
            foreach (var weight in weights)
                if ((support[weight.Vertex] & side) != 0)
                    foreach (int neighbor in neighbours[weight.Vertex])
                        if ((support[neighbor] & side) == 0)
                            boundary.Add(neighbor);
            return SculptFaceProtection.Distances(basis, neighbours, boundary.ToArray(), fade, CancellationToken.None);
        }
    }

    private float ShapeBrushFalloff(Stroke active, SculptHit hit, int vertex, float normalised, float core, float existing, bool mirrored)
    {
        var settings = active.BrushSettings;
        float radiusWeight = 1 - MathF.Max(normalised - core, 0) / (1 - core);
        float weight = settings.Curve switch
        {
            SculptFalloffCurve.Smooth => SmoothStep(radiusWeight),
            SculptFalloffCurve.Sharp => radiusWeight * radiusWeight,
            SculptFalloffCurve.Linear => radiusWeight,
            SculptFalloffCurve.Round => MathF.Sqrt(radiusWeight * (2 - radiusWeight)),
            SculptFalloffCurve.Constant => 1,
            _ => existing
        };
        if (settings.Brush is SculptBrush.DrawSharp or SculptBrush.Crease)
            return weight * weight;
        if (settings.Brush == SculptBrush.ClayStrips)
        {
            var along = mirrored ? Reflect(active.DabTangent) : active.DabTangent;
            var across = Unit(Vector3.Cross(hit.Normal, along), Vector3.Zero);
            float side = MathF.Abs(Vector3.Dot(positions[vertex] - hit.Position, across)) / settings.RadiusMetres;
            return weight * (1 - SmoothStep(Math.Clamp((side - .36f) / .34f, 0, 1)));
        }
        if (settings.Brush == SculptBrush.ContourGrab)
        {
            var point = positions[vertex];
            var eye = mirrored ? ReflectPoint(active.Camera.RayEyeAt(ReflectPoint(point))) : active.Camera.RayEyeAt(point);
            var view = Unit(eye - point, hit.Normal);
            float facing = MathF.Abs(Vector3.Dot(CurrentNormal(vertex), view));
            return weight * (1 - SmoothStep(Math.Clamp((facing - .15f) / .55f, 0, 1)));
        }
        return weight;
    }

    private void PrepareBrushPlanes(Stroke active, TrianglePick pick, GrabWeight[] weights)
    {
        active.DirectPlane = active.MirrorPlane = null;
        var settings = active.BrushSettings;
        if (settings.Brush is not (SculptBrush.ClayStrips or SculptBrush.ScrapeFill or SculptBrush.Flatten))
            return;
        bool clay = settings.Brush == SculptBrush.ClayStrips;
        var hit = pick.Hit;
        var mirrorHit = active.MirroredDab ?? new SculptHit(ReflectPoint(hit.Position), Reflect(hit.Normal));
        float sampleRadiusSquared = settings.RadiusMetres * settings.RadiusMetres * .49f;
        Vector3 position = Vector3.Zero, normal = Vector3.Zero, mirrorPosition = Vector3.Zero, mirrorNormal = Vector3.Zero;
        float total = 0, mirrorTotal = 0;
        foreach (var weight in weights)
        {
            int vertex = weight.Vertex;
            float unmasked = (1 - mask[vertex]) * protection[vertex];
            float direct = weight.Direct * unmasked, mirror = weight.Mirror * unmasked;
            var point = positions[vertex];
            var facing = CurrentNormal(vertex);
            if (clay)
            {
                // Sample the inner surface by area so a dense patch or a brush edge
                // does not steer the plane away from the contact point.
                direct *= ClaySampleWeight(vertex, point, hit);
                mirror *= ClaySampleWeight(vertex, point, mirrorHit);
            }
            position += point * direct;
            normal += facing * direct;
            total += direct;
            mirrorPosition += point * mirror;
            mirrorNormal += facing * mirror;
            mirrorTotal += mirror;
        }
        if (total > 0)
            active.DirectPlane = FitPlane(position / total, normal, hit);
        if (mirrorTotal > 0)
            active.MirrorPlane = FitPlane(mirrorPosition / mirrorTotal, mirrorNormal, mirrorHit);

        float ClaySampleWeight(int vertex, Vector3 point, SculptHit centre) => surfaceArea[vertex] *
            SmoothStep(Math.Clamp(1 - Vector3.DistanceSquared(point, centre.Position) / sampleRadiusSquared, 0, 1));

        SculptHit FitPlane(Vector3 mean, Vector3 normalSum, SculptHit centre)
        {
            var direction = Unit(normalSum, centre.Normal);
            if (!clay)
                return new(mean, direction);
            float depth = Vector3.Dot(mean - centre.Position, direction);
            float limit = settings.RadiusMetres * .025f;
            return new(centre.Position + direction * Math.Clamp(depth, -limit, limit), direction);
        }
    }

    private Vector3 BrushDelta(Stroke active, TrianglePick pick, GrabWeight weight, Vector3 normal, float amount, float sign)
    {
        var settings = active.BrushSettings;
        var point = positions[weight.Vertex];
        bool mirrored = weight.Mirror > weight.Direct;
        var hit = mirrored && active.MirroredDab is { } mirror ? mirror : pick.Hit;
        var plane = (mirrored ? active.MirrorPlane : active.DirectPlane) ?? hit;
        var radius = settings.RadiusMetres;
        switch (settings.Brush)
        {
            case SculptBrush.Draw:
            case SculptBrush.DrawSharp:
                return Unit(Vector3.Lerp(hit.Normal, normal, .3f), normal) * (radius * .065f * amount * sign);
            case SculptBrush.ClayStrips:
                var tangent = mirrored ? Reflect(active.DabTangent) : active.DabTangent;
                tangent = Unit(tangent - plane.Normal * Vector3.Dot(tangent, plane.Normal), Vector3.Zero);
                var stripNormal = Unit(plane.Normal + tangent * .25f, plane.Normal);
                float clayHeight = radius * .07f * sign;
                float clayDistance = Vector3.Dot(point - plane.Position, stripNormal);
                // The tilted tip shapes the strip. Material moves perpendicular to
                // the sampled surface, including when the stroke changes direction.
                return plane.Normal * (Math.Clamp((clayHeight - clayDistance) * sign, 0, radius * .10f) * amount * sign);
            case SculptBrush.Pinch:
            case SculptBrush.Crease:
                var towards = hit.Position - point;
                towards -= normal * Vector3.Dot(normal, towards);
                var pinch = towards * (Math.Clamp(amount * .16f, 0, .6f) * sign);
                return settings.Brush == SculptBrush.Crease ? pinch - normal * (radius * .04f * amount * sign) : pinch;
            case SculptBrush.FineCrease:
                return FineCreaseDelta(active, hit, point, normal, mirrored, amount * sign);
            case SculptBrush.ScrapeFill:
            case SculptBrush.Flatten:
                float height = Vector3.Dot(point - plane.Position, plane.Normal);
                if (settings.Brush == SculptBrush.ScrapeFill && height * sign <= 0)
                    return Vector3.Zero;
                return -plane.Normal * (Math.Clamp(height, -radius * .35f, radius * .35f) * Math.Clamp(amount * .5f, 0, .8f));
            default:
                return Vector3.Zero;
        }
    }

    private static Vector3 FineCreaseDelta(Stroke active, SculptHit hit, Vector3 point, Vector3 normal,
        bool mirrored, float amount)
    {
        float radius = active.BrushSettings.RadiusMetres;
        var radial = point - hit.Position;
        radial -= hit.Normal * Vector3.Dot(radial, hit.Normal);
        var tangent = mirrored ? Reflect(active.DabTangent) : active.DabTangent;
        var across = Unit(Vector3.Cross(hit.Normal, tangent), Unit(radial, Vector3.Zero));
        float width = MathF.Abs(Vector3.Dot(across, radial)) / radius;
        float groove = 1 - SmoothStep(Math.Clamp(width / .38f, 0, 1));
        float edge = SmoothStep(Math.Clamp((width - .24f) / .23f, 0, 1)) *
            (1 - SmoothStep(Math.Clamp((width - .52f) / .43f, 0, 1)));
        float step = MathF.Min(radius * .4f, active.Camera.WorldUnitsPerPixel(hit.Position, active.Size) *
            StrokeSpacing(active, active.Pressure));
        // The narrow depression meets a raised shoulder on either side of the stroke.
        var relief = Unit(Vector3.Lerp(hit.Normal, normal, .35f), normal) * (.063f * edge - .145f * groove);
        var pinch = -across * (MathF.Sign(Vector3.Dot(across, radial)) * (.048f * edge));
        return (relief + pinch) * (step * amount);
    }

    private void CorrectSmoothingVolume(List<BrushEdit> edits, GrabWeight[] weights, SculptSettings settings)
    {
        // Compensate the mean normal motion over the editable region using the same soft boundary.
        // One-ring triangle area weights the estimate on unevenly tessellated faces.
        var compensation = new List<(float Weight, Vector3 Normal)>(edits.Count);
        float normalMotion = 0, budget = 0;
        int affected = 0;
        foreach (var weight in weights)
        {
            int vertex = weight.Vertex;
            float influence = MathF.Max(weight.Direct, weight.Mirror) * settings.Strength *
                (1 - mask[vertex]) * protection[vertex];
            if (influence <= 0)
                continue;
            float area = 0;
            foreach (int triangle in incident[vertex])
                area += FaceNormal(positions, basis.Triangles[triangle], basis.Triangles[triangle + 1],
                    basis.Triangles[triangle + 2]).Length();
            var normal = FairingNormal(vertex);
            normalMotion += Vector3.Dot(edits[affected++].Offset - offsets[vertex], normal) * area;
            budget += influence * area;
            compensation.Add((influence, normal));
        }
        if (budget < 1e-12f)
            return;
        float correction = Math.Clamp(normalMotion / budget, -settings.RadiusMetres * .04f, settings.RadiusMetres * .04f);
        for (int i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            var (weight, normal) = compensation[i];
            var change = normal * (correction * weight);
            if (settings.Symmetric)
                change.X *= MirrorPlaneWeight(edit.Vertex, settings.RadiusMetres);
            edits[i] = edit with { Offset = edit.Offset - change };
        }
    }
}
