using System.Numerics;

namespace HumanDuck;

internal sealed class BodyShoulderApexNumerics(Func<float[], float[]> measure, float[] minimum, float[] maximum)
{
    private const float TargetToleranceCm = .002f;
    private static readonly float[] FullProbes = [.004f, -.004f, .0015f, -.0015f, .012f, -.012f];

    internal float[]? Solve(float[] previous, float[] target, int fixedAxis = -1, float fixedValue = 0,
        bool useAlternateProbes = true, float toleranceCm = TargetToleranceCm, bool projectLocal = true, float stepLimitCm = .09f)
    {
        var best = (float[])previous.Clone();
        if (fixedAxis >= 0)
            best[fixedAxis] = Math.Clamp(fixedValue, minimum[fixedAxis], maximum[fixedAxis]);
        if (projectLocal)
            ProjectLocal(best, fixedAxis);
        if (TryMeasure(best) is not { } initial)
            return null;
        float[] actual = initial;
        for (int iteration = 0; iteration < 13; iteration++)
        {
            if (MaximumError(actual, target) <= toleranceCm)
                return best;

            bool improved = false;
            foreach (float probe in FullProbes.AsSpan(0, useAlternateProbes ? FullProbes.Length : 1))
            {
                var jacobian = new double[target.Length, best.Length];
                for (int column = 0; column < best.Length; column++)
                {
                    if (column == fixedAxis)
                        continue;
                    var candidate = (float[])best.Clone();
                    candidate[column] = Math.Clamp(candidate[column] + probe, minimum[column], maximum[column]);
                    if (candidate[column] == best[column])
                        candidate[column] = Math.Clamp(candidate[column] - probe, minimum[column], maximum[column]);
                    float difference = candidate[column] - best[column];
                    if (difference == 0 || TryMeasure(candidate) is not { } witness)
                        continue;
                    for (int row = 0; row < target.Length; row++)
                        jacobian[row, column] = (witness[row] - actual[row]) / difference;
                }
                var direction = LeastNorm(jacobian, actual, target);
                double norm = Math.Sqrt(direction.Sum(component => component * component));
                float scale = (float)(norm > stepLimitCm ? stepLimitCm / norm : 1);
                float currentScore = Score(actual, target);
                foreach (float fraction in new[] { 1f, .50f, .25f, .10f })
                {
                    var trial = new float[best.Length];
                    for (int i = 0; i < trial.Length; i++)
                        trial[i] = Math.Clamp(best[i] + scale * fraction * (float)direction[i], minimum[i], maximum[i]);
                    if (projectLocal)
                        ProjectLocal(trial, fixedAxis);
                    if (TryMeasure(trial) is not { } witness || Score(witness, target) >= currentScore - 1e-10f)
                        continue;
                    best = trial;
                    actual = witness;
                    improved = true;
                    break;
                }
                if (improved)
                    break;
            }
            if (!improved)
                break;
        }
        return MaximumError(actual, target) <= toleranceCm ? best : null;
    }

    private float[]? TryMeasure(float[] parameters)
    {
        try { return measure(parameters); }
        catch (ExactBodyCandidateRejectedException) { return null; }
    }

    private static void ProjectLocal(float[] parameters, int fixedAxis)
    {
        int up = parameters.Length - 2, forward = parameters.Length - 1;
        var offset = new Vector2(parameters[up], parameters[forward]);
        float limit = BodyShoulderApexPath.OffsetLimitCm;
        if (offset.LengthSquared() <= limit * limit)
            return;
        if (fixedAxis == up || fixedAxis == forward)
        {
            int other = fixedAxis == up ? forward : up;
            float bound = MathF.Sqrt(MathF.Max(0, limit * limit - parameters[fixedAxis] * parameters[fixedAxis]));
            parameters[other] = Math.Clamp(parameters[other], -bound, bound);
        }
        else
        {
            offset *= limit / offset.Length();
            parameters[up] = offset.X;
            parameters[forward] = offset.Y;
        }
    }

    private static double[] LeastNorm(double[,] jacobian, float[] actual, float[] target)
    {
        int rows = jacobian.GetLength(0), columns = jacobian.GetLength(1);
        var system = new double[rows, rows + 1];
        // Keep broad torso compensation available while preferring the local chest landmarks.
        double Weight(int index) => index >= columns - 2 ? 1 : .35;
        for (int row = 0; row < rows; row++)
        {
            for (int other = 0; other < rows; other++)
            {
                for (int column = 0; column < columns; column++)
                    system[row, other] += Weight(column) * jacobian[row, column] * jacobian[other, column];
                if (row == other)
                    system[row, other] += .0005;
            }
            system[row, rows] = target[row] - actual[row];
        }
        for (int column = 0; column < rows; column++)
        {
            int pivot = column;
            for (int row = column + 1; row < rows; row++)
                if (Math.Abs(system[row, column]) > Math.Abs(system[pivot, column]))
                    pivot = row;
            if (pivot != column)
                for (int j = column; j <= rows; j++)
                    (system[column, j], system[pivot, j]) = (system[pivot, j], system[column, j]);
            double diagonal = system[column, column];
            for (int j = column; j <= rows; j++)
                system[column, j] /= diagonal;
            for (int row = 0; row < rows; row++)
            {
                if (row == column)
                    continue;
                double multiple = system[row, column];
                for (int j = column; j <= rows; j++)
                    system[row, j] -= multiple * system[column, j];
            }
        }
        var result = new double[columns];
        for (int column = 0; column < columns; column++)
            for (int row = 0; row < rows; row++)
                result[column] += Weight(column) * jacobian[row, column] * system[row, rows];
        return result;
    }

    private static float Score(float[] actual, float[] desired) =>
        actual.Zip(desired).Sum(pair => (pair.First - pair.Second) * (pair.First - pair.Second));

    private static float MaximumError(float[] actual, float[] desired) =>
        actual.Zip(desired).Max(pair => MathF.Abs(pair.First - pair.Second));
}
