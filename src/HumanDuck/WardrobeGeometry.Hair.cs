using System.Numerics;

namespace HumanDuck;

internal static partial class WardrobeGeometry
{
    private const int HairRows = 22;
    private const int HairColumns = 72;

    private sealed class HairBuilder(WardrobeChoice choice, WardrobeWeights binding)
    {
        private readonly Builder mesh = new();
        private readonly List<HairColorSample> colors = [];
        private readonly Vector3 highlightColor = HighlightColor(choice.Highlights);
        private readonly Vector3 baseColor = choice.HairBase?.BaseColor(choice.Color) ?? choice.Color;
        private readonly Vector3 grayColor = choice.HairBase?.GrayColor ?? choice.Color;

        internal int VertexCount => mesh.Vertices.Count;

        internal int Add(Vector3 position, Vector3 normal, float rootToTip, float variation,
            Vector4 highlightMasks, float rootDistanceCm, float strandSeed, float shade = 1)
        {
            var sample = new HairColorSample(rootToTip, variation, shade, highlightMasks, rootDistanceCm, strandSeed);
            colors.Add(sample);
            return mesh.Add(position, normal, PaintHair(choice, sample, baseColor, grayColor, highlightColor), binding);
        }

        internal void Triangle(int a, int b, int c) => mesh.Triangle(a, b, c);

        internal WardrobePiece Finish(string name, WardrobeJoint[] skeleton) =>
            mesh.Finish(WardrobeSlot.Hair, name, skeleton) with
            {
                HairColorSamples = colors.ToArray(), FiberRoughness = choice.HairBase?.Roughness
            };
    }

    internal static WardrobePiece RecolorHair(WardrobePiece piece, WardrobeChoice choice, CancellationToken token)
    {
        var vertices = new Vertex[piece.Vertices.Length];
        var highlightColor = HighlightColor(choice.Highlights);
        var baseColor = choice.HairBase?.BaseColor(choice.Color) ?? choice.Color;
        var grayColor = choice.HairBase?.GrayColor ?? choice.Color;
        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var color = Vector3.Clamp(PaintHair(choice, piece.HairColorSamples[i], baseColor, grayColor, highlightColor),
                Vector3.Zero, Vector3.One);
            vertices[i] = piece.Vertices[i] with { Color = color };
        }
        return piece with { Vertices = vertices, FiberRoughness = choice.HairBase?.Roughness };
    }

    private static Vector3 PaintHair(WardrobeChoice choice, HairColorSample sample, Vector3 baseColor,
        Vector3 grayColor, Vector3 highlightColor)
    {
        var color = choice.HairBase?.IsGray(sample.StrandSeed) == true ? grayColor : baseColor;
        float ombreAlpha = choice.Ombre is { Enabled: true } ? 0 : 1;
        if (choice.Ombre is { Enabled: true, Intensity: > 0 } ombre)
        {
            float halfWidth = Mix(.31f, .03f, ombre.Contrast);
            float start = Math.Max(0, ombre.Shift - halfWidth);
            float end = Math.Min(1, ombre.Shift + halfWidth);
            ombreAlpha = Smooth(start, end, sample.RootToTip) * ombre.Intensity;
            color = Vector3.Lerp(color, ombre.Color, ombreAlpha);
        }
        if (choice.Highlights is { Enabled: true, Intensity: > 0 } highlights && sample.RootDistanceCm > .2f && ombreAlpha > 0)
        {
            float mask = sample.HighlightMasks[(int)highlights.Variation];
            if (mask > 0)
            {
                float rootGate = Math.Clamp(sample.RootDistanceCm - .2f, 0, 1);
                float alpha = Math.Min(1, 3 * highlights.Intensity * MathF.Pow(mask, 1 + 5 * highlights.Blending));
                color = Vector3.Lerp(color, highlightColor, alpha * rootGate * ombreAlpha);
            }
        }
        return color * sample.Variation * sample.Shade;
    }

    private static Vector3 HighlightColor(HairHighlightsAppearance? highlights)
    {
        if (highlights is not { Enabled: true, Intensity: > 0 })
            return Vector3.Zero;

        return HairPigment.Mix(highlights.Color, highlights.Melanin, highlights.Redness);
    }

    private static WardrobePiece Hair(WardrobeChoice choice, Scene scene, MeshPart part, DnaDocument rig,
        WardrobeJoint[] skeleton, WardrobeSurface surface, CancellationToken token)
    {
        string name = choice.Style switch
        {
            "crop" => "自然短发",
            "sweep" => "侧分短发",
            "bob" => "齐肩波波头",
            "bun" => "后盘发",
            "long-straight" => "长直发",
            _ => throw new InvalidDataException("当前衣橱不支持该发型。")
        };
        var binding = new WardrobeWeights();
        binding.Set(0, checked((ushort)FindJoint(skeleton, "head")), 1);
        var head = Point(skeleton, "head");
        float top = float.NegativeInfinity;
        int end = part.FirstIndex + part.IndexCount;
        for (int i = part.FirstIndex; i < end; i++)
            top = Math.Max(top, scene.Vertices[scene.Indices[i]].Position.Y);
        Vector3 eye = new(head.X, Mix(head.Y, top, .37f), head.Z);
        if (scene.SurfaceLandmarks.Length == 8)
            eye = (scene.SurfaceLandmarks[1] + scene.SurfaceLandmarks[2]) / 2;
        else
        {
            try
            {
                var marks = rig.FusionLandmarks();
                eye = (marks[1] + marks[2]) / 2;
            }
            catch (InvalidOperationException) { }
        }
        float skullHeight = top - eye.Y;
        if (skullHeight is < .055f or > .19f)
            throw new InvalidDataException("中性头部的颅顶位置超出发型适配范围。");
        float section = eye.Y + skullHeight * .18f;
        Vector3 minimum = new(float.PositiveInfinity), maximum = new(float.NegativeInfinity);
        for (int i = part.FirstIndex; i < end; i++)
        {
            var p = scene.Vertices[scene.Indices[i]].Position;
            if (p.Y < section)
                continue;
            minimum = Vector3.Min(minimum, p);
            maximum = Vector3.Max(maximum, p);
        }
        var center = new Vector3(eye.X, eye.Y + skullHeight * .35f, (minimum.Z + maximum.Z) / 2);
        float size = skullHeight / .105f;
        float rayLimit = Math.Max(.28f, (maximum - minimum).Length() * 1.6f);
        var points = new Vector3[(HairRows + 1) * HairColumns];
        var normals = new Vector3[points.Length];
        var builder = new HairBuilder(choice, binding);
        var capMasks = new Vector4[HairColumns];
        var capDistanceCm = new float[HairColumns];

        float crownHit = surface.Raycast(center, Vector3.UnitY, rayLimit);
        if (crownHit == 0)
            throw new InvalidDataException("当前头部没有可定位的连续颅顶表面。");
        var pole = center + Vector3.UnitY * (crownHit + Thickness(0, 0));
        int poleIndex = builder.Add(pole, Vector3.UnitY, 0, .78f, Vector4.Zero, 0, Random(11001));
        for (int column = 0; column < HairColumns; column++)
        {
            points[column] = pole;
            normals[column] = Vector3.UnitY;
            capMasks[column] = HairHighlightMask.ForRoot(column * MathF.Tau / HairColumns, .49f);
        }

        int misses = 0;
        for (int row = 1; row <= HairRows; row++)
        {
            token.ThrowIfCancellationRequested();
            float u = row / (float)HairRows;
            for (int column = 0; column < HairColumns; column++)
            {
                float angle = column * MathF.Tau / HairColumns;
                float front = MathF.Cos(angle);
                float rear = (1 - front) / 2;
                float endAngle = choice.Style switch
                {
                    "crop" => Mix(1.32f, 1.99f, rear),
                    "sweep" => Mix(1.43f, 1.99f, rear) + MathF.Max(0, MathF.Sin(angle)) * MathF.Max(0, front) * .18f,
                    "bob" => Mix(1.40f, 1.94f, rear),
                    "long-straight" => Mix(1.54f, 2.03f, rear) - .41f * Smooth(.74f, 1, front),
                    _ => Mix(1.39f, 2.02f, rear)
                };
                endAngle += MathF.Cos(angle * 2) * .045f;
                float polar = u * endAngle;
                var direction = Sphere(angle, polar);
                float distance = surface.Raycast(center, direction, rayLimit);
                if (distance == 0)
                {
                    misses++;
                    var axis = new Vector3((maximum.X - minimum.X) * .5f, crownHit, (maximum.Z - minimum.Z) * .5f);
                    distance = 1 / MathF.Sqrt((direction / axis).LengthSquared());
                }
                var p = center + direction * (distance + Thickness(angle, u));
                if (choice.Style == "bob")
                {
                    float length = Smooth(.58f, 1, u) * Smooth(.14f, .62f, rear);
                    p += Unit(new(direction.X, 0, direction.Z), Vector3.UnitZ) * (.016f * length * size);
                    p.Y -= length * (.048f + .004f * MathF.Sin(angle * 9)) * size;
                }
                int index = row * HairColumns + column;
                points[index] = p;
                normals[index] = direction;
            }
        }
        if (misses > HairRows * HairColumns / 15)
            throw new InvalidDataException("颅顶表面缺口过大，无法稳定生成贴合的发型。");

        // Recompute the cap normal from the sampled scalp grid so the fade and
        // longer side locks respond consistently to the viewport lighting.
        for (int row = 1; row <= HairRows; row++)
        {
            for (int column = 0; column < HairColumns; column++)
            {
                int index = row * HairColumns + column;
                int previous = row * HairColumns + (column + HairColumns - 1) % HairColumns;
                int next = row * HairColumns + (column + 1) % HairColumns;
                var tangential = points[next] - points[previous];
                var downward = points[Math.Min(HairRows, row + 1) * HairColumns + column] - points[index - HairColumns];
                var normal = Unit(Vector3.Cross(downward, tangential), normals[index]);
                if (Vector3.Dot(normal, normals[index]) < 0)
                    normal = -normal;
                normals[index] = normal;
                float angle = column * MathF.Tau / HairColumns;
                float u = row / (float)HairRows;
                float comb = .76f + .06f * MathF.Sin(angle * 31 + u * 12) + .045f * MathF.Sin(angle * 13 - u * 7);
                if (choice.Style == "long-straight")
                    comb *= 1 - .16f * Smooth(.97f, 1, MathF.Cos(angle));
                capDistanceCm[column] += Vector3.Distance(points[index], points[index - HairColumns]) * 100;
                builder.Add(points[index], normal, choice.Style == "long-straight" ? u * .55f : u, comb,
                    capMasks[column], capDistanceCm[column], Random(11101 + column));
            }
        }

        for (int row = 1; row <= HairRows; row++)
        {
            for (int column = 0; column < HairColumns; column++)
            {
                int a = 1 + (row - 1) * HairColumns + column;
                int b = 1 + (row - 1) * HairColumns + (column + 1) % HairColumns;
                if (row == 1)
                    builder.Triangle(poleIndex, a, b);
                else
                {
                    builder.Triangle(a - HairColumns, a, b);
                    builder.Triangle(a - HairColumns, b, b - HairColumns);
                }
            }
        }

        int strands = choice.Style == "crop" ? 272 : 408;
        Span<Vector3> path = stackalloc Vector3[8];
        Span<Vector3> radial = stackalloc Vector3[8];
        for (int i = 0; i < strands; i++)
        {
            if ((i & 31) == 0)
                token.ThrowIfCancellationRequested();
            float angle = Random(i * 5 + 41) * MathF.Tau;
            float start = .07f + Random(i * 5 + 43) * .77f;
            float length = (choice.Style == "crop" ? .085f : .21f) + Random(i * 5 + 47) * .20f;
            float sweep = choice.Style switch
            {
                "sweep" => .31f + MathF.Cos(angle) * .25f,
                "bob" => .10f + MathF.Sin(angle) * .095f,
                "bun" => MathF.Sin(angle) * .27f,
                _ => .12f
            };
            for (int j = 0; j < path.Length; j++)
            {
                float t = j / (float)(path.Length - 1);
                float u = Math.Min(.999f, start + length * t);
                float theta = angle + sweep * t + MathF.Sin(t * 3 + angle) * .035f;
                (var p, var n) = Sample(theta, u);
                path[j] = p + n * ((.00058f + .0011f * MathF.Sin(t * MathF.PI)) * size);
                radial[j] = n;
            }
            float width = (.00048f + .00047f * Random(i * 5 + 53)) * size;
            float variation = .88f + .42f * Random(i * 5 + 59);
            Strand(path, radial, width, variation, builder, HairHighlightMask.ForRoot(angle, start),
                tip: choice.Style == "long-straight" ? .55f : 1);
        }

        if (choice.Style == "bun")
        {
            var (basePoint, outward) = Sample(MathF.PI, .57f);
            var bunCenter = basePoint + outward * (.024f * size) + Vector3.UnitY * (.012f * size);
            Bun(bunCenter, size * (1 + choice.Fit * .13f), builder);
        }
        else if (choice.Style == "long-straight")
            LongStraight(Sample, center, size, choice.Fit, builder, token);
        return builder.Finish(name, skeleton);

        float Thickness(float theta, float u)
        {
            float crown = 1 - u * u;
            float bulk = choice.Style switch
            {
                "crop" => .0026f + crown * .0052f,
                "sweep" => .0043f + crown * (.013f + .004f * MathF.Sin(theta)),
                "bob" => .0060f + crown * .0086f,
                "long-straight" => .0047f + crown * .010f,
                _ => .0039f + crown * .0071f
            };
            float volume = bulk + (.0014f * MathF.Sin(theta * 9 + u * 9) + .0009f * MathF.Sin(theta * 21 - u * 13)) * u;
            if (choice.Style == "long-straight")
                volume -= .0028f * Smooth(.94f, 1, MathF.Cos(theta)) * Smooth(.1f, .48f, u);
            return Math.Max(.0022f, volume + choice.Fit * .002f) * size;
        }

        (Vector3 Position, Vector3 Normal) Sample(float theta, float u)
        {
            float x = theta / MathF.Tau;
            x = (x - MathF.Floor(x)) * HairColumns;
            int a = Math.Min(HairColumns - 1, (int)x), b = (a + 1) % HairColumns;
            float f = x - a;
            float v = u * HairRows;
            int row = Math.Min(HairRows - 1, (int)v);
            int start = row * HairColumns;
            int next = start + HairColumns;
            var p = Vector3.Lerp(Vector3.Lerp(points[start + a], points[start + b], f),
                Vector3.Lerp(points[next + a], points[next + b], f), v - row);
            var n = Vector3.Lerp(Vector3.Lerp(normals[start + a], normals[start + b], f),
                Vector3.Lerp(normals[next + a], normals[next + b], f), v - row);
            return (p, Unit(n, Vector3.UnitY));
        }
    }

    private static void Strand(ReadOnlySpan<Vector3> path, ReadOnlySpan<Vector3> radial, float width,
        float variation, HairBuilder builder, Vector4 highlightMasks, float root = 0, float tip = 1,
        float initialDistanceCm = 0)
    {
        const int sides = 4;
        int first = builder.VertexCount;
        float strandSeed = Random(20001 + first);
        float distanceCm = initialDistanceCm;
        for (int i = 0; i < path.Length; i++)
        {
            if (i > 0)
                distanceCm += Vector3.Distance(path[i - 1], path[i]) * 100;
            float t = i / (float)(path.Length - 1);
            var tangent = Unit(path[Math.Min(i + 1, path.Length - 1)] - path[Math.Max(i - 1, 0)], Vector3.UnitY);
            var side = Unit(Vector3.Cross(tangent, radial[i]), Vector3.UnitX);
            var up = Unit(Vector3.Cross(side, tangent), radial[i]);
            float radius = width * (1 - t * .87f);
            for (int k = 0; k < sides; k++)
            {
                float angle = k * MathF.Tau / sides;
                var n = side * MathF.Cos(angle) + up * MathF.Sin(angle);
                builder.Add(path[i] + n * radius, n, Mix(root, tip, t), variation,
                    highlightMasks, distanceCm, strandSeed, .91f + .14f * t);
            }
            if (i == 0)
                continue;
            for (int k = 0; k < sides; k++)
            {
                int a = first + i * sides + k, b = first + i * sides + (k + 1) % sides;
                builder.Triangle(a - sides, a, b);
                builder.Triangle(a - sides, b, b - sides);
            }
        }
    }

    private static void LongStraight(Func<float, float, (Vector3 Position, Vector3 Normal)> scalp,
        Vector3 center, float size, float fit, HairBuilder builder, CancellationToken token)
    {
        const int rows = 24;
        const int columns = 57;
        const float sideStart = .96f;
        const float paintRoot = .34f;
        int first = builder.VertexCount;
        var masks = new Vector4[columns];
        for (int column = 0; column < columns; column++)
            masks[column] = HairHighlightMask.ForRoot(Angle(column / (float)(columns - 1)), .49f);
        for (int row = 0; row <= rows; row++)
        {
            token.ThrowIfCancellationRequested();
            float along = row / (float)rows;
            for (int column = 0; column < columns; column++)
            {
                float theta = Angle(column / (float)(columns - 1));
                var (position, normal) = Curtain(theta, along);
                float shade = .74f + .05f * MathF.Sin(theta * 43 + along) + .035f * MathF.Sin(theta * 21);
                float painted = Mix(paintRoot, 1, along);
                float strandSeed = Random(11201 + column);
                // The curtain starts below the already visible crown, past the 1.2 cm root fade.
                builder.Add(position, normal, painted, shade, masks[column], 1.2f, strandSeed);
                builder.Add(position - normal * ((.0024f - .0017f * along) * size), -normal,
                    painted, shade * .87f, masks[column], 1.2f, strandSeed);
                if (row == 0 || column == 0)
                    continue;
                int d = first + (row * columns + column) * 2;
                int c = d - 2, b = d - columns * 2, a = b - 2;
                builder.Triangle(a, b, c);
                builder.Triangle(b, d, c);
                builder.Triangle(a + 1, c + 1, b + 1);
                builder.Triangle(b + 1, c + 1, d + 1);
                if (row == rows)
                {
                    builder.Triangle(c, d, c + 1);
                    builder.Triangle(d, d + 1, c + 1);
                }
                if (column == 1)
                {
                    builder.Triangle(a, c, a + 1);
                    builder.Triangle(c, c + 1, a + 1);
                }
                if (column == columns - 1)
                {
                    builder.Triangle(b, b + 1, d);
                    builder.Triangle(d, b + 1, d + 1);
                }
            }
        }

        Span<Vector3> path = stackalloc Vector3[12];
        Span<Vector3> radial = stackalloc Vector3[12];
        for (int i = 0; i < 200; i++)
        {
            if ((i & 31) == 0)
                token.ThrowIfCancellationRequested();
            float theta = Angle(.012f + .976f * Random(i * 7 + 2309));
            float begin = .01f + .19f * Random(i * 7 + 2311);
            float end = .76f + .28f * Random(i * 7 + 2317);
            for (int j = 0; j < path.Length; j++)
            {
                float t = j / (float)(path.Length - 1);
                float along = Mix(begin, end, t);
                var (position, normal) = Curtain(theta + MathF.Sin(theta * 8 + along * 3) * .013f, along);
                path[j] = position + normal * ((.0007f + .0006f * MathF.Sin(t * MathF.PI)) * size);
                radial[j] = normal;
            }
            float width = (.00053f + .00035f * Random(i * 7 + 2333)) * size;
            float shade = .92f + .34f * Random(i * 7 + 2339);
            Strand(path, radial, width, shade, builder, HairHighlightMask.ForRoot(theta, .49f),
                Mix(paintRoot, 1, begin), Mix(paintRoot, 1, Math.Min(1, end)), initialDistanceCm: 1.2f);
        }

        static float Angle(float fraction) => Mix(sideStart, MathF.Tau - sideStart, fraction);

        (Vector3 Position, Vector3 Normal) Curtain(float theta, float along)
        {
            float cos = MathF.Cos(theta), sin = MathF.Sin(theta);
            float rear = (1 - cos) * .5f;
            var (start, rootNormal) = scalp(theta, .63f + rear * .10f);
            var radial = new Vector3(sin, .04f, cos);
            float length = .209f + .026f * rear - .027f * Smooth(.24f, .575f, cos) +
                .008f * MathF.Sin(theta * 5) + .003f * MathF.Sin(theta * 17) + .004f * MathF.Sin(theta * 49);
            float flare = fit * .006f + .005f * MathF.Sin(theta * 7);
            var tip = center + new Vector3(sin * (.105f + flare), -length, cos * (.113f + flare)) * size;
            float sweep = .0035f * MathF.Sin(along * MathF.PI) * MathF.Sin(theta * 10 + along * 2);
            var point = Vector3.Lerp(start, tip, along) + radial * (sweep * size);
            return (point, Unit(Vector3.Lerp(rootNormal, radial, along), radial));
        }
    }

    private static void Bun(Vector3 center, float size, HairBuilder builder)
    {
        const int rows = 16;
        const int columns = 48;
        var radii = new Vector3(.041f, .035f, .039f) * size;
        int first = builder.VertexCount;
        var masks = new Vector4[columns];
        for (int column = 0; column < columns; column++)
        {
            float theta = column * MathF.Tau / columns;
            masks[column] = HairHighlightMask.ForRoot(MathF.PI + MathF.Sin(theta) * .72f, .66f);
        }
        for (int row = 0; row <= rows; row++)
        {
            float u = row / (float)rows;
            for (int column = 0; column < columns; column++)
            {
                float theta = column * MathF.Tau / columns;
                var n = Sphere(theta, u * MathF.PI);
                float wave = MathF.Sin(theta * 15 + u * 10);
                var p = center + n * radii + n * (wave * .0013f * size);
                float rootToTip = .65f + .35f * (1 - n.Z) * .5f;
                builder.Add(p, n, rootToTip, .77f + wave * .085f, masks[column], 1.2f, Random(11301 + column));
            }
            if (row == 0)
                continue;
            for (int column = 0; column < columns; column++)
            {
                int a = first + row * columns + column;
                int b = first + row * columns + (column + 1) % columns;
                builder.Triangle(a - columns, a, b);
                builder.Triangle(a - columns, b, b - columns);
            }
        }
    }

    private static Vector3 Sphere(float theta, float polar)
    {
        float r = MathF.Sin(polar);
        return new(r * MathF.Sin(theta), MathF.Cos(polar), r * MathF.Cos(theta));
    }

    private static float Random(int index)
    {
        uint x = unchecked((uint)index * 747796405u + 2891336453u);
        uint word = unchecked(((x >> (int)((x >> 28) + 4)) ^ x) * 277803737u);
        return (word >> 8) * (1f / 16777216f);
    }
}
