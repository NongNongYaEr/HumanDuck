using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record BodyEditPlan(BodyEditTarget Target, Scene Neutral, ExactBodyMeasurement Exact,
        BodyMeasurements Actual, float CollarMm, Vector3[] HeadPositions, Vector3[] BodyPositions,
        Vector3 HeadTranslation, CoreBodyEditSolution? Solution = null, BodyMeasurements? NeckReference = null,
        BodyShoulderApexPath.Solution? Apex = null, PreparedNeckEdit? Neck = null, BodyEditPlan? ApexBase = null,
        PreparedBicepEdit? Bicep = null)
    {
        internal float AcrossShoulderOffset => Solution?.AcrossShoulder ?? Target.AcrossShoulderOffset;
    }

    private sealed record CoreBodyEditSolution(BodyMeasurements Baseline, BodyMeasurements Target, float AcrossShoulder,
        BodyChestWarp? Chest = null, BodyThighWarp? Thigh = null, BodyNeckWarp? Neck = null, BodyCalfWarp? Calf = null,
        BodyForearmWarp? Forearm = null, BodyBicepWarp? Bicep = null, BodyWristWarp? Wrist = null, BodyElbowWarp? Elbow = null,
        BodyKneeWarp? Knee = null, BodyHandWarp? Hand = null, BodyUnderbustWarp? Underbust = null,
        BodyBustSpanWarp? BustSpan = null, BodyFrontInterscyeWarp? FrontInterscye = null)
    {
        internal float HeadRiseMeters => (Target.Height - Baseline.Height) / 100;
    }

    private sealed record RebasedShoulderApex(BodyEditPlan Base, ExactBodyMeasurement.Evaluator Evaluator,
        BodyShoulderApexPath Path, DnaDocument? OwnedBody) : IDisposable
    {
        public void Dispose()
        {
            Evaluator.Dispose();
            OwnedBody?.Dispose();
        }
    }

    private sealed class SemanticBodyPlanBasis(BodyEditTarget shape, DnaDocument body, BodyMeasurements measurements,
        BodyMeasurementSnapshot exact, RawDnaMeasurementMesh head, RawDnaMeasurementMesh mesh) : IDisposable
    {
        private ExactBodyMeasurement.Evaluator? evaluator;
        internal BodyEditTarget Shape { get; } = shape;
        internal DnaDocument Body { get; } = body;
        internal BodyMeasurements Measurements { get; } = measurements;
        internal BodyMeasurementSnapshot Exact { get; } = exact;
        internal RawDnaMeasurementMesh Head { get; } = head;
        internal RawDnaMeasurementMesh Mesh { get; } = mesh;

        internal ExactBodyMeasurement.Evaluator Evaluator(BodyEditor editor, CancellationToken token) => evaluator ??=
            ExactBodyMeasurement.PrepareEvaluator(editor.Head, Body, editor.HeadTop, editor.CollarBottom, Measurements,
                token, (Head, Mesh), Exact);

        public void Dispose()
        {
            evaluator?.Dispose();
            Body.Dispose();
        }
    }

    private static BodyEditPlan? PrepareBodyEditPlan(BodyEditor editor, BodyEditTarget request, CancellationToken token) =>
        PrepareBodyEditPlan(editor, request, token, null);

    private static BodyEditPlan? PrepareBodyEditPlan(BodyEditor editor, BodyEditTarget request, CancellationToken token,
        BodyReleasePreview? seed)
    {
        var pins = request.Exact.GetValueOrDefault();
        if (editor.Neutral.LiveFace is not { Lod: 0 } || editor.Neutral.LiveBody is not { Lod: 0 } || HasNeckTargets(pins))
            return null;
        if (editor.ExactBaseline.Values is null)
            return PrepareCompatibleBodyPlan(editor, request, token);

        if (pins.ShoulderApex > 0)
            return IsBaselineApexRequest(editor, request) ? editor.ApexWarmup.Prepare(editor, request, token) :
                PrepareRebasedShoulderApex(editor, request, seed?.Plan, token);

        var shape = request with { Exact = null };
        var nativeShape = request.HasSemanticChange && (request.Exact.HasValue ||
            MathF.Abs(request.TypeTendency) > DnaDocument.BodySemanticTrack ||
            MathF.Abs(request.Muscularity) > DnaDocument.BodySemanticTrack ||
            MathF.Abs(request.Fat) > DnaDocument.BodySemanticTrack);
        var semantic = nativeShape ? PrepareSemanticBodyPlanBasis(editor, shape, token) : null;
        if (request.HasSemanticChange && !request.Exact.HasValue)
        {
            if (semantic is not null)
                return PreviewBodyEditPlan(editor, request, semantic.Mesh.Positions, semantic.Head.Positions,
                    semantic.Measurements, Vector3.Zero, token, measured: semantic.Exact);
            var source = editor.BaselineDragSource;
            if (source is null)
                return null;
            Vector3[]? positions = null;
            AddBodySemanticDragDelta(editor, request, editor.Initial, source.BodyPoints, ref positions, token);
            ValidateSemanticPreview(editor, source.BodyPoints, positions!, token);
            return PreviewBodyEditPlan(editor, request, positions!, source.HeadPoints, editor.Baseline, Vector3.Zero, token);
        }

        var evaluator = semantic?.Evaluator(editor, token) ?? CoreBodyEvaluator(editor, token);
        var baseline = semantic?.Measurements ?? editor.Baseline;
        var reference = semantic?.Exact.Values ?? editor.ExactBaseline.Values;
        var previous = seed?.Plan;
        bool rebaseBicep = ShouldRebaseBicep(editor, request, pins, previous);
        var previousProfile = previous?.Bicep?.Profile ?? BodyBicepProfile.Standard;
        if (rebaseBicep && previousProfile != BodyBicepProfile.Standard && TryBicepProfile(previousProfile) is { } continued)
            return continued;
        if (TryPredictCheckedBodyEdit(editor, request, evaluator, previous, baseline, reference, token) is { } predicted)
        {
            try { return ReadPlan(predicted); }
            catch (ExactBodyCandidateRejectedException) { }
        }
        if (CheckedCoreSeed(request, previous, baseline) is { } nearby && nearby.Target != baseline)
        {
            try { return SolvePlan(nearby); }
            catch (ExactBodyCandidateRejectedException) { }
        }
        try { return SolvePlan(); }
        catch (ExactBodyCandidateRejectedException) when (rebaseBicep)
        {
            if (TryBicepProfile(BodyBicepProfile.Standard) is { } rebased)
                return rebased;
            if (previousProfile != BodyBicepProfile.Legacy && TryBicepProfile(BodyBicepProfile.Legacy) is { } legacy)
                return legacy;
            if (previousProfile != BodyBicepProfile.EarlyBroad && TryBicepProfile(BodyBicepProfile.EarlyBroad) is { } earlyBroad)
                return earlyBroad;
            throw;
        }

        BodyEditPlan? TryBicepProfile(BodyBicepProfile profile)
        {
            try { return PrepareRebasedBicep(editor, request, pins, previous, profile, token); }
            catch (ExactBodyCandidateRejectedException) { return null; }
        }

        BodyEditPlan SolvePlan(CoreBodyEditSolution? nearby = null)
        {
            var solution = SolveCoreBodyEdit(editor, request, semantic?.Body, baseline, token, nearby: nearby,
                preparedEvaluator: evaluator);
            evaluator.FillCandidate(solution.Target, solution.AcrossShoulder, token);
            return ReadPlan(solution);
        }

        BodyEditPlan ReadPlan(CoreBodyEditSolution solution)
        {
            var body = semantic?.Body ?? editor.Character.Body;
            var bodyTarget = solution.Target with { Neck = 0 };
            if (solution.Bicep is { Scale: > .17f })
            {
                using var checkedBody = body.CreateBodyCoreCandidate(editor.HeadTop, editor.CollarBottom, bodyTarget, token,
                    solution.Chest, solution.Thigh, solution.Calf, solution.Forearm, solution.Bicep, solution.Wrist,
                    solution.Elbow, solution.Knee, solution.Hand, solution.Underbust, solution.BustSpan, solution.FrontInterscye);
            }
            else
                body.ValidateHandPoseCandidate(editor.HeadTop, editor.CollarBottom, bodyTarget, solution.Hand, token,
                    solution.Chest, solution.Thigh, solution.Calf, solution.Forearm, solution.Bicep, solution.Wrist,
                    solution.Elbow, solution.Knee, solution.Underbust, solution.BustSpan, solution.FrontInterscye);
            return PreviewBodyEditPlan(editor, request, evaluator.BodyCandidatePositions, evaluator.HeadCandidatePositions,
                solution.Target, Vector3.UnitY * solution.HeadRiseMeters, token, solution,
                warpHead: solution.AcrossShoulder != 0 || solution.Neck.HasValue);
        }
    }

    private static BodyEditPlan? PrepareCompatibleBodyPlan(BodyEditor editor, BodyEditTarget request, CancellationToken token)
    {
        if (request.Exact.HasValue || request.HasSemanticChange || request.AcrossShoulderOffset != 0)
            return null;

        var (basis, body) = PredictCompatibleBody(editor, request, token);
        var solution = new CoreBodyEditSolution(editor.Baseline, request.Legacy, 0);
        var translation = Vector3.UnitY * solution.HeadRiseMeters;
        var head = basis.Head.Positions.Select(point => point + Vector3.UnitY * (translation.Y * 100)).ToArray();
        var scene = BuildBodyDragPreviewScene(editor.Neutral, body, headRiseMeters: translation.Y);
        float seam = CheckedPreviewSeam(scene, token);
        return new(request, scene, editor.ExactBaseline, request.Legacy, seam, head, body, translation, solution);
    }

    private static SemanticBodyPlanBasis PrepareSemanticBodyPlanBasis(BodyEditor editor, BodyEditTarget shape,
        CancellationToken token)
    {
        if (editor.SemanticPlanBasis is { } current && current.Shape == shape)
            return current;
        var body = editor.Character.Body.CreateBodySemanticCandidate(BodyParametersPanel.BodySemanticModelDirectory,
            shape.TypeTendency, shape.Muscularity, shape.Fat, token);
        try
        {
            var baseline = body.MeasureBody(editor.HeadTop, editor.CollarBottom, token);
            var head = editor.BaselineDragSource?.HeadMesh ?? editor.Head.ReadMeasurementMesh();
            var mesh = body.ReadMeasurementMesh();
            var snapshot = ExactBodyMeasurement.RequireAtlas().MeasureWithContours(head.Positions, BodyMeasurementAtlas.HeadTopology,
                mesh.Positions, BodyMeasurementAtlas.BodyTopology, token);
            var candidate = new SemanticBodyPlanBasis(shape, body, baseline, snapshot, head, mesh);
            editor.SemanticPlanBasis?.Dispose();
            return editor.SemanticPlanBasis = candidate;
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private static CoreBodyEditSolution? CheckedCoreSeed(BodyEditTarget request, BodyEditPlan? previous, BodyMeasurements baseline) =>
        previous is { Solution: { } seed, Apex: null, Neck: null, Bicep: null } && seed.Baseline == baseline &&
        (previous.Target with { Exact = null }) == (request with { Exact = null }) ? seed : null;

    private static CoreBodyEditSolution? TryPredictCheckedBodyEdit(BodyEditor editor, BodyEditTarget request,
        ExactBodyMeasurement.Evaluator evaluator, BodyEditPlan? previous, BodyMeasurements baseline,
        IReadOnlyDictionary<string, float> baselineReadings, CancellationToken token)
    {
        const float solvePrecisionCm = .002f;
        if (request.Exact is not { } desired)
            return null;

        var seed = CheckedCoreSeed(request, previous, baseline);
        if (seed is null && (request.AcrossShoulderOffset != 0 || !request.HasSemanticChange && request.Legacy != editor.Baseline))
            return null;

        var oldPins = seed is null ? default : previous!.Target.Exact.GetValueOrDefault();
        BodyMeasure? changed = null;
        foreach (var axis in ExactBodyTargetSolver.EditableMeasures)
        {
            if (oldPins[axis] == desired[axis])
                continue;
            if (changed.HasValue || desired[axis] <= 0)
                return null;
            changed = axis;
        }
        if (changed is not { } measure)
            return null;

        var atlas = ExactBodyMeasurement.RequireAtlas();
        string name = ExactBodyTargetSolver.Name(measure);
        var names = ExactBodyTargetSolver.EditableMeasures.Where(axis => desired[axis] > 0).Select(ExactBodyTargetSolver.Name).ToArray();
        var reference = seed is null ? baselineReadings : previous!.Exact.Values!;
        float original = baselineReadings[name];
        float measured = reference[name];
        float goal = desired[measure];
        var raw = seed?.Target ?? (request.HasSemanticChange ? baseline : request.Legacy);
        float across = seed?.AcrossShoulder ?? request.AcrossShoulderOffset;
        bool shoulder = measure == BodyMeasure.Shoulder;
        bool surface = ExactBodyTargetSolver.SurfaceDimensions.Contains(measure);
        float initial = shoulder ? across : surface && raw[measure] == 0 ? original : raw[measure];
        var bounds = surface ? evaluator.SurfaceTargetBounds(measure, original, token) :
            (Minimum: .01f, Maximum: baseline[measure] + 2 * baseline.Height);
        float probe = initial + (goal - measured) * (shoulder ? 1.4f : 1);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!shoulder)
                probe = Math.Clamp(probe, bounds.Minimum, bounds.Maximum);
            var candidate = shoulder ? raw : raw.With(measure, probe);
            float candidateAcross = shoulder ? probe : across;
            try
            {
                evaluator.FillCandidate(candidate, candidateAcross, token);
                var readings = atlas.Measure(evaluator.HeadCandidatePositions, BodyMeasurementAtlas.HeadTopology,
                    evaluator.BodyCandidatePositions, BodyMeasurementAtlas.BodyTopology, token, names);
                float actual = readings[name];
                if (MathF.Abs(goal - actual) <= solvePrecisionCm)
                {
                    ExactBodyTargetSolver.ValidatePinned(desired, readings, preview: true);
                    return DescribeCoreBodySolution(evaluator, baseline, candidate, candidateAcross, token);
                }

                // Reuse the response measured between the accepted input and this trial.
                float response = (actual - measured) / (probe - initial);
                if (!float.IsFinite(response) || response <= .01f)
                    return null;
                probe += (goal - actual) / response;
            }
            catch (ExactBodyCandidateRejectedException)
            {
                return null;
            }
        }
        return null;
    }

    private static BodyEditPlan? PrepareRebasedShoulderApex(BodyEditor editor, BodyEditTarget request, BodyEditPlan? previous,
        CancellationToken token)
    {
        var key = ShoulderApexBaseTarget(request);
        var basePlan = editor.ReleasePreview?.Plan;
        if (basePlan?.Target != key)
            basePlan = null;
        return editor.ApexWarmup.PrepareRebased(editor, request, key, basePlan, previous, token);
    }

    private static RebasedShoulderApex? CreateRebasedShoulderApex(BodyEditor editor, BodyEditPlan basePlan, CancellationToken token)
    {
        var core = basePlan.Solution;
        if (core is null && !basePlan.Target.HasSemanticChange)
            return null;

        var (top, collar) = basePlan.HeadTranslation != Vector3.Zero || core is { AcrossShoulder: not 0 } || core?.Neck.HasValue == true ?
            WholeCharacter.BodyEditBounds(basePlan.Neutral, token) : (editor.HeadTop, editor.CollarBottom);
        var snapshot = new BodyMeasurementSnapshot(basePlan.Exact.Values!, basePlan.Exact.Contours!);
        DnaDocument? body = null;
        ExactBodyMeasurement.Evaluator? evaluator = null;
        try
        {
            // Surface-only edits keep joint anchors. Joint and semantic edits use the same mapped
            // skeleton as Apply, because an apex profile depends on those anchors as well as skin.
            if (basePlan.Target.HasSemanticChange || CoreBodyMovesJoints(core))
                body = PrepareCoreBodyCandidate(editor, basePlan, token);
            evaluator = ExactBodyMeasurement.PrepareRebasedBodyEvaluator(editor.Head, body ?? editor.Character.Body,
                top, collar, basePlan.HeadPositions, basePlan.BodyPositions, snapshot, token);
            var path = new BodyShoulderApexPath(evaluator, evaluator.Baseline, token, basePlan.Target.Exact.GetValueOrDefault());
            var result = new RebasedShoulderApex(basePlan, evaluator, path, body);
            evaluator = null;
            body = null;
            return result;
        }
        finally
        {
            evaluator?.Dispose();
            body?.Dispose();
        }
    }

    private static bool CoreBodyMovesJoints(CoreBodyEditSolution? core)
    {
        if (core is null)
            return false;
        return core.Target.Height != core.Baseline.Height || core.Target.Shoulder != core.Baseline.Shoulder ||
            core.Target.UpperArm != core.Baseline.UpperArm || core.Target.LowerArm != core.Baseline.LowerArm ||
            core.Target.Inseam != core.Baseline.Inseam || core.Target.Waist != core.Baseline.Waist ||
            core.Target.HighHip != core.Baseline.HighHip || core.Target.Hip != core.Baseline.Hip;
    }

    private static DnaDocument? PrepareCoreBodyCandidate(BodyEditor editor, BodyEditPlan plan, CancellationToken token)
    {
        var sourcePlan = plan.ApexBase ?? plan;
        var semantic = sourcePlan.Target.HasSemanticChange ? PrepareSemanticBodyPlanBasis(editor, sourcePlan.Target with { Exact = null }, token) : null;
        var source = semantic?.Body ?? editor.Character.Body;
        var core = sourcePlan.Solution;
        DnaDocument? candidate;
        if (core is not null && (core.Target with { Neck = 0 }) is var bodyTarget && bodyTarget != core.Baseline)
        {
            candidate = source.CreateBodyCoreCandidate(editor.HeadTop, editor.CollarBottom, bodyTarget, token,
                core.Chest, core.Thigh, core.Calf, core.Forearm, core.Bicep, core.Wrist, core.Elbow, core.Knee,
                core.Hand, core.Underbust, core.BustSpan, core.FrontInterscye);
        }
        else if (semantic is not null)
        {
            var shape = semantic.Shape;
            candidate = editor.Character.Body.CreateBodySemanticCandidate(BodyParametersPanel.BodySemanticModelDirectory,
                shape.TypeTendency, shape.Muscularity, shape.Fat, token);
        }
        else
            return null;

        try
        {
            CheckBodyPlanPositions(candidate.ReadMeasurementMesh().Positions, sourcePlan.BodyPositions, "身体", token);
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    private static BodyEditPlan PreviewRebasedShoulderApex(BodyEditor editor, RebasedShoulderApex source,
        BodyEditTarget request, CancellationToken token, BodyShoulderApexPath.Solution? prepared = null)
    {
        var apex = prepared ?? source.Path.Solve(request.Exact!.Value.ShoulderApex, token);
        source.Evaluator.FillShoulderApex(apex.Raw, apex.Warp, token);
        var origin = source.Base;
        var plan = PreviewBodyEditPlan(editor, request, source.Evaluator.BodyCandidatePositions, origin.HeadPositions,
            origin.Actual, origin.HeadTranslation, token, origin.Solution,
            warpHead: origin.Solution is { AcrossShoulder: not 0 } || origin.Solution?.Neck.HasValue == true);
        source.Path.ValidateReadback(plan.Exact.Values!, apex.PreserveUnpinnedTorso);
        return plan with { Apex = apex, ApexBase = origin };
    }

    private static BodyEditPlan PreviewBodyEditPlan(BodyEditor editor, BodyEditTarget request,
        ReadOnlySpan<Vector3> bodyPositions, ReadOnlySpan<Vector3> headPositions, BodyMeasurements actual,
        Vector3 headTranslation, CancellationToken token, CoreBodyEditSolution? solution = null, bool warpHead = false,
        BodyMeasurements? neckReference = null, BodyMeasurementSnapshot? measured = null)
    {
        var snapshot = measured ?? ExactBodyMeasurement.RequireAtlas().MeasureWithContours(headPositions, BodyMeasurementAtlas.HeadTopology,
            bodyPositions, BodyMeasurementAtlas.BodyTopology, token);
        if (request.Exact is { } requested)
            ExactBodyTargetSolver.ValidatePinned(requested, snapshot.Values, preview: true);

        var scene = BuildBodyDragPreviewScene(editor.Neutral, bodyPositions, warpHead ? headPositions : default,
            headTranslation.Y, headTranslation.Z);
        float seam = CheckedPreviewSeam(scene, token);
        return new(request, scene, new(snapshot.Values, null, snapshot.Contours), actual, seam,
            headPositions.ToArray(), bodyPositions.ToArray(), headTranslation, solution, neckReference);
    }

    private static float CheckedPreviewSeam(Scene scene, CancellationToken token)
    {
        float seam = WholeCharacter.SeamGapMm(scene, scene, token);
        if (seam > WholeCharacter.SeamToleranceMm)
            throw new ExactBodyCandidateRejectedException($"目标身形的头颈间隙为 {seam:0.00} mm，超过接缝校验要求。");
        return seam;
    }

    private static BodyDraft MaterializeBodyEditPlan(BodyEditor editor, BodyEditPlan plan, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        var draft = plan switch
        {
            { Neck: { } neck } => MaterializeNeckPlan(editor, plan, neck, token, progress),
            { Bicep: { } bicep } => MaterializeRebasedBicep(editor, plan, bicep, token, progress),
            { Apex: { } apex } => BuildShoulderApexDraft(editor,
                ShoulderApexBaseFor(editor, plan.Target, token, progress, plan.Solution), plan.Target,
                plan.Target.Exact!.Value.ShoulderApex, token, progress, apex),
            { Solution: { } solution } => BuildBodyDraftCore(editor, plan.Target, token, progress, solution),
            _ => BuildBodyDraft(editor, plan.Target, token, progress)
        };
        try
        {
            if (plan.Exact.Values is { } expected)
            {
                var values = draft.Exact.Values ?? throw new InvalidDataException(draft.Exact.Unavailable);
                foreach (var (name, previewCm) in expected)
                    if (!values.TryGetValue(name, out float actual) || MathF.Abs(actual - previewCm) > ExactBodyTargetSolver.ToleranceCm)
                        throw new InvalidDataException($"写入 DNA 后 {name} 与预览尺寸不一致。");
            }
            CheckBodyPlanPositions((draft.Head ?? editor.Head).ReadMeasurementMesh().Positions, plan.HeadPositions, "头部", token);
            CheckBodyPlanPositions(draft.Character!.Body.ReadMeasurementMesh().Positions, plan.BodyPositions, "身体", token);
            return draft;
        }
        catch
        {
            draft.Dispose();
            throw;
        }

    }

    private static void CheckBodyPlanPositions(ReadOnlySpan<Vector3> written, ReadOnlySpan<Vector3> predicted, string part,
        CancellationToken token)
    {
        const float toleranceCm = .001f;
        if (written.Length != predicted.Length)
            throw new InvalidDataException($"写入 DNA 后{part}顶点数量与预览不一致。");
        for (int index = 0; index < written.Length; index++)
        {
            if ((index & 2047) == 0)
                token.ThrowIfCancellationRequested();
            if (Vector3.DistanceSquared(written[index], predicted[index]) > toleranceCm * toleranceCm)
                throw new InvalidDataException($"写入 DNA 后{part}网格与预览不一致。");
        }
    }

    private static ExactBodyMeasurement.Evaluator CoreBodyEvaluator(BodyEditor editor, CancellationToken token)
    {
        if (editor.BaselineDragSource is { } source)
            return source.Evaluator(token);
        var exact = editor.ExactBaseline;
        var snapshot = exact.Values is { } values && exact.Contours is { } contours ? new BodyMeasurementSnapshot(values, contours) : null;
        return editor.ExactEvaluator ??= ExactBodyMeasurement.PrepareEvaluator(editor.Head, editor.Character.Body,
            editor.HeadTop, editor.CollarBottom, editor.Baseline, token, snapshot: snapshot);
    }

    private static CoreBodyEditSolution SolveCoreBodyEdit(BodyEditor editor, BodyEditTarget request, DnaDocument? semanticBody,
        BodyMeasurements baseline, CancellationToken token, IProgress<ImportProgress>? progress = null,
        CoreBodyEditSolution? nearby = null, ExactBodyMeasurement.Evaluator? preparedEvaluator = null)
    {
        var target = semanticBody is null ? request.Legacy : baseline;
        float acrossShoulder = request.AcrossShoulderOffset;
        if (!request.Exact.HasValue && !ExactBodyTargetSolver.SurfaceDimensions.Any(axis => target[axis] != 0))
            return new(baseline, target, acrossShoulder);

        progress?.Report(new(semanticBody is null ? 3 : 42, "求解 UE 目标尺寸"));
        using var semanticEvaluator = semanticBody is null || preparedEvaluator is not null ? null : ExactBodyMeasurement.PrepareEvaluator(editor.Head, semanticBody,
            editor.HeadTop, editor.CollarBottom, baseline, token);
        var evaluator = preparedEvaluator ?? semanticEvaluator ?? CoreBodyEvaluator(editor, token);
        if (request.Exact is { } desired)
        {
            var (minimum, maximum) = CoreDimensionBounds(baseline);
            foreach (var measure in ExactBodyTargetSolver.SurfaceDimensions)
            {
                if (desired[measure] <= 0)
                    continue;
                float original = evaluator.SurfaceBaselineCm(measure, token);
                var bounds = evaluator.SurfaceTargetBounds(measure, original, token);
                minimum = minimum.With(measure, bounds.Minimum);
                maximum = maximum.With(measure, bounds.Maximum);
                if (target[measure] == 0)
                    target = target.With(measure, original);
            }
            if (nearby is not null)
                foreach (var measure in ExactBodyTargetSolver.Measures.Concat(ExactBodyTargetSolver.SurfaceDimensions))
                    if (desired[measure] > 0 && nearby.Target[measure] > 0)
                        target = target.With(measure, nearby.Target[measure]);
            var measuredNames = ExactBodyTargetSolver.EditableMeasures.Where(measure => desired[measure] > 0)
                .Select(ExactBodyTargetSolver.Name).ToArray();
            target = semanticBody is not null && (desired with { Waist = 0, Hip = 0 }) == default
                ? ExactBodyTargetSolver.SolveCircumferences(baseline, CircumferenceAliases(desired), minimum, maximum, Measure, token)
                : ExactBodyTargetSolver.SolvePinned(target, desired, minimum, maximum, Measure, token, preferSparse: nearby is not null);
            if (desired.Shoulder > 0)
                acrossShoulder = evaluator.SolveAcrossShoulder(target, desired.Shoulder, token);

            IReadOnlyDictionary<string, float> Measure(BodyMeasurements candidate, CancellationToken cancellation) =>
                evaluator.Measure(candidate, cancellation, measuredNames);

        }

        return DescribeCoreBodySolution(evaluator, baseline, target, acrossShoulder, token);
    }

    private static CoreBodyEditSolution DescribeCoreBodySolution(ExactBodyMeasurement.Evaluator evaluator,
        BodyMeasurements baseline, BodyMeasurements target, float acrossShoulder, CancellationToken token)
    {
        var chest = evaluator.ChestWarp(target, token);
        var thigh = evaluator.ThighWarp(target, token);
        var neck = evaluator.NeckWarp(target, token);
        var calf = evaluator.CalfWarp(target, token);
        var forearm = evaluator.ForearmWarp(target, token);
        var bicep = evaluator.BicepWarp(target, token);
        var wrist = evaluator.WristWarp(target, token);
        var elbow = evaluator.ElbowWarp(target, token);
        var knee = evaluator.KneeWarp(target, token);
        var hand = evaluator.HandWarp(target, token);
        var underbust = evaluator.UnderbustWarp(target, token);
        var bustSpan = evaluator.BustSpanWarp(target, token);
        var front = evaluator.FrontInterscyeWarp(target, token);
        var solved = target with
        {
            Chest = chest.HasValue ? target.Chest : 0,
            Thigh = thigh.HasValue ? target.Thigh : 0,
            Neck = neck.HasValue ? target.Neck : 0,
            Calf = calf.HasValue ? target.Calf : 0,
            Forearm = forearm.HasValue ? target.Forearm : 0,
            Bicep = bicep.HasValue ? target.Bicep : 0,
            Wrist = wrist.HasValue ? target.Wrist : 0,
            Elbow = elbow.HasValue ? target.Elbow : 0,
            Knee = knee.HasValue ? target.Knee : 0,
            Hand = hand.HasValue ? target.Hand : 0,
            Underbust = underbust.HasValue ? target.Underbust : 0,
            BustSpan = bustSpan.HasValue ? target.BustSpan : 0,
            FrontInterscye = front.HasValue ? target.FrontInterscye : 0
        };
        return new(baseline, solved, acrossShoulder, chest, thigh, neck, calf, forearm, bicep, wrist, elbow, knee, hand,
            underbust, bustSpan, front);
    }
}
