using System.Numerics;

namespace HumanDuck;

internal readonly record struct AutomaticNoseFit(float BeforeMm, float AfterMm, float PinMm);

internal static partial class FaceContourSolver
{
    private static AutomaticNoseFit? TryFitAutomaticNose(string input, string output, WholeCharacter? whole, Scene source,
        IReadOnlyCollection<FitAnchor>? manualAnchors, CancellationToken token, IProgress<ImportProgress>? progress)
    {
        progress?.Report(new(92, "按源网格核对鼻部深度和头颈接缝"));
        using var original = DnaDocument.Open(input);
        var neutral = original.EvaluateNeutralWithoutWardrobe();
        var initial = BuildAutomaticNosePlan(original, neutral, source, token, manualAnchors);
        if (initial is null)
            return null;

        var topology = ReadTopology(original, neutral, manualAnchors, token);
        var protection = new Plan(topology.Raw, topology.Map, topology.Skin, Matrix4x4.Identity, [], initial.Pins,
            topology.ManualPins.ToArray(), initial.Constraints, AutomaticNose: true);
        var expressions = CheckExpressions.Select(pose => EvaluateExpression(original, whole, pose, token)).ToArray();
        float[] collars = whole is null ? [] : MeasureCollars(original, whole, token);
        var levels = ReadNosePreviewLevels(original, token);
        var score = initial.Baseline;
        float pinMm = 0;
        string? bestPath = null;
        try
        {
            for (int step = 0; step < 3; step++)
            {
                using var reopened = bestPath is null ? null : DnaDocument.Open(bestPath);
                var active = reopened ?? original;
                var plan = reopened is null ? initial : BuildAutomaticNosePlan(active, active.EvaluateNeutralWithoutWardrobe(),
                    source, token, manualAnchors);
                if (plan is null)
                    break;

                bool improved = false;
                for (float maximum = 1; maximum >= .2f; maximum *= .6f)
                {
                    token.ThrowIfCancellationRequested();
                    string? trial = Path.Combine(Path.GetDirectoryName(output)!, $".humanduck-nose-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        float accepted = active.WriteFaceContourCandidate(trial, plan.Constraints, maximum, token, progress: null);
                        if (!(accepted is > 0 and <= 1))
                            break;
                        maximum = accepted;
                        using var edited = DnaDocument.Open(trial);
                        var next = edited.EvaluateNeutralWithoutWardrobe();
                        if (initial.Score(next, token) is not { } measured ||
                            !(measured.Rms <= score.Rms - MathF.Max(.00005f, .01f * score.Rms)) ||
                            measured.CenterRms > score.CenterRms + .0001f || measured.SideRms > score.SideRms + .0001f)
                            continue;

                        var validation = ValidateCandidate(edited, next, original, neutral, whole, protection, expressions, collars, token);
                        if (!validation.Passed || !PreservesNosePreviewLevels(edited, levels, token))
                            continue;
                        original.ValidateFusionWith(edited, token);
                        token.ThrowIfCancellationRequested();

                        if (bestPath is not null)
                            DnaDocument.DeleteScratch(bestPath);
                        bestPath = trial;
                        trial = null;
                        score = measured;
                        pinMm = validation.PinMm;
                        improved = true;
                        break;
                    }
                    catch (InvalidDataException)
                    {
                        // Keep the last candidate that passed both shape and binding checks.
                    }
                    finally
                    {
                        if (trial is not null)
                            DnaDocument.DeleteScratch(trial);
                    }
                }
                if (!improved)
                    break;
            }

            if (bestPath is null)
                return null;
            token.ThrowIfCancellationRequested();
            File.Move(bestPath, output, overwrite: true);
            return new(initial.Baseline.Rms * 1000, score.Rms * 1000, pinMm);
        }
        finally
        {
            if (bestPath is not null)
                DnaDocument.DeleteScratch(bestPath);
        }
    }

    private sealed record NosePreviewLevel(int Lod, float[] Controls, Scene Scene, MeshPart Skin);

    private static NosePreviewLevel[] ReadNosePreviewLevels(DnaDocument head, CancellationToken token)
    {
        var standard = CheckExpressions.Select(pose => new FusionPreviewPose(pose, 0).Controls(head)).ToArray();
        var extras = new List<float[]> { standard[0].Zip(standard[1], MathF.Max).ToArray() };
        var nose = head.Metadata.Controls.Select((control, index) => (control, index)).Where(item =>
            item.control.Name is "CTRL_L_nose_wrinkleUpper.ty" or "CTRL_R_nose_wrinkleUpper.ty").ToArray();
        if (nose.Length > 0)
        {
            var wrinkled = head.NeutralControls();
            foreach (var (control, index) in nose)
                wrinkled[index] = control.Maximum * .8f;
            extras.Add(wrinkled);
        }
        return Enumerable.Range(0, head.Metadata.LodCount).SelectMany(lod =>
            (lod == 0 ? extras : standard.Concat(extras)).Select(controls =>
            {
                var scene = head.EvaluatePreviewLod(controls, lod, token);
                var skin = scene.Parts.Single(part => part.Node == $"head_lod{lod}_mesh");
                return new NosePreviewLevel(lod, controls, scene, skin);
            })).ToArray();
    }

    private static bool PreservesNosePreviewLevels(DnaDocument head, NosePreviewLevel[] levels, CancellationToken token)
    {
        foreach (var (lod, controls, before, skin) in levels)
        {
            var after = head.EvaluatePreviewLod(controls, lod, token);
            if (before.Vertices.Length != after.Vertices.Length || !before.Indices.SequenceEqual(after.Indices) ||
                !SameRig(before.FaceRig, after.FaceRig) || !PreservesPosedTriangles(before, after, skin, token, checkArea: true))
                return false;
        }
        return true;
    }
}
