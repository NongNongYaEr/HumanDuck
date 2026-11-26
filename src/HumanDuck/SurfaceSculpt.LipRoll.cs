using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private readonly record struct LipRollPoint(int Vertex, Vector3 Radial, Vector3 Tangent, float Weight);

    private void PrepareLipRoll(Stroke active, TrianglePick pick)
    {
        var settings = active.Settings;
        var curve = SculptMouthSurface.LipOuterCurve(settings.MouthRegion).Select(vertex => positions[vertex]).ToArray();
        var points = new List<LipRollPoint>();
        foreach (var weight in BrushWeights(active, pick))
        {
            int vertex = weight.Vertex;
            float mobility = MathF.Max(weight.Direct, weight.Mirror) * (1 - mask[vertex]) * protection[vertex];
            if (mobility <= 0)
                continue;
            var point = positions[vertex];
            int segment = 0;
            float best = float.PositiveInfinity;
            float along = 0;
            for (int i = 0; i + 1 < curve.Length; i++)
            {
                // Find the hinge at the same width across the character's mouth.
                // The full XYZ position selects the nearest branch if the lip arc doubles back.
                var a = curve[i];
                var b = curve[i + 1];
                float width = b.X - a.X;
                float t = MathF.Abs(width) > 1e-6f ? Math.Clamp((point.X - a.X) / width, 0, 1) : .5f;
                float distance = Vector3.DistanceSquared(point, Vector3.Lerp(a, b, t));
                if (distance >= best)
                    continue;
                best = distance;
                segment = i;
                along = t;
            }
            var tangentStart = curve[segment + 1] - curve[Math.Max(0, segment - 1)];
            var tangentEnd = curve[Math.Min(segment + 2, curve.Length - 1)] - curve[segment];
            var tangent = Unit(Vector3.Lerp(tangentStart, tangentEnd, along), Vector3.UnitX);
            if (tangent.X < 0)
                tangent = -tangent;
            var radial = point - Vector3.Lerp(curve[segment], curve[segment + 1], along);
            radial -= tangent * Vector3.Dot(radial, tangent);
            points.Add(new(vertex, radial, tangent, mobility));
            Remember(active, vertex);
        }
        active.Roll = points.ToArray();
    }

    private bool MoveLipRoll(Stroke active, Point pixel)
    {
        if (pixel.Y == active.Last.Y)
            return false;
        active.Last = new(pixel.X, pixel.Y);
        var settings = active.Settings;
        int vertical = active.First.Y - pixel.Y;
        float unitsPerPixel = active.Camera.DragOnPlane(active.Hit.Position, new(0, -1), active.Size).Length();
        float direction = settings.MouthRegion == SculptMouthRegion.UpperLip ? -1 : 1;
        float rawTurn = direction * vertical * unitsPerPixel * settings.Strength / MathF.Max(settings.RadiusMetres * .75f, .006f);
        // Keep buildup continuous under repeated long drags. A full pull curls the lip
        // through at most 27.5 degrees, before the independent triangle and pose checks.
        const float maxTurn = .48f;
        float turn = maxTurn * MathF.Tanh(rawTurn / maxTurn);
        var edits = active.Edits;
        edits.Clear();
        foreach (var point in active.Roll)
        {
            float angle = turn * point.Weight;
            var pivotRotation = Quaternion.CreateFromAxisAngle(point.Tangent, angle);
            var change = Vector3.Transform(point.Radial, pivotRotation) - point.Radial;
            if (settings.Symmetric)
                change.X *= MirrorPlaneWeight(point.Vertex, settings.RadiusMetres);
            edits.Add(new(point.Vertex, active.Prior[point.Vertex].Offset + change, mask[point.Vertex]));
        }
        return ApplyBrushEdits(active, edits);
    }
}
