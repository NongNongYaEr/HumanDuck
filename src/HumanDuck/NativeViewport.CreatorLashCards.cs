using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private bool attemptedCreatorLashCoverage;
    private bool creatorLashCoverageInstalled;

    internal void UploadMouthPreview(Scene scene, bool alwaysUseHairCards)
    {
        scene = NativeOutfitViewportRendering.Apply(scene);
        int slice = alwaysUseHairCards && scene.Appearance is { LashesEnabled: true, LashStyle: not LashStyle.None } appearance &&
            scene.Parts.Any(part => part.Material == "DNA" && part.Node.StartsWith("eyelashes_", StringComparison.OrdinalIgnoreCase))
                ? CreatorLashCardSlice(appearance.LashStyle) : -1;
        var render = MouthRendering.Apply(scene, scene.Appearance, slice);
        try
        {
            Upload(render);
        }
        catch (Exception error) when (render.LashMaterial is { CardSlice: >= 0 } &&
            error is InvalidOperationException or EntryPointNotFoundException)
        {
            Trace.WriteLine(error.Message);
            if (error is EntryPointNotFoundException)
                creatorLashCoverageInstalled = false;
            Upload(MouthRendering.Apply(scene, scene.Appearance));
        }
    }

    private int CreatorLashCardSlice(LashStyle style)
    {
        if (CreatorLashCoverageSet.Current is not { } coverage || (uint)style >= coverage.Slices.Length || coverage.Slices[(int)style] < 0)
            return -1;
        if (!attemptedCreatorLashCoverage)
        {
            attemptedCreatorLashCoverage = true;
            try
            {
                byte* error = stackalloc byte[ErrorSize];
                fixed (byte* pixels = coverage.Pixels)
                    creatorLashCoverageInstalled = HdSetCreatorLashCoverage(handle, pixels, (uint)coverage.Pixels.Length,
                        (uint)coverage.Count, error, ErrorSize) != 0;
                if (!creatorLashCoverageInstalled)
                    Trace.WriteLine(Failure("离线睫毛卡片覆盖图上传失败", error).Message);
            }
            catch (EntryPointNotFoundException error)
            {
                Trace.WriteLine(error.Message);
            }
        }
        return creatorLashCoverageInstalled ? coverage.Slices[(int)style] : -1;
    }

    private static SurfaceVertex[]? LashCardAttributes(Scene scene, SurfaceVertex[]? existing)
    {
        if (scene.LashMaterial is not { CardSlice: >= 0 } card)
            return existing;
        var attributes = existing is null ? new SurfaceVertex[scene.Vertices.Length] : (SurfaceVertex[])existing.Clone();
        for (int i = card.FirstIndex; i < scene.Indices.Length; i++)
        {
            uint vertex = scene.Indices[i];
            attributes[vertex] = attributes[vertex] with { Uv = scene.DetailUvs[vertex] };
        }
        return attributes;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetCreatorLashCoverage(nint view, byte* data, uint bytes, uint slices, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdUploadWithLashCards(nint view, Vertex* vertices, uint vertexCount, uint* indices, uint indexCount,
        SurfaceVertex* attributes, SurfaceDraw* draws, uint drawCount, uint lashFirstIndex, float lashRoughness, uint cardSlice,
        MaterialMapUpload* maps, uint mapCount, byte* error, uint capacity);
}

internal static class CreatorLashCoverageSet
{
    private const int BytesPerStyle = (4 * 2048 * 2048 - 1) / 3;
    private static readonly (LashStyle Style, string Hash)[] Profiles =
    [
        (LashStyle.ShortSparse, "5F39A5F4AA2127AF8AF3696BF99BE902B990EB96BB976B38A3B4E0F6F4D5A48E"),
        (LashStyle.ShortFine, "34EB4ECC35125B5FDE8E9C55F439E6A86AE4DCCBB31075B551A1ADF4B677253C"),
        (LashStyle.ShortThin, "A8881EFA9A006EC18C72717DFAF25974AC74F01A04663F70EE677076ADD092CA"),
        (LashStyle.LongSlightCurl, "FFB2C33E9368E41CD92C1FA81369142321FFD6FB468E867C7D91A1DA2E2541BC"),
        (LashStyle.LongCurl, "8DD69FC34F4E67626C69B45C41EB9F2695C5488BD9A22ABC90362726F02A4ECA"),
        (LashStyle.LongThickCurl, "F1AFD2ECB7105F679B5D51528D72D90094A6A0FA0FEFBDD330687787F15269A0")
    ];
    private static readonly Lazy<Coverage?> Local = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorLashCoverage")));

    internal sealed record Coverage(byte[] Pixels, int[] Slices, int Count);
    internal static Coverage? Current => Local.Value;

    internal static Coverage? Load(string directory)
    {
        var slices = new int[(int)LashStyle.LongThickCurl + 1];
        Array.Fill(slices, -1);
        var sources = new List<byte[]>(Profiles.Length);
        foreach (var (style, hash) in Profiles)
        {
            try
            {
                using var stream = File.OpenRead(Path.Combine(directory, style + ".r8-mips"));
                if (stream.Length != BytesPerStyle)
                    continue;
                var bytes = new byte[BytesPerStyle];
                stream.ReadExactly(bytes);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != hash)
                    continue;
                slices[(int)style] = sources.Count;
                sources.Add(bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
        }
        if (sources.Count == 0)
            return null;
        var packed = new byte[BytesPerStyle * sources.Count];
        for (int slice = 0; slice < sources.Count; slice++)
            sources[slice].CopyTo(packed, BytesPerStyle * slice);
        return new(packed, slices, sources.Count);
    }
}
