using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ViewportGuideSegment(Vector3 First, Vector3 Last);

internal enum ViewportAppearance { Skin, Clay, Topology, Unlit, Normals, Wireframe, UnlitClay, UnlitTopology, NormalsGeometry }
internal enum ViewportPreviewMaterial { Skin, Clay, Topology }
internal enum ViewportViewMode { Lit, Unlit, Normals, Wireframe }

internal readonly record struct ViewportDisplaySettings(ViewportPreviewMaterial Material, ViewportViewMode ViewMode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ViewportRenderingQuality Quality = ViewportRenderingQuality.Epic,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DirectShadows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AlwaysUseHairCards = false)
{
    internal bool IsValid => Material is >= ViewportPreviewMaterial.Skin and <= ViewportPreviewMaterial.Topology &&
        ViewMode is >= ViewportViewMode.Lit and <= ViewportViewMode.Wireframe &&
        Quality is >= ViewportRenderingQuality.Epic and <= ViewportRenderingQuality.Medium;

    internal ViewportRenderOptions Rendering => new(Quality switch
    {
        ViewportRenderingQuality.High => 70,
        ViewportRenderingQuality.Medium => 50,
        _ => 100
    }, DirectShadows ?? (Quality != ViewportRenderingQuality.Medium));

    internal ViewportAppearance Appearance => (ViewMode, Material) switch
    {
        (ViewportViewMode.Wireframe, _) => ViewportAppearance.Wireframe,
        (ViewportViewMode.Unlit, ViewportPreviewMaterial.Clay) => ViewportAppearance.UnlitClay,
        (ViewportViewMode.Unlit, ViewportPreviewMaterial.Topology) => ViewportAppearance.UnlitTopology,
        (ViewportViewMode.Unlit, _) => ViewportAppearance.Unlit,
        (ViewportViewMode.Normals, ViewportPreviewMaterial.Skin) => ViewportAppearance.Normals,
        (ViewportViewMode.Normals, _) => ViewportAppearance.NormalsGeometry,
        (_, ViewportPreviewMaterial.Clay) => ViewportAppearance.Clay,
        (_, ViewportPreviewMaterial.Topology) => ViewportAppearance.Topology,
        _ => ViewportAppearance.Skin
    };
}

internal enum ViewportLighting
{
    Studio, Soft, Rim,
    CreatorStudio, CreatorSplit, CreatorFireside, CreatorMoonlight, CreatorTungsten,
    CreatorPortrait, CreatorRedLantern, CreatorTextureBooth
}
internal readonly record struct ViewportLight(ViewportLighting Preset, float YawDegrees = 0, int? BackgroundRgb = null,
    ViewportBoneOptions? Bones = null)
{
    internal static ViewportLight CreatorDefault => new(ViewportLighting.CreatorStudio);

    internal bool IsValid => Preset is >= ViewportLighting.Studio and <= ViewportLighting.CreatorTextureBooth &&
        float.IsFinite(YawDegrees) && YawDegrees is >= -270 and <= 270 &&
        (BackgroundRgb is null or (>= 0 and <= 0xffffff)) && (Bones is null or { IsValid: true });
}

internal sealed unsafe partial class NativeViewport : IDisposable
{
    private const string Library = "HumanDuck.Viewport.dll";
    private const int ErrorSize = 1024;
    private const int MapCount = SurfaceRendering.SkinMicroCavitySlot + 1;
    private nint handle;
    private MaterialOverrides? materialMaps;
    private NativeOutfitViewportTexture[] outfitTextures = [];
    private int materialMask;
    private float[]? faceWeights;
    private int? backgroundRgb;

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialMapUpload
    {
        internal nint Pixels;
        internal ulong Bytes;
        internal uint Width, Height, Slot, Srgb;
    }

    internal NativeViewport(nint window, bool forceWarp = false)
    {
        byte* error = stackalloc byte[ErrorSize];
        string shader = Path.Combine(AppContext.BaseDirectory, "Viewport.hlsl");
        handle = HdCreate(window, shader, forceWarp ? 1 : 0, error, ErrorSize);
        if (handle == 0)
            throw Failure("DX12 初始化失败", error);
        InstallCreatorRectSources();
        InstallCreatorRectLtc();
    }

    internal bool IsWarp => HdIsWarp(handle) != 0;
    internal ulong LastFrameHash => HdLastFrameHash(handle);
    internal ViewportRenderStatus? UploadedStatus { get; private set; }

    internal void Upload(Scene scene)
    {
        byte* error = stackalloc byte[ErrorSize];
        var surface = SurfaceRendering.Prepare(scene);
        var preparedAttributes = LashCardAttributes(scene, surface?.Attributes);
        fixed (Vertex* vertices = scene.Vertices)
        fixed (uint* indices = scene.Indices)
        fixed (SurfaceVertex* attributes = preparedAttributes)
        {
            if (UpdateMaterialScene(scene, surface, vertices, indices, attributes, error))
            {
                SetUploadedScene(scene, surface);
                return;
            }
            int result;
            if (scene.LashMaterial is { CardSlice: >= 0 } card)
            {
                fixed (SurfaceDraw* draws = surface?.Draws)
                    result = HdUploadWithLashCards(handle, vertices, (uint)scene.Vertices.Length, indices, (uint)scene.Indices.Length,
                        attributes, draws, (uint)(surface?.Draws.Length ?? 0), (uint)card.FirstIndex, card.Roughness,
                        (uint)card.CardSlice, null, 0, error, ErrorSize);
            }
            else if (surface is not null)
            {
                fixed (SurfaceDraw* draws = surface.Draws)
                    result = HdUploadWithSurface(handle, vertices, (uint)scene.Vertices.Length, indices,
                        (uint)scene.Indices.Length, attributes, draws, (uint)surface.Draws.Length,
                        (uint)(scene.LashMaterial?.FirstIndex ?? 0), scene.LashMaterial?.Roughness ?? -1, error, ErrorSize);
            }
            else if (scene.LashMaterial is { } lashes)
                result = HdUploadWithLashes(handle, vertices, (uint)scene.Vertices.Length, indices,
                    (uint)scene.Indices.Length, (uint)lashes.FirstIndex, lashes.Roughness, error, ErrorSize);
            else
                result = HdUpload(handle, vertices, (uint)scene.Vertices.Length, indices,
                    (uint)scene.Indices.Length, error, ErrorSize);
            if (result == 0)
                throw Failure("场景上传失败", error);
        }
        SetUploadedScene(scene, surface);
    }

    private void SetUploadedScene(Scene scene, SurfaceRendering.Upload? surface)
    {
        faceWeights = surface?.FaceWeights;
        SetBoneScene(scene);
        SetImportComparisonSkin(scene);
        UploadedStatus = ViewportRenderStatus.FromScene(scene, surface?.Usage ?? default);
    }

    private bool UpdateMaterialScene(Scene scene, SurfaceRendering.Upload? surface, Vertex* vertices, uint* indices,
        SurfaceVertex* attributes, byte* error)
    {
        int mask = surface?.MaterialMask ?? 0;
        var maps = mask == 0 ? null : scene.MaterialMaps;
        var outfit = surface?.OutfitTextures ?? [];
        bool useOutfitUpload = outfit.Length != 0 || outfitTextures.Length != 0;
        if (!useOutfitUpload && mask == materialMask && ReferenceEquals(maps, materialMaps))
            return false;

        var uploads = stackalloc MaterialMapUpload[MapCount];
        const int outfitLimit = NativeOutfitViewportRendering.MaximumTextureSlots;
        var outfitUploads = stackalloc MaterialMapUpload[outfitLimit];
        Span<GCHandle> pins = stackalloc GCHandle[MapCount + outfitLimit];
        int count = 0;
        int outfitCount = 0;
        try
        {
            for (int slot = 0; slot < MapCount; slot++)
            {
                var previous = Texture(materialMaps, materialMask, slot);
                var next = Texture(maps, mask, slot);
                if (next?.Sha256 == previous?.Sha256)
                    continue;
                uploads[count] = new() { Slot = (uint)slot };
                if (next is not null)
                {
                    pins[count] = GCHandle.Alloc(next.Rgba, GCHandleType.Pinned);
                    uploads[count].Pixels = pins[count].AddrOfPinnedObject();
                    uploads[count].Bytes = (ulong)next.Rgba.Length;
                    uploads[count].Width = (uint)next.Width;
                    uploads[count].Height = (uint)next.Height;
                }
                else
                    pins[count] = default;
                count++;
            }
            if (useOutfitUpload)
            {
                for (int slot = 0; slot < Math.Max(outfitTextures.Length, outfit.Length); slot++)
                {
                    var before = slot < outfitTextures.Length ? outfitTextures[slot] : null;
                    var after = slot < outfit.Length ? outfit[slot] : null;
                    if (ReferenceEquals(before, after))
                        continue;
                    outfitUploads[outfitCount] = new() { Slot = (uint)slot };
                    pins[MapCount + outfitCount] = default;
                    if (after is not null)
                    {
                        pins[MapCount + outfitCount] = GCHandle.Alloc(after.Rgba, GCHandleType.Pinned);
                        outfitUploads[outfitCount].Pixels = pins[MapCount + outfitCount].AddrOfPinnedObject();
                        outfitUploads[outfitCount].Bytes = (ulong)after.Rgba.Length;
                        outfitUploads[outfitCount].Width = (uint)after.Width;
                        outfitUploads[outfitCount].Height = (uint)after.Height;
                        outfitUploads[outfitCount].Srgb = after.Srgb ? 1u : 0u;
                    }
                    outfitCount++;
                }
                fixed (SurfaceDraw* draws = surface?.Draws)
                {
                    int result = HdUploadWithNativeOutfit(handle, vertices, (uint)scene.Vertices.Length, indices, (uint)scene.Indices.Length,
                        attributes, draws, (uint)(surface?.Draws.Length ?? 0), (uint)(scene.LashMaterial?.FirstIndex ?? 0),
                        scene.LashMaterial?.Roughness ?? -1, scene.LashMaterial?.CardSlice ?? -1,
                        uploads, (uint)count, outfitUploads, (uint)outfitCount, error, ErrorSize);
                    if (result == 0)
                        throw Failure("原生 Outfit 场景上传失败", error);
                }
                outfitTextures = outfit;
            }
            else if (count > 0)
            {
                fixed (SurfaceDraw* draws = surface?.Draws)
                {
                    int result = scene.LashMaterial is { CardSlice: >= 0 } card
                        ? HdUploadWithLashCards(handle, vertices, (uint)scene.Vertices.Length, indices, (uint)scene.Indices.Length,
                            attributes, draws, (uint)(surface?.Draws.Length ?? 0), (uint)card.FirstIndex, card.Roughness,
                            (uint)card.CardSlice, uploads, (uint)count, error, ErrorSize)
                        : HdUploadWithMaterialMaps(handle, vertices, (uint)scene.Vertices.Length, indices,
                            (uint)scene.Indices.Length, attributes, draws, (uint)(surface?.Draws.Length ?? 0),
                            (uint)(scene.LashMaterial?.FirstIndex ?? 0), scene.LashMaterial?.Roughness ?? -1,
                            uploads, (uint)count, error, ErrorSize);
                    if (result == 0)
                        throw Failure("材质贴图上传失败", error);
                }
            }
            materialMaps = maps;
            materialMask = mask;
            return useOutfitUpload || count > 0;
        }
        finally
        {
            for (int i = 0; i < count; i++)
                if (pins[i].IsAllocated)
                    pins[i].Free();
            for (int i = 0; i < outfitCount; i++)
                if (pins[MapCount + i].IsAllocated)
                    pins[MapCount + i].Free();
        }
    }

    private static MaterialTexture? Texture(MaterialOverrides? maps, int mask, int slot)
    {
        if ((mask & (1 << slot)) == 0)
            return null;
        if (slot == SurfaceRendering.SkinMicroNormalSlot)
            return SkinMicroDetail.Current?.Normal;
        if (slot == SurfaceRendering.SkinAccentMaskSlotOne)
            return SkinAccentMaskSet.Current?.First;
        if (slot == SurfaceRendering.SkinAccentMaskSlotTwo)
            return SkinAccentMaskSet.Current?.Second;
        if (slot == SurfaceRendering.SkinMicroCavitySlot)
            return SkinMicroDetail.Current?.Cavity;
        if (maps is null)
            return null;
        if (slot >= SurfaceRendering.FirstCavitySlot)
            return slot == SurfaceRendering.FirstCavitySlot ? maps.Face?.Cavity : maps.Body?.Cavity;
        if (slot >= FaceExpressionPreview.FirstMaskSlot)
            return FaceExpressionPreview.Texture(slot);
        var binding = MaterialOverrides.Slots[slot];
        return maps.Get(binding.Region, binding.Kind);
    }

    internal uint Draw(Size size, Camera camera, bool readback = false, bool capture = false,
        ViewportMarker[]? markers = null, ViewportAppearance appearance = ViewportAppearance.Skin,
        ViewportGuideSegment[]? guides = null, ViewportLight lighting = default, ViewportRenderOptions? rendering = null,
        ImportComparisonStyle? comparison = null)
    {
        byte* error = stackalloc byte[ErrorSize];
        var requested = rendering ?? ViewportRenderOptions.Compatibility;
        ApplyRenderingOptions(requested, error);
        var matrix = camera.Matrix(size);
        UpdateBoneOverlay(lighting.Bones);
        if (backgroundRgb != lighting.BackgroundRgb)
        {
            HdSetBackground(handle, (uint)(lighting.BackgroundRgb ?? 0x1000000));
            backgroundRgb = lighting.BackgroundRgb;
        }
        int mode = capture ? 2 : readback ? 1 : 0;
        // The high bit marks signed fixed-point yaw at 1/32 degree. Older callers send unsigned whole degrees.
        float lightYaw = lighting.Preset >= ViewportLighting.CreatorStudio
            ? MathF.IEEERemainder(lighting.YawDegrees + camera.Yaw * (180 / MathF.PI), 360)
            : lighting.YawDegrees;
        uint encodedYaw = 0x8000 | (uint)MathF.Round((lightYaw + 270) * 32);
        uint style = (uint)appearance | (uint)lighting.Preset << 8 | encodedYaw << 16;
        uint pixels;
        fixed (ViewportMarker* points = markers)
        fixed (float* weights = faceWeights)
        fixed (ViewportGuideSegment* lines = guides)
        {
            uint count = (uint)(markers?.Length ?? 0);
            int result;
            if (comparison is { } import && appearance == ViewportAppearance.Skin)
                result = DrawImportComparison(size, &matrix, camera.Eye, mode, style, import, points, count, weights,
                    lines, (uint)(guides?.Length ?? 0), out pixels, error);
            else if (lines is not null)
                result = HdDrawGuideView(handle, (uint)size.Width, (uint)size.Height, &matrix, mode, points,
                    count, style, weights, weights is null ? 0u : (uint)FaceExpressionPreview.WeightCount,
                    lines, (uint)guides!.Length, out pixels, error, ErrorSize);
            else if (weights is null)
                result = HdDrawView(handle, (uint)size.Width, (uint)size.Height, &matrix, mode, points,
                    count, style, out pixels, error, ErrorSize);
            else
                result = HdDrawAnimatedView(handle, (uint)size.Width, (uint)size.Height, &matrix, mode, points,
                    count, style, weights, FaceExpressionPreview.WeightCount, out pixels, error, ErrorSize);
            if (result == 0)
                throw Failure("DX12 绘制失败", error);
        }
        ReadPresentedRendering(size, requested);
        return pixels;
    }

    internal void SaveLastFrame(Size size, string path)
    {
        using var bitmap = ReadLastFrame(size);
        bitmap.Save(path, ImageFormat.Png);
    }

    internal Bitmap ReadLastFrame(Size size, Size? thumbnailBounds = null)
    {
        var rgba = new uint[checked(size.Width * size.Height)];
        fixed (uint* source = rgba)
            if (HdCopyLastFrame(handle, source, (uint)rgba.Length) == 0)
                throw new InvalidOperationException("没有可保存的 DX12 帧。");
        var output = size;
        if (thumbnailBounds is { } bounds)
        {
            float scale = MathF.Min(1, MathF.Min(bounds.Width / (float)size.Width, bounds.Height / (float)size.Height));
            output = new(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
        }
        var bitmap = new Bitmap(output.Width, output.Height, PixelFormat.Format32bppArgb);
        try
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, output), ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                for (int y = 0; y < output.Height; y++)
                {
                    var row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    int sourceRow = ((2 * y + 1) * size.Height / (2 * output.Height)) * size.Width;
                    for (int x = 0; x < output.Width; x++)
                    {
                        int sourceX = (2 * x + 1) * size.Width / (2 * output.Width);
                        uint p = rgba[sourceRow + sourceX];
                        row[x] = (p & 0xff00ff00) | ((p & 0xff) << 16) | ((p >> 16) & 0xff);
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static InvalidOperationException Failure(string title, byte* error)
    {
        var bytes = new ReadOnlySpan<byte>(error, ErrorSize);
        int length = bytes.IndexOf((byte)0);
        return new($"{title}。{Encoding.UTF8.GetString(length >= 0 ? bytes[..length] : bytes)}");
    }

    public void Dispose()
    {
        if (handle != 0)
        {
            HdDestroy(handle);
            handle = 0;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdCreate(nint window, [MarshalAs(UnmanagedType.LPWStr)] string shader,
        int forceWarp, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdDestroy(nint view);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdIsWarp(nint view);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdSetBackground(nint view, uint rgb);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong HdLastFrameHash(nint view);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdCopyLastFrame(nint view, uint* rgba, uint count);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUpload(nint view, Vertex* vertices, uint vertexCount,
        uint* indices, uint indexCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadWithLashes(nint view, Vertex* vertices, uint vertexCount,
        uint* indices, uint indexCount, uint lashFirstIndex, float roughness, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadWithSurface(nint view, Vertex* vertices, uint vertexCount,
        uint* indices, uint indexCount, SurfaceVertex* attributes, SurfaceDraw* draws, uint drawCount,
        uint lashFirstIndex, float lashRoughness, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadWithMaterialMaps(nint view, Vertex* vertices, uint vertexCount,
        uint* indices, uint indexCount, SurfaceVertex* attributes, SurfaceDraw* draws, uint drawCount,
        uint lashFirstIndex, float lashRoughness, MaterialMapUpload* maps, uint mapCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadWithNativeOutfit(nint view, Vertex* vertices, uint vertexCount,
        uint* indices, uint indexCount, SurfaceVertex* attributes, SurfaceDraw* draws, uint drawCount,
        uint lashFirstIndex, float lashRoughness, int lashCardSlice, MaterialMapUpload* maps, uint mapCount,
        MaterialMapUpload* outfitMaps, uint outfitMapCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDrawView(nint view, uint width, uint height, Matrix4x4* matrix,
        int readback, ViewportMarker* markers, uint count, uint appearance, out uint pixels, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDrawAnimatedView(nint view, uint width, uint height, Matrix4x4* matrix,
        int readback, ViewportMarker* markers, uint count, uint appearance, float* weights, uint weightCount,
        out uint pixels, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDrawGuideView(nint view, uint width, uint height, Matrix4x4* matrix,
        int readback, ViewportMarker* markers, uint count, uint appearance, float* weights, uint weightCount,
        ViewportGuideSegment* guides, uint guideCount, out uint pixels, byte* error, uint capacity);
}
