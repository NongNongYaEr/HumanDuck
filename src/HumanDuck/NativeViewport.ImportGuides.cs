using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private Scene? importGuideScene;
    private Scene? importGuideUploadedScene;
    private Scene? importGuideFailedScene;
    private bool importGuidesTried, importGuidesInstalled, importGuidesEnabled;

    private void SetImportGuideScene(Scene scene) => importGuideScene = scene;

    private void ApplyImportGuides(bool requested, byte* error)
    {
        if (requested && !importGuidesTried && CreatorImportGuideSet.HasVerifiedFiles)
        {
            importGuidesTried = true;
            var assets = CreatorImportGuideSet.Current;
            MaterialMapUpload* maps = stackalloc MaterialMapUpload[2];
            fixed (byte* head = assets.Head?.Rgba, body = assets.Body?.Rgba)
            {
                uint count = 0;
                if (assets.Head is { } face)
                    maps[count++] = MakeUpload(face, head, 0);
                if (assets.Body is { } figure)
                    maps[count++] = MakeUpload(figure, body, 3);
                try
                {
                    importGuidesInstalled = count > 0 && HdSetImportGuideTextures(handle, maps, count, error, ErrorSize) != 0;
                    if (count > 0 && !importGuidesInstalled)
                        Trace.WriteLine(Failure("拓扑引导贴图上传失败", error).Message);
                }
                catch (EntryPointNotFoundException missing) { Trace.WriteLine(missing.Message); }
            }
        }
        if (!importGuidesInstalled)
            return;

        if (requested && importGuideScene is { SurfaceUvs.Length: > 0 } scene &&
            !ReferenceEquals(scene, importGuideUploadedScene) && !ReferenceEquals(scene, importGuideFailedScene))
        {
            var mapped = new Vector3[scene.Vertices.Length];
            foreach (var part in scene.Parts)
            {
                if (part.Material != "DNA")
                    continue;
                int region = part.Node.StartsWith("head_lod", StringComparison.OrdinalIgnoreCase) ? 1 :
                    part.Node.StartsWith("body_lod", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                if (region == 0)
                    continue;
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; ++i)
                {
                    uint index = scene.Indices[i];
                    if (index < scene.SurfaceUvs.Length)
                        mapped[index] = new(scene.SurfaceUvs[index], region);
                }
            }
            fixed (Vector3* data = mapped)
                if (HdSetImportGuideUvs(handle, data, (uint)mapped.Length, 1, error, ErrorSize) != 0)
                {
                    importGuideUploadedScene = scene;
                    importGuidesEnabled = true;
                    importGuideFailedScene = null;
                }
                else
                {
                    importGuideFailedScene = scene;
                    Trace.WriteLine(Failure("拓扑引导 UV 上传失败", error).Message);
                }
        }
        bool shouldDraw = requested && importGuideScene is not null && ReferenceEquals(importGuideScene, importGuideUploadedScene);
        if (shouldDraw != importGuidesEnabled && HdSetImportGuideUvs(handle, null, 0, shouldDraw ? 1 : 0, error, ErrorSize) != 0)
            importGuidesEnabled = shouldDraw;

        static MaterialMapUpload MakeUpload(MaterialTexture texture, byte* pixels, uint slot) => new()
        {
            Pixels = (nint)pixels, Bytes = (ulong)texture.Rgba.Length, Width = (uint)texture.Width,
            Height = (uint)texture.Height, Slot = slot
        };
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetImportGuideTextures(nint viewport, MaterialMapUpload* maps, uint count, byte* error, uint capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetImportGuideUvs(nint viewport, Vector3* vertices, uint count, int enabled, byte* error, uint capacity);
}
