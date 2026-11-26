using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct StatisticalHeadEditInfo(float Strength, float TargetRmsMm, float PreviewRmsMm, float PeakMoveMm);

internal sealed unsafe partial class DnaDocument
{
    private const int StatisticalHeadPositionCount = 24_049;
    private int[]? headRawVertexIndices;

    internal int? TryGetHeadRawVertexIndex(int renderedIndex)
    {
        if ((uint)renderedIndex >= (uint)Metadata.VertexCount ||
            !Metadata.Parts.Any(part => part.Node == "head_lod0_mesh"))
            return null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (headRawVertexIndices is null)
            {
                var mapping = new int[Metadata.VertexCount];
                byte* error = stackalloc byte[ErrorSize];
                fixed (int* data = mapping)
                    if (HdDnaReadHeadRawVertexIndices(handle, data, (uint)mapping.Length, error, ErrorSize) == 0)
                        throw Failure("无法读取头部顶点编号", error);
                headRawVertexIndices = mapping;
            }
            int index = headRawVertexIndices[renderedIndex];
            return index >= 0 ? index : null;
        }
    }

    internal StatisticalHeadEdit PrepareStatisticalHeadEdit(Vector3[] rawTargetCm, DnaDocument? body,
        CancellationToken token, int[]? markerRawIndices = null)
    {
        ArgumentNullException.ThrowIfNull(rawTargetCm);
        if (rawTargetCm.Length != StatisticalHeadPositionCount)
            throw new InvalidDataException("统计塑形需要头部 LOD0 的 24,049 个原始 DNA 顶点坐标。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (body is null)
                return PrepareLocked(0);
            lock (body.gate)
            {
                ObjectDisposedException.ThrowIf(body.handle == 0, body);
                return PrepareLocked(body.handle);
            }
        }

        StatisticalHeadEdit PrepareLocked(nint bodyHandle)
        {
            token.ThrowIfCancellationRequested();
            byte* error = stackalloc byte[ErrorSize];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            nint result;
            StatisticalHeadEditInfo info;
            fixed (Vector3* target = rawTargetCm)
            fixed (int* markers = markerRawIndices)
                result = HdDnaCreateStatisticalHeadEdit(handle, bodyHandle, target, (uint)rawTargetCm.Length,
                    markers, (uint)(markerRawIndices?.Length ?? 0), out info, callback, error, ErrorSize);
            if (result == 0)
            {
                token.ThrowIfCancellationRequested();
                throw Failure("无法准备统计塑形", error);
            }
            var edit = new StatisticalHeadEdit(this, body, result, info);
            if (token.IsCancellationRequested)
            {
                edit.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return edit;
        }
    }

    internal sealed class StatisticalHeadEdit : SafeHandle
    {
        private readonly DnaDocument source;
        private readonly DnaDocument? body;
        internal StatisticalHeadEditInfo Info { get; }
        public override bool IsInvalid => handle == 0;

        internal StatisticalHeadEdit(DnaDocument source, DnaDocument? body, nint edit, StatisticalHeadEditInfo info)
            : base(0, ownsHandle: true)
        {
            this.source = source;
            this.body = body;
            Info = info;
            SetHandle(edit);
        }

        internal Scene Preview(Scene neutral, CancellationToken token)
        {
            if (neutral.Vertices.Length != source.Metadata.VertexCount ||
                !neutral.Indices.AsSpan().SequenceEqual(source.indices))
                throw new InvalidDataException("统计塑形的预览与原始头部网格不匹配。");
            var vertices = new Vertex[neutral.Vertices.Length];
            byte* error = stackalloc byte[ErrorSize];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            lock (source.gate)
            {
                ObjectDisposedException.ThrowIf(source.handle == 0, source);
                ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
                token.ThrowIfCancellationRequested();
                fixed (Vertex* data = vertices)
                {
                    int result = HdDnaPreviewStatisticalHeadEdit(source.handle, this, data, (uint)vertices.Length,
                        callback, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result == 0)
                        throw Failure("统计塑形预览失败", error);
                }
            }
            Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            foreach (var vertex in vertices)
            {
                min = Vector3.Min(min, vertex.Position);
                max = Vector3.Max(max, vertex.Position);
            }
            return neutral with { Vertices = vertices, Minimum = min, Maximum = max, FaceRig = null };
        }

        internal DnaDocument Write(string output, CancellationToken token, IProgress<ImportProgress>? progress = null)
        {
            if (body?.IsInputPath(output) == true)
                throw new IOException("请选择新的头部 DNA 文件名，原身体 DNA 会保留。");
            source.TransformDna(output, token, progress, "统计塑形写入失败", (temporary, callback, error) =>
            {
                ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
                return HdDnaWriteStatisticalHeadEdit(source.handle, this, temporary, callback, error, ErrorSize);
            });
            return source.OpenEditedHead(output);
        }

        protected override bool ReleaseHandle()
        {
            HdDnaCloseStatisticalHeadEdit(handle);
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaCreateStatisticalHeadEdit(nint face, nint body, Vector3* target, uint count,
        int* markerIndices, uint markerCount, out StatisticalHeadEditInfo info, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPreviewStatisticalHeadEdit(nint face, StatisticalHeadEdit edit,
        Vertex* vertices, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaWriteStatisticalHeadEdit(nint face, StatisticalHeadEdit edit,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdDnaCloseStatisticalHeadEdit(nint edit);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadHeadRawVertexIndices(nint face, int* indices, uint count, byte* error, uint capacity);
}
