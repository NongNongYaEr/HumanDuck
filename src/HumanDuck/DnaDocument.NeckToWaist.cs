using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal (float[] ArmWeights, Vector3[] Collar) ReadNeckToWaistBasis(int positionCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isBody || positionCount != 30455)
            throw new ArgumentException("颈至腰长需要完整身体 DNA 的测量网格。", nameof(positionCount));

        var weights = new float[positionCount];
        var collar = new Vector3[4 * 92];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            FitProgress check = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            uint count;
            fixed (float* nativeWeights = weights)
            fixed (Vector3* nativeCollar = collar)
                count = HdDnaReadNeckToWaistBasis(handle, nativeWeights, (uint)weights.Length, nativeCollar,
                    (uint)collar.Length, check, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (count == 0 || count > collar.Length)
                throw Failure("无法读取颈至腰长的身体领口和蒙皮", error);
            return (weights, collar[..(int)count]);
        }
    }

    internal DnaDocument WriteNeckToWaistDna(DnaDocument originalPeer, string output, BodyNeckToWaistWarp warp,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        ArgumentNullException.ThrowIfNull(originalPeer);
        if (isBody == originalPeer.isBody)
            throw new ArgumentException("颈至腰长需要原始头身两份 DNA。", nameof(originalPeer));
        // Both writers read their original peer to obtain identical shared-joint movement.
        string destination = Path.GetFullPath(output);
        if (StringComparer.OrdinalIgnoreCase.Equals(destination, originalPeer.Source) ||
            originalPeer.protectedInputs.Contains(destination, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("不能覆盖颈至腰长的原始配对 DNA。", nameof(output));
        var head = isBody ? originalPeer : this;
        var body = isBody ? this : originalPeer;
        lock (head.gate)
        lock (body.gate)
        {
            ObjectDisposedException.ThrowIf(originalPeer.handle == 0, originalPeer);
            TransformDna(output, token, progress, "无法写出颈至腰长", (temporary, check, error) =>
                HdDnaEditNeckToWaist(handle, originalPeer.handle, warp, temporary, check, error, ErrorSize));
        }
        string[] peerInputs = [originalPeer.Source, .. originalPeer.protectedInputs];
        return isBody ? OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs, .. peerInputs])
            : OpenEditedHead(output, peerInputs);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaReadNeckToWaistBasis(nint document, float* armWeights, uint positionCount,
        Vector3* collar, uint collarCapacity, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditNeckToWaist(nint document, nint originalPeer, in BodyNeckToWaistWarp warp,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);
}
