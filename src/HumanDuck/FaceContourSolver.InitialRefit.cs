using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    internal static bool PreservesInitialHeadRefit(DnaDocument before, DnaDocument after, GlbFitReview previous,
        GlbFitReview next, uint yaw, bool whole, CancellationToken token)
    {
        float scale = next.InputToCm / previous.InputToCm;
        var inputShift = (previous.InputCenter - next.InputCenter) * next.InputToCm;
        var offset = (GlbFitReview.Rotate(inputShift, yaw) + next.AlignedCenter - previous.AlignedCenter * scale) * .01f;
        var controls = new[] { before.NeutralControls() }.Concat(CheckExpressions.Select(pose =>
            new FusionPreviewPose(pose, 0).Controls(before))).ToArray();
        for (int lod = 0; lod < before.Metadata.LodCount; lod++)
        {
            foreach (var pose in controls)
            {
                token.ThrowIfCancellationRequested();
                var baseline = before.EvaluatePreviewLod(pose, lod, token);
                var candidate = after.EvaluatePreviewLod(pose, lod, token);
                var skin = baseline.Parts.SingleOrDefault(part => part.Node == $"head_lod{lod}_mesh");
                if (skin is null || candidate.Vertices.Length != baseline.Vertices.Length || !candidate.Parts.SequenceEqual(baseline.Parts) ||
                    !candidate.Indices.AsSpan().SequenceEqual(baseline.Indices) ||
                    !PreservesPosedTriangles(baseline, candidate, skin, token, checkArea: true))
                    return false;

                for (int i = 0; i < baseline.Vertices.Length; i++)
                {
                    if ((i & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    if (!(Vector3.DistanceSquared(baseline.Vertices[i].Position * scale + offset,
                            candidate.Vertices[i].Position) <= .008f * .008f))
                        return false;
                }
            }
        }

        if (!whole)
            return true;
        var oldCollar = WholeCharacter.HeadCollar(before.EvaluateNeutralWithoutWardrobe(), token);
        var newCollar = WholeCharacter.HeadCollar(after.EvaluateNeutralWithoutWardrobe(), token);
        return Vector3.Distance(oldCollar.Center * scale + offset, newCollar.Center) <= .002f &&
            MathF.Abs(oldCollar.Top * scale + offset.Y - newCollar.Top) <= .002f;
    }
}
