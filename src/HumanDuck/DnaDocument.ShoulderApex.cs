using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal sealed partial class BodyWarpPredictor
    {
        internal void FillShoulderApex(BodyMeasurements target, Span<Vector3> positions, BodyShoulderApexWarp apex,
            BodyChestWarp? chest, BodyUnderbustWarp? underbust, BodyBustSpanWarp? bustSpan, BodyFrontInterscyeWarp? front,
            CancellationToken token)
        {
            if (positions.Length != vertexCount)
                throw new ArgumentException("预测缓冲区与原始身体网格的顶点数不同。", nameof(positions));
            var native = new NativeBodyMeasurements(target);
            var chestFrame = chest.GetValueOrDefault().Frame;
            var underbustFrame = underbust.GetValueOrDefault().Frame;
            var bustFrame = bustSpan.GetValueOrDefault().Frame;
            var frontFrame = front.GetValueOrDefault().Frame;
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
                token.ThrowIfCancellationRequested();
                fixed (Vector3* output = positions)
                {
                    int result = HdDnaReadBodyWarpCandidateWithShoulderApex(this, native,
                        chest.HasValue ? &chestFrame : null, chest?.Scale ?? 0,
                        underbust.HasValue ? &underbustFrame : null, underbust?.Scale ?? 0,
                        bustSpan.HasValue ? &bustFrame : null, bustSpan?.OffsetCm ?? 0,
                        front.HasValue ? &frontFrame : null, front?.OffsetCm ?? 0,
                        apex.Frame, apex.OffsetCm.X, apex.OffsetCm.Y, output, (uint)positions.Length, callback, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result < 0)
                        throw new ExactBodyCandidateRejectedException(Failure("肩至胸点目标超出可变形范围", error).Message);
                    if (result == 0)
                        throw Failure("无法预测肩至胸点", error);
                }
            }
        }
    }

    internal DnaDocument EditShoulderApexBody(string output, float headTop, float collarBottom, BodyMeasurements target,
        BodyShoulderApexWarp apex, BodyChestWarp? chest, BodyUnderbustWarp? underbust, BodyBustSpanWarp? bustSpan,
        BodyFrontInterscyeWarp? front, CancellationToken token, IProgress<ImportProgress> progress)
    {
        var native = new NativeBodyMeasurements(target);
        TransformDna(output, token, progress, "肩至胸点写入失败", (temporary, callback, error) =>
        {
            var chestFrame = chest.GetValueOrDefault().Frame;
            var underbustFrame = underbust.GetValueOrDefault().Frame;
            var bustFrame = bustSpan.GetValueOrDefault().Frame;
            var frontFrame = front.GetValueOrDefault().Frame;
            return HdDnaEditBodyParametersWithShoulderApex(handle, headTop, collarBottom, native,
                chest.HasValue ? &chestFrame : null, chest?.Scale ?? 0,
                underbust.HasValue ? &underbustFrame : null, underbust?.Scale ?? 0,
                bustSpan.HasValue ? &bustFrame : null, bustSpan?.OffsetCm ?? 0,
                front.HasValue ? &frontFrame : null, front?.OffsetCm ?? 0,
                apex.Frame, apex.OffsetCm.X, apex.OffsetCm.Y, temporary, callback, error, ErrorSize);
        });
        return OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs]);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithShoulderApex(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyUnderbustFrame* underbust, float underbustScale,
        BodyBustSpanFrame* bustSpan, float bustSpanOffset, BodyFrontInterscyeFrame* front, float frontOffset,
        in BodyShoulderApexFrame apex, float up, float forward, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithShoulderApex(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyUnderbustFrame* underbust, float underbustScale,
        BodyBustSpanFrame* bustSpan, float bustSpanOffset, BodyFrontInterscyeFrame* front, float frontOffset,
        in BodyShoulderApexFrame apex, float up, float forward, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);
}
