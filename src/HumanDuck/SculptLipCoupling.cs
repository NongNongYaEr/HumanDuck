using System.Numerics;

namespace HumanDuck;

internal sealed class SculptLipCoupling
{
    // MetaHumanAnimator MeshFitting/Template/curves_config.json pairs the two inner-lip
    // paths from the centre to each corner. The shared centre pair is listed once.
    // Both corners use one raw vertex for both lips and need no additional coupling.
    private static readonly (int Upper, int Lower)[] ContactPairs =
    [
        (2884, 2904), (6731, 6461), (3421, 3284), (6726, 6455), (3414, 3279), (6712, 6445),
        (3413, 3272), (6710, 6432), (3409, 3273), (6702, 6844), (3405, 3264), (6694, 6417),
        (3401, 3259), (6686, 6407), (3397, 3254), (6678, 6397), (3393, 3249), (6670, 6387),
        (3389, 3237), (6662, 6361), (3388, 3236), (6660, 6359), (3387, 3235), (6658, 6357),
        (3386, 3234), (6657, 6354),
        (12692, 12412), (350, 213), (12684, 12402), (343, 208), (12671, 12392), (342, 201),
        (12668, 12382), (338, 202), (12660, 12808), (334, 193), (12652, 12364), (330, 188),
        (12644, 12354), (326, 183), (12636, 12344), (322, 178), (12628, 12334), (318, 166),
        (12620, 12308), (317, 165), (12618, 12306), (316, 164), (12616, 12304), (315, 163),
        (12613, 12303)
    ];

    private static readonly SculptLipCoupling Shared = new();

    private SculptLipCoupling() { }

    internal static SculptLipCoupling? Create(DnaSculptBasis basis) => SculptFaceProtection.Supports(basis)
        ? Shared : null;

    internal ReadOnlySpan<(int Upper, int Lower)> Pairs => ContactPairs;

    // Changes already include each vertex's own brush, mask and protection weights.
    // Match the pair's increment so an existing lip gap stays the same while both rims move.
    internal void Couple(Span<Vector3> changes, ReadOnlySpan<float> mask, ReadOnlySpan<float> protection)
    {
        foreach (var (upper, lower) in Pairs)
        {
            var upperChange = changes[upper];
            var lowerChange = changes[lower];
            if (upperChange == Vector3.Zero && lowerChange == Vector3.Zero)
                continue;

            float upperMobility = (1 - mask[upper]) * protection[upper];
            float lowerMobility = (1 - mask[lower]) * protection[lower];
            float mobility = MathF.Min(upperMobility, lowerMobility);
            var common = Vector3.Zero;
            if (mobility > 0)
            {
                upperChange *= mobility / upperMobility;
                lowerChange *= mobility / lowerMobility;
                common = upperChange == Vector3.Zero ? lowerChange : lowerChange == Vector3.Zero
                    ? upperChange : (upperChange + lowerChange) * .5f;
            }
            changes[upper] = changes[lower] = common;
        }
    }
}
