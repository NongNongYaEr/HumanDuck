using System.Numerics;

namespace HumanDuck;

internal enum NoseOcclusionFitOutcome { None, Retained, Refitted }

internal sealed record HeadSurfaceFit(string DnaPath, string ResidualPath, GlbFitStats Stats, GlbFitReview Review,
    NoseOcclusionFitOutcome Occlusion = NoseOcclusionFitOutcome.None)
{
    internal static HeadSurfaceFit Run(DnaDocument donor, Scene source, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress, DnaDocument? body = null)
    {
        var first = Fit(source, progress);
        if (!HasRegistration(first))
            return first;

        var fallback = first;
        try
        {
            using var initial = DnaDocument.Open(first.DnaPath);
            var aligned = first.Review.AlignSource(source, first.Stats.YawDegrees, token);
            if (FaceContourSolver.FindNoseOcclusionTriangles(initial, aligned, token) is not { Length: > 0 } triangles)
                return first;

            fallback = first with { Occlusion = NoseOcclusionFitOutcome.Retained };
            if (RemoveOcclusion(source, triangles, token) is not { } filtered)
                return fallback;

            progress.Report(new(92, "鼻区疑似遮挡，检查下层表面的复拟合"));
            var next = Fit(filtered, null);
            if (!KeepsRegistrationAndCoverage(first, next) || HeadFitResidual.ReadGlb(next.ResidualPath) is not { IsValid: true })
                return fallback;
            using var candidate = DnaDocument.Open(next.DnaPath);
            initial.ValidateFusionWith(candidate, token);
            if (FaceContourSolver.PreservesInitialHeadRefit(initial, candidate, first.Review, next.Review,
                    next.Stats.YawDegrees, body is not null, token))
                return next with { Occlusion = NoseOcclusionFitOutcome.Refitted };
        }
        catch (InvalidDataException)
        {
            // Keep the complete first result if the optional retry cannot produce usable DNA.
        }
        return fallback;

        HeadSurfaceFit Fit(Scene input, IProgress<ImportProgress>? stage)
        {
            string output = scratch(), residual = scratch();
            var stats = donor.FitHeadSurface(input, output, token, out var review, stage, residual, body);
            return new(output, residual, stats, review);
        }
    }

    internal static Scene? RemoveOcclusion(Scene input, int[] triangles, CancellationToken token)
    {
        int count = input.Indices.Length / 3;
        var excluded = triangles.ToHashSet();
        if (input.Indices.Length % 3 != 0 || excluded.Count == 0 || excluded.Count > count / 10 ||
            excluded.Any(index => (uint)index >= count))
            return null;

        var indices = new uint[(count - excluded.Count) * 3];
        var vertexUse = new int[input.Vertices.Length];
        int write = 0;
        for (int triangle = 0; triangle < count; triangle++)
        {
            if ((triangle & 4095) == 0)
                token.ThrowIfCancellationRequested();
            bool keep = !excluded.Contains(triangle);
            for (int corner = 0; corner < 3; corner++)
            {
                uint vertex = input.Indices[triangle * 3 + corner];
                if (keep)
                {
                    indices[write++] = vertex;
                    vertexUse[vertex] = 1;
                }
                else if (vertexUse[vertex] == 0)
                    vertexUse[vertex] = -1;
            }
        }

        var vertices = new List<Vertex>(input.Vertices.Length);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < vertexUse.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            if (vertexUse[i] < 0)
                continue;
            vertexUse[i] = vertices.Count;
            var vertex = input.Vertices[i];
            vertices.Add(vertex);
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            indices[i] = (uint)vertexUse[indices[i]];
        }
        // The native fit consumes geometry only. The original scene supplies the preview and saved GLB.
        return new(vertices.ToArray(), indices, [], min, max, []);
    }

    private static bool HasRegistration(HeadSurfaceFit fit) => fit.Stats.YawDegrees is 0 or 90 or 180 or 270 &&
        float.IsFinite(fit.Review.InputToCm) && fit.Review.InputToCm > 0;

    private static bool KeepsRegistrationAndCoverage(HeadSurfaceFit first, HeadSurfaceFit next) =>
        HasRegistration(next) && next.Stats.YawDegrees == first.Stats.YawDegrees &&
        MathF.Abs(next.Review.InputToCm / first.Review.InputToCm - 1) <= .01f &&
        next.Stats.Coverage >= first.Stats.Coverage - .02f &&
        next.Stats.AfterRmsMm <= first.Stats.AfterRmsMm + .5f &&
        KeepsRegion(first.Review.Eyelids, next.Review.Eyelids) && KeepsRegion(first.Review.Lips, next.Review.Lips);

    private static bool KeepsRegion(FitRegion before, FitRegion after) => before.Samples == after.Samples &&
        after.Matched >= before.Matched - .02f * before.Samples &&
        (before.Matched == 0 || after.RmsMm <= before.RmsMm + .35f);
}
