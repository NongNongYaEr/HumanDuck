using System.Numerics;

namespace HumanDuck;

internal sealed record CreatorHeadPlacement(Vector3 Offset, float MouthBeforeMm, float MouthAfterMm)
{
    internal string Summary => Offset == Vector3.Zero
        ? $"保留官方位置 · 嘴角偏差 {MouthBeforeMm:0.0} mm"
        : $"已按四个眼角校位 · 嘴角偏差 {MouthBeforeMm:0.0} → {MouthAfterMm:0.0} mm";
}

internal static partial class FaceContourSolver
{
    internal static CreatorHeadPlacement? MeasureCreatorPlacement(DnaDocument head, Scene neutral, Scene source,
        FaceTrackingArchive tracking, string config, CancellationToken token)
    {
        var projection = tracking.Frame.Camera.Matrix(FaceTrackingFrame.ImageSize);
        if (!Matrix4x4.Invert(projection, out var inverse)) return null;
        var topology = ReadTopology(head, neutral, null, token);
        var paths = ReadPaths(config);
        var surface = new WardrobeSurface(source, new MeshPart("参考头", "", 0, source.Indices.Length), token);
        var eyes = new List<Vector3>(4);
        var mouth = new List<Vector3>(2);
        float outerSpan = 0;
        foreach (var (part, end, differences) in new[] {
            ("crv_eyelid_upper_", false, eyes), ("crv_eyelid_upper_", true, eyes), ("crv_lip_upper_outer_", true, mouth) })
        {
            var picks = new List<(float X, Vector3 Point)>(2);
            var fitted = new List<(float X, Vector3 Point)>(2);
            foreach (var side in new[] { "l", "r" })
            {
                var name = part + side;
                var curve = tracking.Curves.Single(c => c.Name == name);
                var pixel = end ? curve.Points[^1] : curve.Points[0];
                if (RayOnTrackedSurface(pixel, inverse, surface) is not { } hit) return null;
                picks.Add((pixel.X, hit));
                var ids = paths[name];
                var point = topology.Raw[end ? ids[^1] : ids[0]];
                fitted.Add((Project(point, projection).X, point));
            }
            picks.Sort((a,b) => a.X.CompareTo(b.X));
            fitted.Sort((a,b) => a.X.CompareTo(b.X));
            for (int i = 0; i < picks.Count; i++)
                differences.Add(picks[i].Point - fitted[i].Point);
            if (part == "crv_eyelid_upper_" && end)
                outerSpan = Vector3.Distance(picks[0].Point, picks[1].Point);
        }
        Vector3 offset = eyes.Aggregate(Vector3.Zero, (sum, point) => sum + point) / eyes.Count;
        float MouthError(Vector3 translation) => 1000 * MathF.Sqrt(mouth.Average(delta => (delta - translation).LengthSquared()));
        float before = MouthError(Vector3.Zero), after = MouthError(offset);
        // Keep Creator's position when the eyes disagree or the independently measured mouth would not improve.
        if (outerSpan <= 0 || offset.Length() > outerSpan ||
            eyes.Any(delta => (delta - offset).Length() > outerSpan * .25f) || after >= before || offset.Length() < .0001f)
            return new(Vector3.Zero, before, before);
        return new(offset, before, after);
    }

    internal static DnaDocument PlaceCreatorHead(DnaDocument head, string path, Vector3 offset, CancellationToken token)
    {
        head.PlaceHead(path, 1, offset, token, null);
        var placed = head.OpenEditedHead(path);
        try
        {
            ValidatePlacement(head, placed, offset, token);
            return placed;
        }
        catch
        {
            placed.Dispose();
            throw;
        }
    }
}
