using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyOnlyNeckResult(Vector3 HeadPlacement, float BeforeMm, float SourceGapMm);

internal sealed unsafe partial class DnaDocument
{
    internal BodyOnlyNeckResult ConformBodyOnlyNeck(DnaDocument body, Vector3[] sourceRing, string? blendMask,
        string headScratch, string bodyScratch, CancellationToken token, IProgress<ImportProgress> progress)
    {
        if (ReferenceEquals(this, body) || IsInputPath(headScratch) || IsInputPath(bodyScratch) ||
            body.IsInputPath(headScratch) || body.IsInputPath(bodyScratch) || SamePath(headScratch, bodyScratch) ||
            (blendMask is not null && (SamePath(blendMask, headScratch) || SamePath(blendMask, bodyScratch))) ||
            new FileInfo(headScratch) is not { Exists: true, Length: 0 } || new FileInfo(bodyScratch) is not { Exists: true, Length: 0 })
            throw new IOException("仅身体拟合需要独立的头部和身体 DNA 输出。");
        BodyOnlyNeckResult result;
        int lastPercent = 0;
        FitProgress callback = percent =>
        {
            if (token.IsCancellationRequested)
                return 1;
            if (percent >= 0)
            {
                lastPercent = Math.Max(lastPercent, percent);
                progress.Report(new(lastPercent, lastPercent < 72 ? "调整共享头颈关节和局部领口" : "写入头身 DNA 与绑定"));
            }
            return 0;
        };
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        lock (body.gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0 || body.handle == 0, this);
            token.ThrowIfCancellationRequested();
            fixed (Vector3* points = sourceRing)
            {
                int success = HdDnaConformBodyOnlyNeck(handle, body.handle, points, (uint)sourceRing.Length, blendMask,
                    headScratch, bodyScratch, out result, callback, error, ErrorSize);
                token.ThrowIfCancellationRequested();
                if (success == 0)
                    throw Failure("仅身体领口适配失败", error);
            }
        }
        return result;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int HdDnaConformBodyOnlyNeck(nint head, nint body, Vector3* sourceRing, uint count,
        string? blendMask, string headScratch, string bodyScratch, out BodyOnlyNeckResult result,
        FitProgress callback, byte* error, uint capacity);
}
