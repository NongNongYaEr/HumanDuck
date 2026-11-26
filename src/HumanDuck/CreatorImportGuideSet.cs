using System.Security.Cryptography;

namespace HumanDuck;

internal sealed record CreatorImportGuideSet(MaterialTexture? Head, MaterialTexture? Body)
{
    private sealed record Profile(string Name, int Bytes, int Edge, string Sha256);
    private static readonly Profile HeadProfile = new("T_Gray_Head_D_Guides_2k.png", 3037399, 2048,
        "5AB27063A9197B41AE45653DD564FDD9F228433359CBC6D533BFA981E8093155");
    private static readonly Profile BodyProfile = new("T_Gray_Body_D_Guides_4k.png", 13394528, 4096,
        "585C45492F9F75607AB6597A651286F53A8C00FBD307B67F836772FE9DB262BF");
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorImportGuides");
    private static readonly Lazy<(bool Head, bool Body)> Verified = new(() => (Verify(HeadProfile), Verify(BodyProfile)));
    private static readonly Lazy<CreatorImportGuideSet> Assets = new(() => new(
        Verified.Value.Head ? Load(HeadProfile) : null, Verified.Value.Body ? Load(BodyProfile) : null));

    internal static (bool Head, bool Body) Availability => Verified.Value;
    internal static bool HasVerifiedFiles => Availability.Head || Availability.Body;
    internal static CreatorImportGuideSet Current => Assets.Value;

    private static bool Verify(Profile profile)
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(Root, profile.Name));
            return file.Length == profile.Bytes && Convert.ToHexString(SHA256.HashData(file)) == profile.Sha256;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static MaterialTexture? Load(Profile profile)
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(Root, profile.Name));
            if (file.Length != profile.Bytes)
                return null;
            var bytes = new byte[profile.Bytes];
            file.ReadExactly(bytes);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != profile.Sha256)
                return null;
            var texture = MaterialTexture.Decode(profile.Name, bytes, default);
            return texture.Width == profile.Edge && texture.Height == profile.Edge ? texture : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }
}
