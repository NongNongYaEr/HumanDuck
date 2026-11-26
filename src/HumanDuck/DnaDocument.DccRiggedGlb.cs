using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DccSkinInfluence(ushort Joint, ushort Reserved, float Weight);

internal sealed record DccSkinWeights(uint[] Offsets, DccSkinInfluence[] Influences)
{
    internal ReadOnlySpan<DccSkinInfluence> At(int vertex)
    {
        int start = (int)Offsets[vertex], end = (int)Offsets[vertex + 1];
        return Influences.AsSpan(start, end - start);
    }
}

internal sealed unsafe partial class DnaDocument
{
    internal DccSkinWeights ReadDccSkinWeights(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            FitProgress check = _ => token.IsCancellationRequested ? 1 : 0;
            byte* error = stackalloc byte[ErrorSize];
            uint count = HdDnaReadDccSkin(handle, null, 0, null, 0, check, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (count is 0 or > 8_000_000)
                throw Failure("无法读取 DCC 蒙皮权重", error);
            var offsets = new uint[checked(Metadata.VertexCount + 1)];
            var weights = new DccSkinInfluence[count];
            fixed (uint* layout = offsets)
            fixed (DccSkinInfluence* data = weights)
                if (HdDnaReadDccSkin(handle, layout, (uint)offsets.Length, data, count, check, error, ErrorSize) != count)
                {
                    token.ThrowIfCancellationRequested();
                    throw Failure("无法读取 DCC 蒙皮权重", error);
                }
            token.ThrowIfCancellationRequested();
            return new(offsets, weights);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaReadDccSkin(nint document, uint* offsets, uint offsetCount,
        DccSkinInfluence* weights, uint capacity, FitProgress progress, byte* error, uint errorCapacity);
}
