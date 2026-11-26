using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private const float MouthDepthInwardTransition = .003f;
    private readonly record struct MouthDepthPoint(int Vertex, float ForwardWeight, float BackwardWeight);

    private void PrepareMouthDepth(Stroke active)
    {
        var weights = faceContacts?.MouthDepthWeights;
        if (weights is null)
            return;
        var points = new List<MouthDepthPoint>();
        for (int vertex = 0; vertex < weights.Value.Forward.Length; vertex++)
        {
            float mobility = (1 - mask[vertex]) * protection[vertex];
            float forward = weights.Value.Forward[vertex] * mobility;
            float backward = weights.Value.Backward[vertex] * mobility;
            if (MathF.Max(forward, backward) <= 0)
                continue;
            Remember(active, vertex);
            points.Add(new(vertex, forward, backward));
        }
        active.MouthDepth = points.ToArray();
    }

    private bool MoveMouthDepth(Stroke active, Point pixel)
    {
        if (pixel.Y == active.Last.Y)
            return false;
        active.Last = new(pixel.X, pixel.Y);
        int vertical = active.First.Y - pixel.Y;
        float unitsPerPixel = active.Camera.DragOnPlane(active.Hit.Position, new(0, -1), active.Size).Length();
        float requested = vertical * unitsPerPixel * active.Settings.Strength;
        bool inward = requested < 0;
        // Use a finer response for the full lip surface. On the compressed side,
        // ease into the short oral transition to keep tissue clear of fixed teeth.
        float compression = inward ? requested / MouthDepthInwardTransition : 0;
        float amount = requested * .55f / MathF.Sqrt(1 + compression * compression);
        var edits = active.Edits;
        edits.Clear();
        foreach (var point in active.MouthDepth)
        {
            // Sculpt positions are canonical, with positive Z toward the front of the face.
            float weight = inward ? point.BackwardWeight : point.ForwardWeight;
            var change = Vector3.UnitZ * (amount * weight);
            edits.Add(new(point.Vertex, active.Prior[point.Vertex].Offset + change, mask[point.Vertex]));
        }
        return ApplyBrushEdits(active, edits);
    }
}
