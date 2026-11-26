using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private void InstallCreatorRectSources()
    {
        if (CreatorRectSourceSet.Current is not { } pixels)
            return;
        byte* error = stackalloc byte[ErrorSize];
        fixed (byte* data = pixels)
            if (HdSetCreatorRectSources(handle, data, (uint)pixels.Length, error, ErrorSize) == 0)
                Trace.WriteLine(Failure("离线矩形光源纹理上传失败", error).Message);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetCreatorRectSources(nint view, byte* data, uint bytes, byte* error, uint capacity);
}

internal static class CreatorRectSourceSet
{
    private const int Size = 256;
    private const int MipCount = 8;
    private const int SliceCount = 3;
    private const int PayloadBytes = SliceCount * 8 * (4 * Size * Size - 4) / 3;
    private static readonly Lazy<byte[]?> Local = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorRectSources")));
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record Index(string Schema, int Version, int TextureSize, int MipCount, int SliceCount, string PayloadSha256);

    internal static byte[]? Current => Local.Value;

    internal static byte[]? Load(string directory)
    {
        try
        {
            using var manifest = File.OpenRead(Path.Combine(directory, "index.json"));
            if (manifest.Length is < 16 or > 4096)
                return null;
            var index = JsonSerializer.Deserialize<Index>(manifest, JsonOptions);
            if (index is not { Schema: "HumanDuck.CreatorRectSources", Version: 1, TextureSize: Size,
                MipCount: MipCount, SliceCount: SliceCount, PayloadSha256.Length: 64 })
                return null;
            using var file = File.OpenRead(Path.Combine(directory, "rect-sources.rgba16f"));
            if (file.Length != PayloadBytes)
                return null;
            var pixels = new byte[PayloadBytes];
            file.ReadExactly(pixels);
            if (!Convert.ToHexString(SHA256.HashData(pixels)).Equals(index.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                return null;

            // Positive finite half floats are required for RGB. Each texel's reserved alpha is 1.0.
            var channels = MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
            for (int indexOfChannel = 0; indexOfChannel < channels.Length; indexOfChannel++)
            {
                ushort bits = channels[indexOfChannel];
                if ((indexOfChannel & 3) == 3 ? bits != 0x3c00 : (bits & 0x8000) != 0 || (bits & 0x7c00) == 0x7c00)
                    return null;
            }
            return pixels;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
