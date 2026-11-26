using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal const float BodySemanticTrack = .35f;

    // Each invocation is relative to this document, never to an already rendered draft.
    internal DnaDocument EditMuscularity(string output, string atlasDirectory, float amount,
        CancellationToken token, IProgress<ImportProgress>? progress = null) =>
        EditBodySemantic(output, atlasDirectory, amount, token, progress, "肌肉感写入失败", HdDnaEditMuscularity);

    internal DnaDocument EditFat(string output, string atlasDirectory, float amount,
        CancellationToken token, IProgress<ImportProgress>? progress = null) =>
        EditBodySemantic(output, atlasDirectory, amount, token, progress, "脂肪量写入失败", HdDnaEditFat);

    internal DnaDocument EditBodyTypeTendency(string output, string atlasDirectory, float amount,
        CancellationToken token, IProgress<ImportProgress>? progress = null) =>
        EditBodySemantic(output, atlasDirectory, amount, token, progress, "体型倾向写入失败", HdDnaEditBodyTypeTendency);

    internal DnaDocument EditBodySemantics(string output, string atlasDirectory, float typeTendency, float muscularity, float fat,
        CancellationToken token, IProgress<ImportProgress>? progress = null)
    {
        ValidateBodySemanticAmount(typeTendency, nameof(typeTendency));
        ValidateBodySemanticAmount(muscularity, nameof(muscularity));
        ValidateBodySemanticAmount(fat, nameof(fat));
        if (typeTendency == 0 && muscularity == 0 && fat == 0)
            return CopyBody(output, token);
        string atlas = Path.GetFullPath(atlasDirectory);
        return WriteBodySemantics(output, token, progress, "身体形状写入失败",
            (temporary, callback, error) => HdDnaEditBodySemantics(handle, atlas, typeTendency, muscularity, fat,
                temporary, callback, error, ErrorSize));
    }

    internal DnaDocument CreateBodySemanticCandidate(string atlasDirectory, float typeTendency, float muscularity, float fat,
        CancellationToken token)
    {
        string atlas = Path.GetFullPath(atlasDirectory);
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        byte* error = stackalloc byte[ErrorSize];
        nint native;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaCreateBodySemanticCandidate(handle, atlas, typeTendency, muscularity, fat,
                out native, callback, error, ErrorSize);
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure("身体形状预览不可用", error).Message);
            if (result == 0)
            {
                token.ThrowIfCancellationRequested();
                throw Failure("身体形状预览不可用", error);
            }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            return new(Source, native, ownsSource: false, [Source, .. protectedInputs], body: true);
        }
        catch
        {
            HdDnaClose(native);
            throw;
        }
    }

    private DnaDocument EditBodySemantic(string output, string atlasDirectory, float amount,
        CancellationToken token, IProgress<ImportProgress>? progress, string errorMessage, NativeSemanticEdit edit)
    {
        ValidateBodySemanticAmount(amount, nameof(amount));
        if (amount == 0)
            return CopyBody(output, token);
        string atlas = Path.GetFullPath(atlasDirectory);
        return WriteBodySemantics(output, token, progress, errorMessage,
            (temporary, callback, error) => edit(handle, atlas, amount, temporary, callback, error, ErrorSize));
    }

    private static void ValidateBodySemanticAmount(float amount, string parameter)
    {
        if (!float.IsFinite(amount))
            throw new ArgumentOutOfRangeException(parameter);
    }

    private DnaDocument WriteBodySemantics(string output, CancellationToken token, IProgress<ImportProgress>? progress,
        string errorMessage, DnaTransform write)
    {
        TransformDna(output, token, progress, errorMessage, (temporary, callback, error) =>
        {
            int result = write(temporary, callback, error);
            token.ThrowIfCancellationRequested();
            if (result < 0)
                throw new ExactBodyCandidateRejectedException(Failure(errorMessage, error).Message);
            return result;
        });
        try
        {
            token.ThrowIfCancellationRequested();
            var document = OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs]);
            if (token.IsCancellationRequested)
            {
                document.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return document;
        }
        catch
        {
            DeleteScratch(output);
            throw;
        }
    }

    private delegate int NativeSemanticEdit(nint document, string atlasDirectory, float amount, string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditMuscularity(nint document,
        [MarshalAs(UnmanagedType.LPWStr)] string atlasDirectory, float amount,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditFat(nint document,
        [MarshalAs(UnmanagedType.LPWStr)] string atlasDirectory, float amount,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyTypeTendency(nint document,
        [MarshalAs(UnmanagedType.LPWStr)] string atlasDirectory, float amount,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodySemantics(nint document,
        [MarshalAs(UnmanagedType.LPWStr)] string atlasDirectory, float typeTendency, float muscularity, float fat,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaCreateBodySemanticCandidate(nint document,
        [MarshalAs(UnmanagedType.LPWStr)] string atlasDirectory, float typeTendency, float muscularity, float fat,
        out nint candidate, FitProgress progress, byte* error, uint capacity);
}
