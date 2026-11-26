using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NeckAlignmentResult(float BeforeMm, float AfterMm, float PeakMoveMm, uint ChangedLods);

internal sealed unsafe partial class DnaDocument
{
    internal (DnaDocument? Document, NeckAlignmentResult Result) AlignNeck(string output, DnaDocument body,
        CancellationToken token, IProgress<ImportProgress>? progress)
    {
        if (body.IsInputPath(output))
            throw new IOException("请选择新的头部 DNA 文件名。");
        NeckAlignmentResult result = default;
        TransformDna(output, token, progress, "颈部对齐失败", (temporary, callback, error) =>
        {
            lock (body.gate)
            {
                ObjectDisposedException.ThrowIf(body.handle == 0, body);
                return HdDnaAlignNeck(handle, body.handle, temporary, out result, callback, error, ErrorSize);
            }
        }, () => result.ChangedLods != 0);
        return (result.ChangedLods != 0 ? OpenEditedHead(output) : null, result);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaAlignNeck(nint head, nint body, [MarshalAs(UnmanagedType.LPWStr)] string path,
        out NeckAlignmentResult result, FitProgress progress, byte* error, uint capacity);
}
