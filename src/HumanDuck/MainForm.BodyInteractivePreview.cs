using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record BodyDragPreview(BodyEditTarget Target, Scene Neutral, BodyMeasurements Actual, ExactBodyMeasurement Exact,
        BodyMeasurements? NeckReference = null);

    private static readonly string[] BodyDragNeckNames = ExactBodyTargetSolver.NeckDimensions.Select(ExactBodyTargetSolver.Name).ToArray();

    private sealed class BodyDragSource(DnaDocument head, DnaDocument body, RawDnaMeasurementMesh headMesh, RawDnaMeasurementMesh bodyMesh,
        ExactBodyMeasurement measurements, BodyMeasurements profile,
        float headTop, float collarBottom) : IDisposable
    {
        internal DnaDocument Head { get; } = head;
        internal DnaDocument Body { get; } = body;
        internal ExactBodyMeasurement Measurements { get; } = measurements;
        internal Vector3[] HeadPoints => headMesh.Positions;
        internal Vector3[] BodyPoints => bodyMesh.Positions;
        internal RawDnaMeasurementMesh HeadMesh => headMesh;
        internal RawDnaMeasurementMesh BodyMesh => bodyMesh;
        private ExactBodyMeasurement.Evaluator? evaluator;
        internal BodyNeckToWaistField? NeckToWaist;
        internal BodyNeckBaseField? NeckBase;
        internal BodyNeckLengthFrame? NeckLength;
        internal (BodyShoulderApexFrame Frame, Vector2 Direction)? ShoulderApex;
        private float? forearmResponse;

        internal ExactBodyMeasurement.Evaluator Evaluator(CancellationToken token)
            => evaluator ??= ExactBodyMeasurement.PrepareEvaluator(Head, Body, headTop, collarBottom,
                profile, token, (headMesh, bodyMesh), new(Measurements.Values!, Measurements.Contours!));

        internal float ForearmResponse(CancellationToken token)
        {
            if (forearmResponse is { } response)
                return response;
            string name = ExactBodyTargetSolver.Name(BodyMeasure.Forearm);
            float original = Measurements.Values![name];
            var predictor = Evaluator(token);
            foreach (float probe in new[] { .25f, -.25f })
            {
                try
                {
                    var predicted = predictor.Measure(profile with { Forearm = original + probe }, token, [name]);
                    float slope = (predicted[name] - original) / probe;
                    if (!float.IsFinite(slope) || slope <= .01f)
                        continue;
                    forearmResponse = slope;
                    return slope;
                }
                catch (ExactBodyCandidateRejectedException) { }
            }
            throw new ExactBodyCandidateRejectedException("前臂围暂无法计算拖动预览。");
        }

        public void Dispose() => evaluator?.Dispose();
    }

    private static void PrepareBodyDragSource(BodyEditor editor,
        (RawDnaMeasurementMesh Head, RawDnaMeasurementMesh Body)? meshes, CancellationToken token)
    {
        if (meshes is null || CreateBodyDragSource(editor, token, meshes) is not { } source)
            return;
        try
        {
            source.Evaluator(token);
            editor.BaselineDragSource = source;
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            // A predictor is optional for editing. Report preparation failures on the validated path if needed.
            source.Dispose();
        }
    }

    private static BodyDragSource? CreateBodyDragSource(BodyEditor editor, CancellationToken token,
        (RawDnaMeasurementMesh Head, RawDnaMeasurementMesh Body)? meshes = null)
    {
        var measurements = editor.ExactBaseline;
        if (editor.Neutral.LiveFace is not { Lod: 0 } || editor.Neutral.LiveBody is not { Lod: 0 } ||
            measurements.Values is null || measurements.Contours is null)
            return null;
        var head = editor.Head;
        var body = editor.Character.Body;
        var headMesh = meshes?.Head ?? head.ReadMeasurementMesh();
        token.ThrowIfCancellationRequested();
        var bodyMesh = meshes?.Body ?? body.ReadMeasurementMesh();
        return new(head, body, headMesh, bodyMesh, measurements, editor.Baseline, editor.HeadTop, editor.CollarBottom);
    }

    private static BodyDragPreview? BuildBodyDragPreview(BodyEditor editor, BodyEditTarget request, BodyMeasure? measure,
        IReadOnlyCollection<string> visibleGuides, CancellationToken token)
    {
        var pins = request.Exact.GetValueOrDefault();
        var source = editor.BaselineDragSource ??= CreateBodyDragSource(editor, token);
        if (source is null)
            return BuildCompatibleBodyPreview(editor, request, token);

        var atlas = ExactBodyMeasurement.RequireAtlas();
        var snapshot = new BodyMeasurementSnapshot(source.Measurements.Values!, source.Measurements.Contours!);
        BodyMeasurements profile = editor.Baseline;
        float shoulder = request.AcrossShoulderOffset;
        var names = new HashSet<string>(visibleGuides, StringComparer.Ordinal);
        if (measure is { } axis)
            names.Add(ExactBodyTargetSolver.Name(axis));
        foreach (var dimension in ExactBodyTargetSolver.EditableMeasures)
            if (pins[dimension] > 0)
                names.Add(ExactBodyTargetSolver.Name(dimension));
        try
        {
            if (measure == BodyMeasure.Forearm && editor.ReleasePreview?.Plan is { Apex: not null, Solution: { } core } accepted &&
                request with { Exact = pins.With(BodyMeasure.Forearm, accepted.Target.Exact!.Value.Forearm) } == accepted.Target &&
                PreviewForearmOnApex(editor, source, accepted, core, request, names, token) is { } forearm)
                return forearm;

            foreach (var dimension in ExactBodyTargetSolver.EditableMeasures)
            {
                if (dimension == BodyMeasure.Shoulder)
                    shoulder += Delta(dimension) * 1.4f;
                else if (ExactBodyTargetSolver.Measures.Contains(dimension))
                {
                    float adjustment = pins[dimension] > 0 ? Delta(dimension) : request.Legacy[dimension] - editor.Baseline[dimension];
                    profile = profile.With(dimension, profile[dimension] + adjustment);
                }
                else if (ExactBodyTargetSolver.SurfaceDimensions.Contains(dimension) && Delta(dimension) is var delta && delta != 0)
                {
                    if (dimension == BodyMeasure.Forearm)
                        delta /= source.ForearmResponse(token);
                    profile = profile.With(dimension, snapshot.Values[ExactBodyTargetSolver.Name(dimension)] + delta);
                }
            }

            Vector3[]? bodyPositions = null, headPositions = null;
            Vector3 headTranslation = Vector3.UnitY * ((profile.Height - editor.Baseline.Height) * .01f);
            if (profile != editor.Baseline || shoulder != 0)
            {
                var evaluator = source.Evaluator(token);
                evaluator.FillCandidate(profile, shoulder, token);
                bodyPositions = evaluator.BodyCandidatePositions.ToArray();
                if (headTranslation.Y != 0 || shoulder != 0 || profile.Neck != editor.Baseline.Neck)
                    headPositions = evaluator.HeadCandidatePositions.ToArray();
            }

            // Compose pending edits relative to the same checked geometry, so repeated drags don't accumulate error.
            if (Delta(BodyMeasure.ShoulderApex) is var apexDelta && apexDelta != 0)
            {
                if (source.ShoulderApex is null)
                {
                    var points = snapshot.Contours[ExactBodyTargetSolver.Name(BodyMeasure.ShoulderApex)].Points;
                    var line = points[^1] - points[0];
                    var direction = new Vector2(line.Y, line.Z);
                    if (direction.LengthSquared() < .01f)
                        return null;
                    source.ShoulderApex = (atlas.ShoulderApexFrame(snapshot), direction * (line.Length() / direction.LengthSquared()));
                }
                var (frame, axisDirection) = source.ShoulderApex.Value;
                var offset = axisDirection * apexDelta;
                var evaluator = source.Evaluator(token);
                evaluator.FillShoulderApex(editor.Baseline, new(frame, offset), token);
                bodyPositions = AddBodyDragDelta(bodyPositions, evaluator.BodyCandidatePositions, source.BodyPoints);
            }

            BodyMeasurements? neckReference = null;
            IReadOnlyDictionary<string, float> neckValues = snapshot.Values;
            if (headTranslation.Y != 0)
            {
                // Height changes the reference for unpinned neck rows before the checked draft arrives.
                neckValues = atlas.Measure(headPositions ?? source.HeadPoints, BodyMeasurementAtlas.HeadTopology,
                    bodyPositions ?? source.BodyPoints, BodyMeasurementAtlas.BodyTopology, token, BodyDragNeckNames);
                neckReference = ExactBodyTargetSolver.ReadNeckDimensions(neckValues);
                names.UnionWith(BodyDragNeckNames);
            }
            float neckLength = Delta(BodyMeasure.NeckLength, neckValues);
            float neckToWaist = Delta(BodyMeasure.NeckToWaist, neckValues);
            bool solveLocalNeckLength = true;
            if (neckToWaist != 0)
            {
                var field = source.NeckToWaist ??= new(source.Body, snapshot, source.HeadPoints, source.BodyPoints, token);
                bool heightPinned = pins.Height > 0 || request.Legacy.Height != editor.Baseline.Height;
                solveLocalNeckLength = CanStretchTorso(field, heightPinned);
                var warp = solveLocalNeckLength ? field.CreateTorsoStretch(neckToWaist, token) :
                    field.CreateWarp(neckToWaist, heightPinned, pins.NeckLength > 0, pins.ShoulderApex > 0, pins.Neck > 0,
                        pins.NeckLength > 0 ? neckLength : null, token);
                var movedHead = new Vector3[source.HeadPoints.Length];
                var movedBody = new Vector3[source.BodyPoints.Length];
                field.Fill(warp, movedHead, movedBody);
                headPositions = AddBodyDragDelta(headPositions, movedHead, source.HeadPoints);
                bodyPositions = AddBodyDragDelta(bodyPositions, movedBody, source.BodyPoints);
                headTranslation += new Vector3(0, warp.HeadCm * .01f, warp.HeadBackCm * .01f);
            }
            if (neckLength != 0 && solveLocalNeckLength)
            {
                var moved = (Vector3[])source.HeadPoints.Clone();
                (source.NeckLength ??= atlas.NeckLengthFrame(snapshot)).Apply(moved, neckLength, token);
                headPositions = AddBodyDragDelta(headPositions, moved, source.HeadPoints);
            }
            if (Delta(BodyMeasure.NeckBase, neckValues) is var neckBase && neckBase != 0)
            {
                if (source.NeckBase is null)
                {
                    var jaw = source.Head.ReadWardrobeSkeleton().FirstOrDefault(joint => joint.Name == "FACIAL_C_Jaw");
                    if (jaw is null)
                        return null;
                    source.NeckBase = BodyNeckBaseField.Create(atlas, snapshot, source.HeadPoints, jaw.NeutralWorld[13] * 100);
                }
                float measured = snapshot.Values[ExactBodyTargetSolver.Name(BodyMeasure.NeckBase)];
                float scale = neckBase / measured;
                headPositions ??= (Vector3[])source.HeadPoints.Clone();
                for (int i = 0; i < headPositions.Length; i++)
                    headPositions[i] += source.NeckBase.Warp(source.HeadPoints[i], scale);
            }
            AddBodySemanticDragDelta(editor, request, editor.Initial, source.BodyPoints, ref bodyPositions, token);
            if (bodyPositions is null && headPositions is null)
                return new(request, editor.Neutral, editor.Baseline, source.Measurements);
            var measurements = MeasureBodyDrag(atlas, source.Measurements, headPositions ?? source.HeadPoints,
                bodyPositions ?? source.BodyPoints, names, token);
            var scene = BuildBodyDragPreviewScene(editor.Neutral, bodyPositions, headPositions, headTranslation.Y,
                headTranslation.Z);
            return new(request, scene, profile, measurements, neckReference);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            // A temporary pose can be unavailable near a limit. Keep the last render until a usable preview is found.
            return null;
        }

        float Delta(BodyMeasure dimension, IReadOnlyDictionary<string, float>? values = null)
        {
            float target = pins[dimension];
            if (target <= 0)
                return 0;
            float delta = target - (values ?? snapshot.Values)[ExactBodyTargetSolver.Name(dimension)];
            return MathF.Abs(delta) < .001f ? 0 : delta;
        }
    }

    private static BodyDragPreview? PreviewForearmOnApex(BodyEditor editor, BodyDragSource source, BodyEditPlan accepted,
        CoreBodyEditSolution core, BodyEditTarget request, IReadOnlyCollection<string> names, CancellationToken token)
    {
        string forearm = ExactBodyTargetSolver.Name(BodyMeasure.Forearm);
        float measured = accepted.Exact.Values![forearm];
        float original = source.Measurements.Values![forearm];
        float oldRaw = core.Target.Forearm > 0 ? core.Target.Forearm : original;
        float newRaw = oldRaw + (request.Exact!.Value.Forearm - measured) / source.ForearmResponse(token);
        if (newRaw <= 0)
            return null;
        var evaluator = source.Evaluator(token);
        var body = (Vector3[])accepted.BodyPositions.Clone();
        if (core.Forearm.HasValue)
        {
            evaluator.FillCandidate(editor.Baseline with { Forearm = oldRaw }, 0, token);
            var oldForearm = evaluator.BodyCandidatePositions;
            for (int index = 0; index < body.Length; index++)
                body[index] -= oldForearm[index] - source.BodyPoints[index];
        }
        evaluator.FillCandidate(editor.Baseline with { Forearm = newRaw }, 0, token);
        AddBodyDragDelta(body, evaluator.BodyCandidatePositions, source.BodyPoints);
        var exact = MeasureBodyDrag(ExactBodyMeasurement.RequireAtlas(), accepted.Exact, accepted.HeadPositions, body, names, token);
        ReadOnlySpan<Vector3> head = core.AcrossShoulder != 0 || core.Neck.HasValue ? accepted.HeadPositions : default;
        var scene = BuildBodyDragPreviewScene(editor.Neutral, body, head, accepted.HeadTranslation.Y, accepted.HeadTranslation.Z);
        return new(request, scene, accepted.Actual.With(BodyMeasure.Forearm, newRaw), exact, accepted.NeckReference);
    }

    private static ExactBodyMeasurement MeasureBodyDrag(BodyMeasurementAtlas atlas, ExactBodyMeasurement baseline,
        Vector3[] head, Vector3[] body, IReadOnlyCollection<string> names, CancellationToken token)
    {
        if (names.Count == 0)
            return baseline;
        var result = atlas.MeasureWithContours(head, BodyMeasurementAtlas.HeadTopology, body,
            BodyMeasurementAtlas.BodyTopology, token, names);
        var values = new Dictionary<string, float>(baseline.Values!, StringComparer.Ordinal);
        foreach (var item in result.Values)
            values[item.Key] = item.Value;
        var contours = new Dictionary<string, BodyMeasurementContour>(baseline.Contours!, StringComparer.Ordinal);
        foreach (var item in result.Contours)
            contours[item.Key] = item.Value;
        return new(values, null, contours);
    }

    private static Vector3[] AddBodyDragDelta(Vector3[]? current, ReadOnlySpan<Vector3> moved, ReadOnlySpan<Vector3> basis)
    {
        if (current is null)
            return moved.ToArray();
        for (int i = 0; i < current.Length; i++)
            current[i] += moved[i] - basis[i];
        return current;
    }

    private static BodyDragPreview? BuildCompatibleBodyPreview(BodyEditor editor, BodyEditTarget request, CancellationToken token)
    {
        if (request.Exact.HasValue || request.HasSemanticChange || request.AcrossShoulderOffset != 0 ||
            editor.Neutral.LiveFace is not { Lod: 0 } || editor.Neutral.LiveBody is not { Lod: 0 })
            return null;
        try
        {
            var (_, positions) = PredictCompatibleBody(editor, request, token);
            float rise = (request.Legacy.Height - editor.Baseline.Height) * .01f;
            var scene = BuildBodyDragPreviewScene(editor.Neutral, positions, headRiseMeters: rise);
            return new(request, scene, request.Legacy, editor.ExactBaseline);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static (CompatibleBodyPreviewBasis Basis, Vector3[] Positions) PredictCompatibleBody(BodyEditor editor,
        BodyEditTarget request, CancellationToken token)
    {
        var basis = editor.CompatibleBodyPreview;
        if (basis is null)
        {
            var head = editor.Head.ReadMeasurementMesh();
            var body = editor.Character.Body.ReadMeasurementMesh();
            basis = new(head, body.Positions.Length, editor.Character.Body.CreateBodyWarpPredictor(editor.HeadTop,
                editor.CollarBottom, body.Positions.Length, token));
            editor.CompatibleBodyPreview = basis;
        }
        var positions = new Vector3[basis.VertexCount];
        basis.Predictor.Fill(request.Legacy, positions, token);
        return (basis, positions);
    }

    private sealed record CompatibleBodyPreviewBasis(RawDnaMeasurementMesh Head, int VertexCount, DnaDocument.BodyWarpPredictor Predictor);

    private static Scene BuildBodyDragPreviewScene(Scene baseline, ReadOnlySpan<Vector3> bodyPositions,
        ReadOnlySpan<Vector3> headPositions = default, float headRiseMeters = 0, float headBackMeters = 0)
    {
        var vertices = (Vertex[])baseline.Vertices.Clone();
        var headTranslation = new Vector3(0, headRiseMeters, headBackMeters);
        var face = Warp(baseline.LiveFace, headPositions, "head_lod0_mesh", headTranslation);
        var body = Warp(baseline.LiveBody, bodyPositions, "body_lod0_mesh", Vector3.Zero);
        if (headTranslation != Vector3.Zero && face is not null && body is not null)
            for (int i = face.VertexStart + face.Indices.Length; i < body.VertexStart; i++)
                vertices[i] = vertices[i] with { Position = vertices[i].Position + headTranslation };
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var vertex in vertices)
        {
            minimum = Vector3.Min(minimum, vertex.Position);
            maximum = Vector3.Max(maximum, vertex.Position);
        }
        return baseline with { Vertices = vertices, LiveFace = face, LiveBody = body, Minimum = minimum, Maximum = maximum };

        LiveVertexLayout? Warp(LiveVertexLayout? layout, ReadOnlySpan<Vector3> points, string mesh, Vector3 translation)
        {
            if (layout is not { Lod: 0 } || points.IsEmpty && translation == Vector3.Zero)
                return layout;
            var rest = (Vector3[])layout.Rest.Clone();
            var normals = (Vector3[])layout.Normals.Clone();
            bool changed = false;
            for (int i = 0; i < rest.Length; i++)
            {
                var raw = layout.Indices[i];
                var movement = translation;
                if (raw.Mesh == 0 && raw.Position < points.Length)
                {
                    var point = points[(int)raw.Position];
                    var offset = new Vector3(-point.X, point.Y, point.Z) * .01f - rest[i];
                    movement = offset.LengthSquared() > 1e-12f ? offset : Vector3.Zero;
                }
                if (movement == Vector3.Zero)
                    continue;
                changed = true;
                rest[i] += movement;
                int vertex = layout.VertexStart + i;
                vertices[vertex] = vertices[vertex] with { Position = vertices[vertex].Position + movement };
            }
            if (!changed)
                return layout;

            // Blend the change in geometric normals into the existing smoothed/UV-split normals.
            if (!points.IsEmpty && baseline.Parts.FirstOrDefault(part => part.Node == mesh) is { } skin)
            {
                var before = new Vector3[points.Length];
                var after = new Vector3[points.Length];
                for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i += 3)
                {
                    int a = (int)baseline.Indices[i], b = (int)baseline.Indices[i + 1], c = (int)baseline.Indices[i + 2];
                    var normalBefore = Vector3.Cross(baseline.Vertices[b].Position - baseline.Vertices[a].Position,
                        baseline.Vertices[c].Position - baseline.Vertices[a].Position);
                    var normalAfter = Vector3.Cross(vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position);
                    Add(a, normalBefore, normalAfter);
                    Add(b, normalBefore, normalAfter);
                    Add(c, normalBefore, normalAfter);
                }
                for (int i = 0; i < normals.Length; i++)
                {
                    var raw = layout.Indices[i];
                    if (raw.Mesh != 0 || raw.Position >= before.Length)
                        continue;
                    int index = (int)raw.Position;
                    if (before[index] == after[index] || before[index].LengthSquared() < 1e-16f || after[index].LengthSquared() < 1e-16f)
                        continue;
                    var difference = Vector3.Normalize(after[index]) - Vector3.Normalize(before[index]);
                    var normal = normals[i] + difference;
                    if (normal.LengthSquared() < 1e-12f)
                        continue;
                    normals[i] = Vector3.Normalize(normal);
                    int vertex = layout.VertexStart + i;
                    vertices[vertex] = vertices[vertex] with { Normal = normals[i] };
                }

                void Add(int vertex, Vector3 oldNormal, Vector3 newNormal)
                {
                    int index = (int)layout.Indices[vertex - layout.VertexStart].Position;
                    before[index] += oldNormal;
                    after[index] += newNormal;
                }
            }
            return layout with { Rest = rest, Normals = normals };
        }
    }
}
