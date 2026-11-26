namespace HumanDuck;

internal sealed class ExactBodyCandidateRejectedException(string message) : InvalidOperationException(message);

internal readonly record struct BodyCircumferenceLocks(float? Waist = null, float? Hip = null)
{
    internal bool Any => Waist.HasValue || Hip.HasValue;

    internal float? this[BodyMeasure measure] => measure switch
    {
        BodyMeasure.Waist => Waist,
        BodyMeasure.Hip => Hip,
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };

    internal BodyMeasurements ApplyTo(BodyMeasurements baseline) => baseline with
    {
        Waist = Waist ?? baseline.Waist,
        Hip = Hip ?? baseline.Hip
    };
}

internal static class ExactBodyTargetSolver
{
    internal const float ToleranceCm = .02f;
    internal const float AcrossShoulderRangeCm = .45f;
    internal const float ChestRangeCm = 2f;
    internal const float ThighRangeCm = 1.5f;
    internal const float NeckRangeCm = 1f;
    internal const float CalfRangeCm = 2f;
    internal const float ForearmRangeCm = 2f;
    internal const float BicepRangeCm = 2f;
    internal const float WristRangeCm = 1f;
    internal const float ElbowRangeCm = 1f;
    internal const float KneeRangeCm = 1f;
    internal const float HandRangeCm = 1f;
    internal const float UnderbustRangeCm = 1f;
    internal const float BustSpanRangeCm = .50f;
    internal const float FrontInterscyeRangeCm = .50f;
    internal const float ShoulderApexRangeCm = .30f;
    internal const float NeckToWaistRangeCm = 1f;
    internal const float NeckBaseRangeCm = .50f;
    internal const float NeckLengthRangeCm = .25f;
    private const float SolverToleranceCm = .002f;
    private const float DifferenceStepCm = .15f;
    private const int IterationLimit = 9;
    private static readonly BodyMeasure[] Circumferences = [BodyMeasure.Waist, BodyMeasure.Hip];

    internal static IReadOnlyList<BodyMeasure> Measures { get; } = Array.AsReadOnly<BodyMeasure>(
        [BodyMeasure.Height, BodyMeasure.Waist, BodyMeasure.Hip, BodyMeasure.HighHip,
            BodyMeasure.UpperArm, BodyMeasure.LowerArm, BodyMeasure.Inseam]);
    internal static IReadOnlyList<BodyMeasure> SurfaceDimensions { get; } = Array.AsReadOnly<BodyMeasure>(
        [BodyMeasure.Chest, BodyMeasure.Thigh, BodyMeasure.Neck, BodyMeasure.Calf, BodyMeasure.Forearm, BodyMeasure.Bicep,
            BodyMeasure.Wrist, BodyMeasure.Elbow, BodyMeasure.Knee, BodyMeasure.Hand, BodyMeasure.Underbust, BodyMeasure.BustSpan,
            BodyMeasure.FrontInterscye]);
    internal static IReadOnlyList<BodyMeasure> NeckDimensions { get; } = Array.AsReadOnly<BodyMeasure>(
        [BodyMeasure.NeckToWaist, BodyMeasure.NeckBase, BodyMeasure.NeckLength]);
    private static readonly BodyMeasure[] BasePinnedDimensions = [.. Measures, .. SurfaceDimensions, BodyMeasure.ShoulderApex];
    private static readonly BodyMeasure[] PinnedDimensions = [.. BasePinnedDimensions, .. NeckDimensions];
    internal static IReadOnlyList<BodyMeasure> EditableMeasures { get; } = Array.AsReadOnly<BodyMeasure>(
        [.. Measures, BodyMeasure.Chest, BodyMeasure.Thigh, BodyMeasure.Neck, BodyMeasure.Shoulder, BodyMeasure.Calf, BodyMeasure.Forearm,
            BodyMeasure.Bicep, BodyMeasure.Wrist, BodyMeasure.Elbow, BodyMeasure.Knee, BodyMeasure.Hand, BodyMeasure.Underbust,
            BodyMeasure.BustSpan, BodyMeasure.FrontInterscye, BodyMeasure.ShoulderApex, .. NeckDimensions]);

    internal static BodyMeasurements ReadNeckDimensions(IReadOnlyDictionary<string, float>? actual)
    {
        BodyMeasurements result = default;
        if (actual is not null)
            foreach (var measure in NeckDimensions)
                if (actual.TryGetValue(Name(measure), out float value) && Positive(value))
                    result = result.With(measure, value);
        return result;
    }

    internal static string Name(BodyMeasure measure) => measure switch
    {
        BodyMeasure.Height => "Height",
        BodyMeasure.Shoulder => "Across Shoulder",
        BodyMeasure.Waist => "Waist",
        BodyMeasure.Hip => "Hip",
        BodyMeasure.HighHip => "High Hip",
        BodyMeasure.UpperArm => "Upper Arm Length",
        BodyMeasure.LowerArm => "Lower Arm Length",
        BodyMeasure.Inseam => "Inseam",
        BodyMeasure.Chest => "Chest",
        BodyMeasure.Thigh => "Thigh",
        BodyMeasure.Neck => "Neck",
        BodyMeasure.Calf => "Calf",
        BodyMeasure.Forearm => "Forearm",
        BodyMeasure.Bicep => "Bicep",
        BodyMeasure.Wrist => "Wrist",
        BodyMeasure.Elbow => "Elbow",
        BodyMeasure.Knee => "Knee",
        BodyMeasure.Hand => "Hand Circumference",
        BodyMeasure.Underbust => "Underbust",
        BodyMeasure.BustSpan => "Bust Span",
        BodyMeasure.FrontInterscye => "Front Interscye Length",
        BodyMeasure.ShoulderApex => "Shoulder to Apex",
        BodyMeasure.NeckToWaist => "Neck to Waist",
        BodyMeasure.NeckBase => "Neck Base",
        BodyMeasure.NeckLength => "Neck Length",
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };

    internal static string Label(BodyMeasure measure) => measure switch
    {
        BodyMeasure.Height => "身高",
        BodyMeasure.Shoulder => "过肩长",
        BodyMeasure.Waist => "腰围",
        BodyMeasure.Hip => "臀围",
        BodyMeasure.HighHip => "高臀围",
        BodyMeasure.UpperArm => "上臂长",
        BodyMeasure.LowerArm => "前臂长",
        BodyMeasure.Inseam => "内腿长",
        BodyMeasure.Chest => "胸围",
        BodyMeasure.Thigh => "大腿围",
        BodyMeasure.Neck => "颈围",
        BodyMeasure.Calf => "小腿围",
        BodyMeasure.Forearm => "前臂围",
        BodyMeasure.Bicep => "上臂围",
        BodyMeasure.Wrist => "腕围",
        BodyMeasure.Elbow => "肘围",
        BodyMeasure.Knee => "膝围",
        BodyMeasure.Hand => "手围",
        BodyMeasure.Underbust => "下胸围",
        BodyMeasure.BustSpan => "胸点间距",
        BodyMeasure.FrontInterscye => "前腋间长",
        BodyMeasure.ShoulderApex => "肩至胸点",
        BodyMeasure.NeckToWaist => "颈至腰长",
        BodyMeasure.NeckBase => "颈根围",
        BodyMeasure.NeckLength => "颈长",
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };

    internal static BodyMeasurements FromMeasurements(IReadOnlyDictionary<string, float> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        var values = ReadMeasurements(actual, Measures);
        if (actual.TryGetValue(Name(BodyMeasure.Shoulder), out float shoulder) && Positive(shoulder))
            values = values.With(BodyMeasure.Shoulder, shoulder);
        return values;
    }

    internal static void Validate(BodyMeasurements desired, IReadOnlyDictionary<string, float> actual)
        => ValidateDimensions(desired, actual, Measures);

    internal static void ValidatePinned(BodyMeasurements desired, IReadOnlyDictionary<string, float> actual,
        bool preview = false)
    {
        var axes = PinnedDimensions.Where(axis => desired[axis] > 0).ToArray();
        if (axes.Length != 0)
            ValidateDimensions(desired, actual, axes, preview);
        if (desired.Shoulder > 0)
            ValidateAcrossShoulder(desired.Shoulder, actual, preview);
    }

    private static void ValidateDimensions(BodyMeasurements desired, IReadOnlyDictionary<string, float> actual,
        IReadOnlyList<BodyMeasure> axes, bool preview = false)
    {
        ValidateDesired(desired, axes);
        Sample check = Compare(default, ReadMeasurements(actual, axes), desired, axes);
        if (check.MaxError > ToleranceCm)
            throw ReadbackMismatch(DescribeError(ReadbackLabel(preview), desired, check), preview);
    }

    internal static void ValidateAcrossShoulder(float desired, IReadOnlyDictionary<string, float> actual, bool preview = false)
    {
        if (!Positive(desired))
            throw new ArgumentOutOfRangeException(nameof(desired), "过肩长目标必须为正数。");
        float measured = ReadRequired(actual, BodyMeasure.Shoulder);
        if (Math.Abs(desired - measured) > ToleranceCm)
            throw ReadbackMismatch(ShoulderError(ReadbackLabel(preview), desired, measured), preview);
    }

    private static string ReadbackLabel(bool preview) => preview ? "预览复测未达到目标" : "写出 DNA 后复测未达到目标";

    private static InvalidOperationException ReadbackMismatch(string message, bool preview) =>
        preview ? new ExactBodyCandidateRejectedException(message) : new InvalidOperationException(message);

    internal static BodyMeasurements SolveCircumferences(BodyMeasurements baseline, BodyCircumferenceLocks targets,
        BodyMeasurements minimum, BodyMeasurements maximum,
        Func<BodyMeasurements, CancellationToken, IReadOnlyDictionary<string, float>> measure, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(measure);
        token.ThrowIfCancellationRequested();
        if (targets.Waist.HasValue && targets.Hip.HasValue)
            return SolveDimensions(baseline, targets.ApplyTo(baseline), minimum, maximum, Circumferences, measure, token);
        var axis = targets.Waist.HasValue ? BodyMeasure.Waist : BodyMeasure.Hip;
        return targets[axis] is { } desired
            ? SolveCircumference(baseline, axis, desired, minimum[axis], maximum[axis],
                (candidate, cancellation) => ReadRequired(measure(candidate, cancellation), axis), token)
            : baseline;
    }

    private static BodyMeasurements SolveCircumference(BodyMeasurements baseline, BodyMeasure axis,
        float desired, float minimum, float maximum,
        Func<BodyMeasurements, CancellationToken, float> measure, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(measure);
        token.ThrowIfCancellationRequested();
        if (!Positive(desired))
            throw new ArgumentOutOfRangeException(nameof(desired), $"{Label(axis)}目标必须为正数。");
        if (!Positive(baseline[axis]) || !Positive(minimum) || !Positive(maximum) || minimum > maximum)
            throw new ArgumentException($"{Label(axis)}基准或调整范围无效。");

        float bestInput = Math.Clamp(baseline[axis], minimum, maximum);
        float bestMeasured;
        try { bestMeasured = Evaluate(bestInput); }
        catch (ExactBodyCandidateRejectedException error)
        {
            throw new InvalidOperationException($"当前身形在指定调整范围内无法建立{Label(axis)}求解基准。", error);
        }

        float bestError = MathF.Abs(desired - bestMeasured);
        float direction = MathF.Sign(desired - bestMeasured);
        float near = bestInput, nearMeasured = bestMeasured;
        float far = direction > 0 ? maximum : minimum;
        float? farMeasured = null;
        bool canProbeBound = true;
        float input = Math.Clamp(near + (desired - nearMeasured), minimum, maximum);
        // Search outward from the semantic draft. A rejected candidate caps the safe side of the interval.
        for (int probe = 0; probe < 16 && bestError > SolverToleranceCm && near != far; probe++)
        {
            if (input == near || (input == far && (farMeasured.HasValue || !canProbeBound)))
                break;
            try
            {
                float measured = Evaluate(input);
                float error = MathF.Abs(desired - measured);
                if (error < bestError)
                {
                    bestInput = input;
                    bestMeasured = measured;
                    bestError = error;
                }
                if ((desired - measured) * direction > 0)
                {
                    near = input;
                    nearMeasured = measured;
                }
                else
                {
                    far = input;
                    farMeasured = measured;
                }
            }
            catch (ExactBodyCandidateRejectedException)
            {
                far = input;
                farMeasured = null;
                canProbeBound = false;
            }

            if (farMeasured is { } other)
            {
                float fraction = (desired - nearMeasured) / (other - nearMeasured);
                input = near + (far - near) * Math.Clamp(fraction, .125f, .875f);
            }
            else
                input = canProbeBound ? far : near + (far - near) * .5f;
        }

        token.ThrowIfCancellationRequested();
        if (bestError > ToleranceCm)
            throw new ExactBodyCandidateRejectedException(CircumferenceError("现有变形未能达到目标", axis, desired, bestMeasured));
        return baseline.With(axis, bestInput);

        float Evaluate(float value)
        {
            token.ThrowIfCancellationRequested();
            return measure(baseline.With(axis, value), token);
        }
    }

    internal static float SolveAcrossShoulder(float desired, float baseline, Func<float, float> measure,
        CancellationToken token)
        => SolveLocalOffset(BodyMeasure.Shoulder, desired, baseline, measure, token);

    internal static float SolveLocalOffset(BodyMeasure axis, float desired, float baseline, Func<float, float> measure,
        CancellationToken token, float precisionCm = SolverToleranceCm)
    {
        token.ThrowIfCancellationRequested();
        if (!Positive(desired) || !Positive(baseline))
            throw new ArgumentException($"{Label(axis)}目标和当前实测值必须为正数。");
        float direction = MathF.Sign(desired - baseline);
        float bestError = MathF.Abs(desired - baseline);
        if (bestError <= precisionCm)
            return 0;
        float low = 0, high = float.PositiveInfinity;
        float offset = MathF.Min(MathF.Max(bestError, .01f), .25f);
        float bestOffset = 0, bestMeasurement = baseline;
        for (int i = 0; i < 26; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!(low < offset && offset < high))
                break;
            try
            {
                float measured = measure(direction * offset);
                float signedError = (desired - measured) * direction;
                float error = MathF.Abs(signedError);
                if (error < bestError)
                {
                    bestError = error;
                    bestOffset = direction * offset;
                    bestMeasurement = measured;
                }
                if (bestError <= precisionCm)
                    return bestOffset;
                if (!Positive(measured) || (measured - baseline) * direction <= 0 || signedError <= 0)
                    high = offset;
                else
                    low = offset;
            }
            catch (ExactBodyCandidateRejectedException)
            {
                high = offset;
            }
            offset = float.IsFinite(high) ? (low + high) * .5f : offset * 2;
        }
        if (bestError > ToleranceCm)
            throw new ExactBodyCandidateRejectedException(
                $"{Label(axis)}目标 {desired:0.00} cm，复测 {bestMeasurement:0.00} cm。现有头颈变形未能达到目标。");
        return bestOffset;
    }

    internal static BodyMeasurements Solve(BodyMeasurements seed, BodyMeasurements desired, BodyMeasurements minimum,
        BodyMeasurements maximum, Func<BodyMeasurements, CancellationToken, IReadOnlyDictionary<string, float>> measure,
        CancellationToken token = default) => SolveDimensions(seed, desired, minimum, maximum, Measures, measure, token);

    internal static BodyMeasurements SolvePinned(BodyMeasurements seed, BodyMeasurements desired, BodyMeasurements minimum,
        BodyMeasurements maximum, Func<BodyMeasurements, CancellationToken, IReadOnlyDictionary<string, float>> measure,
        CancellationToken token) => SolvePinned(seed, desired, minimum, maximum, measure, token, preferSparse: false);

    internal static BodyMeasurements SolvePinned(BodyMeasurements seed, BodyMeasurements desired, BodyMeasurements minimum,
        BodyMeasurements maximum, Func<BodyMeasurements, CancellationToken, IReadOnlyDictionary<string, float>> measure,
        CancellationToken token, bool preferSparse)
    {
        var axes = BasePinnedDimensions.Where(axis => desired[axis] > 0).ToArray();
        if (axes.Length == 0)
            return seed;

        if (preferSparse && axes.Length > 2)
        {
            var start = seed;
            foreach (var axis in axes)
                start = start.With(axis, Math.Clamp(seed[axis], minimum[axis], maximum[axis]));
            try
            {
                var readings = ReadMeasurements(measure(start, token), axes);
                var active = axes.Where(axis => MathF.Abs(readings[axis] - desired[axis]) > SolverToleranceCm).ToArray();
                if (active.Length == 0)
                    return start;
                // Large endpoint requests can need a different feasible starting shape. Avoid
                // repeating a speculative solve when the requested change is far from the seed.
                if (active.Length <= 4 && active.Length < axes.Length &&
                    active.All(axis => MathF.Abs(readings[axis] - desired[axis]) <= 2f))
                {
                    var corrected = SolveDimensions(start, desired, minimum, maximum, active, measure, token, iterationLimit: 3);
                    var verified = ReadMeasurements(measure(corrected, token), axes);
                    if (Compare(corrected, verified, desired, axes).MaxError <= ToleranceCm)
                        return corrected;
                }
            }
            catch (ExactBodyCandidateRejectedException)
            {
                // Coupled pins can require a different axis or a feasible start. Retry the full solve.
            }
        }

        return SolveDimensions(seed, desired, minimum, maximum, axes, measure, token);
    }

    private static BodyMeasurements SolveDimensions(BodyMeasurements seed, BodyMeasurements desired, BodyMeasurements minimum,
        BodyMeasurements maximum, IReadOnlyList<BodyMeasure> axes,
        Func<BodyMeasurements, CancellationToken, IReadOnlyDictionary<string, float>> measure, CancellationToken token,
        int iterationLimit = IterationLimit)
    {
        ArgumentNullException.ThrowIfNull(measure);
        token.ThrowIfCancellationRequested();
        ValidateDesired(desired, axes);
        if (axes == Measures && !Positive(seed.Shoulder))
            throw new ArgumentOutOfRangeException(nameof(seed), "原始肩宽必须为正数。");
        BodyMeasurements start = seed;
        foreach (BodyMeasure dimension in axes)
        {
            float low = minimum[dimension], high = maximum[dimension];
            if (!Positive(seed[dimension]) || !Positive(low) || !Positive(high) || low > high)
                throw new ArgumentException($"尺寸 {Name(dimension)} 的原始值或范围无效。");
            start = start.With(dimension, Math.Clamp(seed[dimension], low, high));
        }
        if (!TryEvaluate(start, out Sample best))
            throw new ExactBodyCandidateRejectedException("当前身形在指定调整范围内无法建立求解基准。");

        int dimensionCount = axes.Count;
        Span<double> jacobian = stackalloc double[dimensionCount * dimensionCount];
        Span<double> step = stackalloc double[dimensionCount];
        double damping = .002;
        for (int iteration = 0; iteration < iterationLimit && best.MaxError > SolverToleranceCm; iteration++)
        {
            jacobian.Clear();
            for (int column = 0; column < dimensionCount; column++)
            {
                BodyMeasure axis = axes[column];
                float center = best.Raw[axis];
                float low = Math.Max(minimum[axis], center - DifferenceStepCm);
                float high = Math.Min(maximum[axis], center + DifferenceStepCm);
                Sample below = best, above = best;
                if (low < center && TryEvaluate(best.Raw.With(axis, low), out Sample lower))
                    below = lower;
                if (high > center && TryEvaluate(best.Raw.With(axis, high), out Sample upper))
                    above = upper;
                float width = above.Raw[axis] - below.Raw[axis];
                if (width <= 0)
                    continue;
                for (int row = 0; row < dimensionCount; row++)
                {
                    BodyMeasure output = axes[row];
                    jacobian[row * dimensionCount + column] = ((double)above.Actual[output] - below.Actual[output]) / width;
                }
            }

            bool improved = false;
            for (int attempt = 0; attempt < 4 && !improved; attempt++)
            {
                if (SolveStep(jacobian, best, desired, minimum, maximum, axes, damping, step))
                {
                    // Backtrack from the feasible search box, even for a target far outside it.
                    // Clamping after multiplying made multiple trials repeat the same rejected endpoint.
                    for (int i = 0; i < dimensionCount; i++)
                    {
                        BodyMeasure axis = axes[i];
                        float raw = best.Raw[axis];
                        step[i] = Math.Clamp(step[i], minimum[axis] - raw, maximum[axis] - raw);
                    }
                    for (float fraction = 1; fraction >= .0625f; fraction *= .5f)
                    {
                        BodyMeasurements proposed = best.Raw;
                        for (int i = 0; i < dimensionCount; i++)
                        {
                            BodyMeasure axis = axes[i];
                            float value = (float)(best.Raw[axis] + step[i] * fraction);
                            proposed = proposed.With(axis, value);
                        }
                        if (proposed == best.Raw || !TryEvaluate(proposed, out Sample trial) || trial.ErrorSquared >= best.ErrorSquared)
                            continue;
                        best = trial;
                        damping = Math.Max(.000001, damping * .25);
                        improved = true;
                        break;
                    }
                }
                if (!improved)
                    damping *= 10;
            }
            if (!improved)
                break;
        }

        token.ThrowIfCancellationRequested();
        if (best.MaxError > ToleranceCm)
            throw new ExactBodyCandidateRejectedException(DescribeError("现有变形未能达到目标", desired, best));
        return best.Raw;

        bool TryEvaluate(BodyMeasurements raw, out Sample sample)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var measured = measure(raw, token);
                sample = Compare(raw, ReadMeasurements(measured, axes), desired, axes);
                return true;
            }
            catch (ExactBodyCandidateRejectedException)
            {
                sample = default;
                return false;
            }
        }
    }

    private static bool SolveStep(ReadOnlySpan<double> jacobian, Sample current, BodyMeasurements desired,
        BodyMeasurements minimum, BodyMeasurements maximum, IReadOnlyList<BodyMeasure> axes, double damping, Span<double> step)
    {
        int dimensionCount = axes.Count;
        Span<double> lower = stackalloc double[dimensionCount * dimensionCount];
        step.Clear();
        for (int i = 0; i < dimensionCount; i++)
        {
            for (int row = 0; row < dimensionCount; row++)
            {
                BodyMeasure measure = axes[row];
                step[i] += jacobian[row * dimensionCount + i] * ((double)desired[measure] - current.Actual[measure]);
            }
            for (int j = 0; j <= i; j++)
            {
                double entry = 0;
                for (int row = 0; row < dimensionCount; row++)
                    entry += jacobian[row * dimensionCount + i] * jacobian[row * dimensionCount + j];
                lower[i * dimensionCount + j] = entry;
            }
        }

        for (int i = 0; i < dimensionCount; i++)
        {
            BodyMeasure axis = axes[i];
            float raw = current.Raw[axis];
            if (minimum[axis] == maximum[axis] ||
                (raw <= minimum[axis] && step[i] < 0) || (raw >= maximum[axis] && step[i] > 0))
            {
                lower.Slice(i * dimensionCount, i).Clear();
                for (int row = i + 1; row < dimensionCount; row++)
                    lower[row * dimensionCount + i] = 0;
                lower[i * dimensionCount + i] = 1;
                step[i] = 0;
            }
            else
            {
                int diagonal = i * dimensionCount + i;
                lower[diagonal] += damping * Math.Max(1, lower[diagonal]);
            }
        }

        // Cholesky factorization of the damped normal equations.
        for (int i = 0; i < dimensionCount; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double value = lower[i * dimensionCount + j];
                for (int k = 0; k < j; k++)
                    value -= lower[i * dimensionCount + k] * lower[j * dimensionCount + k];
                if (i == j && (!(value > 0) || !double.IsFinite(value)))
                    return false;
                lower[i * dimensionCount + j] = i == j ? Math.Sqrt(value) : value / lower[j * dimensionCount + j];
            }
        }

        for (int i = 0; i < dimensionCount; i++)
        {
            for (int j = 0; j < i; j++)
                step[i] -= lower[i * dimensionCount + j] * step[j];
            step[i] /= lower[i * dimensionCount + i];
        }
        for (int i = dimensionCount - 1; i >= 0; i--)
        {
            for (int j = i + 1; j < dimensionCount; j++)
                step[i] -= lower[j * dimensionCount + i] * step[j];
            step[i] /= lower[i * dimensionCount + i];
            if (!double.IsFinite(step[i]))
                return false;
        }
        return true;
    }

    private static Sample Compare(BodyMeasurements raw, BodyMeasurements actual, BodyMeasurements desired,
        IReadOnlyList<BodyMeasure> axes)
    {
        double score = 0;
        float maxError = 0;
        BodyMeasure worst = axes[0];
        foreach (BodyMeasure measure in axes)
        {
            float difference = Math.Abs(desired[measure] - actual[measure]);
            score += (double)difference * difference;
            if (difference > maxError)
            {
                maxError = difference;
                worst = measure;
            }
        }
        return new(raw, actual, score, maxError, worst);
    }

    private static void ValidateDesired(BodyMeasurements desired, IReadOnlyList<BodyMeasure> axes)
    {
        foreach (BodyMeasure measure in axes)
            if (!Positive(desired[measure]))
                throw new ArgumentOutOfRangeException(nameof(desired), $"目标尺寸 {Name(measure)} 必须为正数。");
    }

    private static BodyMeasurements ReadMeasurements(IReadOnlyDictionary<string, float> actual, IReadOnlyList<BodyMeasure> axes)
    {
        BodyMeasurements values = default;
        foreach (var measure in axes)
            values = values.With(measure, ReadRequired(actual, measure));
        return values;
    }

    private static float ReadRequired(IReadOnlyDictionary<string, float> actual, BodyMeasure measure)
    {
        if (!actual.TryGetValue(Name(measure), out float value) || !Positive(value))
            throw new InvalidDataException($"求解器未取得有效的 {Name(measure)} 实测尺寸。");
        return value;
    }

    private static bool Positive(float value) => float.IsFinite(value) && value > 0;

    private static string DescribeError(string description, BodyMeasurements desired, Sample closest) =>
        $"{Label(closest.Worst)}目标 {desired[closest.Worst]:0.00} cm，复测 {closest.Actual[closest.Worst]:0.00} cm。{description}。";

    private static string ShoulderError(string description, float desired, float actual) =>
        $"{description}。过肩长目标 {desired:0.00} cm，复测 {actual:0.00} cm，相差 {MathF.Abs(desired - actual):0.00} cm。";

    private static string CircumferenceError(string description, BodyMeasure axis, float desired, float actual) =>
        $"{Label(axis)}目标 {desired:0.00} cm，复测 {actual:0.00} cm。{description}。";

    private readonly record struct Sample(BodyMeasurements Raw, BodyMeasurements Actual,
        double ErrorSquared, float MaxError, BodyMeasure Worst);
}

