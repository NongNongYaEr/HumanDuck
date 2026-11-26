using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptMeshEdge(int First, int Second)
{
    internal static SculptMeshEdge Between(int a, int b) => a <= b ? new(a, b) : new(b, a);
}

internal sealed record DnaSculptBasis(Vector3[] Positions, int[] Triangles, int[] RenderToRaw,
    ulong TopologySignature, int[] CollarVertices)
{
    internal IReadOnlySet<SculptMeshEdge>? PolygonEdges { get; init; }

    internal float ValidateSculptReadback(Vector3[] authored, Vector3[] bound,
        DnaDocument candidate, CancellationToken token)
    {
        var saved = candidate.ReadSculptBasis(token);
        if (saved.TopologySignature != TopologySignature || !saved.RenderToRaw.AsSpan().SequenceEqual(RenderToRaw) ||
            saved.Positions.Length != Positions.Length)
            throw new InvalidDataException("写回后的雕刻网格拓扑发生变化。");
        float maxFit = 0;
        for (int index = 0; index < saved.Positions.Length; index++)
        {
            var expected = Positions[index] + bound[index];
            if (Vector3.DistanceSquared(expected, saved.Positions[index]) > .00002f * .00002f)
                throw new InvalidDataException("写回后的雕刻形状与已校验的绑定网格不同。");
            maxFit = MathF.Max(maxFit, Vector3.DistanceSquared(authored[index], bound[index]));
        }
        return MathF.Sqrt(maxFit) * 1000;
    }

    internal int[] FirstRenderVertex()
    {
        var result = new int[Positions.Length];
        Array.Fill(result, -1);
        for (int render = 0; render < RenderToRaw.Length; render++)
        {
            int raw = RenderToRaw[render];
            if (raw >= 0 && result[raw] < 0)
                result[raw] = render;
        }
        return result;
    }
}

internal enum SculptBindingPose : uint
{
    None, Neutral, Blink, Jaw, Smile, DentitionNeutral, DentitionJaw, SalivaNeutral, HalfBlink, LookUp, LookDown
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptTriangleIssue(SculptBindingPose Pose, uint Lod, uint Triangle,
    uint Flipped, float AreaRatio, Vector3 Anchor);

internal sealed class SculptBindingCheck(float limitMm)
{
    internal float LimitMm { get; } = limitMm;
    internal SculptTriangleIssue Issue { get; set; }
}

internal sealed class SculptBindingException(bool body, SculptTriangleIssue issue, Exception inner)
    : IOException(inner.Message, inner)
{
    internal bool Body { get; } = body;
    internal SculptTriangleIssue Issue { get; } = issue;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptSeamSegment(Vector3 A, Vector3 B, Vector3 MoveA, Vector3 MoveB)
{
    internal static SculptSeamSegment[] FromHead(DnaSculptBasis basis, Vector3[] offsets)
    {
        if (basis.CollarVertices.All(vertex => offsets[vertex] == Vector3.Zero))
            return [];
        var collar = basis.CollarVertices.ToHashSet();
        var counts = new Dictionary<(int A, int B), int>();
        for (int i = 0; i < basis.Triangles.Length; i += 3)
            for (int corner = 0; corner < 3; corner++)
            {
                int a = basis.Triangles[i + corner], b = basis.Triangles[i + (corner + 1) % 3];
                if (a != b && collar.Contains(a) && collar.Contains(b))
                {
                    var key = (Math.Min(a, b), Math.Max(a, b));
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        return counts.Where(edge => edge.Value == 1).Select(edge =>
        {
            var (a, b) = edge.Key;
            return new SculptSeamSegment(basis.Positions[a], basis.Positions[b], offsets[a], offsets[b]);
        }).ToArray();
    }
}

internal sealed unsafe partial class DnaDocument
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SculptBasisInfo(ulong TopologySignature, uint PositionCount, uint IndexCount, uint CollarCount);

    private HashSet<SculptMeshEdge>? sculptPolygonEdges;

    internal IReadOnlySet<SculptMeshEdge> ReadSculptPolygonEdges()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (sculptPolygonEdges is { } cached)
                return cached;
            byte* error = stackalloc byte[ErrorSize];
            try
            {
                if (HdDnaReadSculptPolygonEdges(handle, null, 0, out uint count, error, ErrorSize) == 0 || count > 1_500_000)
                    throw Failure("无法读取雕刻网格的原始面边数量", error);
                var pairs = new SculptMeshEdge[count];
                if (count > 0)
                    fixed (SculptMeshEdge* output = pairs)
                        if (HdDnaReadSculptPolygonEdges(handle, output, count, out _, error, ErrorSize) == 0)
                            throw Failure("无法读取雕刻网格的原始面边", error);
                return sculptPolygonEdges = pairs.Select(pair => SculptMeshEdge.Between(pair.First, pair.Second)).ToHashSet();
            }
            catch (EntryPointNotFoundException)
            {
                return sculptPolygonEdges = [];
            }
        }
    }

    internal DnaSculptBasis ReadSculptBasis(CancellationToken token)
    {
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaReadSculptBasis(handle, out var info, null, null, null, 0, null, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw Failure("无法读取雕刻所需的原始皮肤网格", error);

            var positions = new Vector3[info.PositionCount];
            var triangles = new int[info.IndexCount];
            var renderToRaw = new int[Metadata.VertexCount];
            var collar = new int[info.CollarCount];
            fixed (Vector3* raw = positions)
            fixed (int* topology = triangles, mapping = renderToRaw, ring = collar)
                result = HdDnaReadSculptBasis(handle, out _, raw, topology, mapping, (uint)renderToRaw.Length, ring,
                    callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw Failure("无法读取雕刻的原始顶点与领口编号", error);
            return new(positions, triangles, renderToRaw, info.TopologySignature, collar);
        }
    }

    internal DnaDocument ApplySculptOffsets(string output, DnaSculptBasis basis, Vector3[] offsets,
        CancellationToken token, IProgress<ImportProgress>? progress = null, SculptSeamSegment[]? seam = null,
        SculptDentalPlacement dental = default, Vector3[]? boundOffsets = null, SculptBindingCheck? check = null,
        SculptEyePlacement eyes = default)
    {
        if (offsets.Length != basis.Positions.Length || boundOffsets is not null && boundOffsets.Length != offsets.Length)
            throw new InvalidDataException("雕刻位移数量与原始皮肤顶点不同。");
        if (!dental.IsValid || isBody && !dental.IsEmpty)
            throw new InvalidDataException("牙列位置与当前头部 DNA 不匹配。");
        if (check is not null && boundOffsets is null)
            throw new ArgumentException("绑定矫正需要顶点位移缓冲区。", nameof(boundOffsets));
        if (!eyes.IsValid || !eyes.IsEmpty && (isBody || boundOffsets is null))
            throw new InvalidDataException("眼部适配需要匹配的头部绑定和顶点位移缓冲区。");
        try
        {
            TransformDna(output, token, progress, "应用雕刻到 DNA 失败", (temporary, callback, error) =>
            {
                fixed (Vector3* original = basis.Positions, movement = offsets, bound = boundOffsets)
                fixed (SculptSeamSegment* segments = seam)
                {
                    uint count = (uint)offsets.Length, segmentCount = (uint)(seam?.Length ?? 0);
                    if (!eyes.IsEmpty)
                    {
                        var placement = eyes;
                        int result = HdDnaReviewSculptAttachments(handle, original, movement, bound, count, basis.TopologySignature,
                            segments, segmentCount, dental.Upper, dental.Lower, &placement, check?.LimitMm ?? 0, out var issue,
                            temporary, callback, error, ErrorSize);
                        if (check is not null)
                            check.Issue = issue;
                        return result;
                    }
                    if (check is not null)
                    {
                        int result = HdDnaReviewSculptBinding(handle, original, movement, bound, count, basis.TopologySignature,
                            segments, segmentCount, dental.Upper, dental.Lower, check.LimitMm, out var issue,
                            temporary, callback, error, ErrorSize);
                        check.Issue = issue;
                        return result;
                    }
                    if (boundOffsets is not null)
                        return HdDnaBindSculptFitted(handle, original, movement, bound, count, basis.TopologySignature,
                            segments, segmentCount, dental.Upper, dental.Lower, temporary, callback, error, ErrorSize);
                    if (!dental.IsEmpty)
                        return HdDnaBindSculptDentition(handle, original, movement, count, basis.TopologySignature,
                            segments, segmentCount, dental.Upper, dental.Lower, temporary, callback, error, ErrorSize);
                    return seam is null
                        ? HdDnaApplySculptOffsets(handle, original, movement, count, basis.TopologySignature,
                            temporary, callback, error, ErrorSize)
                        : HdDnaBindSculpt(handle, original, movement, count, basis.TopologySignature,
                            segments, segmentCount, temporary, callback, error, ErrorSize);
                }
            });
        }
        catch (InvalidDataException error) when (check is { Issue.Pose: not SculptBindingPose.None })
        {
            throw new SculptBindingException(isBody, check.Issue, error);
        }
        return isBody ? OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs]) : OpenEditedHead(output);
    }

    internal Vector2[]? ReadSculptDentalWeights(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            var weights = new Vector2[Metadata.VertexCount];
            byte* error = stackalloc byte[ErrorSize];
            fixed (Vector2* output = weights)
            {
                int result = HdDnaReadSculptDentalWeights(handle, output, (uint)weights.Length, error, ErrorSize);
                if (result == 0)
                    throw Failure("无法读取上下牙列绑定", error);
                return result > 0 ? weights : null;
            }
        }
    }

    internal SculptLidLink[] ReadSculptLidLinks(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            var result = new SculptLidLink[Metadata.VertexCount];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            fixed (SculptLidLink* links = result)
            {
                int success = HdDnaReadSculptLidLinks(handle, links, (uint)result.Length, callback, error, ErrorSize);
                token.ThrowIfCancellationRequested();
                if (success == 0)
                    throw Failure("无法读取眼缘和睫毛的表面绑定", error);
            }
            return result;
        }
    }

    internal (Vector3[] Offsets, uint[] Issues) FitSculptEyelids(DnaSculptBasis basis, Vector3[] offsets,
        byte[] movable, CancellationToken token, SculptEyePlacement eyes = default)
    {
        if (basis.Positions.Length != offsets.Length || movable.Length != offsets.Length)
            throw new InvalidDataException("眼睑区域与当前头部网格无法对应。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            var fitted = new Vector3[offsets.Length];
            // Before and after each of neutral, blink, half blink and both gaze directions.
            var issues = new uint[10];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            fixed (Vector3* current = offsets, result = fitted)
            fixed (byte* region = movable)
            fixed (uint* counts = issues)
            {
                var placement = eyes;
                int success = HdDnaFitSculptEyelids(handle, current, region, result, (uint)fitted.Length,
                    basis.TopologySignature, &placement, counts, callback, error, ErrorSize);
                token.ThrowIfCancellationRequested();
                if (success == 0)
                    throw Failure("无法拟合眼睑的表情变形", error);
            }
            return (fitted, issues);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptPolygonEdges(nint document, SculptMeshEdge* output, uint capacity,
        out uint count, byte* error, uint errorCapacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptBasis(nint document, out SculptBasisInfo info, Vector3* positions,
        int* triangles, int* renderToRaw, uint renderCount, int* collar, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaApplySculptOffsets(nint document, Vector3* original, Vector3* offsets,
        uint count, ulong topologySignature, string output, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaBindSculpt(nint document, Vector3* original, Vector3* offsets, uint count,
        ulong topologySignature, SculptSeamSegment* seam, uint seamCount, string output, FitProgress callback,
        byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptDentalWeights(nint document, Vector2* output, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaBindSculptDentition(nint document, Vector3* original, Vector3* offsets,
        uint count, ulong topologySignature, SculptSeamSegment* seam, uint seamCount, float upper, float lower,
        string output, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaBindSculptFitted(nint document, Vector3* original, Vector3* offsets, Vector3* boundOffsets,
        uint count, ulong topologySignature, SculptSeamSegment* seam, uint seamCount, float upper, float lower,
        string output, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaReviewSculptBinding(nint document, Vector3* original, Vector3* offsets, Vector3* boundOffsets,
        uint count, ulong topologySignature, SculptSeamSegment* seam, uint seamCount, float upper, float lower,
        float correctionMm, out SculptTriangleIssue issue, string output, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptLidLinks(nint document, SculptLidLink* links, uint count,
        FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitSculptEyelids(nint document, Vector3* offsets, byte* movable, Vector3* fitted,
        uint count, ulong topologySignature, SculptEyePlacement* eyes, uint* issues, FitProgress callback, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaReviewSculptAttachments(nint document, Vector3* original, Vector3* offsets,
        Vector3* boundOffsets, uint count, ulong topologySignature, SculptSeamSegment* seam, uint seamCount,
        float upper, float lower, SculptEyePlacement* eyes, float limitMm, out SculptTriangleIssue issue,
        string output, FitProgress callback, byte* error, uint capacity);
}
