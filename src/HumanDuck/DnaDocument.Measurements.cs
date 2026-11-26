using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed record RawDnaMeasurementMesh(Vector3[] Positions, ulong TopologySignature, uint PolygonCount);

internal sealed unsafe partial class DnaDocument
{
    internal RawDnaMeasurementMesh ReadMeasurementMesh()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            byte* error = stackalloc byte[ErrorSize];
            uint count = HdDnaMeasurementMesh(handle, null, 0, null, null, error, ErrorSize);
            if (count == 0)
                throw Failure("无法读取测量所需的 DNA 原始网格", error);
            var positions = new Vector3[count];
            uint polygonCount;
            ulong signature;
            fixed (Vector3* output = positions)
                if (HdDnaMeasurementMesh(handle, output, count, &polygonCount, &signature, error, ErrorSize) != count)
                    throw Failure("无法读取测量所需的 DNA 原始网格", error);
            return new(positions, signature, polygonCount);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaMeasurementMesh(nint document, Vector3* positions, uint count,
        uint* polygonCount, ulong* topologySignature, byte* error, uint capacity);
}
