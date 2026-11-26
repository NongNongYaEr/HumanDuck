using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed record HeadFitResidual(byte[] Samples, float Value)
{
    internal const int SizeLimit = 16 * 1024 * 1024;

    internal int Version => Samples is { Length: >= 12 and <= SizeLimit } &&
        BinaryPrimitives.ReadUInt32LittleEndian(Samples) == 0x52464448
        ? BinaryPrimitives.ReadUInt16LittleEndian(Samples.AsSpan(4)) : 0;
    internal bool IsGlb => Version == 2;
    internal bool IsValid => float.IsFinite(Value) && Value is >= 0 and <= 1 &&
        (Version == 1 || IsGlb && Samples.Length >= 64 && BinaryPrimitives.ReadUInt16LittleEndian(Samples.AsSpan(6)) == 0);

    internal static HeadFitResidual? ReadGlb(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length == 0)
            return null;
        if (input.Length is < 64 or > SizeLimit)
            throw new InvalidDataException("离线拟合残差大小无效。");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        var residual = new HeadFitResidual(bytes, 1);
        return residual is { IsValid: true, IsGlb: true } ? residual :
            throw new InvalidDataException("离线拟合残差格式无效。");
    }
}

internal sealed unsafe partial class DnaDocument
{
    internal HeadFitResidual? GlobalFitResidual { get; set; }
    internal HeadSculptResidualRecipe? GlobalFitSculptRecipe { get; set; }
    private IdentitySculptReference? identitySculptReference;
    internal DnaDocument? IdentitySculptBaseline => identitySculptReference?.Baseline;

    private sealed class IdentitySculptReference(DnaDocument baseline)
    {
        private int owners = 1;
        internal DnaDocument Baseline { get; } = baseline;
        internal IdentitySculptReference Share()
        {
            Interlocked.Increment(ref owners);
            return this;
        }
        internal void Release()
        {
            if (Interlocked.Decrement(ref owners) == 0)
                Baseline.Dispose();
        }
    }

    internal void OwnIdentitySculptBaseline(DnaDocument baseline)
    {
        if (identitySculptReference is not null || ReferenceEquals(this, baseline) ||
            GlobalFitResidual is not { Version: 1, IsValid: true } active || GlobalFitSculptRecipe is null ||
            baseline.GlobalFitResidual is not { Version: 1, IsValid: true, Value: 1 } full ||
            baseline.GlobalFitSculptRecipe is not null || !ReferenceEquals(full.Samples, active.Samples))
            throw new InvalidDataException("Identity 雕刻缺少匹配的完整参考 DNA。");
        identitySculptReference = new(baseline);
    }

    internal void ShareIdentitySculptBaseline(DnaDocument active)
    {
        if (identitySculptReference is not null || active.identitySculptReference is not { } reference ||
            !ReferenceEquals(GlobalFitResidual?.Samples, reference.Baseline.GlobalFitResidual?.Samples))
            throw new InvalidDataException("Identity 雕刻缺少匹配的完整参考 DNA。");
        identitySculptReference = reference.Share();
    }

    internal DnaDocument ApplyGlobalFitResidual(string output, float value, CancellationToken token,
        IProgress<ImportProgress>? progress = null, DnaDocument? fullFit = null)
    {
        if (GlobalFitResidual is not { IsValid: true } residual || !float.IsFinite(value) || value is < 0 or > 1)
            throw new InvalidDataException("当前头部没有可用的拟合残差，或数值超出 0 到 1。");
        var recipe = GlobalFitSculptRecipe;
        var reference = this;
        if ((residual.IsGlb && residual.Value != 1) || recipe is not null)
        {
            var full = residual.IsGlb ? fullFit : IdentitySculptBaseline;
            if (full?.GlobalFitResidual is not { Value: 1, IsValid: true } baseline || full.GlobalFitSculptRecipe is not null ||
                !ReferenceEquals(baseline.Samples, residual.Samples))
                throw new InvalidDataException("缺少此拟合的完整参考 DNA。");
            reference = full;
        }
        if (IsInputPath(output))
            throw new IOException("请选择新的 DNA 文件名，原拟合结果会保留。");
        if (recipe is not null)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(output))!;
            string purePath = Path.Combine(directory, $"HumanDuck-residual-base-{Guid.NewGuid():N}.tmp");
            try
            {
                recipe.ValidateReference(reference, token);
                WritePure(purePath, progress: null);
                using var pure = OpenEditedHead(purePath);
                pure.GlobalFitResidual = residual with { Value = value };
                var edited = recipe.Replay(pure, this, output, value, token, progress);
                try
                {
                    if (!residual.IsGlb)
                        edited.ShareIdentitySculptBaseline(this);
                    return edited;
                }
                catch
                {
                    edited.Dispose();
                    throw;
                }
            }
            finally { DeleteScratch(purePath); }
        }
        WritePure(output, progress);
        var fitted = OpenEditedHead(output);
        fitted.GlobalFitResidual = residual with { Value = value };
        return fitted;

        void WritePure(string path, IProgress<ImportProgress>? progress)
        {
            reference.TransformDna(path, token, progress, "全局拟合残差写入失败", (temporary, callback, error) =>
            {
                fixed (byte* samples = residual.Samples)
                    return residual.IsGlb
                        ? HdDnaApplyGlbHeadResidual(reference.handle, samples, (uint)residual.Samples.Length,
                            value, temporary, callback, error, ErrorSize)
                        : HdDnaApplySampledHeadDelta(reference.handle, samples, (uint)residual.Samples.Length,
                            value, temporary, callback, error, ErrorSize);
            });
        }
    }

    internal static HeadFitResidual PlaceGlbResidual(HeadFitResidual residual, string output, float scale, Vector3 offset,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte* error = stackalloc byte[ErrorSize];
        fixed (byte* bytes = residual.Samples)
        {
            if (HdDnaPlaceGlbHeadResidual(bytes, (uint)residual.Samples.Length, scale, in offset, output, error, ErrorSize) == 0)
                throw Failure("离线拟合残差定位失败", error);
        }
        token.ThrowIfCancellationRequested();
        return HeadFitResidual.ReadGlb(output) ?? throw new InvalidDataException("离线拟合残差定位后缺少数据。");
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaApplySampledHeadDelta(nint document, byte* payload, uint length, float scale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaApplyGlbHeadResidual(nint fullFit, byte* payload, uint length, float scale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPlaceGlbHeadResidual(byte* payload, uint length, float scale, in Vector3 offset,
        [MarshalAs(UnmanagedType.LPWStr)] string path, byte* error, uint capacity);
}
