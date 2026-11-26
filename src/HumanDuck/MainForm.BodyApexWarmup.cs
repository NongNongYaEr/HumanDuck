using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private static bool IsBaselineApexRequest(BodyEditor editor, BodyEditTarget request)
    {
        var pins = request.Exact.GetValueOrDefault();
        return pins.ShoulderApex > 0 && !editor.ChangesShape(ShoulderApexBaseTarget(request));
    }

    private static BodyEditTarget ShoulderApexBaseTarget(BodyEditTarget request)
    {
        var pins = request.Exact.GetValueOrDefault() with { ShoulderApex = 0 };
        return request with { Exact = pins == default ? null : pins };
    }

    private static void WarmBodyApexDuringDrag(BodyEditor editor, BodyEditTarget target)
    {
        if (editor.ExactGestureMeasure != BodyMeasure.ShoulderApex || target.Exact is not { ShoulderApex: > 0 } pins)
            return;
        var key = ShoulderApexBaseTarget(target);
        if (!editor.ChangesShape(key))
            editor.ApexWarmup.Queue(editor, pins.ShoulderApex, key, null, baseline: true);
        else if (!target.HasSemanticChange && !HasNeckTargets(pins))
        {
            var accepted = editor.ReleasePreview?.Plan;
            editor.ApexWarmup.Queue(editor, pins.ShoulderApex, key, accepted?.Target == key ? accepted : null, baseline: false);
        }
    }

    private static Task StopBodyApexWarmupAsync(BodyEditor editor) => editor.ApexWarmup.StopAsync();

    private static void WarmBodyApexAtOpen(BodyEditor editor)
    {
        if (editor.BaselineDragSource is not null)
            editor.ApexWarmup.QueueNeutral(editor);
    }

    private sealed class BodyApexWarmup : IDisposable
    {
        private readonly object gate = new();
        private Task? pending;
        private CancellationTokenSource? cancellation;
        private ExactBodyMeasurement.Evaluator? evaluator;
        private BodyShoulderApexPath? path;
        private BodyMeasurements pathPins;
        private RebasedShoulderApex? rebased;
        private float requested;

        internal void QueueNeutral(BodyEditor editor) => Start(token =>
        {
            // Both continuations are deterministic. Yield the gate between steps so an actual
            // request can complete on the existing route even if preparation is still running.
            bool lower = true, upper = true;
            for (int step = 0; step < 62 && (lower || upper); step++)
            {
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (pathPins != default)
                        break;
                    var route = GetPath(editor, default, token);
                    if (lower && (step % 2 == 0 || !upper))
                        lower = route.WarmNextTick(route.ReferenceCm - .31f, token);
                    else if (upper)
                        upper = route.WarmNextTick(route.ReferenceCm + .31f, token);
                }
            }
        });

        internal void Queue(BodyEditor editor, float targetCm, BodyEditTarget key, BodyEditPlan? basePlan, bool baseline)
        {
            Volatile.Write(ref requested, targetCm);
            Start(token =>
            {
                for (int step = 0; step < 30; step++)
                {
                    lock (gate)
                    {
                        token.ThrowIfCancellationRequested();
                        var route = baseline ? GetPath(editor, key.Exact.GetValueOrDefault(), token) :
                            GetRebased(editor, key, basePlan, token)?.Path;
                        if (route is null || !route.WarmNextTick(Volatile.Read(ref requested), token))
                            break;
                    }
                }
            });
        }

        private void Start(Action<CancellationToken> warm)
        {
            if (pending is { IsCompleted: false })
                return;
            cancellation?.Dispose();
            cancellation = new();
            var token = cancellation.Token;
            pending = Task.Run(() =>
            {
                try { warm(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
                {
                    // The checked release reports invalid targets, while warming remains optional.
                    System.Diagnostics.Trace.WriteLine(error);
                }
            });
        }

        internal BodyEditPlan? PrepareRebased(BodyEditor editor, BodyEditTarget request, BodyEditTarget key,
            BodyEditPlan? basePlan, BodyEditPlan? previous, CancellationToken token)
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (rebased?.Base.Target != key)
                {
                    var prior = previous?.ApexBase;
                    basePlan ??= PrepareBodyEditPlan(editor, key, token, prior is null ? null :
                        new(prior.Target, prior.Neutral, prior.Actual, prior.Exact, prior));
                }
                if (GetRebased(editor, key, basePlan, token) is not { } source)
                    return null;
                if (previous is { Apex: { } old, ApexBase: { } oldBase } &&
                    IsNearbyBaseEdit(key, oldBase) &&
                    source.Path.TrySolveRebased(request.Exact!.Value.ShoulderApex, old, oldBase.Exact.Values!, token) is { } nearby)
                {
                    try { return PreviewRebasedShoulderApex(editor, source, request, token, nearby); }
                    catch (Exception error) when (error is ExactBodyCandidateRejectedException or InvalidDataException) { }
                }
                return PreviewRebasedShoulderApex(editor, source, request, token);
            }
        }

        private static bool IsNearbyBaseEdit(BodyEditTarget next, BodyEditPlan previous)
        {
            if ((next with { Exact = null }) != (previous.Target with { Exact = null }))
                return false;
            var from = previous.Target.Exact.GetValueOrDefault();
            var to = next.Exact.GetValueOrDefault();
            int changed = 0;
            foreach (var axis in ExactBodyTargetSolver.EditableMeasures)
            {
                if (from[axis] == to[axis])
                    continue;
                if (to[axis] <= 0 || ++changed > 1)
                    return false;
                float old = from[axis] > 0 ? from[axis] : previous.Exact.Values![ExactBodyTargetSolver.Name(axis)];
                float limit = ExactBodyTargetSolver.Measures.Contains(axis) ? 4 : .35f;
                if (MathF.Abs(old - to[axis]) > limit)
                    return false;
            }
            return changed == 1;
        }

        private RebasedShoulderApex? GetRebased(BodyEditor editor, BodyEditTarget key, BodyEditPlan? basePlan, CancellationToken token)
        {
            if (rebased?.Base.Target == key)
                return rebased;
            if (basePlan is null || CreateRebasedShoulderApex(editor, basePlan, token) is not { } source)
                return null;
            rebased?.Dispose();
            rebased = source;
            return rebased;
        }

        internal BodyEditPlan Prepare(BodyEditor editor, BodyEditTarget request, CancellationToken token)
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                var route = GetPath(editor, ShoulderApexBaseTarget(request).Exact.GetValueOrDefault(), token);
                var apex = route.Solve(request.Exact!.Value.ShoulderApex, token);
                var candidate = evaluator!;
                candidate.FillShoulderApex(apex.Raw, apex.Warp, token);
                var plan = PreviewBodyEditPlan(editor, request, candidate.BodyCandidatePositions, candidate.HeadSourcePositions,
                    editor.Baseline, Vector3.Zero, token);
                route.ValidateReadback(plan.Exact.Values!, apex.PreserveUnpinnedTorso);
                return plan with { Apex = apex };
            }
        }

        private BodyShoulderApexPath GetPath(BodyEditor editor, BodyMeasurements pins, CancellationToken token)
        {
            // Baseline routes only consult these four pin flags. All other pins are checked
            // against the actual candidate by PreviewBodyEditPlan before it can be shown.
            pins = default(BodyMeasurements) with
            {
                Chest = pins.Chest, Underbust = pins.Underbust, BustSpan = pins.BustSpan, FrontInterscye = pins.FrontInterscye
            };
            if (path is not null && pathPins == pins)
                return path;

            var exact = editor.ExactBaseline;
            var source = editor.BaselineDragSource;
            var meshes = source is not null ? (source.HeadMesh, source.BodyMesh) : ((RawDnaMeasurementMesh, RawDnaMeasurementMesh)?)null;
            var snapshot = new BodyMeasurementSnapshot(exact.Values!, exact.Contours!);
            var candidate = ExactBodyMeasurement.PrepareEvaluator(editor.Head, editor.Character.Body, editor.HeadTop,
                editor.CollarBottom, editor.Baseline, token, meshes, snapshot);
            try
            {
                var replacement = new BodyShoulderApexPath(candidate, editor.Baseline, token, pins);
                evaluator?.Dispose();
                path = replacement;
                pathPins = pins;
                evaluator = candidate;
                return path;
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }

        internal Task StopAsync()
        {
            cancellation?.Cancel();
            return pending ?? Task.CompletedTask;
        }

        public void Dispose()
        {
            cancellation?.Cancel();
            lock (gate)
            {
                evaluator?.Dispose();
                rebased?.Dispose();
            }
            cancellation?.Dispose();
        }
    }
}
