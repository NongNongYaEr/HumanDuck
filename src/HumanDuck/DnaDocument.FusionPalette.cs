using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionPaletteVolume(Vector3 Center, Vector3 InverseRadius);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionPaletteCollar(float Height, Vector3 NeckDelta);

internal sealed record FusionDnaPalette(DnaDocument?[] Donors, FusionPaletteCollar[] Collars,
    FusionPaletteVolume[] Regions, float[] Shape, float[]? Skeleton);

internal sealed unsafe partial class DnaDocument
{
    internal void FusePalette(FusionDnaPalette palette, string output, CancellationToken token, IProgress<ImportProgress> progress)
    {
        if (palette.Donors.Any(donor => donor is not null && SamePath(donor.Source, output)))
            throw new IOException("融合 DNA 需要写入新的文件。");
        TransformDna(output, token, progress, "多来源融合 DNA 写入失败", (temporary, callback, error) =>
            WithPaletteDonors(palette.Donors, handles =>
            {
                fixed (nint* donors = handles)
                fixed (FusionPaletteCollar* collars = palette.Collars)
                fixed (FusionPaletteVolume* regions = palette.Regions)
                fixed (float* shape = palette.Shape, skeleton = palette.Skeleton)
                    return HdDnaFusePalette(donors, collars, (uint)handles.Length, regions, (uint)palette.Regions.Length,
                        shape, skeleton, temporary, callback, error, ErrorSize);
            }));
    }

    internal Vertex[] PreviewPalette(FusionDnaPalette palette, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var vertices = new Vertex[Metadata.VertexCount];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            WithPaletteDonors(palette.Donors, handles =>
            {
                byte* error = stackalloc byte[ErrorSize];
                fixed (nint* donors = handles)
                fixed (FusionPaletteCollar* collars = palette.Collars)
                fixed (FusionPaletteVolume* regions = palette.Regions)
                fixed (float* shape = palette.Shape, skeleton = palette.Skeleton)
                fixed (Vertex* output = vertices)
                {
                    int result = HdDnaPreviewPalette(donors, collars, (uint)handles.Length, regions, (uint)palette.Regions.Length,
                        shape, skeleton, output, (uint)vertices.Length, callback, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result == 0)
                        throw Failure("多来源融合预览失败", error);
                    return result;
                }
            });
        }
        return vertices;
    }

    private int WithPaletteDonors(DnaDocument?[] sources, Func<nint[], int> operation)
    {
        ObjectDisposedException.ThrowIf(handle == 0, this);
        var handles = new nint[sources.Length];
        handles[0] = handle;
        return Next(1);

        int Next(int index)
        {
            if (index == sources.Length)
                return operation(handles);
            if (sources[index] is not { } donor)
                return Next(index + 1);
            lock (donor.gate)
            {
                ObjectDisposedException.ThrowIf(donor.handle == 0, donor);
                handles[index] = donor.handle;
                return Next(index + 1);
            }
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFusePalette(nint* donors, FusionPaletteCollar* collars, uint sourceCount,
        FusionPaletteVolume* regions, uint regionCount, float* shape, float* skeleton,
        [MarshalAs(UnmanagedType.LPWStr)] string output, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPreviewPalette(nint* donors, FusionPaletteCollar* collars, uint sourceCount,
        FusionPaletteVolume* regions, uint regionCount, float* shape, float* skeleton,
        Vertex* output, uint vertexCount, FitProgress progress, byte* error, uint capacity);
}
