using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal AcrossShoulderPredictor CreateAcrossShoulderPredictor(int rawVertexCount, CancellationToken token,
        BodyNeckFrame? neck = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rawVertexCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rawVertexCount, Metadata.VertexCount);
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            var pointer = neck is { } frame
                ? HdDnaCreateHeadSizePredictor(handle, (uint)rawVertexCount, frame, callback, error, ErrorSize)
                : HdDnaCreateAcrossShoulderPredictor(handle, (uint)rawVertexCount, callback, error, ErrorSize);
            if (pointer == 0)
            {
                token.ThrowIfCancellationRequested();
                throw Failure(neck.HasValue ? "无法准备颈围变形预测" : "无法准备跨肩变形预测", error);
            }
            var predictor = new AcrossShoulderPredictor(pointer, rawVertexCount);
            if (token.IsCancellationRequested)
            {
                predictor.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return predictor;
        }
    }

    internal DnaDocument EditAcrossShoulder(string output, float amountCm, float riseMeters,
        CancellationToken token, IProgress<ImportProgress>? progress)
    {
        TransformDna(output, token, progress, "跨肩变形写入失败", (temporary, callback, error) =>
        {
            int result = HdDnaEditAcrossShoulder(handle, amountCm, riseMeters, temporary, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure("跨肩目标超出安全变形范围", error).Message);
            return result;
        });
        return OpenEditedHead(output);
    }

    internal DnaDocument EditHeadSizes(string output, float shoulderCm, float riseMeters, BodyNeckWarp neck,
        CancellationToken token, IProgress<ImportProgress>? progress)
    {
        TransformDna(output, token, progress, "颈围变形写入失败", (temporary, callback, error) =>
        {
            int result = HdDnaEditHeadSizes(handle, shoulderCm, riseMeters, neck.Frame, neck.Scale,
                temporary, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure("头颈目标超出安全变形范围", error).Message);
            return result;
        });
        return OpenEditedHead(output);
    }

    internal sealed class AcrossShoulderPredictor : SafeHandle
    {
        private readonly int vertexCount;
        public override bool IsInvalid => handle == 0;

        internal AcrossShoulderPredictor(nint pointer, int vertexCount) : base(0, ownsHandle: true)
        {
            SetHandle(pointer);
            this.vertexCount = vertexCount;
        }

        internal void Fill(float amountCm, float riseMeters, Span<Vector3> positions, CancellationToken token,
            float neckScale = 0)
        {
            if (positions.Length != vertexCount)
                throw new ArgumentException("预测缓冲区与原始头部网格的顶点数不同。", nameof(positions));
            ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
            token.ThrowIfCancellationRequested();
            byte* error = stackalloc byte[ErrorSize];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            fixed (Vector3* positionBuffer = positions)
            {
                int result = neckScale == 0
                    ? HdDnaReadAcrossShoulderCandidate(this, amountCm, riseMeters, positionBuffer,
                        (uint)positions.Length, callback, error, ErrorSize)
                    : HdDnaReadHeadSizeCandidate(this, amountCm, riseMeters, neckScale, positionBuffer,
                        (uint)positions.Length, callback, error, ErrorSize);
                token.ThrowIfCancellationRequested();
                if (result < 0)
                    throw new ExactBodyCandidateRejectedException(Failure(neckScale == 0 ? "跨肩目标超出安全变形范围" :
                        "头颈目标超出安全变形范围", error).Message);
                if (result == 0)
                    throw Failure(neckScale == 0 ? "无法预测跨肩目标" : "无法预测头颈目标", error);
            }
        }

        protected override bool ReleaseHandle()
        {
            HdDnaCloseAcrossShoulderPredictor(handle);
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaCreateAcrossShoulderPredictor(nint document, uint count,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaCreateHeadSizePredictor(nint document, uint count, in BodyNeckFrame neck,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadAcrossShoulderCandidate(AcrossShoulderPredictor predictor, float amount, float rise,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadHeadSizeCandidate(AcrossShoulderPredictor predictor, float shoulder, float rise,
        float neckScale, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdDnaCloseAcrossShoulderPredictor(nint predictor);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditAcrossShoulder(nint document, float amount, float rise,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditHeadSizes(nint document, float shoulder, float rise, in BodyNeckFrame neck,
        float neckScale, [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);
}
