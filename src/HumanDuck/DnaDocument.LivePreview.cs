using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    private readonly Dictionary<int, LiveVertexLayout> liveVertexLayouts = [];

    private Scene WithLiveVertexLayout(Scene scene, int lod)
    {
        if (Metadata.LiveLayoutVersion != 1)
            return scene;
        LiveVertexLayout layout;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (!liveVertexLayouts.TryGetValue(lod, out layout!))
            {
                var indices = new LiveVertexIndex[scene.Vertices.Length];
                byte* error = stackalloc byte[ErrorSize];
                fixed (LiveVertexIndex* output = indices)
                    if (HdDnaReadLiveVertexIndices(handle, (ushort)lod, output, (uint)indices.Length, error, ErrorSize) == 0)
                        throw Failure("读取实时视口的 DNA 顶点索引失败", error);
                var surface = lod == 0 ? surfaceLayout ??= ReadSurfaceLayout() : GetPreviewLodLocked((ushort)lod, error).Surface;
                liveVertexLayouts[lod] = layout = new(lod, 0, indices, surface.Rest, surface.Normals)
                {
                    EyeDetails = lod == 0 && !isBody ? ReadEyeDetails(error) : [],
                    SalivaDetails = lod == 0 && !isBody ? ReadSalivaDetails(error) : []
                };
            }
        }
        return isBody ? scene with { LiveBody = layout } : scene with { LiveFace = layout };
    }

    private SculptEyeDetail[] ReadEyeDetails(byte* error)
    {
        if (HdDnaReadSculptEyeDetails(handle, null, 0, out uint count, error, ErrorSize) == 0 || count > 100_000)
            throw Failure("读取眼球外壳与眼缘索引失败", error);
        if (count == 0)
            return [];
        var result = new SculptEyeDetail[count];
        fixed (SculptEyeDetail* output = result)
            if (HdDnaReadSculptEyeDetails(handle, output, count, out _, error, ErrorSize) == 0)
                throw Failure("读取眼球外壳与眼缘网格失败", error);
        return result;
    }

    private SculptSalivaDetail[] ReadSalivaDetails(byte* error)
    {
        if (HdDnaReadSculptSalivaDetails(handle, null, 0, out uint count, error, ErrorSize) == 0 || count > 100_000)
            throw Failure("读取口腔附属网格索引失败", error);
        if (count == 0)
            return [];
        var result = new SculptSalivaDetail[count];
        fixed (SculptSalivaDetail* output = result)
            if (HdDnaReadSculptSalivaDetails(handle, output, count, out _, error, ErrorSize) == 0)
                throw Failure("读取口腔附属网格失败", error);
        return result;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadLiveVertexIndices(nint document, ushort lod, LiveVertexIndex* output,
        uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptEyeDetails(nint document, SculptEyeDetail* output, uint capacity,
        out uint count, byte* error, uint errorCapacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadSculptSalivaDetails(nint document, SculptSalivaDetail* output, uint capacity,
        out uint count, byte* error, uint errorCapacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadEvaluatedBlendShapes(nint document, float* values, uint count, byte* error, uint capacity);
}
