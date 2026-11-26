using System.Numerics;

namespace HumanDuck;

internal sealed class BodyShoulderApexPath
{
    internal const float OffsetLimitCm = .99f;
    private const float RecheckMotionMm = .35f;
    private const float RecheckGuideMm = .90f;
    private const float ContinuationRangeCm = .305f;
    private const float EndpointToleranceCm = .006f;
    private static readonly BodyMeasure[] TorsoMeasures = [BodyMeasure.Chest, BodyMeasure.Underbust, BodyMeasure.BustSpan, BodyMeasure.FrontInterscye];
    private static readonly string[] MeasurementNames = [.. TorsoMeasures.Select(ExactBodyTargetSolver.Name), "Shoulder to Apex"];
    private static readonly string[] MotionGuideNames = ["Chest"];
    private readonly ExactBodyMeasurement.Evaluator evaluator;
    private readonly BodyMeasurements profile;
    private readonly BodyShoulderApexFrame frame;
    private readonly float[] initial, minimum, maximum, measured;
    private readonly BodyMeasurements pinned;
    private readonly Dictionary<int, float[]> samples = [];
    private readonly Dictionary<int, float[]> distantSamples = [];
    private readonly Dictionary<float, float[]> extendedSamples = [];
    private readonly int firstLower, firstUpper;
    private int nextLower, nextUpper;

    internal readonly record struct Solution(BodyMeasurements Raw, BodyShoulderApexWarp Warp, bool PreserveUnpinnedTorso);

    internal float ReferenceCm => measured[^1];

    internal BodyShoulderApexPath(ExactBodyMeasurement.Evaluator evaluator, BodyMeasurements profile, CancellationToken token,
        BodyMeasurements pinned = default)
    {
        this.evaluator = evaluator;
        this.profile = profile;
        this.pinned = pinned;
        frame = evaluator.ShoulderApexFrame(token);
        initial = new float[6];
        minimum = new float[6];
        maximum = new float[6];
        for (int i = 0; i < TorsoMeasures.Length; i++)
        {
            var measure = TorsoMeasures[i];
            float source = evaluator.SurfaceBaselineCm(measure, token);
            // Keep the local continuation stable. Large requests retry with the full regional search.
            float range = measure switch
            {
                BodyMeasure.Chest => .04f * source,
                BodyMeasure.Underbust => .027f * source,
                BodyMeasure.BustSpan => 1.12f,
                BodyMeasure.FrontInterscye => .84f,
                _ => throw new ArgumentOutOfRangeException(nameof(measure))
            };
            initial[i] = source;
            minimum[i] = source - range;
            maximum[i] = source + range;
        }
        minimum[4] = minimum[5] = -OffsetLimitCm;
        maximum[4] = maximum[5] = OffsetLimitCm;
        measured = Measure(initial, token);
        firstLower = nextLower = (int)MathF.Ceiling(ReferenceCm * 100 - .0001f) - 1;
        firstUpper = nextUpper = (int)MathF.Floor(ReferenceCm * 100 + .0001f) + 1;
    }

    internal Solution Solve(float targetCm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (MathF.Abs(targetCm - ReferenceCm) < .00001f)
            return State(initial);
        float delta = targetCm - ReferenceCm;
        if (!float.IsFinite(targetCm) || targetCm <= 0)
            throw Unreachable(targetCm);
        if (MathF.Abs(delta) <= 1.1f)
        {
            try
            {
                var local = MathF.Abs(delta) <= ContinuationRangeCm ? SolveContinuation(targetCm, token) :
                    SolveDistant(targetCm, token);
                if (local is not null)
                    return State(local);
            }
            catch (ExactBodyCandidateRejectedException)
            {
                // A local compensation may be infeasible although the full support can reach the target.
            }
        }
        return State(SolveExtended(targetCm, token), preserveUnpinnedTorso: false);
    }

    internal Solution? TrySolveRebased(float targetCm, Solution previous,
        IReadOnlyDictionary<string, float> previousBase, CancellationToken token)
    {
        if (previous.PreserveUnpinnedTorso && MathF.Abs(targetCm - ReferenceCm) > ContinuationRangeCm)
            return null;
        var seed = (float[])initial.Clone();
        for (int i = 0; i < TorsoMeasures.Length; i++)
            seed[i] += previous.Raw[TorsoMeasures[i]] - previousBase[MeasurementNames[i]];
        seed[4] = previous.Warp.OffsetCm.X;
        seed[5] = previous.Warp.OffsetCm.Y;
        if (!previous.PreserveUnpinnedTorso)
            return TrySolveExtendedSeed(targetCm, seed, token) is { } extended ? State(extended, preserveUnpinnedTorso: false) : null;
        for (int i = 0; i < seed.Length; i++)
            if (seed[i] < minimum[i] || seed[i] > maximum[i])
                return null;

        var targets = (float[])measured.Clone();
        targets[^1] = targetCm;
        var numerics = new BodyShoulderApexNumerics(parameters => Measure(parameters, token), minimum, maximum);
        // Keep the previous upward offset when possible, as the checked local continuation does.
        var fit = numerics.Solve(seed, targets, fixedAxis: 4, fixedValue: seed[4], useAlternateProbes: false) ??
            numerics.Solve(seed, targets, useAlternateProbes: false);
        return fit is null ? null : State(fit);
    }

    private float[] SolveContinuation(float targetCm, CancellationToken token)
    {
        int direction = targetCm > ReferenceCm ? 1 : -1;
        int tick = (int)MathF.Round(targetCm * 100);
        if (samples.TryGetValue(tick, out var cached) && MathF.Abs(tick / 100f - targetCm) < .00001f)
            return cached;
        int stop = direction > 0 ? (int)MathF.Floor(targetCm * 100 + .0001f) : (int)MathF.Ceiling(targetCm * 100 - .0001f);
        int first = direction > 0 ? firstUpper : firstLower;
        if (direction * (stop - first) < 0)
            return SolveStep(initial, targetCm, token);
        ref int next = ref (direction > 0 ? ref nextUpper : ref nextLower);
        if (samples.TryGetValue(stop, out var known))
            return MathF.Abs(stop / 100f - targetCm) < .00001f ? known : SolveStep(known, targetCm, token);

        var previous = samples.GetValueOrDefault(next - direction) ?? initial;
        while (direction * (stop - next) >= 0)
        {
            previous = SolveStep(previous, next / 100f, token);
            samples.Add(next, previous);
            next += direction;
        }
        return MathF.Abs((next - direction) / 100f - targetCm) < .00001f ? previous : SolveStep(previous, targetCm, token);
    }

    private float[]? SolveDistant(float targetCm, CancellationToken token)
    {
        int tick = (int)MathF.Round(targetCm * 100);
        bool cacheable = MathF.Abs(targetCm - tick / 100f) < .00001f;
        if (cacheable && distantSamples.TryGetValue(tick, out var cached))
            return cached;

        float[] targets = (float[])measured.Clone();
        targets[^1] = targetCm;
        var numerics = new BodyShoulderApexNumerics(parameters => Measure(parameters, token), minimum, maximum);
        float delta = targetCm - ReferenceCm;
        int anchor = delta > 0 ? (int)MathF.Floor((ReferenceCm + ContinuationRangeCm) * 100) :
            (int)MathF.Ceiling((ReferenceCm - ContinuationRangeCm) * 100);
        float anchorCm = anchor / 100f;
        float[]? fit = null;
        try
        {
            _ = SolveContinuation(anchorCm, token);
            if (samples.TryGetValue(anchor, out var previous))
            {
                // Start from the accepted near-range shape so crossing the continuation boundary remains smooth.
                var preferred = (float[])previous.Clone();
                preferred[4] -= targetCm - anchorCm;
                fit = Fit(preferred) ?? Fit(previous);
            }
        }
        catch (ExactBodyCandidateRejectedException)
        {
            // Other candidates below can reach a distant target even if this continuation branch ends early.
        }

        fit ??= FitFromBaseline();
        if (cacheable && fit is not null)
            distantSamples.Add(tick, fit);
        return fit;

        float[]? Fit(float[] seed) => numerics.Solve(seed, targets, useAlternateProbes: false, toleranceCm: EndpointToleranceCm);

        float[]? FitFromBaseline()
        {
            // Explore upward and forward combinations while keeping all four measured torso dimensions locked.
            ReadOnlySpan<Vector2> directions = [new(-1, 0), new(-.7f, .7f), new(-.4f, 1.1f), Vector2.Zero,
                new(-1.15f, -.15f), new(-.75f, -.65f), new(0, 1.6f)];
            float[]? best = null;
            float bestOffset = float.PositiveInfinity;
            foreach (var direction in directions)
            {
                var seed = (float[])initial.Clone();
                seed[4] = direction.X * delta;
                seed[5] = direction.Y * delta;
                if (Fit(seed) is not { } candidate)
                    continue;
                float offset = new Vector2(candidate[4], candidate[5]).Length();
                if (offset < bestOffset)
                {
                    best = candidate;
                    bestOffset = offset;
                }
                if (offset < MathF.Abs(delta) * 1.15f)
                    break;
            }
            return best;
        }
    }

    private float[] SolveExtended(float targetCm, CancellationToken token)
    {
        if (extendedSamples.TryGetValue(targetCm, out var cached))
            return cached;

        var (numerics, targets, read, _, _) = ExtendedNumerics(targetCm, token);
        // Use the measured response of the landmarks to seed large edits. The native field checks
        // the available support and actual skin triangles for every attempted displacement.
        float delta = targetCm - ReferenceCm;
        var seed = (float[])initial.Clone();
        seed[4] = .01f;
        float upResponse = (read(seed)[^1] - ReferenceCm) * 100;
        seed[4] = 0;
        seed[5] = .01f;
        float forwardResponse = (read(seed)[^1] - ReferenceCm) * 100;
        var direction = new Vector2(upResponse, forwardResponse);
        if (direction.LengthSquared() > .01f)
            direction /= direction.LengthSquared();

        ReadOnlySpan<Vector2> seeds = [direction, new(-1, 0), new(-.9f, .5f), new(-.9f, -.5f), Vector2.Zero];
        foreach (var candidate in seeds)
        {
            token.ThrowIfCancellationRequested();
            seed[4] = candidate.X * delta;
            seed[5] = candidate.Y * delta;
            var fit = numerics.Solve(seed, targets, useAlternateProbes: false, toleranceCm: EndpointToleranceCm,
                projectLocal: false, stepLimitCm: .7f);
            if (fit is null)
                continue;
            extendedSamples.Add(targetCm, fit);
            return fit;
        }
        throw Unreachable(targetCm);
    }

    private float[]? TrySolveExtendedSeed(float targetCm, float[] seed, CancellationToken token)
    {
        var (numerics, targets, _, lower, upper) = ExtendedNumerics(targetCm, token);
        for (int i = 0; i < seed.Length; i++)
            seed[i] = Math.Clamp(seed[i], lower[i], upper[i]);
        return numerics.Solve(seed, targets, useAlternateProbes: false, toleranceCm: EndpointToleranceCm,
            projectLocal: false, stepLimitCm: .7f);
    }

    private (BodyShoulderApexNumerics Solver, float[] Targets, Func<float[], float[]> Read, float[] Minimum, float[] Maximum)
        ExtendedNumerics(float targetCm, CancellationToken token)
    {
        var axes = Enumerable.Range(0, TorsoMeasures.Length).Where(axis => pinned[TorsoMeasures[axis]] > 0)
            .Append(TorsoMeasures.Length).ToArray();
        var names = axes.Select(axis => MeasurementNames[axis]).ToArray();
        var targets = axes.Select(axis => measured[axis]).ToArray();
        targets[^1] = targetCm;
        var lower = (float[])minimum.Clone();
        var upper = (float[])maximum.Clone();
        for (int i = 0; i < TorsoMeasures.Length; i++)
        {
            if (axes.Length == 1)
                lower[i] = upper[i] = initial[i];
            else
                (lower[i], upper[i]) = evaluator.SurfaceTargetBounds(TorsoMeasures[i], initial[i], token);
        }
        lower[4] = lower[5] = float.NegativeInfinity;
        upper[4] = upper[5] = float.PositiveInfinity;

        float[] Read(float[] parameters)
        {
            var (raw, warp, _) = State(parameters);
            var actual = evaluator.MeasureShoulderApex(raw, warp, token, names);
            return names.Select(name => actual[name]).ToArray();
        }

        return (new(Read, lower, upper), targets, Read, lower, upper);
    }

    internal bool WarmNextTick(float targetCm, CancellationToken token)
    {
        bool increasing = targetCm > ReferenceCm;
        float nextCm = (increasing ? nextUpper : nextLower) / 100f;
        if (MathF.Abs(nextCm - ReferenceCm) > ContinuationRangeCm ||
            (increasing ? nextCm > targetCm : nextCm < targetCm))
            return false;
        SolveContinuation(nextCm, token);
        return true;
    }

    internal void ValidateReadback(IReadOnlyDictionary<string, float> actual, bool preserveUnpinnedTorso)
    {
        for (int i = 0; i < TorsoMeasures.Length; i++)
        {
            if (!preserveUnpinnedTorso && pinned[TorsoMeasures[i]] <= 0)
                continue;
            if (!actual.TryGetValue(MeasurementNames[i], out float current) ||
                MathF.Abs(current - measured[i]) > ExactBodyTargetSolver.ToleranceCm)
                throw new InvalidDataException($"肩至胸点写入后的 {MeasurementNames[i]} 超出固定尺寸容差。");
        }
    }

    private float[] SolveStep(float[] previous, float targetCm, CancellationToken token)
    {
        float[] targets = (float[])measured.Clone();
        targets[^1] = targetCm;
        var before = Snapshot(previous, token);
        Vector3[] priorPositions = evaluator.BodyCandidatePositions.ToArray();
        var numerics = new BodyShoulderApexNumerics(parameters => Measure(parameters, token), minimum, maximum);
        var fit = numerics.Solve(previous, targets, fixedAxis: 4, fixedValue: previous[4]);
        var bestMotion = fit is null ? (Body: float.PositiveInfinity, Guide: float.PositiveInfinity) : Motion(fit);

        // These comparisons select among already valid candidates. Mesh validity is checked by the native predictor and writer.
        if (fit is null || bestMotion.Body > RecheckMotionMm || bestMotion.Guide > RecheckGuideMm)
        {
            Consider(numerics.Solve(previous, targets));
            foreach (float offset in new[] { .004f, -.004f, .008f, -.008f, .013f, -.013f, .019f, -.019f, .025f, -.025f })
            {
                Consider(numerics.Solve(previous, targets, fixedAxis: 4, fixedValue: previous[4] + offset));
                if (Score(bestMotion) <= .17f)
                    break;
            }
            if (bestMotion.Guide > RecheckGuideMm)
                foreach (float offset in new[] { .004f, -.004f, .009f, -.009f, .016f, -.016f, .024f, -.024f })
                {
                    Consider(numerics.Solve(previous, targets, fixedAxis: 5, fixedValue: previous[5] + offset));
                    if (bestMotion.Guide <= RecheckGuideMm && bestMotion.Body <= RecheckMotionMm)
                        break;
                }
        }
        return fit ?? throw Unreachable(targetCm);

        void Consider(float[]? candidate)
        {
            if (candidate is null)
                return;
            var motion = Motion(candidate);
            if (Score(motion) >= Score(bestMotion))
                return;
            fit = candidate;
            bestMotion = motion;
        }

        (float Body, float Guide) Motion(float[] candidate)
        {
            var after = Snapshot(candidate, token);
            return (MaximumMotionMm(priorPositions, evaluator.BodyCandidatePositions),
                MaximumMotionMm(before.Contours["Chest"].Points, after.Contours["Chest"].Points));
        }
    }

    private static ExactBodyCandidateRejectedException Unreachable(float targetCm) =>
        new($"当前身形无法生成通过校验的肩至胸点 {targetCm:0.00} cm。");

    private static float Score((float Body, float Guide) motion) => motion.Body +
        (motion.Body > RecheckMotionMm ? 2 : motion.Guide > RecheckGuideMm ? .4f : 0);

    private static float MaximumMotionMm(ReadOnlySpan<Vector3> before, ReadOnlySpan<Vector3> after)
    {
        if (before.Length != after.Length)
            return float.PositiveInfinity;
        float maximum = 0;
        for (int i = 0; i < before.Length; i++)
            maximum = MathF.Max(maximum, Vector3.DistanceSquared(before[i], after[i]));
        return MathF.Sqrt(maximum) * 10;
    }

    private Solution State(float[] parameters, bool preserveUnpinnedTorso = true) => new(profile with
    {
        Chest = parameters[0], Underbust = parameters[1], BustSpan = parameters[2], FrontInterscye = parameters[3]
    }, new(frame, new(parameters[4], parameters[5])), preserveUnpinnedTorso);

    private float[] Measure(float[] parameters, CancellationToken token)
    {
        var (raw, warp, _) = State(parameters);
        var values = evaluator.MeasureShoulderApex(raw, warp, token, MeasurementNames);
        return MeasurementNames.Select(name => values[name]).ToArray();
    }

    private BodyMeasurementSnapshot Snapshot(float[] parameters, CancellationToken token)
    {
        var (raw, warp, _) = State(parameters);
        return evaluator.MeasureShoulderApexWithContours(raw, warp, token, MotionGuideNames);
    }
}
