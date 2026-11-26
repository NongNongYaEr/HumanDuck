using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record PreparedBicepEdit(BodyEditPlan Base, BodyMeasurements Raw, BodyBicepWarp Warp,
        BodyBicepProfile Profile);

    private sealed record BicepPlanBasis(BodyEditTarget RequestedBase, BodyEditPlan Base, DnaDocument Body,
        ExactBodyMeasurement.Evaluator Evaluator, float HeadTop, float CollarBottom, BodyBicepProfile Profile,
        bool OwnsBody) : IDisposable
    {
        public void Dispose()
        {
            Evaluator.Dispose();
            if (OwnsBody)
                Body.Dispose();
        }
    }

    private static bool ShouldRebaseBicep(BodyEditor editor, BodyEditTarget target, BodyMeasurements pins, BodyEditPlan? prior)
    {
        if (pins.Bicep <= 0 || pins.ShoulderApex > 0)
            return false;
        var baseTarget = BicepBaseTarget(target);
        var existing = prior?.Bicep?.Base;
        float original = (existing?.Target == baseTarget ? existing.Exact.Values : null)?["Bicep"] ??
            editor.ExactBaseline.Values!["Bicep"];
        return existing?.Target == baseTarget || pins.Bicep > original * 1.17f;
    }

    private static BodyEditTarget BicepBaseTarget(BodyEditTarget target)
    {
        var pins = target.Exact.GetValueOrDefault() with { Bicep = 0 };
        return target with { Exact = pins == default ? null : pins };
    }

    private static BodyEditPlan? PrepareRebasedBicep(BodyEditor editor, BodyEditTarget target, BodyMeasurements pins,
        BodyEditPlan? prior, BodyBicepProfile profile, CancellationToken token)
    {
        var baseTarget = BicepBaseTarget(target);
        var basis = editor.BicepBasis;
        if (basis?.RequestedBase != baseTarget || basis.Profile != profile)
        {
            var oldBase = prior?.Bicep?.Base ?? prior;
            var basePlan = oldBase?.Target == baseTarget ? oldBase :
                PrepareBodyEditPlan(editor, baseTarget, token, oldBase is null ? null :
                    new(oldBase.Target, oldBase.Neutral, oldBase.Actual, oldBase.Exact, oldBase));
            if (basePlan is null || CreateRebasedBicepBasis(editor, baseTarget, basePlan, profile, token) is not { } replacement)
                return null;
            basis?.Dispose();
            basis = editor.BicepBasis = replacement;
        }

        var desired = default(BodyMeasurements) with { Bicep = pins.Bicep };
        const string upperArm = "Upper Arm Length";
        for (int correction = 0; ; correction++)
        {
            var evaluator = basis.Evaluator;
            float original = evaluator.SurfaceBaselineCm(BodyMeasure.Bicep, token);
            var limits = evaluator.SurfaceTargetBounds(BodyMeasure.Bicep, original, token);
            var starting = evaluator.Baseline with { Bicep = original };
            var raw = ExactBodyTargetSolver.SolvePinned(starting, desired, starting with { Bicep = limits.Minimum },
                starting with { Bicep = limits.Maximum }, (candidate, cancellation) =>
                    evaluator.MeasureRebasedBicep(candidate, profile, cancellation, ["Bicep"]), token);
            var warp = evaluator.BicepWarp(raw, token);
            if (warp is null)
                return null;

            var origin = basis.Base;
            if (pins.UpperArm > 0 && warp.Value.Scale > .17f && correction < 5)
            {
                var readings = evaluator.MeasureRebasedBicep(raw, profile, token, [upperArm]);
                float error = pins.UpperArm - readings[upperArm];
                if (MathF.Abs(error) > .008f)
                {
                    // This is an internal base length. The final mesh still has to meet the original
                    // upper-arm length together with all other requested pins and the full pose checks.
                    float nextLength = origin.Exact.Values![upperArm] + error;
                    if (!float.IsFinite(nextLength) || nextLength <= 0)
                        break;
                    var coreTarget = baseTarget with { Exact = baseTarget.Exact.GetValueOrDefault() with { UpperArm = nextLength } };
                    var basePlan = PrepareBodyEditPlan(editor, coreTarget, token,
                        new(origin.Target, origin.Neutral, origin.Actual, origin.Exact, origin));
                    if (basePlan is null || CreateRebasedBicepBasis(editor, baseTarget, basePlan, profile, token) is not { } replacement)
                        break;
                    basis.Dispose();
                    basis = editor.BicepBasis = replacement;
                    continue;
                }
            }

            using var checkedBody = basis.Body.CreateRebasedBicepCandidate(basis.HeadTop, basis.CollarBottom, raw, warp.Value, profile, token);
            var body = checkedBody.ReadMeasurementMesh().Positions;
            var plan = PreviewBodyEditPlan(editor, target, body, origin.HeadPositions, origin.Actual, origin.HeadTranslation,
                token, origin.Solution, warpHead: origin.Solution is { AcrossShoulder: not 0 } || origin.Solution?.Neck.HasValue == true);
            return plan with { Bicep = new(origin, raw, warp.Value, profile) };
        }
        return null;
    }

    private static BicepPlanBasis? CreateRebasedBicepBasis(BodyEditor editor, BodyEditTarget requestedBase, BodyEditPlan origin,
        BodyBicepProfile profile, CancellationToken token)
    {
        var ownedBody = PrepareCoreBodyCandidate(editor, origin, token);
        var body = ownedBody ?? editor.Character.Body;
        try
        {
            var (top, collar) = origin.HeadTranslation != Vector3.Zero || origin.Solution is { AcrossShoulder: not 0 } ||
                origin.Solution?.Neck.HasValue == true ? WholeCharacter.BodyEditBounds(origin.Neutral, token) :
                (editor.HeadTop, editor.CollarBottom);
            var snapshot = new BodyMeasurementSnapshot(origin.Exact.Values!, origin.Exact.Contours!);
            var evaluator = ExactBodyMeasurement.PrepareRebasedBodyEvaluator(editor.Head, body, top, collar,
                origin.HeadPositions, origin.BodyPositions, snapshot, token);
            return new(requestedBase, origin, body, evaluator, top, collar, profile, ownedBody is not null);
        }
        catch
        {
            ownedBody?.Dispose();
            throw;
        }
    }

    private static BodyDraft MaterializeRebasedBicep(BodyEditor editor, BodyEditPlan plan, PreparedBicepEdit bicep,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        using var origin = MaterializeBodyEditPlan(editor, bicep.Base, token,
            new BodyEditProgress(progress, 0, 65, "生成已固定的上臂与前臂"));
        var source = origin.Character!.Body;
        var (top, collar) = origin.Head is null ? (editor.HeadTop, editor.CollarBottom) :
            WholeCharacter.BodyEditBounds(origin.Neutral, token);
        string? scratch = CreateFitScratch();
        DnaDocument? body = null;
        try
        {
            if (bicep.Profile == BodyBicepProfile.Standard)
                body = source.EditBody(scratch, top, collar, bicep.Raw, token,
                    new BodyEditProgress(progress, 65, 88, "更新上臂围与各级网格"), bicep: bicep.Warp);
            else
            {
                using var checkedBody = source.CreateRebasedBicepCandidate(top, collar, bicep.Raw, bicep.Warp, bicep.Profile, token);
                body = checkedBody.CopyBody(scratch, token);
            }
            scratch = null;
            var draft = FinishBodyDraft(editor, plan.Target, body, origin.Head, plan.Actual, plan.AcrossShoulderOffset,
                token, progress);
            origin.Head = null;
            body = null;
            return draft;
        }
        finally
        {
            body?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
        }
    }
}
