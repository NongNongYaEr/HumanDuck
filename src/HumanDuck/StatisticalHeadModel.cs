using System.Numerics;
using System.Security.Cryptography;

namespace HumanDuck;

internal readonly record struct StatisticalHeadConstraint(int RawVertexId, Vector3 TargetCm);

internal sealed record StatisticalHeadSolution(Vector3[] PositionsCm, float MarkerRmsCm,
    float PeakDisplacementCm, bool Limited);

internal sealed class StatisticalHeadModel
{
    internal const string ModelRelativePath =
        "Engine/Plugins/MetaHuman/MetaHumanCharacter/Content/Face/IdentityTemplate/rig_calibration_models/geo_and_bindpose.pca";
    internal const int MaximumConstraints = 16;
    internal const float MaximumMarkerOffsetCm = .8f;
    internal const float MaximumSurfaceOffsetCm = .9f;
    internal const float InfluenceRadiusCm = 4f;

    private const string ModelSha256 = "E6AB11CCD00BE644D51B5234BEBCB6FA62CDB34E5B6B91925C66A63DB3C3ED2E";
    private const int ModelLength = 40_811_857;
    private const int HeadStart = 870;
    private const int ModelPointCount = 30_705;
    private const int RegionCount = 22;
    private const int ModesPerRegion = 8;
    private const int ModeCount = RegionCount * ModesPerRegion;
    private const float CollarFadeCm = 3.5f;
    private const float AnchorSeparationCm = 1.15f;
    private const double MarkerWeight = 32;
    private const double AnchorWeight = 12;
    private const double Regularization = .006;

    // Stable raw DNA points around the forehead, eyes, cheeks, mouth, jaw, ears and crown.
    private static readonly int[] Anchors =
        [2951, 9293, 15276, 2907, 2974, 8390, 14368, 5363, 2292, 23071, 20058,
         2960, 10481, 16486, 6004, 2931, 2982, 2268, 5339];

    private readonly record struct Term(int Mode, Vector3 Direction);
    private readonly Term[][] basis;

    private StatisticalHeadModel(Term[][] basis) => this.basis = basis;

    internal static StatisticalHeadModel Load(string modelPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, options: FileOptions.SequentialScan);
        if (file.Length != ModelLength || Convert.ToHexString(SHA256.HashData(file)) != ModelSha256)
            throw new InvalidDataException("当前 UE 头部统计模型与已验证的 5.8.4 模型不匹配。");

        file.Position = 0;
        using var reader = new BinaryReader(file);
        if (reader.ReadUInt32() != 0x88770001 || reader.ReadInt32() != 1 || reader.ReadInt32() != RegionCount ||
            reader.ReadInt32() != 3 || reader.ReadInt32() != ModelPointCount)
            throw new InvalidDataException("头部统计模型的版本或维度不受支持。");
        file.Seek(3L * ModelPointCount * sizeof(float), SeekOrigin.Current);

        var head = new List<Term>?[BodyMeasurementAtlas.HeadTopology.Vertices];
        for (int region = 0; region < RegionCount; region++)
        {
            token.ThrowIfCancellationRequested();
            SkipString(reader);
            int rows = reader.ReadInt32();
            int columns = reader.ReadInt32();
            if (rows <= 0 || rows % 3 != 0 || rows / 3 > ModelPointCount || columns < ModesPerRegion)
                throw new InvalidDataException("头部统计模型的局部模式维度无效。");
            int count = rows / 3;
            var modes = new Vector3[ModesPerRegion * count];
            for (int i = 0; i < modes.Length; i++)
                modes[i] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            file.Seek((long)rows * (columns - ModesPerRegion) * sizeof(float), SeekOrigin.Current);

            ReadColumnHeader(reader, count);
            var ids = new int[count];
            for (int i = 0; i < count; i++)
                ids[i] = reader.ReadInt32();
            ReadColumnHeader(reader, count);
            for (int i = 0; i < count; i++)
            {
                float weight = reader.ReadSingle();
                int vertex = ids[i] - HeadStart;
                if ((uint)vertex >= (uint)head.Length || weight == 0)
                    continue;
                var terms = head[vertex] ??= [];
                for (int mode = 0; mode < ModesPerRegion; mode++)
                    terms.Add(new(region * ModesPerRegion + mode, weight * modes[mode * count + i]));
            }

            if (reader.ReadUInt64() != (ulong)columns)
                throw new InvalidDataException("头部统计模型缺少局部模式名。");
            for (int i = 0; i < columns; i++)
                SkipString(reader);
        }

        if (file.Position != file.Length || head.Any(terms => terms is null))
            throw new InvalidDataException("头部统计模型与原型头部的点序不完整。");
        return new(head.Select(terms => terms!.ToArray()).ToArray());
    }

    internal StatisticalHeadSolution Solve(RawDnaMeasurementMesh mesh,
        IReadOnlyList<StatisticalHeadConstraint> constraints, float lockBelowCm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var positions = mesh.Positions;
        var topology = new BodyDnaTopology(positions.Length, checked((int)mesh.PolygonCount), mesh.TopologySignature);
        if (topology != BodyMeasurementAtlas.HeadTopology)
            throw new InvalidDataException("当前头部 DNA 的顶点顺序与 UE 5.8 统计模型不匹配。");
        if (!float.IsFinite(lockBelowCm))
            throw new ArgumentOutOfRangeException(nameof(lockBelowCm));
        if (constraints.Count > MaximumConstraints)
            throw new InvalidOperationException($"一次最多保留 {MaximumConstraints} 个统计塑形点。");

        var vertices = new HashSet<int>();
        var markers = new List<(int Vertex, Vector3 Delta)>(constraints.Count);
        bool limited = false;
        foreach (var constraint in constraints)
        {
            int vertex = constraint.RawVertexId;
            if ((uint)vertex >= (uint)positions.Length || !vertices.Add(vertex))
                throw new InvalidDataException("统计塑形点的原始顶点编号无效或重复。");
            var delta = constraint.TargetCm - positions[vertex];
            float length = delta.Length();
            if (!float.IsFinite(length))
                throw new InvalidDataException("统计塑形点的目标坐标无效。");
            if (length == 0)
                continue;
            if (positions[vertex].Y <= lockBelowCm)
                throw new InvalidOperationException("领口保护区域中的点不可用于统计塑形。");
            if (length > MaximumMarkerOffsetCm)
            {
                delta *= MaximumMarkerOffsetCm / length;
                limited = true;
            }
            markers.Add((vertex, delta));
        }

        if (markers.Count == 0)
            return new((Vector3[])positions.Clone(), 0, 0, false);

        float DistanceToMarker(Vector3 point)
        {
            float distanceSquared = float.PositiveInfinity;
            foreach (var marker in markers)
                distanceSquared = MathF.Min(distanceSquared, Vector3.DistanceSquared(point, positions[marker.Vertex]));
            return MathF.Sqrt(distanceSquared);
        }

        float CollarFade(Vector3 point) => Smooth((point.Y - lockBelowCm) / CollarFadeCm);

        var matrix = new double[ModeCount][];
        var right = new double[ModeCount];
        for (int i = 0; i < ModeCount; i++)
        {
            matrix[i] = new double[i + 1];
            matrix[i][i] = Regularization;
        }
        foreach (var marker in markers)
            AddConstraint(marker.Vertex, marker.Delta, MarkerWeight, CollarFade(positions[marker.Vertex]), matrix, right);
        foreach (int anchor in Anchors)
        {
            var point = positions[anchor];
            if (point.Y <= lockBelowCm || vertices.Contains(anchor))
                continue;
            float distance = DistanceToMarker(point);
            if (distance >= AnchorSeparationCm && distance < InfluenceRadiusCm)
                AddConstraint(anchor, Vector3.Zero, AnchorWeight,
                    Smooth(1 - distance / InfluenceRadiusCm) * CollarFade(point), matrix, right);
        }
        var coefficients = SolvePositiveDefinite(matrix, right, token);

        var output = new Vector3[positions.Length];
        float peak = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            if ((i & 511) == 0)
                token.ThrowIfCancellationRequested();
            var point = positions[i];
            if (point.Y <= lockBelowCm)
                continue;
            float influence = Smooth(1 - DistanceToMarker(point) / InfluenceRadiusCm) * CollarFade(point);
            if (influence == 0)
                continue;
            Vector3 delta = Vector3.Zero;
            foreach (var term in basis[i])
                delta += term.Direction * (float)coefficients[term.Mode];
            output[i] = delta * influence;
            peak = MathF.Max(peak, output[i].Length());
        }

        float scale = peak > MaximumSurfaceOffsetCm ? MaximumSurfaceOffsetCm / peak : 1;
        limited |= scale < 1;
        double squaredError = 0;
        foreach (var marker in markers)
            squaredError += Vector3.DistanceSquared(output[marker.Vertex] * scale, marker.Delta);
        for (int i = 0; i < output.Length; i++)
            output[i] = output[i] == Vector3.Zero ? positions[i] : positions[i] + output[i] * scale;
        return new(output, (float)Math.Sqrt(squaredError / markers.Count), peak * scale, limited);
    }

    private static float Smooth(float value)
    {
        float clamped = Math.Clamp(value, 0, 1);
        return clamped * clamped * (3 - 2 * clamped);
    }

    private void AddConstraint(int vertex, Vector3 target, double weight, float influence,
        double[][] matrix, double[] right)
    {
        var terms = basis[vertex];
        double factor = influence;
        double normalWeight = weight * factor * factor;
        double targetWeight = weight * factor;
        for (int i = 0; i < terms.Length; i++)
        {
            var term = terms[i];
            right[term.Mode] += targetWeight * Vector3.Dot(term.Direction, target);
            for (int j = 0; j <= i; j++)
            {
                var other = terms[j];
                matrix[term.Mode][other.Mode] += normalWeight * Vector3.Dot(term.Direction, other.Direction);
            }
        }
    }

    // In-place Cholesky factorization of the lower triangle of the ridge normal equations.
    private static double[] SolvePositiveDefinite(double[][] matrix, double[] right, CancellationToken token)
    {
        for (int i = 0; i < right.Length; i++)
        {
            if ((i & 15) == 0)
                token.ThrowIfCancellationRequested();
            for (int j = 0; j <= i; j++)
            {
                double value = matrix[i][j];
                for (int k = 0; k < j; k++)
                    value -= matrix[i][k] * matrix[j][k];
                matrix[i][j] = i == j ? Math.Sqrt(value) : value / matrix[j][j];
            }
            for (int j = 0; j < i; j++)
                right[i] -= matrix[i][j] * right[j];
            right[i] /= matrix[i][i];
        }

        for (int i = right.Length - 1; i >= 0; i--)
        {
            for (int j = i + 1; j < right.Length; j++)
                right[i] -= matrix[j][i] * right[j];
            right[i] /= matrix[i][i];
            if (!double.IsFinite(right[i]))
                throw new InvalidOperationException("头部统计约束未得到有限的解。");
        }
        return right;
    }

    private static void ReadColumnHeader(BinaryReader reader, int expectedRows)
    {
        if (reader.ReadInt32() != expectedRows || reader.ReadInt32() != 1)
            throw new InvalidDataException("头部统计模型的局部点或权重维度无效。");
    }

    private static void SkipString(BinaryReader reader)
    {
        uint bytes = reader.ReadUInt32();
        if (bytes > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("头部统计模型的名称数据无效。");
        reader.BaseStream.Seek(bytes, SeekOrigin.Current);
    }
}
