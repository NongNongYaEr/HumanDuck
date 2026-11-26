using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum ViewportRenderingQuality { Epic, High, Medium }

internal readonly record struct ViewportRenderOptions(uint Percent, bool DirectShadows)
{
    internal static ViewportRenderOptions Compatibility => new(100, false);
}

internal sealed record ViewportPresentedRendering(Size Output, Size Scene, uint ShadowCasterCount, ViewportRenderOptions Requested);

internal sealed unsafe partial class NativeViewport
{
    private ViewportRenderOptions appliedRendering = ViewportRenderOptions.Compatibility;
    private bool missingRenderingApi;
    internal ViewportPresentedRendering? PresentedRendering { get; private set; }

    private void ApplyRenderingOptions(ViewportRenderOptions next, byte* error)
    {
        if (missingRenderingApi || appliedRendering == next)
            return;
        try
        {
            if (next.Percent != appliedRendering.Percent && HdSetSceneScale(handle, next.Percent, error, ErrorSize) == 0)
                throw Failure("设置视口渲染比例失败", error);
            if (next.DirectShadows != appliedRendering.DirectShadows &&
                HdSetDynamicShadows(handle, next.DirectShadows ? 1 : 0, error, ErrorSize) == 0)
                throw Failure("设置视口直射阴影失败", error);
            appliedRendering = next;
        }
        catch (EntryPointNotFoundException)
        {
            missingRenderingApi = true;
        }
    }

    private void ReadPresentedRendering(Size output, ViewportRenderOptions requested)
    {
        Size scene = output;
        uint casters = 0;
        if (!missingRenderingApi)
        {
            try
            {
                HdGetLastSceneExtent(handle, out uint width, out uint height);
                if (width is > 0 and <= 8192 && height is > 0 and <= 8192)
                    scene = new((int)width, (int)height);
                casters = HdGetLastShadowCasterCount(handle);
            }
            catch (EntryPointNotFoundException)
            {
                missingRenderingApi = true;
            }
        }
        if (PresentedRendering is not { } last || last.Output != output || last.Scene != scene ||
            last.ShadowCasterCount != casters || last.Requested != requested)
            PresentedRendering = new(output, scene, casters, requested);
    }

    [LibraryImport(Library)]
    private static partial int HdSetSceneScale(nint viewport, uint percent, byte* error, uint errorCapacity);

    [LibraryImport(Library)]
    private static partial int HdSetDynamicShadows(nint viewport, int enabled, byte* error, uint errorCapacity);

    [LibraryImport(Library)]
    private static partial void HdGetLastSceneExtent(nint viewport, out uint width, out uint height);

    [LibraryImport(Library)]
    private static partial uint HdGetLastShadowCasterCount(nint viewport);
}
