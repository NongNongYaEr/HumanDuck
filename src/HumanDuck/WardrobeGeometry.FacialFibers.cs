using System.Numerics;

namespace HumanDuck;

internal static partial class WardrobeGeometry
{
    internal const int NativeBrowPointCount = 6;
    internal const int NativeBrowFillCount = 210;

    private static WardrobePiece FacialFibers(WardrobeSlot slot, WardrobeChoice choice, Scene neutral,
        WardrobeJoint[] skeleton, WardrobeWeights[] skin, WardrobeSurface surface, CancellationToken token)
    {
        var builder = new Builder();
        var strands = new List<WardrobeGroomStrand>();
        var random = new Random(6029 + (int)slot);
        var baseColor = choice.HairBase?.BaseColor(choice.Color) ?? choice.Color;
        var grayColor = choice.HairBase?.GrayColor ?? choice.Color;
        float front = neutral.Maximum.Z + .018f;
        float lengthScale = 1 + .35f * choice.Fit;
        switch (slot)
        {
            case WardrobeSlot.Eyebrows:
                Eyebrow("L");
                Eyebrow("R");
                Eyebrow("L", nativeOnly: true);
                Eyebrow("R", nativeOnly: true);
                break;
            case WardrobeSlot.Beard:
                Stubble();
                break;
            case WardrobeSlot.PeachFuzz:
                Cheek("L");
                Cheek("R");
                break;
        }
        return builder.Finish(slot, WardrobeCatalog.Name(slot, choice), skeleton) with
        {
            GroomStrands = strands.ToArray(), FiberRoughness = choice.HairBase?.Roughness
        };

        Vector3 Face(string name) => Point(skeleton, "FACIAL_" + name);
        float Signed() => random.NextSingle() * 2 - 1;

        void Eyebrow(string side, bool nativeOnly = false)
        {
            var inner = Face(side + "_ForeheadIn");
            var arch = Face(side + "_ForeheadMid2") + new Vector3(0, .0035f, 0);
            var outer = Face(side + "_ForeheadOutA2") + new Vector3(0, .0020f, 0);
            var tail = Face(side + "_ForeheadOutB2") + new Vector3(0, .0005f, 0);
            float direction = MathF.Sign(outer.X - inner.X);
            int count = nativeOnly ? NativeBrowFillCount / 2 : 210;
            for (int i = 0; i < count; i++)
            {
                float t = random.NextSingle();
                // Spread the extra fine fibers across each brow without changing the ribbon roots.
                if (nativeOnly)
                    t = (i + t) / count;
                var curve = t < .52f ? Vector3.Lerp(inner, arch, t / .52f) :
                    t < .80f ? Vector3.Lerp(arch, outer, (t - .52f) / .28f) : Vector3.Lerp(outer, tail, (t - .80f) / .20f);
                float taper = .20f + .80f * MathF.Sin(MathF.PI * MathF.Pow(t, .71f));
                float length = (.0032f + .0039f * random.NextSingle()) * (.60f + .40f * taper);
                float x = curve.X + .0009f * Signed();
                float row = Signed();
                float drift = Signed();
                Fiber(x, curve.Y + .0034f * taper * row,
                    new(direction, .8f - 1.45f * t + .23f * drift, 0), length, .00029f, .00060f,
                    new(t, row, drift), nativeOnly);
            }
        }

        void Stubble()
        {
            float middle = Face("C_Chin1").X;
            float lip = Face("C_LipLowerSkin").Y - .0028f;
            float chin = Face("C_Jawline").Y + .0055f;
            float cheek = (Face("L_CheekLower").Y + Face("R_CheekLower").Y) * .5f;
            float width = MathF.Abs(Face("L_Jawline").X - Face("R_Jawline").X) * .55f;
            for (int i = 0; i < 1500; i++)
            {
                float x = Signed();
                float outer = MathF.Abs(x);
                float high = Mix(lip, cheek, Smooth(.44f, .88f, outer));
                float low = chin + .015f * outer * outer;
                float v = random.NextSingle();
                if (high <= low || random.NextSingle() > (1 - Smooth(.77f, 1, outer)) * (.55f + .45f * MathF.Sin(MathF.PI * v)))
                    continue;
                Fiber(middle + width * x, Mix(low, high, v), new(x * .54f + .24f * Signed(), -1, 0),
                    .00135f + .00155f * random.NextSingle(), .00027f, .00084f);
            }

            var upperLip = Face("C_LipUpperSkin");
            var nose = Face("C_NoseLower");
            float lipWidth = MathF.Abs(Face("L_LipCorner").X - Face("R_LipCorner").X) * .5f;
            for (int i = 0; i < 195; i++)
            {
                float x = Signed();
                float distance = MathF.Abs(x);
                if (distance < .10f || random.NextSingle() < distance * distance * .65f)
                    continue;
                float low = upperLip.Y + .0014f - .005f * distance * distance;
                float high = Math.Max(low + .0018f, nose.Y - .0026f - .0030f * distance);
                Fiber(upperLip.X + lipWidth * x, Mix(low, high, random.NextSingle()), new(x * .7f, -1, 0),
                    .00115f + .00125f * random.NextSingle(), .00025f, .00067f);
            }
        }

        void Cheek(string side)
        {
            var inner = Face(side + "_CheekInner");
            var outer = Face(side + "_CheekOuter");
            var lower = Face(side + "_CheekLower");
            var eye = Face(side + "_EyeCornerOuter");
            var center = Vector3.Lerp(inner, outer, .67f);
            center.Y = (lower.Y + outer.Y) * .5f;
            float width = MathF.Abs(outer.X - inner.X) * 1.13f;
            float height = MathF.Abs(eye.Y - lower.Y) * .36f;
            float outward = MathF.Sign(outer.X - inner.X);
            for (int i = 0; i < 620; i++)
            {
                float x = Signed(), y = Signed();
                float radius = x * x + y * y;
                if (radius > 1 || random.NextSingle() > 1 - .65f * radius)
                    continue;
                Fiber(center.X + x * width, center.Y + y * height, new(outward * (.28f + .34f * Signed()), -1, 0),
                    .00090f + .0010f * random.NextSingle(), .00015f, .00046f);
            }
        }

        void Fiber(float x, float y, Vector3 direction, float length, float width, float lift,
            BrowFlow? browFlow = null, bool nativeOnly = false)
        {
            token.ThrowIfCancellationRequested();
            if (surface.Raycast(new(x, y, front), -Vector3.UnitZ, .26f, out var hit) == 0)
                return;
            var normal = SurfaceNormal(neutral, hit);
            if (normal.Z < .18f)
                return;
            var tangent = Unit(direction - normal * Vector3.Dot(direction, normal), Vector3.UnitY);
            var across = Unit(Vector3.Cross(normal, tangent), Vector3.UnitX) * width;
            var root = hit.Position + normal * .00032f;
            var middle = root + tangent * (length * lengthScale * .53f) + normal * (lift * lengthScale * .66f);
            var tip = root + tangent * (length * lengthScale) + normal * (lift * lengthScale);
            // Keep the geometry's random stream unchanged when grooming colors change.
            float strandSeed = Random(120001 + (int)slot * 4096 + strands.Count);
            var color = (choice.HairBase?.IsGray(strandSeed) == true ? grayColor : baseColor) *
                (.75f + .38f * random.NextSingle());
            var groomColor = Vector3.Clamp(color, Vector3.Zero, Vector3.One);
            strands.Add(browFlow is { } flow
                ? NativeBrowStrand(hit.Position, normal, direction.X, length * lengthScale, flow, groomColor, strands.Count)
                : new([hit.Position, middle, tip], [2 * width, 1.3f * width, .000001f], groomColor));
            if (nativeOnly)
                return;
            var binding = BlendWeights(skin[hit.A], skin[hit.B], skin[hit.C], hit.Barycentric);
            int a = builder.Add(root - across, normal, color * .88f, binding);
            int b = builder.Add(root + across, normal, color * .88f, binding);
            int c = builder.Add(middle - across * .65f, normal, color, binding);
            int d = builder.Add(middle + across * .65f, normal, color, binding);
            int e = builder.Add(tip, normal, color * 1.10f, binding);
            builder.Triangle(a, b, c);
            builder.Triangle(b, d, c);
            builder.Triangle(c, d, e);
        }

        WardrobeGroomStrand NativeBrowStrand(Vector3 root, Vector3 normal, float side, float length, BrowFlow flow,
            Vector3 color, int index)
        {
            float upright = 1 - Smooth(.04f, .50f, flow.Along);
            float tail = Smooth(.43f, 1, flow.Along);
            float pitch = .16f + 1.18f * upright - .60f * tail - .18f * flow.Row + .14f * flow.Drift;
            var along = new Vector3(side, pitch, 0);
            var tangent = Unit(along - normal * Vector3.Dot(along, normal), Vector3.UnitY);
            var up = Unit(Vector3.UnitY - normal * normal.Y, Vector3.UnitY);
            float bend = .15f + .31f * upright + .08f * flow.Drift;
            length *= Mix(.74f, .94f, Random(53123 + index));
            // Native Groom widths are diameters in metres. DX12 ribbons keep their coverage above.
            float diameter = Mix(.000105f, .000140f, Random(89473 + index)) * Mix(1, .88f, tail);
            var points = new Vector3[NativeBrowPointCount];
            var widths = new float[NativeBrowPointCount];
            points[0] = root;
            widths[0] = diameter;
            const float probe = .0022f;
            for (int i = 1; i < points.Length; i++)
            {
                float t = i / (points.Length - 1f);
                var position = root + length * t * (tangent - up * (bend * t));
                var direction = normal;
                // Follow the local forehead instead of extending the first triangle's tangent into the air.
                if (surface.Raycast(position + normal * probe, -normal, 2 * probe, out var hit) > 0)
                {
                    var sampledNormal = SurfaceNormal(neutral, hit);
                    if (Vector3.Dot(normal, sampledNormal) > .65f)
                    {
                        position = hit.Position;
                        direction = sampledNormal;
                    }
                }
                float lift = t * (.00022f + .00115f * (1 - t));
                points[i] = position + direction * lift;
                widths[i] = diameter * Mix(1, .045f, MathF.Pow(t, 1.5f));
            }
            return new(points, widths, color);
        }
    }

    private readonly record struct BrowFlow(float Along, float Row, float Drift);
}
