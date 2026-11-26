using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed class NeckDraftBase(BodyEditTarget target, BodyDraft? draft) : IDisposable
    {
        internal BodyEditTarget Target { get; } = target;
        internal BodyDraft? Draft { get; } = draft;
        public void Dispose() => Draft?.Dispose();
    }

    private static bool HasNeckTargets(BodyMeasurements target) =>
        target.NeckToWaist > 0 || target.NeckBase > 0 || target.NeckLength > 0;

    private static bool CanStretchTorso(BodyNeckToWaistField field, bool heightPinned) =>
        field.SupportsTorsoStretch && !heightPinned;

    private const int NeckPinCorrectionLimit = 6;

    private static BodyReleasePreview? PrepareNeckReleasePreview(BodyEditor editor, BodyEditTarget request,
        BodyMeasurements desired, CancellationToken token) => PrepareNeckReleasePreview(editor, request, desired, null, token);

    private static BodyReleasePreview? PrepareNeckReleasePreview(BodyEditor editor, BodyEditTarget request,
        BodyMeasurements desired, BodyEditPlan? prior, CancellationToken token)
    {
        bool heightPinned = desired.Height > 0 || request.Legacy.Height != editor.Baseline.Height;
        bool mayCompensate = desired.Height > 0 && desired.NeckToWaist > 0 && request.Legacy.Height == editor.Baseline.Height;
        if (!mayCompensate)
            return PrepareNeckPlan(editor, request, desired, prior, heightPinned, null, token);

        var priorNeck = prior?.Neck;
        if (priorNeck?.Edit.Waist is { IsTorsoStretch: true })
            return PrepareNeckPlan(editor, request, desired, prior, heightPinned, priorNeck.Base.Exact.Values!["Height"], token);

        try
        {
            return PrepareNeckPlan(editor, request, desired, prior, heightPinned, null, token);
        }
        catch (ExactBodyCandidateRejectedException)
        {
            // Redo or a direct two-target edit can arrive without a previous broad plan.
            // Reuse its underlying height if possible, then solve against the final height.
            var unpinned = desired with { Height = 0 };
            var broad = PrepareNeckPlan(editor, request with { Exact = unpinned }, unpinned, prior,
                heightPinned: false, compensatedBaseHeight: null, token);
            if (broad?.Plan?.Neck is not { Edit.Waist.IsTorsoStretch: true } neck)
                throw;
            return PrepareNeckPlan(editor, request, desired, broad.Plan, heightPinned, neck.Base.Exact.Values!["Height"], token);
        }
    }

    private static BodyReleasePreview? PrepareNeckPlan(BodyEditor editor, BodyEditTarget request, BodyMeasurements desired,
        BodyEditPlan? prior, bool heightPinned, float? compensatedBaseHeight, CancellationToken token)
    {
        var basePins = WithoutNeckTargets(desired);
        var correctedPins = basePins;
        var atlas = ExactBodyMeasurement.RequireAtlas();
        bool compensateHeight = false;
        if (compensatedBaseHeight is { } baseHeight && prior?.Exact.Values is { } priorSizes)
        {
            float initialHeight = baseHeight + desired.Height - priorSizes["Height"];
            compensateHeight = initialHeight > 0 && float.IsFinite(initialHeight);
            if (compensateHeight)
                correctedPins = correctedPins with { Height = initialHeight };
        }
        BodyMeasurements? reference = null;
        var previousBase = prior?.Neck?.Base;
        for (int attempt = 0; ; attempt++)
        {
            var baseRequest = request with { Exact = correctedPins == default ? null : correctedPins };
            var seed = previousBase is null ? null : new BodyReleasePreview(previousBase.Target, previousBase.Neutral,
                previousBase.Actual, previousBase.Exact, previousBase);
            var source = correctedPins == basePins ? PrepareNeckPreviewBase(editor, baseRequest, seed, token) :
                PrepareBodyEditPlan(editor, baseRequest, token, seed);
            if (source is null)
                return null;
            previousBase = source;

            var snapshot = new BodyMeasurementSnapshot(source.Exact.Values!, source.Exact.Contours!);
            reference ??= ExactBodyTargetSolver.ReadNeckDimensions(snapshot.Values);
            var edit = PlanNeckEdit(atlas, editor.Head, editor.Character.Body, source.HeadPositions, source.BodyPositions,
                snapshot, desired, heightPinned && !compensateHeight, token,
                source.HeadTranslation, source.Neutral);
            var nextPins = CorrectBodyPins(correctedPins, basePins, edit.Measurements);
            if (compensateHeight)
            {
                float heightError = desired.Height - edit.Measurements["Height"];
                if (MathF.Abs(heightError) > .003f)
                    nextPins = nextPins with { Height = correctedPins.Height + heightError };
            }
            if (attempt >= NeckPinCorrectionLimit || nextPins == correctedPins)
            {
                var translation = source.HeadTranslation;
                if (edit.Waist is { } waist)
                    translation += .01f * new Vector3(0, waist.HeadCm, waist.HeadBackCm);
                var preview = PreviewBodyEditPlan(editor, request, edit.BodyPositions, edit.HeadPositions, source.Actual,
                    translation, token, warpHead: true, neckReference: reference, measured: edit.Snapshot) with { Neck = new(source, edit) };
                return new(request, preview.Neutral, preview.Actual, preview.Exact, preview, reference);
            }
            correctedPins = nextPins;
        }
    }

    private static BodyEditPlan? PrepareNeckPreviewBase(BodyEditor editor, BodyEditTarget request, BodyReleasePreview? seed,
        CancellationToken token)
    {
        if (editor.NeckPreviewBase?.Target == request)
            return editor.NeckPreviewBase;
        var accepted = editor.ReleasePreview?.Plan;
        var source = accepted?.Target == request ? accepted :
            !editor.ChangesShape(request) && editor.BaselineDragSource is { } baseline
                ? new(request, editor.Neutral, editor.ExactBaseline, editor.Baseline, 0, baseline.HeadPoints, baseline.BodyPoints, Vector3.Zero)
                : PrepareBodyEditPlan(editor, request, token, seed);
        editor.NeckPreviewBase = source;
        return source;
    }

    private static BodyMeasurements WithoutNeckTargets(BodyMeasurements values) =>
        values with { NeckToWaist = 0, NeckBase = 0, NeckLength = 0 };

    private static BodyDraft BuildNeckDraft(BodyEditor editor, BodyEditTarget request, BodyMeasurements desired,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        var basePins = WithoutNeckTargets(desired);
        var baseRequest = request with { Exact = basePins == default ? null : basePins };
        var baseSource = editor.NeckSource;
        if (baseSource is null || baseSource.Target != baseRequest)
        {
            var baseDraft = editor.ChangesShape(baseRequest) ? BuildBodyDraftWithoutNeck(editor, baseRequest, token,
                new BodyEditProgress(progress, 0, 52, "准备其他已固定尺寸")) : null;
            baseSource?.Dispose();
            editor.NeckSource = baseSource = new(baseRequest, baseDraft);
        }

        var atlas = ExactBodyMeasurement.RequireAtlas();
        var originalDraft = baseSource.Draft;
        var reference = originalDraft?.NeckReference ?? ExactBodyTargetSolver.ReadNeckDimensions(editor.ExactBaseline.Values);
        var correctedPins = basePins;
        BodyDraft? correctedDraft = null;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var draft = correctedDraft ?? originalDraft;
                var head = draft?.Head ?? editor.Head;
                var body = draft?.Character?.Body ?? editor.Character.Body;
                progress.Report(new(56, "求解颈部和上躯干尺寸"));
                var headPositions = head.ReadMeasurementMesh().Positions;
                var bodyPositions = body.ReadMeasurementMesh().Positions;
                var snapshot = ReadNeckSnapshot(atlas, headPositions, bodyPositions, token);
                var plan = PlanNeckEdit(atlas, head, body, headPositions, bodyPositions, snapshot, desired,
                    desired.Height > 0 || request.Legacy.Height != editor.Baseline.Height, token);
                var nextPins = CorrectBodyPins(correctedPins, basePins, plan.Measurements);
                if (attempt >= NeckPinCorrectionLimit || nextPins == correctedPins)
                {
                    ExactBodyTargetSolver.ValidatePinned(desired, plan.Measurements);
                    return WriteNeckDraft(editor, request, draft, head, body, plan, reference,
                        originalDraft?.ShoulderApexReference, token, progress);
                }
                correctedDraft?.Dispose();
                correctedDraft = null;
                correctedPins = nextPins;
                correctedDraft = BuildBodyDraftWithoutNeck(editor, baseRequest with { Exact = correctedPins }, token,
                    new BodyEditProgress(progress, 57, 69, "校正仍固定的身体尺寸"));
            }
        }
        finally { correctedDraft?.Dispose(); }
    }

    private static BodyMeasurements CorrectBodyPins(BodyMeasurements current, BodyMeasurements desired,
        IReadOnlyDictionary<string, float> measurements)
    {
        foreach (var measure in ExactBodyTargetSolver.EditableMeasures)
        {
            if (measure == BodyMeasure.Height || desired[measure] <= 0)
                continue;
            float error = desired[measure] - measurements[ExactBodyTargetSolver.Name(measure)];
            if (MathF.Abs(error) > .015f)
                current = current.With(measure, current[measure] + error);
        }
        return current;
    }

    private sealed record PreparedNeckEdit(BodyEditPlan Base, NeckEditPlan Edit);

    private sealed record NeckEditPlan(BodyNeckToWaistWarp? Waist, (BodyNeckBaseField Field, float Scale)? Circumference,
        (BodyNeckLengthFrame Frame, float OffsetCm)? Length, BodyMeasurementSnapshot Snapshot,
        Vector3[] HeadPositions, Vector3[] BodyPositions)
    {
        internal IReadOnlyDictionary<string, float> Measurements => Snapshot.Values;
    }

    private static BodyDraft MaterializeNeckPlan(BodyEditor editor, BodyEditPlan plan, PreparedNeckEdit neck,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        using var source = editor.ChangesShape(neck.Base.Target)
            ? MaterializeBodyEditPlan(editor, neck.Base, token, new BodyEditProgress(progress, 0, 65, "准备已复测的固定尺寸"))
            : null;
        var head = source?.Head ?? editor.Head;
        var body = source?.Character?.Body ?? editor.Character.Body;
        return WriteNeckDraft(editor, plan.Target, source, head, body, neck.Edit, plan.NeckReference.GetValueOrDefault(),
            source?.ShoulderApexReference, token, progress);
    }

    private static BodyMeasurementSnapshot ReadNeckSnapshot(BodyMeasurementAtlas atlas, Vector3[] head, Vector3[] body,
        CancellationToken token) => atlas.MeasureWithContours(head, BodyMeasurementAtlas.HeadTopology,
        body, BodyMeasurementAtlas.BodyTopology, token);

    private static NeckEditPlan PlanNeckEdit(BodyMeasurementAtlas atlas, DnaDocument head, DnaDocument body,
        Vector3[] headPositions, Vector3[] bodyPositions, BodyMeasurementSnapshot snapshot,
        BodyMeasurements desired, bool heightPinned, CancellationToken token, Vector3 baseHeadTranslation = default,
        Scene? lod0 = null)
    {
        BodyNeckToWaistWarp? waist = null;
        (BodyNeckBaseField Field, float Scale)? circumference = null;
        (BodyNeckLengthFrame Frame, float OffsetCm)? length = null;
        const float epsilon = .001f;
        if (desired.NeckToWaist > 0 && MathF.Abs(Delta(BodyMeasure.NeckToWaist)) > epsilon)
        {
            var basis = body.ReadNeckToWaistBasis(bodyPositions.Length, token);
            if (baseHeadTranslation != Vector3.Zero)
            {
                // Non-neck size edits retain the shared collar shape and raise it with the head at every LOD.
                Vector3 rawShift = 100 * new Vector3(-baseHeadTranslation.X, baseHeadTranslation.Y, baseHeadTranslation.Z);
                for (int index = 0; index < basis.Collar.Length; index++)
                    basis.Collar[index] += rawShift;
            }
            var field = new BodyNeckToWaistField(basis, snapshot, headPositions, bodyPositions);
            float delta = Delta(BodyMeasure.NeckToWaist);
            // The broad torso warp carries the whole neck together. An explicit neck-length target is
            // then solved with its own local field below, so adding the pin cannot switch the torso warp.
            var warp = CanStretchTorso(field, heightPinned) ? field.CreateTorsoStretch(delta, token) :
                field.CreateWarp(delta, heightPinned, neckLengthPinned: desired.NeckLength > 0,
                    shoulderApexPinned: desired.ShoulderApex > 0, neckPinned: desired.Neck > 0,
                    neckLengthDeltaCm: desired.NeckLength > 0 ? Delta(BodyMeasure.NeckLength) : null, token: token);
            var movedHead = new Vector3[headPositions.Length];
            var movedBody = new Vector3[bodyPositions.Length];
            field.Fill(warp, movedHead, movedBody);
            if (lod0 is not null)
            {
                float strain = warp.IsTorsoStretch ? 3 : .85f;
                CheckNeckPreviewTriangles(lod0, "head_lod0_mesh", lod0.LiveFace!, headPositions, movedHead, token, .15f, 4, maxEdgeStrain: strain);
                CheckNeckPreviewTriangles(lod0, "body_lod0_mesh", lod0.LiveBody!, bodyPositions, movedBody, token, .15f, 4, maxEdgeStrain: strain);
            }
            headPositions = movedHead;
            bodyPositions = movedBody;
            waist = warp;
            snapshot = Measure();
        }
        if (desired.NeckBase > 0 && MathF.Abs(Delta(BodyMeasure.NeckBase)) > epsilon)
        {
            var jaw = head.ReadWardrobeSkeleton().FirstOrDefault(joint => joint.Name == "FACIAL_C_Jaw") ??
                throw new InvalidDataException("颈根围需要可识别的下颌绑定。");
            var input = headPositions;
            var jawWorld = new Vector3(jaw.NeutralWorld[12], jaw.NeutralWorld[13], jaw.NeutralWorld[14]) + baseHeadTranslation;
            var jawRaw = 100 * new Vector3(-jawWorld.X, jawWorld.Y, jawWorld.Z);
            float jawY = jawRaw.Y + (waist?.HeadMovement(jawRaw).Y ?? 0);
            var field = BodyNeckBaseField.Create(atlas, snapshot, input, jawY);
            string name = ExactBodyTargetSolver.Name(BodyMeasure.NeckBase);
            float circumferenceCm = snapshot.Values[name];
            headPositions = new Vector3[input.Length];
            var radial = new Vector3[input.Length];
            for (int vertex = 0; vertex < input.Length; vertex++)
            {
                if ((vertex & 2047) == 0)
                    token.ThrowIfCancellationRequested();
                radial[vertex] = field.Warp(input[vertex], 1);
            }
            float scale = ExactBodyTargetSolver.SolveLocalOffset(BodyMeasure.NeckBase, desired.NeckBase, circumferenceCm,
                offset => MeasureCircumference(offset / circumferenceCm), token, precisionCm: epsilon) / circumferenceCm;
            _ = MeasureCircumference(scale);
            snapshot = Measure();
            circumference = (field, scale);

            float MeasureCircumference(float candidate)
            {
                if (candidate <= -1)
                    throw new ExactBodyCandidateRejectedException("颈根围收缩会使截面半径失效。");
                for (int vertex = 0; vertex < input.Length; vertex++)
                    headPositions[vertex] = input[vertex] + candidate * radial[vertex];
                if (lod0 is not null)
                    CheckNeckPreviewTriangles(lod0, "head_lod0_mesh", lod0.LiveFace!, input, headPositions, token,
                        .60f, 1.50f, maxGradient: .55f);
                return atlas.Measure(headPositions, BodyMeasurementAtlas.HeadTopology, bodyPositions,
                    BodyMeasurementAtlas.BodyTopology, token, [name])[name];
            }
        }
        if (desired.NeckLength > 0 && MathF.Abs(Delta(BodyMeasure.NeckLength)) > epsilon)
        {
            var frame = atlas.NeckLengthFrame(snapshot);
            float offset = Delta(BodyMeasure.NeckLength);
            var input = headPositions;
            headPositions = (Vector3[])input.Clone();
            frame.Apply(headPositions, offset, token);
            if (lod0 is not null)
                CheckNeckPreviewTriangles(lod0, "head_lod0_mesh", lod0.LiveFace!, input, headPositions, token, .45f, 1.70f);
            length = (frame, offset);
            snapshot = Measure();
        }
        return new(waist, circumference, length, snapshot, headPositions, bodyPositions);

        BodyMeasurementSnapshot Measure() => ReadNeckSnapshot(atlas, headPositions, bodyPositions, token);

        float Delta(BodyMeasure measure) => desired[measure] - snapshot.Values[ExactBodyTargetSolver.Name(measure)];
    }

    private static void CheckNeckPreviewTriangles(Scene scene, string mesh, LiveVertexLayout layout,
        Vector3[] before, Vector3[] after, CancellationToken token, float minArea, float maxArea,
        float? maxEdgeStrain = null, float? maxGradient = null,
        string rejection = "颈部预览会拉坏网格，请减小调整幅度。")
    {
        var skin = scene.Parts.Single(part => part.Node == mesh);
        float minAreaSquared = minArea * minArea, maxAreaSquared = maxArea * maxArea;
        for (int index = skin.FirstIndex; index < skin.FirstIndex + skin.IndexCount; index += 3)
        {
            if ((index & 2047) == 0)
                token.ThrowIfCancellationRequested();
            int a = RawIndex(index), b = RawIndex(index + 1), c = RawIndex(index + 2);
            Vector3 first = before[b] - before[a], second = before[c] - before[a];
            Vector3 firstChange = (after[b] - before[b]) - (after[a] - before[a]);
            Vector3 secondChange = (after[c] - before[c]) - (after[a] - before[a]);
            if (firstChange == Vector3.Zero && secondChange == Vector3.Zero)
                continue;
            Vector3 originalNormal = Vector3.Cross(first, second);
            Vector3 normal = Vector3.Cross(first + firstChange, second + secondChange);
            float originalArea = originalNormal.LengthSquared(), area = normal.LengthSquared();
            if (originalArea > 1e-10f && !(Vector3.Dot(originalNormal, normal) > 0 &&
                area >= originalArea * minAreaSquared && area <= originalArea * maxAreaSquared))
                Reject();
            if (maxEdgeStrain is { } strain)
            {
                CheckEdge(first, firstChange, strain);
                CheckEdge(second, secondChange, strain);
                CheckEdge(second - first, secondChange - firstChange, strain);
            }
            if (maxGradient is { } gradient && originalArea > 1e-10f)
            {
                float variation = second.LengthSquared() * firstChange.LengthSquared() + first.LengthSquared() * secondChange.LengthSquared() -
                    2 * Vector3.Dot(first, second) * Vector3.Dot(firstChange, secondChange);
                if (!(variation <= originalArea * gradient * gradient))
                    Reject();
            }
        }

        int RawIndex(int index)
        {
            var entry = layout.Indices[checked((int)scene.Indices[index] - layout.VertexStart)];
            return entry.Mesh == 0 && entry.Position < before.Length ? (int)entry.Position :
                throw new InvalidDataException("颈部预览的测量顶点与视口网格不一致。");
        }

        void CheckEdge(Vector3 original, Vector3 movement, float limit)
        {
            if (!(movement.LengthSquared() <= limit * limit * original.LengthSquared() + 1e-10f))
                Reject();
        }

        void Reject() => throw new ExactBodyCandidateRejectedException(rejection);
    }

    private static BodyDraft WriteNeckDraft(BodyEditor editor, BodyEditTarget request, BodyDraft? source, DnaDocument head,
        DnaDocument body, NeckEditPlan plan, BodyMeasurements reference, float? shoulderReference, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        DnaDocument? outputHead = null, outputBody = null;
        var scratchFiles = new List<string>();
        try
        {
            if (plan.Waist is { } waist)
            {
                outputBody = body.WriteNeckToWaistDna(head, Scratch(), waist, token,
                    new BodyEditProgress(progress, 70, 77, "写入四级身体"));
                outputHead = head.WriteNeckToWaistDna(body, Scratch(), waist, token,
                    new BodyEditProgress(progress, 77, 84, "写入八级头部"));
            }
            if (plan.Circumference is { } circumference)
            {
                var edited = (outputHead ?? head).EditNeckBase(Scratch(), circumference.Field,
                    circumference.Scale, token, new BodyEditProgress(progress, 84, 87, "写入颈根围"));
                outputHead?.Dispose();
                outputHead = edited;
            }
            if (plan.Length is { } length)
            {
                var edited = (outputHead ?? head).EditNeckLength(Scratch(), length.Frame, length.OffsetCm, token,
                    new BodyEditProgress(progress, 87, 89, "写入颈长"));
                outputHead?.Dispose();
                outputHead = edited;
            }
            if (outputHead is null && source?.Head is not null)
                outputHead = head.CopyHead(Scratch(), token);
            outputBody ??= body.CopyBody(Scratch(), token);
            var result = FinishBodyDraft(editor, request, outputBody, outputHead, source?.Solved ?? editor.Baseline,
                source?.AcrossShoulderOffset ?? 0, token, progress, shoulderReference: shoulderReference, neckReference: reference);
            if (outputHead is not null)
                scratchFiles.Remove(outputHead.Source);
            scratchFiles.Remove(outputBody.Source);
            outputBody = outputHead = null;
            return result;
        }
        finally
        {
            outputHead?.Dispose();
            outputBody?.Dispose();
            foreach (string scratch in scratchFiles)
                DnaDocument.DeleteScratch(scratch);
        }

        string Scratch()
        {
            string path = CreateFitScratch();
            scratchFiles.Add(path);
            return path;
        }
    }
}
