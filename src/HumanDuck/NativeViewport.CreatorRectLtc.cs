using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed unsafe partial class NativeViewport
{
    private void InstallCreatorRectLtc()
    {
        if (CreatorRectLtcSet.Current is not { } pixels)
            return;
        try
        {
            byte* error = stackalloc byte[ErrorSize];
            fixed (byte* data = pixels)
                if (HdSetCreatorRectLtc(handle, data, (uint)pixels.Length, error, ErrorSize) == 0)
                    Trace.WriteLine(Failure("离线矩形灯高光表上传失败", error).Message);
        }
        catch (EntryPointNotFoundException error)
        {
            Trace.WriteLine(error.Message);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdSetCreatorRectLtc(nint view, byte* data, uint bytes, byte* error, uint capacity);
}

internal static class CreatorRectLtcSet
{
    // The 64×64 matrix uses RGBA16F. The matching amplitude uses RG16F.
    private const int PayloadBytes = 64 * 64 * (8 + 4);
    private const string PayloadSha256 = "3CC1A86EE6567DA37C46ABC8BEC01B14C7DD45D68FC8271B57812594B16E861A";
    private static readonly Lazy<byte[]?> Local = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorRectLtc")));

    internal static byte[]? Current => Local.Value;

    internal static byte[]? Load(string directory)
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(directory, "ggx-ltc.native-half"));
            if (file.Length != PayloadBytes)
                return null;
            var pixels = new byte[PayloadBytes];
            file.ReadExactly(pixels);
            return Convert.ToHexString(SHA256.HashData(pixels)) == PayloadSha256 ? pixels : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
