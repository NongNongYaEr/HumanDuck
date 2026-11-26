using System.Numerics;
using System.Runtime.ExceptionServices;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly BodyParametersPanel bodyParameters;
    private BodyEditor? bodyEditor;
    private CancellationTokenSource? bodyPreviewCancellation;
    private Task? bodyPreviewTask;
    private long bodyPreviewRequest;
    private bool bodyPreviewIsInteractive;

    private enum BodySemanticAxis { TypeTendency, Muscularity, Fat }

    private readonly record struct BodyEditAxis(BodyMeasure? Measure, BodySemanticAxis? Semantic = null, bool Legacy = false)
    {
        internal float Value(BodyEditTarget target) => Semantic switch
        {
            BodySemanticAxis.TypeTendency => target.TypeTendency,
            BodySemanticAxis.Muscularity => target.Muscularity,
            BodySemanticAxis.Fat => target.Fat,
            _ => Legacy ? target.Legacy[Measure!.Value] : target.Exact.GetValueOrDefault()[Measure!.Value]
        };

        internal BodyEditTarget With(BodyEditTarget target, float amount) => Semantic switch
        {
            BodySemanticAxis.TypeTendency => target with { TypeTendency = amount },
            BodySemanticAxis.Muscularity => target with { Muscularity = amount },
            BodySemanticAxis.Fat => target with { Fat = amount },
            _ => Legacy ? target with { Legacy = target.Legacy.With(Measure!.Value, amount) } :
                target with { Exact = target.Exact.GetValueOrDefault().With(Measure!.Value, amount) }
        };
    }

    // Exact contains targets for pinned rows. A zero entry leaves that measurement free.
    private readonly record struct BodyEditTarget(BodyMeasurements Legacy, BodyMeasurements? Exact = null,
        float AcrossShoulderOffset = 0, float TypeTendency = 0, float Muscularity = 0, float Fat = 0)
    {
        internal bool HasSemanticChange => TypeTendency != 0 || Muscularity != 0 || Fat != 0;
    }

    private sealed class BodyEditor(DnaDocument head, WholeCharacter character, Scene neutralHead, Scene neutral, Scene previousScene,
        Camera previousCamera, float headTop, float collarBottom, BodyMeasurements baseline,
        ExactBodyMeasurement exactBaseline) : IDisposable
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter Character { get; } = character;
        internal Scene NeutralHead { get; } = neutralHead;
        internal Scene Neutral { get; } = neutral;
        internal Scene PreviousScene { get; } = previousScene;
        internal Camera PreviousCamera { get; } = previousCamera;
        internal float HeadTop { get; } = headTop;
        internal float CollarBottom { get; } = collarBottom;
        internal BodyMeasurements Baseline { get; } = baseline;
        internal ExactBodyMeasurement ExactBaseline { get; } = exactBaseline;
        internal BodyEditTarget Initial { get; } = new(baseline);
        internal BodyEditTarget Target = new(baseline);
        internal BodyEditTarget PreviewedTarget = new(baseline);
        internal BodyEditTarget? ExactGestureStart;
        internal long GestureSequence;
        internal BodyMeasure? ExactGestureMeasure;
        internal BodyEditAxis? GestureAxis;
        internal BodySemanticDragBasis? SemanticDragBasis;
        internal SemanticBodyPlanBasis? SemanticPlanBasis;
        internal BicepPlanBasis? BicepBasis;
        internal BodyDragSource? BaselineDragSource;
        internal CompatibleBodyPreviewBasis? CompatibleBodyPreview;
        internal BodyMeasurements? FrozenNeckReference;
        internal ExactBodyMeasurement.Evaluator? ExactEvaluator;
        internal readonly BodyApexWarmup ApexWarmup = new();
        internal ShoulderApexBase? ShoulderApex;
        internal NeckDraftBase? NeckSource;
        internal BodyEditPlan? NeckPreviewBase;
        internal BodyReleasePreview? ReleasePreview;
        internal BodyReleasePreview? GestureCheckedPreview;
        internal BodyReleasePreview? GesturePresentedPreview;
        internal BodyEditTarget? GestureCheckedRequest;
        internal (BodyEditTarget Start, BodyEditTarget Requested, BodyEditAxis Axis, BodyReleasePreview? Fallback)? CheckedBodyRelease;
        internal (BodyEditAxis Axis, BodyEditTarget Requested)? UnmetBodyRequest;
        internal BodyDragPreview? InteractivePreview;
        internal Scene? InteractiveScene;
        internal long InteractiveSceneSequence;
        internal bool InteractiveSceneIsDrag;
        internal readonly Stack<BodyEditTarget> Undo = new(), Redo = new();
        internal bool Compare;
        internal ExactBodyMeasurement VisibleMeasurement = exactBaseline;
        internal ViewportGuideSegment[]? VisibleGuides;
        internal bool Presenting, RedrawAfterPresent;
        internal bool HasShapeChange => ChangesShape(Target);

        internal bool ChangesShape(BodyEditTarget target) => target.Legacy != Baseline || target.AcrossShoulderOffset != 0 ||
            target.HasSemanticChange ||
            (target.Exact is { } pins && ExactBaseline.Values is { } values && ExactBodyTargetSolver.EditableMeasures.Any(measure =>
                pins[measure] > 0 && values.TryGetValue(ExactBodyTargetSolver.Name(measure), out float value) && pins[measure] != value));

        public void Dispose()
        {
            ApexWarmup.Dispose();
            BaselineDragSource?.Dispose();
            SemanticPlanBasis?.Dispose();
            BicepBasis?.Dispose();
            CompatibleBodyPreview?.Predictor.Dispose();
            NeckSource?.Dispose();
            ShoulderApex?.Dispose();
            ExactEvaluator?.Dispose();
        }
    }

    private sealed record BodyReleasePreview(BodyEditTarget Target, Scene Neutral, BodyMeasurements Actual,
        ExactBodyMeasurement Exact, BodyEditPlan? Plan = null, BodyMeasurements? NeckReference = null)
    {
        internal bool Verified => Plan is not null;
        internal float? CollarMm => Plan?.CollarMm;
    }

    private static BodyReleasePreview? PrepareBodyReleasePreview(BodyEditor editor, BodyEditTarget target,
        BodyReleasePreview? seed, CancellationToken token)
    {
        var exact = target.Exact.GetValueOrDefault();
        if (HasNeckTargets(exact))
            return PrepareNeckReleasePreview(editor, target, exact, seed?.Plan, token);
        if (PrepareBodyEditPlan(editor, target, token, seed) is { } plan)
            return new(target, plan.Neutral, plan.Actual, plan.Exact, plan,
                plan.NeckReference ?? ExactBodyTargetSolver.ReadNeckDimensions(plan.Exact.Values));
        return null;
    }

    private static BodyReleasePreview? PrepareDeferredBodyPreview(BodyEditor editor, BodyEditTarget target,
        IReadOnlyCollection<string> visibleGuides, CancellationToken token)
    {
        var preview = BuildBodyDragPreview(editor, target, null, visibleGuides, token);
        if (preview is null || !editor.ChangesShape(target))
            return null;
        if (target.Exact is { } pins)
        {
            if (preview.Exact.Values is not { } measured)
                return null;
            ExactBodyTargetSolver.ValidatePinned(pins, measured, preview: true);
        }
        return new(target, preview.Neutral, preview.Actual, preview.Exact, NeckReference: preview.NeckReference);
    }

    private sealed class BodyDraft(WholeCharacter character, DnaDocument? head, Scene neutral, BodyEditTarget target,
        BodyMeasurements solved, float acrossShoulderOffset, BodyMeasurements actual, ExactBodyMeasurement exact,
        float? shoulderApexReference = null, BodyMeasurements? neckReference = null) : IDisposable
    {
        internal WholeCharacter? Character = character;
        internal DnaDocument? Head = head;
        internal Scene Neutral { get; } = neutral;
        internal BodyEditTarget Target { get; } = target;
        internal BodyMeasurements Solved { get; } = solved;
        internal float AcrossShoulderOffset { get; } = acrossShoulderOffset;
        internal BodyMeasurements Actual { get; } = actual;
        internal ExactBodyMeasurement Exact { get; } = exact;
        internal float? ShoulderApexReference { get; } = shoulderApexReference ?? ShoulderApexReading(exact);
        internal BodyMeasurements NeckReference { get; } = neckReference ?? ExactBodyTargetSolver.ReadNeckDimensions(exact.Values);

        public void Dispose()
        {
            Character?.Dispose();
            Head?.Dispose();
        }
    }

    private sealed class ShoulderApexBase(BodyEditTarget target, BodyDraft? draft, DnaDocument head, DnaDocument body,
        float headTop, float collarBottom, ExactBodyMeasurement.Evaluator evaluator, BodyShoulderApexPath path) : IDisposable
    {
        internal BodyEditTarget Target { get; } = target;
        internal BodyDraft? Draft { get; } = draft;
        internal DnaDocument Head { get; } = head;
        internal DnaDocument Body { get; } = body;
        internal float HeadTop { get; } = headTop;
        internal float CollarBottom { get; } = collarBottom;
        internal ExactBodyMeasurement.Evaluator Evaluator { get; } = evaluator;
        internal BodyShoulderApexPath Path { get; } = path;

        public void Dispose()
        {
            if (Draft is not null)
                Evaluator.Dispose();
            Draft?.Dispose();
        }
    }

    internal BodyMeasurements? BodyEditMeasurements => bodyEditor is { } editor
        ? editor.InteractivePreview?.Actual ?? editor.ReleasePreview?.Actual ?? editor.Baseline : null;

    private void WireBodyEditing()
    {
        bodyParameters.TargetChanged += SetBodyTarget;
        bodyParameters.CompatibleGestureStarted += () => BeginExactBodyGesture(compatible: true);
        bodyParameters.CompatibleGestureChanged += (measure, cm) => UpdateBodyTarget(measure, cm, dragging: true);
        bodyParameters.CompatibleGestureFinished += FinishExactBodyGesture;
        bodyParameters.ExactTargetChanged += SetExactBodyTarget;
        bodyParameters.ExactPinChanged += (measure, pinned) => SetExactBodyPins([measure], pinned);
        bodyParameters.ExactGroupPinChanged += SetExactBodyPins;
        bodyParameters.ExactGestureStarted += () => BeginExactBodyGesture();
        bodyParameters.ExactGestureChanged += (measure, cm) => UpdateExactBodyTarget(measure, cm, previewOnly: true);
        bodyParameters.ExactGestureFinished += FinishExactBodyGesture;
        bodyParameters.ShapeGestureStarted += () => BeginExactBodyGesture();
        bodyParameters.ShapeGestureChanged += (axis, amount) => SetBodySemanticAmount((BodySemanticAxis)axis, amount, dragging: true);
        bodyParameters.ShapeGestureFinished += FinishExactBodyGesture;
        bodyParameters.TypeTendencyChanged += SetBodyTypeTendency;
        bodyParameters.MuscularityChanged += SetBodyMuscularity;
        bodyParameters.FatChanged += SetBodyFat;
        bodyParameters.GuidesChanged += RedrawBodyMeasurementGuides;
        bodyParameters.HistoryRequested += StepBodyHistory;
        bodyParameters.ResetRequested += () =>
        {
            if (bodyEditor is { } editor && !busy)
                ChangeBodyTarget(editor, editor.Initial);
        };
        bodyParameters.CompareChanged += compare =>
        {
            if (bodyEditor is not { } editor || busy)
                return;
            editor.Compare = compare;
            RequestBodyPreview(editor);
        };
        bodyParameters.ApplyRequested += () => _ = ApplyBodyEditAsync();
        bodyParameters.CancelRequested += () => _ = CancelBodyEditAsync();
    }

    internal Task BeginBodyEditAsync() => CanImport && markingAnchor is null && dna is { } head &&
        wholeCharacter is { } character ? operationTask = OpenBodyEditorAsync(head, character) : Task.CompletedTask;

    private async Task OpenBodyEditorAsync(DnaDocument head, WholeCharacter character)
    {
        using var current = new CancellationTokenSource();
        BodyEditor? opening = null;
        BeginOperation(current, "测量中性身形", keepLiveUnreal: true);
        PrewarmEmbeddedBodyGeometry();
        try
        {
            if (poseTask is { } posing)
                await posing;
            var previousScene = worker!.VisibleScene;
            var previousCamera = camera;
            var editor = opening = await Task.Run(() =>
            {
                var neutralHead = head.Evaluate(head.NeutralControls());
                var (top, collar) = WholeCharacter.BodyEditBounds(neutralHead, current.Token);
                var values = character.Body.MeasureBody(top, collar, current.Token);
                var exact = ExactBodyMeasurement.Read(head, character.Body, current.Token, out var meshes);
                var prepared = new BodyEditor(head, character, neutralHead, character.Assemble(neutralHead), previousScene,
                    previousCamera, top, collar, values, exact);
                PrepareBodyDragSource(prepared, meshes, current.Token);
                return prepared;
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            OpenCharacterWorkspace();
            var framed = previousCamera != Camera.Empty ? previousCamera :
                Camera.FrameFront(editor.Neutral.Minimum, editor.Neutral.Maximum, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX);
            await worker.ShowAsync(editor.Neutral, ViewSize, framed);
            if (closing)
                return;
            camera = framed;
            bodyParameters.Begin(editor.Baseline, editor.ExactBaseline);
            bodyEditor = editor;
            opening = null;
            WarmBodyApexAtOpen(editor);
            editor.VisibleGuides = BuildBodyMeasurementGuides(editor.ExactBaseline);
            status.Text = editor.ExactBaseline.Values is null ? "输入兼容尺寸以预览身形" :
                "拖动尺寸条或输入厘米值，调整后自动固定目标";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开身体参数"; }
        catch (Exception error)
        {
            status.Text = "无法打开身体参数";
            if (!closing)
                ShowError(error.Message, "身体参数", error);
        }
        finally
        {
            opening?.Dispose();
            uploading = false;
            EndOperation();
        }
    }

    internal void SetBodyTarget(BodyMeasure measure, float cm) => UpdateBodyTarget(measure, cm, dragging: false);

    private void UpdateBodyTarget(BodyMeasure measure, float cm, bool dragging)
    {
        if (bodyEditor is not { } editor || busy || closing || editor.Target.HasSemanticChange ||
            ExactBodyTargetSolver.SurfaceDimensions.Contains(measure) || measure == BodyMeasure.ShoulderApex ||
            ExactBodyTargetSolver.NeckDimensions.Contains(measure) ||
            !float.IsFinite(cm) || cm <= 0 || bodyParameters.IsPinned(measure) || dragging != editor.ExactGestureStart.HasValue)
            return;
        float target = cm;
        if (Math.Abs(target - editor.Baseline[measure]) < .0051f)
            target = editor.Baseline[measure];
        var start = editor.ExactGestureStart ?? editor.Target;
        var pins = start.Exact.GetValueOrDefault().With(measure, 0);
        var request = start with { Legacy = start.Legacy.With(measure, target), Exact = pins == default ? null : pins };
        var axis = new BodyEditAxis(measure, Legacy: true);
        if (!dragging)
            ChangeBodyTarget(editor, request, axis);
        else if (request != editor.Target)
        {
            editor.GestureAxis = axis;
            editor.Target = request;
            RequestBodyPreview(editor);
        }
    }

    internal void SetExactBodyTarget(BodyMeasure measure, float cm) => UpdateExactBodyTarget(measure, cm, previewOnly: false);

    private void UpdateExactBodyTarget(BodyMeasure measure, float cm, bool previewOnly)
    {
        if (bodyEditor is not { } editor || !CanEditExactBody(editor) || !float.IsFinite(cm) || cm <= 0 ||
            previewOnly != editor.ExactGestureStart.HasValue || !ExactBodyTargetSolver.EditableMeasures.Contains(measure))
            return;
        string name = ExactBodyTargetSolver.Name(measure);
        if (!editor.ExactBaseline.Values!.TryGetValue(name, out float original) ||
            !CurrentExactSizes(editor).TryGetValue(name, out float measured))
            return;
        if (ExactBodyTargetSolver.NeckDimensions.Contains(measure) && CurrentNeckReference(editor)[measure] is > 0 and var neckReference)
            original = neckReference;
        var pinned = editor.Target.Exact ?? default;
        float displayed = pinned[measure] > 0 ? pinned[measure] : measured;
        if (MathF.Abs(cm - displayed) < .0051f)
            cm = displayed;
        else if (MathF.Abs(cm - original) < .0051f)
            cm = original;
        var target = editor.Target with { Exact = pinned.With(measure, cm) };
        if (target == editor.Target)
            return;
        if (!previewOnly)
            ChangeBodyTarget(editor, target, new(measure));
        else
        {
            editor.ExactGestureMeasure = measure;
            editor.GestureAxis = new(measure);
            editor.Target = target;
            RequestBodyPreview(editor);
        }
    }

    private void SetExactBodyPins(BodyMeasure[] measures, bool pinned)
    {
        if (bodyEditor is not { } editor || !CanEditExactBody(editor) || editor.ExactGestureStart is not null)
            return;
        var targets = editor.Target.Exact ?? default;
        var current = CurrentExactSizes(editor);
        foreach (var measure in measures)
        {
            if (!ExactBodyTargetSolver.EditableMeasures.Contains(measure))
                continue;
            float value = targets[measure];
            if (pinned && value == 0 && current.TryGetValue(ExactBodyTargetSolver.Name(measure), out float measured))
                targets = targets.With(measure, measured);
            else if (!pinned && value > 0)
                targets = targets.With(measure, 0);
        }
        ChangeBodyTarget(editor, editor.Target with { Exact = targets == default ? null : targets });
    }

    private bool CanEditExactBody(BodyEditor editor) => !busy && !closing && !viewportFailed && editor.ExactBaseline.Values is not null;

    private static IReadOnlyDictionary<string, float> CurrentExactSizes(BodyEditor editor) =>
        (editor.HasShapeChange ? editor.InteractivePreview?.Exact.Values ?? editor.ReleasePreview?.Exact.Values : null)
        ?? editor.ExactBaseline.Values!;

    private static BodyMeasurements CurrentNeckReference(BodyEditor editor) => editor.FrozenNeckReference ??
        PendingNeckReference(editor) ?? editor.ReleasePreview?.NeckReference ?? ExactBodyTargetSolver.ReadNeckDimensions(editor.ExactBaseline.Values);

    private static BodyMeasurements? PendingNeckReference(BodyEditor editor)
    {
        if (editor.InteractivePreview is not { NeckReference: { } reference } preview)
            return null;
        if (preview.Target == editor.Target)
            return reference;
        var previous = preview.Target.Exact.GetValueOrDefault();
        var current = editor.Target.Exact.GetValueOrDefault();
        if (previous.Height > 0 && current.Height > 0 && preview.Target with { Exact = previous with { Height = current.Height } } == editor.Target)
            return reference;
        return null;
    }

    private static float? ShoulderApexReading(ExactBodyMeasurement measurement) =>
        measurement.Values?.TryGetValue(ExactBodyTargetSolver.Name(BodyMeasure.ShoulderApex), out float value) == true ? value : null;

    private static BodyReleasePreview? BuildCheckedBodyEdit(BodyEditor editor, BodyEditTarget start, BodyEditTarget requested,
        BodyEditAxis axis, BodyReleasePreview? accepted, IReadOnlyCollection<string> guides, CancellationToken token,
        Func<bool>? superseded = null)
    {
        const int refinementSteps = 6;
        float minimumStep = axis.Semantic.HasValue ? .01f : .05f;
        float to = axis.Value(requested);
        if (accepted?.Target == requested)
            return accepted;
        if (superseded?.Invoke() == true)
            return accepted;
        if (TryCandidate(requested) is { } direct)
            return direct;

        // Search between the checked pose and the rejected input. Each candidate goes through the same
        // pin, mesh and seam checks as an applied edit before it can be shown in the viewport.
        float? anchor = BodyAxisReading(axis, accepted?.Target ?? start, accepted?.Exact ??
            (editor.ReleasePreview?.Target == start ? editor.ReleasePreview.Exact : editor.ExactBaseline),
            accepted?.Actual ?? editor.Baseline);
        if (anchor is not { } from)
            return accepted;
        for (int step = 0; step < refinementSteps && MathF.Abs(to - from) > minimumStep; step++)
        {
            if (superseded?.Invoke() == true)
                break;
            float next = MathF.Round(from + (to - from) * .5f, 2);
            if (TryCandidate(axis.With(requested, next)) is { } refined)
            {
                accepted = refined;
                from = next;
            }
            else
                to = next;
        }
        return accepted;

        BodyReleasePreview? TryCandidate(BodyEditTarget target)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var seed = accepted ?? editor.ReleasePreview;
                return PrepareBodyReleasePreview(editor, target, seed, token) ??
                    PrepareDeferredBodyPreview(editor, target, guides, token);
            }
            catch (ExactBodyCandidateRejectedException)
            {
                return null;
            }
        }
    }

    private static float? BodyAxisReading(BodyEditAxis axis, BodyEditTarget target, ExactBodyMeasurement exact, BodyMeasurements actual)
    {
        if (axis.Semantic.HasValue)
            return axis.Value(target);
        if (axis.Legacy)
            return actual[axis.Measure!.Value];
        return exact.Values?.TryGetValue(ExactBodyTargetSolver.Name(axis.Measure!.Value), out float measured) == true ? measured : null;
    }

    private static string? CheckedBodyNotice(BodyEditAxis axis, BodyEditTarget requested, BodyEditTarget shownTarget,
        ExactBodyMeasurement verified, BodyMeasurements actual)
    {
        float target = axis.Value(requested);
        string unit = axis.Semantic.HasValue ? "" : " cm";
        float tolerance = axis.Semantic.HasValue ? .005f : ExactBodyTargetSolver.ToleranceCm;
        return BodyAxisReading(axis, shownTarget, verified, actual) is { } measured && MathF.Abs(target - measured) > tolerance
            ? $"目标 {target:0.00}{unit} · 当前 {measured:0.00}{unit}"
            : null;
    }

    private void BeginExactBodyGesture(bool compatible = false)
    {
        if (bodyEditor is { ExactGestureStart: null } editor && (CanEditExactBody(editor) ||
            compatible && !busy && !closing && !viewportFailed))
        {
            if (editor.CheckedBodyRelease is { } pending)
            {
                editor.CheckedBodyRelease = null;
                bodyPreviewCancellation?.Cancel();
                editor.Target = pending.Fallback?.Target ?? pending.Start;
                if (pending.Fallback is { } fallback && fallback.Target != pending.Start)
                {
                    editor.ReleasePreview = fallback;
                    editor.PreviewedTarget = fallback.Target;
                    editor.Undo.Push(pending.Start);
                    editor.Redo.Clear();
                }
            }
            editor.GestureCheckedPreview = null;
            editor.GesturePresentedPreview = null;
            editor.GestureCheckedRequest = null;
            editor.GestureAxis = null;
            editor.FrozenNeckReference = CurrentNeckReference(editor);
            editor.ExactGestureStart = editor.Target;
            ++editor.GestureSequence;
            DisplayBodyEditor(editor);
        }
    }

    private void FinishExactBodyGesture(bool committed)
    {
        if (bodyEditor is not { ExactGestureStart: { } start } editor)
            return;
        var axis = editor.GestureAxis;
        var requested = editor.Target;
        var checkedPreview = editor.GestureCheckedPreview?.Target == requested ? editor.GestureCheckedPreview :
            editor.GesturePresentedPreview ?? editor.GestureCheckedPreview;
        bool checkedRequest = editor.GestureCheckedRequest == requested;
        editor.ExactGestureStart = null;
        editor.ExactGestureMeasure = null;
        editor.GestureAxis = null;
        editor.FrozenNeckReference = null;
        editor.GestureCheckedPreview = null;
        editor.GesturePresentedPreview = null;
        editor.GestureCheckedRequest = null;
        if (committed && requested != start && axis is { } editedAxis)
        {
            editor.UnmetBodyRequest = (editedAxis, requested);
            if (checkedRequest && checkedPreview is not null)
            {
                editor.Target = checkedPreview.Target;
                editor.ReleasePreview = checkedPreview;
            }
            else if (!checkedRequest && (checkedPreview is not null || editor.ChangesShape(requested)))
            {
                editor.CheckedBodyRelease = (start, requested, editedAxis, checkedPreview);
                if (!busy && !closing)
                    RequestBodyPreview(editor);
                return;
            }
            else
            {
                editor.Target = start;
            }
        }
        if (editor.Target != start)
        {
            if (committed)
            {
                editor.Undo.Push(start);
                editor.Redo.Clear();
            }
            else
                editor.Target = start;
        }
        if (!busy && !closing)
            RequestBodyPreview(editor);
    }

    internal ViewportGuideSegment[]? BodyMeasurementGuides() => bodyEditor?.VisibleGuides;
    private Scene? EmbeddedGeometryInput => restoreReviewScene ?? sculptAttachmentPreview ?? sculptBindingPreview ?? sculptSession?.Preview ??
        bodyEditor?.InteractiveScene ?? worker?.VisibleScene;

    private static bool CanApplyBodyDraft(BodyEditor editor) => editor.ExactGestureStart is null && editor.HasShapeChange &&
        editor.CheckedBodyRelease is null && editor.ReleasePreview?.Target == editor.Target;

    internal void SetBodyTypeTendency(float amount) => SetBodySemanticAmount(BodySemanticAxis.TypeTendency, amount);

    internal void SetBodyMuscularity(float amount) => SetBodySemanticAmount(BodySemanticAxis.Muscularity, amount);

    internal void SetBodyFat(float amount) => SetBodySemanticAmount(BodySemanticAxis.Fat, amount);

    // Each semantic preview uses the DNA opened for this editing session.
    private void SetBodySemanticAmount(BodySemanticAxis axis, float amount, bool dragging = false)
    {
        if (bodyEditor is not { } editor || busy || closing || viewportFailed || !float.IsFinite(amount) ||
            !CanEditBodyShape(editor) || !BodyParametersPanel.HasBodySemanticModel || dragging != editor.ExactGestureStart.HasValue)
            return;
        amount = MathF.Round(amount, 2);
        var editAxis = new BodyEditAxis(null, axis);
        var target = editAxis.With(editor.Target, amount);
        if (!dragging)
            ChangeBodyTarget(editor, target, editAxis);
        else if (target != editor.Target)
        {
            editor.GestureAxis = editAxis;
            editor.Target = target;
            RequestBodyPreview(editor);
        }
    }

    private static bool CanEditBodyShape(BodyEditor editor) => editor.Target.Legacy == editor.Baseline &&
        editor.Target.AcrossShoulderOffset == 0;

    private void RedrawBodyMeasurementGuides()
    {
        if (bodyEditor is not { } editor)
            return;
        editor.VisibleGuides = BuildBodyMeasurementGuides(editor.VisibleMeasurement);
        Draw();
    }

    private ViewportGuideSegment[]? BuildBodyMeasurementGuides(ExactBodyMeasurement measurement)
    {
        if (measurement.Contours is not { } contours)
            return null;
        var segments = new List<ViewportGuideSegment>();
        foreach (string name in bodyParameters.SelectedGuides)
        {
            if (!contours.TryGetValue(name, out var contour) || contour.Points.Length < 2)
                continue;
            Vector3 first = ToViewport(contour.Points[0]);
            Vector3 previous = first;
            for (int i = 1; i < contour.Points.Length; i++)
            {
                Vector3 next = ToViewport(contour.Points[i]);
                if (previous != next)
                    segments.Add(new(previous, next));
                previous = next;
            }
            if (contour.Closed && previous != first)
                segments.Add(new(previous, first));
        }
        return segments.Count != 0 ? segments.ToArray() : null;

        // The atlas accepts authored DNA with left/up/front centimeter axes.
        static Vector3 ToViewport(Vector3 raw) => new Vector3(-raw.X, raw.Y, raw.Z) * .01f;
    }

    private void ChangeBodyTarget(BodyEditor editor, BodyEditTarget target, BodyEditAxis? axis = null)
    {
        if (editor.Target == target || editor.ExactGestureStart is not null || editor.CheckedBodyRelease is not null)
            return;
        editor.UnmetBodyRequest = null;
        if (axis is { } editedAxis && editor.ChangesShape(target))
        {
            editor.CheckedBodyRelease = (editor.Target, target, editedAxis, null);
            editor.UnmetBodyRequest = (editedAxis, target);
        }
        else
        {
            editor.Undo.Push(editor.Target);
            editor.Redo.Clear();
        }
        editor.Target = target;
        RequestBodyPreview(editor);
    }

    private void StepBodyHistory(bool redo)
    {
        if (bodyEditor is not { ExactGestureStart: null, CheckedBodyRelease: null } editor || busy)
            return;
        var from = redo ? editor.Redo : editor.Undo;
        var to = redo ? editor.Undo : editor.Redo;
        if (from.TryPop(out var next))
        {
            editor.UnmetBodyRequest = null;
            to.Push(editor.Target);
            editor.Target = next;
            RequestBodyPreview(editor);
        }
    }

    private void DisplayBodyEditor(BodyEditor editor)
    {
        bool dirty = editor.HasShapeChange;
        bool ready = CanApplyBodyDraft(editor);
        if (!dirty)
            editor.Compare = false;
        bool original = editor.Compare || !dirty;
        bool checkedGesture = editor.GestureAxis.HasValue || editor.CheckedBodyRelease.HasValue;
        var presented = editor.GesturePresentedPreview ?? editor.CheckedBodyRelease?.Fallback;
        var actual = checkedGesture ? presented?.Actual : editor.InteractivePreview?.Actual;
        var measured = checkedGesture ? presented?.Exact : editor.InteractivePreview?.Exact;
        var shownLegacy = ready ? editor.ReleasePreview!.Actual : editor.Target.Legacy;
        if (editor.ExactGestureStart is null && editor.UnmetBodyRequest is { Axis: { Legacy: true, Measure: { } legacyAxis } } legacy)
            shownLegacy = shownLegacy.With(legacyAxis, legacy.Axis.Value(legacy.Requested));
        bodyParameters.Display(shownLegacy,
            original ? editor.Baseline : actual ?? editor.ReleasePreview?.Actual ?? editor.Baseline,
            editor.Undo.Count != 0, editor.Redo.Count != 0, dirty, ready,
            canReset: editor.Target != editor.Initial, compareShown: editor.Compare);
        var draft = dirty ? measured ?? editor.ReleasePreview?.Exact ?? editor.ExactBaseline : editor.ExactBaseline;
        var shown = original ? editor.ExactBaseline : draft;
        var exactTarget = editor.Target.Exact;
        var pins = exactTarget is { } targets
            ? ExactBodyTargetSolver.EditableMeasures.Where(measure => targets[measure] > 0).ToArray() : [];
        var pending = editor.ExactGestureStart is null ? editor.UnmetBodyRequest : null;
        BodyMeasure? unmetMeasure = null;
        if (pending is { Axis: { Legacy: false, Measure: { } axis } } unmet)
        {
            exactTarget = exactTarget.GetValueOrDefault().With(axis, unmet.Axis.Value(unmet.Requested));
            unmetMeasure = axis;
        }
        bodyParameters.DisplayExact(editor.ExactBaseline, shown, draft, exactTarget, pins, CurrentNeckReference(editor), unmetMeasure);
        var shownShape = editor.CheckedBodyRelease?.Fallback?.Target ?? (editor.CheckedBodyRelease?.Start ?? editor.Target);
        bodyParameters.DisplayShapeControls(shownShape.TypeTendency, shownShape.Muscularity, shownShape.Fat,
            CircumferenceAliases(editor.Target.Exact), shown.Values, CanEditBodyShape(editor),
            RequestedShape(BodySemanticAxis.TypeTendency), RequestedShape(BodySemanticAxis.Muscularity), RequestedShape(BodySemanticAxis.Fat));
        UpdateCharacterWorkspace();

        float? RequestedShape(BodySemanticAxis axis) => pending is { } request && request.Axis.Semantic == axis
            ? request.Axis.Value(request.Requested) : null;
    }

    internal Task PreviewBodyEditAsync() => bodyEditor is { } editor && !busy && !closing
        ? RequestBodyPreview(editor) : Task.CompletedTask;

    private Task RequestBodyPreview(BodyEditor editor)
    {
        Interlocked.Increment(ref bodyPreviewRequest);
        bool interactive = editor.ExactGestureStart.HasValue;
        if (interactive && bodyPreviewIsInteractive && bodyPreviewCancellation is { IsCancellationRequested: false } &&
            bodyPreviewTask is { IsCompleted: false } pending)
            return pending;
        bodyPreviewCancellation?.Cancel();
        var previous = bodyPreviewTask ?? Task.CompletedTask;
        var current = new CancellationTokenSource();
        bodyPreviewCancellation = current;
        bodyPreviewIsInteractive = interactive;
        if (!interactive)
            DisplayBodyEditor(editor);
        return bodyPreviewTask = RenderBodyPreviewsAsync(editor, previous, interactive, current);
    }

    private async Task RenderBodyPreviewsAsync(BodyEditor editor, Task previous, bool interactive,
        CancellationTokenSource current)
    {
        try
        {
            await Task.Yield();
            await previous;
            current.Token.ThrowIfCancellationRequested();
            long request;
            do
            {
                request = Volatile.Read(ref bodyPreviewRequest);
                await RenderBodyPreviewAsync(editor, interactive, current);
            }
            while (interactive && request != Volatile.Read(ref bodyPreviewRequest) && !current.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        finally
        {
            if (bodyPreviewCancellation == current)
                bodyPreviewCancellation = null;
            current.Dispose();
        }
    }

    private async Task RenderBodyPreviewAsync(BodyEditor editor, bool interactive, CancellationTokenSource current)
    {
        try
        {
            var target = editor.Target;
            bool CanPublish() => bodyPreviewCancellation == current && editor == bodyEditor && (interactive || editor.Target == target) &&
                !closing && !busy && !viewportFailed && !current.IsCancellationRequested;
            if (!CanPublish())
                return;
            bool dirty = editor.ChangesShape(target);
            bool original = editor.Compare || !dirty;
            BodyDragPreview? gesturePreview = null;
            BodyReleasePreview? release = editor.ReleasePreview?.Target == target ? editor.ReleasePreview : null;
            BodyReleasePreview? checkedPreview = null;
            string? rejected = null;
            string? bodyNotice = null;
            BodyEditAxis? checkedAxis = interactive ? editor.GestureAxis : null;
            var selectedGuides = bodyParameters.SelectedGuides.ToArray();
            if (!interactive && editor.CheckedBodyRelease is { } pending && pending.Requested == target)
            {
                var startPreview = editor.ReleasePreview?.Target == pending.Start ? editor.ReleasePreview : null;
                bodyParameters.SetProgress("正在求解与复测身形");
                var accepted = await Task.Run(() => BuildCheckedBodyEdit(editor, pending.Start, target, pending.Axis,
                    pending.Fallback ?? startPreview, selectedGuides, current.Token), current.Token);
                if (!CanPublish() || editor.CheckedBodyRelease != pending)
                    return;
                editor.CheckedBodyRelease = null;
                editor.Target = target = accepted?.Target ?? pending.Start;
                release = accepted ?? startPreview;
                if (target != pending.Start)
                {
                    editor.Undo.Push(pending.Start);
                    editor.Redo.Clear();
                }
                dirty = editor.ChangesShape(target);
                original = editor.Compare || !dirty;
            }
            if (interactive ? !editor.Compare && (dirty || checkedAxis.HasValue) : dirty && release is null)
            {
                if (interactive)
                {
                    if (checkedAxis is { } axis && editor.ExactGestureStart is { } start)
                    {
                        var seed = editor.GestureCheckedPreview;
                        long request = Volatile.Read(ref bodyPreviewRequest);
                        bodyParameters.SetProgress("正在求解与复测身形");
                        checkedPreview = await Task.Run(() => BuildCheckedBodyEdit(editor, start, target, axis,
                            seed, selectedGuides, current.Token, () => request != Volatile.Read(ref bodyPreviewRequest)), current.Token);
                        if (!CanPublish())
                            return;
                        if (request == Volatile.Read(ref bodyPreviewRequest) || checkedPreview?.Target == target)
                            editor.GestureCheckedRequest = target;
                        var retained = checkedPreview ?? editor.ReleasePreview;
                        bodyNotice = CheckedBodyNotice(axis, target, retained?.Target ?? start,
                            retained?.Exact ?? editor.ExactBaseline, retained?.Actual ?? editor.Baseline);
                        if (checkedPreview is null || ReferenceEquals(checkedPreview, seed))
                        {
                            bodyParameters.SetProgress(bodyNotice ?? "保持当前身形");
                            return;
                        }
                        gesturePreview = new(checkedPreview.Target, checkedPreview.Neutral, checkedPreview.Actual,
                            checkedPreview.Exact, checkedPreview.NeckReference);
                    }
                    if (gesturePreview is null)
                    {
                        if (CanPublish())
                            bodyParameters.SetProgress("等待身形预览");
                        return;
                    }
                }
                else
                {
                    var seed = editor.ReleasePreview;
                    bodyParameters.SetProgress("正在复测视口尺寸");
                    try
                    {
                        release = await Task.Run(() => PrepareBodyReleasePreview(editor, target, seed, current.Token) ??
                            PrepareDeferredBodyPreview(editor, target, selectedGuides, current.Token), current.Token);
                        if (release is null)
                            throw new ExactBodyCandidateRejectedException("当前尺寸组合暂未得到可预览的身形。");
                    }
                    catch (ExactBodyCandidateRejectedException error) when (CanPublish())
                    {
                        var previous = editor.PreviewedTarget;
                        editor.Target = target = previous;
                        dirty = editor.ChangesShape(target);
                        original = editor.Compare || !dirty;
                        release = editor.ReleasePreview;
                        rejected = error.Message;
                    }
                }
            }
            if (!CanPublish())
                return;
            var preview = gesturePreview?.Neutral ?? (original ? editor.Neutral : release!.Neutral);
            var measurement = gesturePreview?.Exact ?? (original ? editor.ExactBaseline : release!.Exact);
            var guides = BuildBodyMeasurementGuides(measurement);
            if (EmbeddedLumenVisible && embeddedGeometryWriter?.SupportsEmbeddedShape(preview) == true)
            {
                editor.InteractiveScene = preview;
                editor.InteractiveSceneSequence = editor.GestureSequence;
                editor.InteractiveSceneIsDrag = interactive;
                if (checkedPreview is null)
                {
                    editor.VisibleMeasurement = measurement;
                    editor.VisibleGuides = guides;
                }
                embeddedToolsDirty = true;
            }
            else
            {
                editor.Presenting = true;
                try
                {
                    await worker!.ShowAsync(preview, ViewSize, camera, guides: guides);
                    if (!CanPublish())
                        return;
                    editor.InteractiveScene = null;
                    editor.VisibleMeasurement = measurement;
                    editor.VisibleGuides = guides;
                    if (checkedPreview is not null)
                        editor.GesturePresentedPreview = checkedPreview;
                }
                finally
                {
                    editor.Presenting = false;
                    if (editor.RedrawAfterPresent)
                    {
                        editor.RedrawAfterPresent = false;
                        if (CanPublish())
                            RedrawBodyMeasurementGuides();
                    }
                }
            }
            editor.InteractivePreview = gesturePreview;
            if (checkedAxis.HasValue)
                editor.GestureCheckedPreview = checkedPreview;
            if (!interactive)
            {
                editor.ReleasePreview = dirty ? release : null;
                editor.PreviewedTarget = target;
                if (editor.UnmetBodyRequest is { } request)
                {
                    bodyNotice = CheckedBodyNotice(request.Axis, request.Requested, target,
                        release?.Exact ?? editor.ExactBaseline, release?.Actual ?? editor.Baseline);
                    if (bodyNotice is null)
                        editor.UnmetBodyRequest = null;
                }
            }
            DisplayBodyEditor(editor);
            if (rejected is not null)
            {
                bodyParameters.SetProgress(rejected, error: true);
                status.Text = "未能求解目标尺寸 · 已保留上一份预览";
                return;
            }
            bodyParameters.SetProgress(editor.Compare ? "正在对照编辑前的身形" :
                bodyNotice ?? (checkedAxis.HasValue ? checkedPreview?.Verified == true ? "拖动尺寸已复测" : "预览已更新 · 应用时复测" :
                release?.Verified == true ? $"视口尺寸已复测 · 领口 {release.CollarMm:0.000} mm" : release is not null ?
                "预览已更新 · 应用时复测尺寸与绑定" : "正在查看中性身形"));
            status.Text = editor.Compare || !dirty ? "中性身形 · 身体参数" :
                interactive ? "正在预览身形" : "身体参数草稿 · 可继续编辑或应用";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closing && bodyPreviewCancellation == current)
            {
                if (!interactive)
                {
                    if (editor == bodyEditor)
                    {
                        if (editor.CheckedBodyRelease is { } pending)
                        {
                            editor.Target = pending.Fallback?.Target ?? pending.Start;
                            if (pending.Fallback is { } fallback && fallback.Target != pending.Start)
                            {
                                editor.ReleasePreview = fallback;
                                editor.PreviewedTarget = fallback.Target;
                                editor.Undo.Push(pending.Start);
                                editor.Redo.Clear();
                            }
                            editor.CheckedBodyRelease = null;
                        }
                        editor.InteractivePreview = null;
                        if (editor.InteractiveSceneIsDrag)
                            editor.InteractiveScene = editor.ReleasePreview?.Neutral ?? editor.Neutral;
                        editor.InteractiveSceneIsDrag = false;
                        editor.VisibleMeasurement = editor.Compare ? editor.ExactBaseline : editor.ReleasePreview?.Exact ?? editor.ExactBaseline;
                        RedrawBodyMeasurementGuides();
                        DisplayBodyEditor(editor);
                    }
                    status.Text = "身形预览失败 · 请在身体参数面板查看原因";
                }
                bodyParameters.SetProgress(interactive ? "松手后复测尺寸" : error.Message, error: !interactive);
            }
        }
    }

    private static BodyDraft BuildBodyDraft(BodyEditor editor, BodyEditTarget request, CancellationToken token,
        IProgress<ImportProgress> progress)
        => request.Exact is { } exact && HasNeckTargets(exact)
            ? BuildNeckDraft(editor, request, exact, token, progress)
            : BuildBodyDraftWithoutNeck(editor, request, token, progress);

    private static BodyDraft BuildBodyDraftWithoutNeck(BodyEditor editor, BodyEditTarget request, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        if (request.Exact is not { ShoulderApex: > 0 } exact)
            return BuildBodyDraftCore(editor, request, token, progress);
        var source = ShoulderApexBaseFor(editor, request, token, progress);
        return BuildShoulderApexDraft(editor, source, request, exact.ShoulderApex, token, progress);
    }

    private static ShoulderApexBase ShoulderApexBaseFor(BodyEditor editor, BodyEditTarget request, CancellationToken token,
        IProgress<ImportProgress>? progress = null, CoreBodyEditSolution? prepared = null)
    {
        var pins = request.Exact!.Value with { ShoulderApex = 0 };
        var key = request with { Exact = pins == default ? null : pins };
        if (editor.ShoulderApex?.Target != key)
        {
            var replacement = PrepareShoulderApexBase(editor, key, token, progress, prepared);
            editor.ShoulderApex?.Dispose();
            editor.ShoulderApex = replacement;
        }
        return editor.ShoulderApex!;
    }

    private static ShoulderApexBase PrepareShoulderApexBase(BodyEditor editor, BodyEditTarget key, CancellationToken token,
        IProgress<ImportProgress>? progress, CoreBodyEditSolution? prepared)
    {
        BodyDraft? draft = null;
        ExactBodyMeasurement.Evaluator? evaluator = null;
        try
        {
            if (editor.ChangesShape(key))
                draft = BuildBodyDraftCore(editor, key, token, new BodyEditProgress(progress, 1, 62, "准备已固定的身体尺寸"), prepared);
            var head = draft?.Head ?? editor.Head;
            var body = draft?.Character?.Body ?? editor.Character.Body;
            var (top, collar) = draft?.Head is not null ? WholeCharacter.BodyEditBounds(draft.Neutral, token) :
                (editor.HeadTop, editor.CollarBottom);
            var profile = draft?.Actual ?? editor.Baseline;
            var exact = draft?.Exact ?? editor.ExactBaseline;
            var snapshot = exact.Values is { } values && exact.Contours is { } contours
                ? new BodyMeasurementSnapshot(values, contours) : null;
            var pathEvaluator = draft is null ? CoreBodyEvaluator(editor, token) :
                (evaluator = ExactBodyMeasurement.PrepareEvaluator(head, body, top, collar, profile, token, snapshot: snapshot));
            var path = new BodyShoulderApexPath(pathEvaluator, profile, token, key.Exact.GetValueOrDefault());
            var result = new ShoulderApexBase(key, draft, head, body, top, collar, pathEvaluator, path);
            draft = null;
            evaluator = null;
            return result;
        }
        finally
        {
            evaluator?.Dispose();
            draft?.Dispose();
        }
    }

    private static BodyDraft BuildShoulderApexDraft(BodyEditor editor, ShoulderApexBase source, BodyEditTarget request, float target,
        CancellationToken token, IProgress<ImportProgress> progress, BodyShoulderApexPath.Solution? prepared = null)
    {
        progress.Report(new(63, "求解肩至胸点及固定尺寸"));
        var (raw, warp, preserveUnpinnedTorso) = prepared ?? source.Path.Solve(target, token);
        string? bodyPath = CreateFitScratch(), headPath = null;
        DnaDocument? body = null, head = null;
        try
        {
            var evaluator = source.Evaluator;
            var chest = evaluator.ChestWarp(raw, token);
            var underbust = evaluator.UnderbustWarp(raw, token);
            var bustSpan = evaluator.BustSpanWarp(raw, token);
            var front = evaluator.FrontInterscyeWarp(raw, token);
            bool sameShape = warp.OffsetCm == Vector2.Zero && chest is null && underbust is null && bustSpan is null && front is null;
            body = sameShape ? source.Body.CopyBody(bodyPath, token) :
                source.Body.EditShoulderApexBody(bodyPath, source.HeadTop, source.CollarBottom, raw, warp,
                    chest, underbust, bustSpan, front, token, new BodyEditProgress(progress, 70, 88, "写入肩至胸点及四级身体"));
            bodyPath = null;
            if (source.Draft?.Head is not null)
            {
                headPath = CreateFitScratch();
                head = source.Head.CopyHead(headPath, token);
                headPath = null;
            }
            var result = FinishBodyDraft(editor, request, body, head, source.Draft?.Solved ?? editor.Baseline,
                source.Draft?.AcrossShoulderOffset ?? 0, token, progress, source.Path,
                preserveUnpinnedTorso: preserveUnpinnedTorso);
            body = head = null;
            return result;
        }
        finally
        {
            body?.Dispose();
            head?.Dispose();
            if (bodyPath is not null)
                DnaDocument.DeleteScratch(bodyPath);
            if (headPath is not null)
                DnaDocument.DeleteScratch(headPath);
        }
    }

    private static BodyDraft BuildBodyDraftCore(BodyEditor editor, BodyEditTarget request, CancellationToken token,
        IProgress<ImportProgress> progress, CoreBodyEditSolution? prepared = null)
    {
        string? bodyPath = CreateFitScratch(), headPath = null;
        DnaDocument? body = null, head = null;
        try
        {
            var baseline = editor.Baseline;
            if (request.HasSemanticChange)
            {
                var stage = new BodyEditProgress(progress, 5, request.Exact.HasValue ? 40 : 88,
                    "更新组合身形与身体绑定");
                body = editor.Character.Body.EditBodySemantics(bodyPath, BodyParametersPanel.BodySemanticModelDirectory,
                    request.TypeTendency, request.Muscularity, request.Fat, token, stage);
                bodyPath = null;
                baseline = body.MeasureBody(editor.HeadTop, editor.CollarBottom, token);
            }
            var solution = prepared ?? SolveCoreBodyEdit(editor, request, body, baseline, token, progress);
            var target = solution.Target;
            float acrossShoulder = solution.AcrossShoulder;
            float raise = solution.HeadRiseMeters;
            bool editHead = acrossShoulder != 0 || raise != 0 || solution.Neck.HasValue;
            var bodyTarget = target with { Neck = 0 };
            bool editBody = body is null || bodyTarget != baseline;
            if (editHead && editBody)
            {
                // These writers work on separate DNA documents. Join both before seam and binding validation.
                try { Parallel.Invoke(WriteBody, () => WriteHead(null)); }
                catch (AggregateException error)
                {
                    token.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
                }
            }
            else if (editBody)
                WriteBody();
            else if (editHead)
                WriteHead(progress);

            var draft = FinishBodyDraft(editor, request, body!, head, target, acrossShoulder, token, progress);
            body = head = null;
            return draft;

            void WriteBody()
            {
                var semanticBody = body;
                var shapeBase = semanticBody ?? editor.Character.Body;
                int from = semanticBody is null ? 5 : 50;
                progress.Report(new(from - 1, "求解身体尺寸并检查网格"));
                bodyPath ??= CreateFitScratch();
                body = editHead && bodyTarget == baseline
                    ? shapeBase.CopyBody(bodyPath, token)
                    : shapeBase.EditBody(bodyPath, editor.HeadTop, editor.CollarBottom, bodyTarget, token,
                        new BodyEditProgress(progress, from, 88, "更新身体几何与骨骼"), solution.Chest, solution.Thigh,
                        solution.Calf, solution.Forearm, solution.Bicep, solution.Wrist, solution.Elbow,
                        solution.Knee, solution.Hand, solution.Underbust, solution.BustSpan, solution.FrontInterscye);
                bodyPath = null;
                semanticBody?.Dispose();
            }

            void WriteHead(IProgress<ImportProgress>? writerProgress)
            {
                headPath = CreateFitScratch();
                IProgress<ImportProgress>? Stage(string label) => writerProgress is null
                    ? null : new BodyEditProgress(writerProgress, 70, 88, label);
                head = solution.Neck is { } neckWarp
                    ? editor.Head.EditHeadSizes(headPath, acrossShoulder, raise, neckWarp, token,
                        Stage("更新颈围与各级头颈网格"))
                    : acrossShoulder != 0
                        ? editor.Head.EditAcrossShoulder(headPath, acrossShoulder, raise, token,
                            Stage("更新过肩长与各级头颈网格"))
                        : editor.Head.RaiseHead(headPath, raise, token,
                            Stage("同步移动头部与面部绑定"));
                headPath = null;
            }
        }
        finally
        {
            body?.Dispose();
            head?.Dispose();
            if (bodyPath is not null)
                DnaDocument.DeleteScratch(bodyPath);
            if (headPath is not null)
                DnaDocument.DeleteScratch(headPath);
        }
    }

    private static BodyDraft FinishBodyDraft(BodyEditor editor, BodyEditTarget request, DnaDocument body, DnaDocument? head,
        BodyMeasurements target, float acrossShoulder, CancellationToken token, IProgress<ImportProgress> progress,
        BodyShoulderApexPath? shoulderApex = null, float? shoulderReference = null,
        BodyMeasurements? neckReference = null, bool preserveUnpinnedTorso = true)
    {
        progress.Report(new(90, "重读身体 DNA，复测尺寸与领口"));
        var faceDocument = head ?? editor.Head;
        var face = head is null ? editor.NeutralHead : head.Evaluate(head.NeutralControls());
        var neutralBody = body.Evaluate(body.NeutralControls());
        var (top, collar) = head is null ? (editor.HeadTop, editor.CollarBottom) : WholeCharacter.BodyEditBounds(face, token);
        var actual = body.MeasureBody(top, collar, token);
        var previousBody = editor.Character.NeutralBody;
        if (!SameBinding(editor.Character.Body, body) || !SameBinding(editor.Head, faceDocument) ||
            previousBody.Vertices.Length != neutralBody.Vertices.Length ||
            !previousBody.Indices.AsSpan().SequenceEqual(neutralBody.Indices) ||
            !previousBody.Parts.SequenceEqual(neutralBody.Parts))
            throw new InvalidDataException("参数编辑后的 DNA 拓扑、LOD 或绑定与原人物不同。");
        float seam = WholeCharacter.SeamGapMm(neutralBody, face, token);
        if (seam > WholeCharacter.SeamToleranceMm)
            throw new InvalidDataException($"编辑后的头颈最大间隙为 {seam:0.00} mm，请减小调整幅度。");
        var exact = editor.ExactBaseline.Values is null ? editor.ExactBaseline : ExactBodyMeasurement.Read(faceDocument, body, token);
        if (request.Exact is { } requested)
        {
            var values = exact.Values ?? throw new InvalidDataException(exact.Unavailable);
            ExactBodyTargetSolver.ValidatePinned(requested, values);
            shoulderApex?.ValidateReadback(values, preserveUnpinnedTorso);
        }
        var character = new WholeCharacter(body, neutralBody, editor.Character.Template,
            editor.Character.AfterMm, seam)
        {
            Fusion = editor.Character.Fusion, FusionBase = editor.Character.FusionBase,
            MatchedToImportedHead = editor.Character.MatchedToImportedHead
        };
        return new(character, head, character.Assemble(face), request, target, acrossShoulder, actual, exact,
            shoulderReference ?? shoulderApex?.ReferenceCm, neckReference);
    }

    private static BodyCircumferenceLocks CircumferenceAliases(BodyMeasurements? targets) => new(
        targets is { Waist: > 0 } waist ? waist.Waist : null,
        targets is { Hip: > 0 } hip ? hip.Hip : null);

    private static (BodyMeasurements Minimum, BodyMeasurements Maximum) CoreDimensionBounds(BodyMeasurements baseline)
    {
        var minimum = baseline;
        var maximum = baseline;
        // This is a numerical trial envelope. Native prediction and DNA writeback
        // validate the actual dimensions and deformed mesh.
        float trialExpansion = 2 * baseline.Height;
        foreach (var measure in ExactBodyTargetSolver.Measures)
        {
            minimum = minimum.With(measure, .01f);
            maximum = maximum.With(measure, baseline[measure] + trialExpansion);
        }
        return (minimum, maximum);
    }

    private static bool SameBinding(DnaDocument before, DnaDocument after)
    {
        var a = before.Metadata;
        var b = after.Metadata;
        return a.Generation == b.Generation && a.Version == b.Version && a.LodCount == b.LodCount &&
            a.JointCount == b.JointCount && a.BlendShapeCount == b.BlendShapeCount && a.Controls.SequenceEqual(b.Controls);
    }

    private sealed class BodyEditProgress(IProgress<ImportProgress>? output, int from, int to, string label) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => output?.Report(new(from + value.Percent * (to - from) / 100, label));
    }

    internal Task ApplyBodyEditAsync() => bodyEditor is { ReleasePreview: { } preview } editor && !busy && !closing &&
        !viewportFailed && CanApplyBodyDraft(editor)
        ? operationTask = CommitBodyEditAsync(editor, preview) : Task.CompletedTask;

    private async Task CommitBodyEditAsync(BodyEditor editor, BodyReleasePreview preview)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "生成并校验完整头身绑定", keepLiveUnreal: true);
        try
        {
            bodyPreviewCancellation?.Cancel();
            if (bodyPreviewTask is { } previewing)
                await previewing;
            await StopBodyApexWarmupAsync(editor);
            var progress = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            using var draft = await Task.Run(() => preview.Plan is { } plan
                ? MaterializeBodyEditPlan(editor, plan, current.Token, progress)
                : BuildBodyDraft(editor, preview.Target, current.Token, progress), current.Token);
            var character = draft.Character!;
            var head = draft.Head ?? editor.Head;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            var (face, visible, review) = await Task.Run(() =>
            {
                var (face, visible) = character.Evaluate(head, controls, pose);
                var review = editor.Character.Review;
                if (review is not null)
                {
                    var measurements = BodyProfile.Measure(draft.Neutral, current.Token).Dimensions;
                    review = review with { Reference = review.Reference with { Fitted = measurements } };
                }
                return (face, visible, review);
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(visible, ViewSize, camera);
            if (closing)
                return;

            var stagedRole = EmbeddedGeometryRole(visible);
            resumeLumenAfterEmbeddedEdit |= stagedRole is null && EmbeddedCharacterMatches;
            embeddedWardrobeDetached = false;
            if (draft.Head is not null)
            {
                bool keepPrevious = PrepareFitForContinuedHeadEdit();
                BindFace(head, controls, keepPrevious);
                if (fitComparison is not null)
                    UpdateAnchorPanel();
                draft.Head = null;
            }
            character.Review = review;
            editor.Character.Review = null;
            editor.Character.Dispose();
            wholeCharacter = character;
            RetainEmbeddedGeometryRole(stagedRole, head, character);
            draft.Character = null;
            currentLibraryCharacter = null;
            displayedName = $"{displayedName ?? "人物"} · 身形";
            Text = $"Human鸭 — {displayedName}";
            scene = face;
            showWholeCharacter = true;
            showOriginalCharacter = poseDirty = false;
            ShowParts(visible);
            CloseBodyEditor(editor);
            if (review is not null)
                BindWholeMeasures(review, select: false);
            status.Text = "身形已应用 · 可另存人物或导出头身 DNA";
        }
        catch (OperationCanceledException) { status.Text = "已取消应用，可继续编辑身形"; }
        catch (Exception error)
        {
            status.Text = "应用身形失败";
            if (!closing)
            {
                bodyParameters.SetProgress(error.Message, error: true);
                ShowError(error.Message, "身体参数", error);
            }
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal Task CancelBodyEditAsync() => bodyEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeBodyEditAsync(editor) : Task.CompletedTask;

    private async Task RestoreBeforeBodyEditAsync(BodyEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复编辑前的整人预览", keepLiveUnreal: true);
        try
        {
            bodyPreviewCancellation?.Cancel();
            if (bodyPreviewTask is { } previewing)
                await previewing;
            await StopBodyApexWarmupAsync(editor);
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(editor.PreviousScene, ViewSize, editor.PreviousCamera);
            camera = editor.PreviousCamera;
            CloseBodyEditor(editor);
            status.Text = "已取消身形调整";
        }
        catch (Exception error)
        {
            if (!closing)
                ShowError(error.Message, "退出身体参数", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private void CloseBodyEditor(BodyEditor editor)
    {
        editor.Dispose();
        bodyEditor = null;
        info.Text = Hint;
    }
}
