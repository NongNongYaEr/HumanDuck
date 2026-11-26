using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FaceContourConstraint(int RawVertex, Vector3 Displacement);

internal sealed unsafe partial class DnaDocument
{
    internal float WriteFaceContourCandidate(string output, FaceContourConstraint[] constraints, float maximumScale,
        CancellationToken token, IProgress<ImportProgress>? progress)
    {
        float accepted = 0;
        TransformDna(output, token, progress, "面部曲线 DNA 写入失败", (temporary, callback, error) =>
        {
            fixed (FaceContourConstraint* points = constraints)
                return HdDnaSolveFaceContours(handle, temporary, points, (uint)constraints.Length, maximumScale,
                    out accepted, callback, error, ErrorSize);
        });
        return accepted;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaSolveFaceContours(nint head, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FaceContourConstraint* constraints, uint count, float maximumScale, out float accepted,
        FitProgress progress, byte* error, uint capacity);
}
