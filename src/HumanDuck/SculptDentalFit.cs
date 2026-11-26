using System.Numerics;

namespace HumanDuck;

internal static class SculptDentalFit
{
    internal static readonly SculptPreviewPose[] Poses = [SculptPreviewPose.Neutral, SculptPreviewPose.Jaw, SculptPreviewPose.Smile];
    private const int SearchMm = 15;
    internal sealed record Result(SculptDentalPlacement Placement, int[] Before, int[] After);
    private sealed record MovingTriangle(int A, int B, int C, Vector3 UpperA, Vector3 UpperB, Vector3 UpperC,
        Vector3 LowerA, Vector3 LowerB, Vector3 LowerC, SculptContactTriangle[] Nearby);
    private sealed record BiteTriangle(int A, int B, int C, SculptContactTriangle[] LowerNeighbours);

    internal static Result Fit(SculptDentition dentition, SculptMouthSurface mouth, DnaSculptBasis basis,
        IReadOnlyList<Scene> posedSkin, SculptDentalPlacement current, CancellationToken token)
    {
        var render = basis.FirstRenderVertex();
        var probes = posedSkin.Select((scene, pose) => Prepare(scene, pose != 0)).ToArray();
        var baseline = Score(0, 0);
        var best = (Upper: 0f, Lower: 0f, Counts: baseline);
        var bite = new Lazy<(BiteTriangle[] Triangles, int Before)>(() =>
        {
            var triangles = PrepareBite(probes[0].Scene);
            return (triangles, BiteCrossings(triangles, 0));
        });
        if (baseline.Any(count => count > 0))
        {
            // Try the same movement first to preserve the relationship between the two arches.
            for (int mm = -SearchMm; mm <= SearchMm; mm++)
                Consider(mm, mm);
            for (int pass = 0; pass < 2; pass++)
            {
                var start = best;
                for (int mm = -SearchMm; mm <= SearchMm; mm++)
                    Consider(mm, best.Lower);
                for (int mm = -SearchMm; mm <= SearchMm; mm++)
                    Consider(best.Upper, mm);
                if (start == best)
                    break;
            }
            var coarse = best;
            for (int upper = -2; upper <= 2; upper++)
                for (int lower = -2; lower <= 2; lower++)
                    Consider(coarse.Upper + upper * .25f, coarse.Lower + lower * .25f);
        }
        return new(Placement(best.Upper, best.Lower), baseline, best.Counts);

        SculptDentalPlacement Placement(float upper, float lower) => new(current.Upper + upper * .001f, current.Lower + lower * .001f);

        void Consider(float upper, float lower)
        {
            if (MathF.Abs(upper) > SearchMm || MathF.Abs(lower) > SearchMm || !Placement(upper, lower).IsValid)
                return;
            var counts = Score(upper, lower);
            if (counts.Where((count, pose) => count > baseline[pose]).Any())
                return;
            int sum = counts.Sum(), bestSum = best.Counts.Sum();
            if ((sum < bestSum || sum == bestSum && Travel(upper, lower) < Travel(best.Upper, best.Lower)) &&
                (upper == lower || BiteCrossings(bite.Value.Triangles, upper - lower) <= bite.Value.Before))
                best = (upper, lower, counts);
        }

        static float Travel(float upper, float lower) => MathF.Abs(upper) + MathF.Abs(lower) + MathF.Abs(upper - lower) * .75f;

        int[] Score(float upper, float lower)
        {
            token.ThrowIfCancellationRequested();
            var hits = new int[probes.Length];
            for (int pose = 0; pose < probes.Length; pose++)
            {
                var (scene, teeth) = probes[pose];
                foreach (var t in teeth)
                {
                    var tooth = new SculptContactTriangle(t.A, t.B, t.C,
                        scene.Vertices[t.A].Position + t.UpperA * upper + t.LowerA * lower,
                        scene.Vertices[t.B].Position + t.UpperB * upper + t.LowerB * lower,
                        scene.Vertices[t.C].Position + t.UpperC * upper + t.LowerC * lower);
                    foreach (var lip in t.Nearby)
                        if (tooth.Crosses(lip, out _))
                            hits[pose]++;
                }
            }
            return hits;
        }

        (Scene Scene, MovingTriangle[] Teeth) Prepare(Scene scene, bool posed)
        {
            var start = dentition.Preview(scene, current, posed);
            var upper = dentition.Preview(scene, current with { Upper = current.Upper + .001f }, posed);
            var lower = dentition.Preview(scene, current with { Lower = current.Lower + .001f }, posed);
            var lips = new List<SculptContactTriangle>();
            for (int triangle = 0; triangle < mouth.ExteriorTriangles.Length; triangle++)
            {
                if (!mouth.ExteriorTriangles[triangle])
                    continue;
                int i = triangle * 3;
                lips.Add(new(render[basis.Triangles[i]], render[basis.Triangles[i + 1]], render[basis.Triangles[i + 2]], start));
            }
            var teeth = new List<MovingTriangle>();
            foreach (var part in start.Parts.Where(part => part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase)))
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i += 3)
                {
                    if ((i & 255) == 0)
                        token.ThrowIfCancellationRequested();
                    int a = (int)start.Indices[i], b = (int)start.Indices[i + 1], c = (int)start.Indices[i + 2];
                    var first = Vertex(a);
                    var second = Vertex(b);
                    var third = Vertex(c);
                    var min = Vector3.Min(first.Min, Vector3.Min(second.Min, third.Min));
                    var max = Vector3.Max(first.Max, Vector3.Max(second.Max, third.Max));
                    var nearby = lips.Where(lip => Overlaps(min, max, lip)).ToArray();
                    if (nearby.Length != 0)
                        teeth.Add(new(a, b, c, first.Upper, second.Upper, third.Upper, first.Lower, second.Lower, third.Lower, nearby));
                }
            return (start, [.. teeth]);

            (Vector3 Min, Vector3 Max, Vector3 Upper, Vector3 Lower) Vertex(int index)
            {
                var point = start.Vertices[index].Position;
                var rise = upper.Vertices[index].Position - point;
                var fall = lower.Vertices[index].Position - point;
                var extend = (Vector3.Abs(rise) + Vector3.Abs(fall)) * SearchMm + new Vector3(.00001f);
                return (point - extend, point + extend, rise, fall);
            }
        }

        static bool Overlaps(Vector3 min, Vector3 max, SculptContactTriangle lip) => min.X <= lip.Max.X && max.X >= lip.Min.X &&
            min.Y <= lip.Max.Y && max.Y >= lip.Min.Y && min.Z <= lip.Max.Z && max.Z >= lip.Min.Z;

        BiteTriangle[] PrepareBite(Scene scene)
        {
            var upper = new List<(int A, int B, int C, SculptContactTriangle Surface)>();
            var lower = new List<SculptContactTriangle>();
            var weights = dentition.Weights;
            foreach (var part in scene.Parts.Where(part => part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase)))
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i += 3)
                {
                    if ((i & 511) == 0)
                        token.ThrowIfCancellationRequested();
                    int a = (int)scene.Indices[i], b = (int)scene.Indices[i + 1], c = (int)scene.Indices[i + 2];
                    if (weights[a].X > .999f && weights[b].X > .999f && weights[c].X > .999f)
                        upper.Add((a, b, c, new(a, b, c, scene)));
                    else if (weights[a].Y > .999f && weights[b].Y > .999f && weights[c].Y > .999f)
                        lower.Add(new(a, b, c, scene));
                }
            var travel = new Vector3(0, 0, SearchMm * .002f + .00001f);
            return upper.Select(t => new BiteTriangle(t.A, t.B, t.C,
                lower.Where(other => Overlaps(t.Surface.Min - travel, t.Surface.Max + travel, other)).ToArray()))
                .Where(t => t.LowerNeighbours.Length != 0).ToArray();
        }

        int BiteCrossings(BiteTriangle[] triangles, float relativeMm)
        {
            token.ThrowIfCancellationRequested();
            int result = 0;
            var scene = probes[0].Scene;
            var move = new Vector3(0, 0, relativeMm * .001f);
            foreach (var t in triangles)
            {
                var upper = new SculptContactTriangle(t.A, t.B, t.C, scene.Vertices[t.A].Position + move,
                    scene.Vertices[t.B].Position + move, scene.Vertices[t.C].Position + move);
                foreach (var lower in t.LowerNeighbours)
                    if (upper.Crosses(lower, out _))
                        result++;
            }
            return result;
        }
    }
}
