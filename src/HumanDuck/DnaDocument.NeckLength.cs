using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal DnaDocument EditNeckLength(string output, BodyNeckLengthFrame frame, float offsetCm,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        TransformDna(output, token, progress, "颈长变形写入失败", (temporary, callback, error) =>
        {
            int result = HdDnaEditNeckLength(handle, frame, offsetCm, temporary, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure("颈长超出安全变形范围", error).Message);
            return result;
        });
        return OpenEditedHead(output);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditNeckLength(nint document, in BodyNeckLengthFrame frame, float offsetCm,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);
}
