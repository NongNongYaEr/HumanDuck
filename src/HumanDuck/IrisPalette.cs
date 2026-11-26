using System.Numerics;

namespace HumanDuck;

internal static class IrisPalette
{
    private const int Columns = 13, Rows = 7;

    // Sparse sRGB swatches sampled across the installed Creator iris picker.
    // The actual selected coordinates are exported separately from the preview color.
    private static readonly Vector3[] Colors = new uint[]
    {
        0x22242B, 0x21242C, 0x1F252B, 0x1F2629, 0x1F2724, 0x21271D, 0x262617, 0x2A2413, 0x2D2312, 0x2F2112, 0x302114, 0x2D2117, 0x2B221A,
        0x2D3039, 0x2C3039, 0x2A3139, 0x2A3239, 0x2A3232, 0x2D3329, 0x313221, 0x36311E, 0x392F1C, 0x3C2D1B, 0x3E2C1D, 0x3C2D20, 0x392E23,
        0x393D48, 0x383D49, 0x363E49, 0x363F49, 0x373F41, 0x3A4036, 0x3F3F2D, 0x443E28, 0x493C26, 0x4D3A24, 0x4E3926, 0x4B3929, 0x473A2C,
        0x454A56, 0x434A59, 0x414B59, 0x414C56, 0x444D4E, 0x484C42, 0x4F4B36, 0x554A30, 0x5A472D, 0x5E452C, 0x5D452D, 0x5A4633, 0x554739,
        0x515662, 0x505765, 0x4E5764, 0x4E5860, 0x505858, 0x56584E, 0x5D5741, 0x635537, 0x695335, 0x6C5136, 0x695139, 0x65523F, 0x605346,
        0x5F636D, 0x5E636D, 0x5D646C, 0x5D656A, 0x5E6563, 0x63645A, 0x6A644E, 0x6F6244, 0x746043, 0x765E46, 0x735F4B, 0x706051, 0x6D6155,
        0x6D7078, 0x6C7078, 0x6C7177, 0x6B7174, 0x6D7270, 0x717267, 0x76715C, 0x7B7054, 0x7E6E53, 0x806D57, 0x7D6C5C, 0x7A6D61, 0x796E64,
    }.Select(rgb => new Vector3(SurfaceEditPanel.Decode((byte)(rgb >> 16)),
        SurfaceEditPanel.Decode((byte)(rgb >> 8)), SurfaceEditPanel.Decode((byte)rgb))).ToArray();

    internal static Vector3 Sample(Vector2 uv)
    {
        uv = Vector2.Clamp(uv, Vector2.Zero, Vector2.One);
        float x = uv.X * (Columns - 1), y = uv.Y * (Rows - 1);
        int left = Math.Min((int)x, Columns - 2), top = Math.Min((int)y, Rows - 2);
        int a = top * Columns + left, b = a + Columns;
        return Vector3.Lerp(Vector3.Lerp(Colors[a], Colors[a + 1], x - left),
            Vector3.Lerp(Colors[b], Colors[b + 1], x - left), y - top);
    }
}
