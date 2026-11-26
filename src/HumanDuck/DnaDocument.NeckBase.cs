using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal DnaDocument EditNeckBase(string output, BodyNeckBaseField field, float scale, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        var frame = field.NativeFrame;
        var protectedPoints = field.CanonicalProtectedPoints();
        TransformDna(output, token, progress, "颈根围变形写入失败", (temporary, callback, error) =>
        {
            int result;
            fixed (Vector3* points = protectedPoints)
                result = HdDnaEditNeckBase(handle, frame, points, (uint)protectedPoints.Length, scale, temporary, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure("颈根围目标超出安全变形范围", error).Message);
            return result;
        });
        return OpenEditedHead(output);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditNeckBase(nint document, in BodyNeckBaseFrame frame, Vector3* protectedPoints,
        uint count, float scale, [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);
}
