using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private Scene? importComparisonSource;
    private MeshPart[] importComparisonFittedParts = [];
    private ImportSkinRange[]? importComparisonSkin;

    internal void SetImportComparisonSource(Scene? source)
    {
        if (ReferenceEquals(importComparisonSource, source))
            return;
        byte* error = stackalloc byte[ErrorSize];
        fixed (Vertex* vertices = source?.Vertices)
        fixed (uint* indices = source?.Indices)
            if (HdUploadImportSource(handle, vertices, (uint)(source?.Vertices.Length ?? 0), indices,
                (uint)(source?.Indices.Length ?? 0), error, ErrorSize) == 0)
                throw Failure("原始网格对照上传失败", error);
        importComparisonSource = source;
    }

    private void SetImportComparisonSkin(Scene scene)
    {
        importComparisonFittedParts = scene.Parts;
        importComparisonSkin = null;
        SetImportGuideScene(scene);
    }

    private int DrawImportComparison(Size size, Matrix4x4* matrix, Vector3 eye, int mode, uint style,
        ImportComparisonStyle comparison, ViewportMarker* markers, uint markerCount, float* weights,
        ViewportGuideSegment* guides, uint guideCount, out uint pixels, byte* error)
    {
        ApplyImportGuides(comparison.Fitted.Matcap && comparison.Guides, error);
        var settings = new NativeImportComparison(ToNative(comparison.Source), ToNative(comparison.Fitted), eye, comparison.Order);
        var ranges = comparison.Fitted.Matcap ? importComparisonSkin ??= importComparisonFittedParts.Where(part => part.Material == "DNA" &&
            (part.Node.StartsWith("head_lod", StringComparison.OrdinalIgnoreCase) || part.Node.StartsWith("body_lod", StringComparison.OrdinalIgnoreCase)))
            .Select(part => new ImportSkinRange((uint)part.FirstIndex, (uint)part.IndexCount)).ToArray() : null;
        fixed (ImportSkinRange* skin = ranges)
            return HdDrawImportComparison(handle, (uint)size.Width, (uint)size.Height, matrix, mode, style, &settings,
                skin, (uint)(ranges?.Length ?? 0), markers, markerCount, weights, guides, guideCount, out pixels, error, ErrorSize);

        static NativeImportLayer ToNative(ImportComparisonLayer layer) => new(layer.Matcap ? 2u : 1u, layer.Opacity, layer.Color);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ImportSkinRange(uint FirstIndex, uint IndexCount);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeImportLayer(uint Mode, float Opacity, Vector3 Tint);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeImportComparison(NativeImportLayer Source, NativeImportLayer Fitted, Vector3 Eye,
        ImportComparisonOrder Order);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadImportSource(nint viewport, Vertex* vertices, uint vertexCount, uint* indices,
        uint indexCount, byte* error, uint capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDrawImportComparison(nint viewport, uint width, uint height, Matrix4x4* matrix, int mode, uint style,
        NativeImportComparison* comparison, ImportSkinRange* skin, uint skinCount, ViewportMarker* markers, uint markerCount,
        float* weights, ViewportGuideSegment* guides, uint guideCount, out uint pixels, byte* error, uint capacity);
}
