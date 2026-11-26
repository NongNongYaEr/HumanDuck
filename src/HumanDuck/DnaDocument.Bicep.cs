using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum BodyBicepProfile
{
    Standard,
    Legacy,
    EarlyBroad
}

internal sealed unsafe partial class DnaDocument
{
    internal sealed partial class BodyWarpPredictor
    {
        internal void FillRebasedBicep(BodyMeasurements target, Span<Vector3> positions, BodyBicepWarp? warp,
            BodyBicepProfile profile, CancellationToken token)
        {
            if (profile == BodyBicepProfile.Standard || warp is not { } bicep)
            {
                Fill(target, positions, token, bicep: warp);
                return;
            }
            if (positions.Length != vertexCount)
                throw new ArgumentException("预测缓冲区与原始身体网格的顶点数不同。", nameof(positions));
            var native = new NativeBodyMeasurements(target);
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
                token.ThrowIfCancellationRequested();
                fixed (Vector3* output = positions)
                {
                    int result = HdDnaReadRebasedBicepCandidate(this, native, bicep.Frame, bicep.Scale, profile,
                        output, (uint)positions.Length, out _, callback, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result < 0)
                        throw new ExactBodyCandidateRejectedException(Failure("上臂围超出可变形范围", error).Message);
                    if (result == 0)
                        throw Failure("无法预测上臂围", error);
                }
            }
        }
    }

    internal DnaDocument CreateRebasedBicepCandidate(float headTop, float collarBottom, BodyMeasurements target,
        BodyBicepWarp bicep, BodyBicepProfile profile, CancellationToken token)
    {
        if (profile == BodyBicepProfile.Standard)
            return CreateBodyCoreCandidate(headTop, collarBottom, target, token, bicep: bicep);
        var native = new NativeBodyMeasurements(target);
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        byte* error = stackalloc byte[ErrorSize];
        nint candidate;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaCreateRebasedBicepCandidate(handle, headTop, collarBottom, native, bicep.Frame, bicep.Scale,
                profile, out candidate, callback, error, ErrorSize);
            if (result == 0)
            {
                token.ThrowIfCancellationRequested();
                throw new ExactBodyCandidateRejectedException(Failure("上臂围未通过完整网格与绑定检查", error).Message);
            }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            return new(Source, candidate, ownsSource: false, [Source, .. protectedInputs], body: true);
        }
        catch
        {
            HdDnaClose(candidate);
            throw;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadRebasedBicepCandidate(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        in BodyArmFrame frame, float scale, BodyBicepProfile profile, Vector3* positions, uint count, out Vector3 head,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaCreateRebasedBicepCandidate(nint body, float headTop, float collarBottom,
        in NativeBodyMeasurements target, in BodyArmFrame frame, float scale, BodyBicepProfile profile, out nint candidate,
        FitProgress progress, byte* error, uint capacity);
}
