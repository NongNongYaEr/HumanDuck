using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal float FitBodyToLockedFace(DnaDocument body, string output, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        if (ReferenceEquals(this, body) || body.IsInputPath(output))
            throw new IOException("身体求解需要独立的身体 DNA 输出。");
        float beforeMm = 0;
        TransformDna(output, token, progress, "保持当前头部的身体适配失败", (temporary, callback, error) =>
        {
            lock (body.gate)
            {
                ObjectDisposedException.ThrowIf(body.handle == 0, body);
                return HdDnaFitBodyToLockedFace(handle, body.handle, temporary, out beforeMm, callback, error, ErrorSize);
            }
        });
        return beforeMm;
    }

    internal DnaDocument OpenBodyStageResult(string output, string[] inputs) =>
        OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs, .. inputs]);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitBodyToLockedFace(nint face, nint body, [MarshalAs(UnmanagedType.LPWStr)] string path,
        out float beforeMm, FitProgress callback, byte* error, uint capacity);
}
