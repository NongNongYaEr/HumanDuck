using System.Numerics;

namespace HumanDuck;

internal readonly record struct AutomaticNostrilFit(float BeforeMm, float AfterMm, float PinMm, bool Placement);

internal static partial class FaceContourSolver
{
    private static AutomaticNostrilFit? TryFitAutomaticNostrils(string input, string output, WholeCharacter? whole,
        Scene source, string curveConfig, IReadOnlyCollection<FitAnchor>? manualAnchors, CancellationToken token,
        IProgress<ImportProgress>? progress)
    {
        progress?.Report(new(93, "从低角度核对鼻孔开口和周围曲面"));
        using var original = DnaDocument.Open(input);
        var neutral = original.EvaluateNeutralWithoutWardrobe();
        var initial = BuildAutomaticNostrilPlan(original, neutral, source, curveConfig, token, manualAnchors);
        if (initial is null)
            return null;

        var topology = ReadTopology(original, neutral, manualAnchors, token);
        var profiles = ReadNostrilFrontProfiles(topology, neutral, source, token);
        if (profiles is null)
            return null;
        var sagittal = initial.Mode == NostrilFitMode.Placement ? ReadNostrilSagittalProfiles(topology, neutral, source, token) : null;
        if (initial.Mode == NostrilFitMode.Placement && sagittal is null)
            return null;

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
            for (int step = 0; step < 2; step++)
            {
                using var reopened = bestPath is null ? null : DnaDocument.Open(bestPath);
                var active = reopened ?? original;
                var plan = reopened is null ? initial : BuildAutomaticNostrilPlan(active, active.EvaluateNeutralWithoutWardrobe(),
                    source, curveConfig, token, manualAnchors, initial.Mode);
                if (plan is null)
                    break;

                bool improved = false;
                for (float maximum = 1; maximum >= .15f; maximum *= .7f)
                {
                    token.ThrowIfCancellationRequested();
                    string? trial = Path.Combine(Path.GetDirectoryName(output)!, $".humanduck-nostrils-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        float accepted = active.WriteFaceContourCandidate(trial, plan.Constraints, maximum, token, progress: null);
                        if (!(accepted is > 0 and <= 1))
                            break;
                        maximum = accepted;
                        using var edited = DnaDocument.Open(trial);
                        var next = edited.EvaluateNeutralWithoutWardrobe();
                        if (initial.Score(next, token) is not { } measured ||
                            !ImprovesNostrils(initial, score, measured) || !PreservesNostrilFrontProfiles(next, topology.Skin, profiles, token) ||
                            sagittal is not null && !PreservesNostrilFrontProfiles(next, topology.Skin, sagittal, token))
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
                        // A smaller trial can preserve the posed rim and keep the earlier fit.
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
            bool placement = initial.Mode == NostrilFitMode.Placement;
            float before = placement ? initial.Baseline.PlacementRms : initial.Baseline.WidthError;
            float after = placement ? score.PlacementRms : score.WidthError;
            return new(before * 1000, after * 1000, pinMm, placement);
        }
        finally
        {
            if (bestPath is not null)
                DnaDocument.DeleteScratch(bestPath);
        }
    }

    private static bool ImprovesNostrils(AutomaticNostrilPlan initial, AutomaticNostrilScore previous, AutomaticNostrilScore candidate)
    {
        if (initial.Mode == NostrilFitMode.Width)
            return candidate.WidthError <= previous.WidthError - MathF.Max(.00018f, .015f * previous.WidthError) &&
                candidate.Rms <= previous.Rms + .0001f;

        var baseline = initial.Baseline;
        return MathF.Abs(candidate.Width - baseline.Width) <= .00025f && candidate.WidthError <= baseline.WidthError + .0002f &&
            candidate.PlacementRms <= previous.PlacementRms - MathF.Max(.0002f, .04f * previous.PlacementRms) &&
            candidate.HeightRms <= previous.HeightRms + .0001f && candidate.DepthRms <= previous.DepthRms + .0001f &&
            candidate.Rms < previous.Rms;
    }

    private sealed record NostrilFrontProfiles(NoseFrame Frame, NoseSample[][] Samples, float[] Baseline);

    private static NostrilFrontProfiles? ReadNostrilFrontProfiles(RawTopology topology, Scene neutral, Scene source,
        CancellationToken token)
    {
        if (CreateNoseFrame(topology.Raw) is not { } frame || NoseSourceTriangles(source, frame, token) is not { } isolated)
            return null;
        float[] columns = [-.012f, -.008f, 0, .008f, .012f];
        return CaptureNostrilFrontProfiles(topology.Skin, neutral, isolated, frame, columns, frame.Bottom + .0021f,
            frame.Top - .001f, coherent: true, token);
    }

    private static NostrilFrontProfiles? ReadNostrilSagittalProfiles(RawTopology topology, Scene neutral, Scene source,
        CancellationToken token)
    {
        if (CreateNoseFrame(topology.Raw) is not { } frame || NoseSourceTriangles(source, frame, token) is not { } isolated)
            return null;
        // Keep first-hit silhouette samples around both openings, including where the local normal turns sharply.
        frame = frame with { Side = Vector3.UnitX, Up = Vector3.UnitY, Front = Vector3.UnitZ };
        var raw = topology.Raw;
        float first = MathF.Ceiling((raw[NoseFrameVertices[6]].Y + raw[NoseFrameVertices[7]].Y) * 500) * .001f - frame.Origin.Y;
        float last = MathF.Floor((raw[NoseFrameVertices[0]].Y + raw[NoseFrameVertices[1]].Y) * 500) * .001f - frame.Origin.Y;
        float[] columns = [-.012f, -.00845f, -.008f, -.00755f, 0, .00755f, .008f, .00845f, .012f];
        return CaptureNostrilFrontProfiles(topology.Skin, neutral, isolated, frame, columns, first, last, coherent: false, token);
    }

    private static NostrilFrontProfiles? CaptureNostrilFrontProfiles(MeshPart part, Scene neutral, Scene source, NoseFrame frame,
        float[] columns, float first, float last, bool coherent, CancellationToken token)
    {
        var skin = new NoseSurface(neutral, part, token);
        var target = new NoseSurface(source, new MeshPart("鼻部源", "", 0, source.Indices.Length), token);
        var profiles = new NoseSample[columns.Length][];
        var baseline = new float[columns.Length];
        for (int column = 0; column < columns.Length; column++)
        {
            var samples = new List<NoseSample>();
            float squares = 0;
            for (float y = first; y <= last; y += .001f)
            {
                token.ThrowIfCancellationRequested();
                var point = new Vector2(columns[column], y);
                float? desiredDepth = coherent ? CoherentNoseDepth(target, frame, point) : NoseDepth(target, frame, point);
                if (desiredDepth is not { } desired || NoseDepth(skin, frame, point) is not { } before)
                    continue;
                float error = desired - before;
                squares += error * error;
                samples.Add(new(point, desired, column == 2));
            }
            if (samples.Count < 16)
                return null;
            profiles[column] = [.. samples];
            baseline[column] = MathF.Sqrt(squares / samples.Count);
        }
        return new(frame, profiles, baseline);
    }

    private static bool PreservesNostrilFrontProfiles(Scene candidate, MeshPart part, NostrilFrontProfiles profiles, CancellationToken token)
    {
        var skin = new NoseSurface(candidate, part, token);
        for (int column = 0; column < profiles.Samples.Length; column++)
        {
            var samples = profiles.Samples[column];
            float squares = 0;
            foreach (var sample in samples)
            {
                token.ThrowIfCancellationRequested();
                if (NoseDepth(skin, profiles.Frame, sample.Pixel) is not { } depth)
                    return false;
                float error = depth - sample.Target;
                squares += error * error;
            }
            if (MathF.Sqrt(squares / samples.Length) > profiles.Baseline[column] + .00015f)
                return false;
        }
        return true;
    }
}
