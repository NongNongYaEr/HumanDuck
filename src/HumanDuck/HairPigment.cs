using System.Numerics;

namespace HumanDuck;

internal static class HairPigment
{
    internal static Vector3 Mix(Vector3 dye, float melanin, float redness)
    {
        // Eumelanin and pheomelanin absorb different wavelengths. Dye adds its own absorption.
        float density = -MathF.Log(Math.Max(.0001f, 1 - MathF.Pow(melanin, 2.2f)));
        var pigment = Vector3.Lerp(new(.506f, .841f, 1.653f), new(.343f, .733f, 1.924f), redness) * density;
        return new(Channel(dye.X, pigment.X), Channel(dye.Y, pigment.Y), Channel(dye.Z, pigment.Z));
    }

    private static float Channel(float dye, float pigment)
    {
        const float opticalScale = 5.888415f;
        if (dye <= 0)
            return 0;
        float dyeDepth = MathF.Log(dye);
        return MathF.Exp(-MathF.Sqrt(opticalScale * opticalScale * pigment + dyeDepth * dyeDepth));
    }
}
