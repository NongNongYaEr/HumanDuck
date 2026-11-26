using System.Numerics;
using System.Runtime.CompilerServices;

namespace HumanDuck;

internal static class MouthRendering
{
    private const int Rings = 7;
    private const int Sides = 4;
    private static readonly ConditionalWeakTable<Vector2[], LashAtlas> Atlases = new();
    private static readonly Vector3 EnamelBase = new(0.72f, 0.66f, 0.57f);
    private static readonly Vector3 GumBase = new(0.48f, 0.19f, 0.18f);
    private static readonly Vector3 PlaqueBase = new(0.68f, 0.48f, 0.25f);

    internal static Scene Apply(Scene scene, MouthAppearance? appearance, int lashCardSlice = -1)
    {
        var settings = appearance ?? MouthAppearance.Default;
        var lashParts = scene.Parts.Where(IsLashCard).ToArray();
        var vertices = ApplyToothColors(scene, settings);
        if (lashParts.Length == 0)
            return ReferenceEquals(vertices, scene.Vertices) ? scene : scene with { Vertices = vertices };

        bool showLashes = settings.LashesEnabled && settings.LashStyle != LashStyle.None;
        bool cards = showLashes && lashCardSlice >= 0 && HasCardUvs(scene, lashParts);
        var strands = showLashes && !cards &&
            scene.DetailUvs is { Length: > 0 } uv
                ? Atlases.GetValue(uv, _ => new LashAtlas(scene, uv, lashParts)).Strands(settings.LashStyle)
                : [];
        var indices = new List<uint>(scene.Indices.Length + strands.Length * (Rings - 1) * Sides * 6);
        var parts = new List<MeshPart>(scene.Parts.Length);
        int previous = 0;
        foreach (var part in scene.Parts.OrderBy(part => part.FirstIndex))
        {
            for (int i = previous; i < part.FirstIndex; i++)
                indices.Add(scene.Indices[i]);
            previous = part.FirstIndex + part.IndexCount;
            if (IsLashCard(part))
                continue;
            parts.Add(part with { FirstIndex = indices.Count });
            for (int i = part.FirstIndex; i < previous; i++)
                indices.Add(scene.Indices[i]);
        }
        for (int i = previous; i < scene.Indices.Length; i++)
            indices.Add(scene.Indices[i]);
        int lashStart = indices.Count;
        if (cards)
        {
            vertices = (Vertex[])vertices.Clone();
            var color = settings.EffectiveLashColor;
            foreach (var part in lashParts)
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
                {
                    uint vertex = scene.Indices[i];
                    indices.Add(vertex);
                    vertices[vertex] = vertices[vertex] with { Color = color };
                }
        }
        if (strands.Length > 0)
        {
            var color = settings.EffectiveLashColor;
            var styled = new List<Vertex>(vertices.Length + strands.Length * Rings * Sides);
            styled.AddRange(vertices);
            foreach (var strand in strands)
                AddStrand(vertices, styled, indices, strand, color);
            vertices = styled.ToArray();
        }
        if (indices.Count == lashStart)
            return scene with { Vertices = vertices, Indices = indices.ToArray(), Parts = parts.ToArray() };
        parts.Add(new(cards ? "lash_cards" : "lash_strands", "Hair", lashStart, indices.Count - lashStart));
        return scene with
        {
            Vertices = vertices,
            Indices = indices.ToArray(),
            Parts = parts.ToArray(),
            LashMaterial = new(lashStart, settings.LashRoughness, cards ? lashCardSlice : -1)
        };
    }

    private static bool HasCardUvs(Scene scene, MeshPart[] parts)
    {
        if (scene.DetailUvs.Length == 0)
            return false;
        bool nonzero = false;
        foreach (var part in parts)
            for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
            {
                uint vertex = scene.Indices[i];
                if (vertex >= scene.DetailUvs.Length)
                    return false;
                var uv = scene.DetailUvs[vertex];
                if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y) || uv.X is < -.05f or > 1.05f || uv.Y is < -.05f or > 1.05f)
                    return false;
                nonzero |= uv != Vector2.Zero;
            }
        return nonzero;
    }

    private static bool IsLashCard(MeshPart part) => part.Material == "DNA" &&
        part.Node.StartsWith("eyelashes_", StringComparison.OrdinalIgnoreCase);

    private static Vertex[] ApplyToothColors(Scene scene, MouthAppearance settings)
    {
        bool enamel = settings.TeethColor != Vector3.One;
        bool gums = settings.GumColor != Vector3.One;
        float plaque = settings.PlaqueAmount;
        if ((!enamel && !gums && plaque <= 0) || scene.DetailUvs is not { Length: > 0 } uv)
            return scene.Vertices;
        var part = scene.Parts.FirstOrDefault(part => part.Material == "DNA" &&
            part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase));
        if (part is null)
            return scene.Vertices;
        var ids = new HashSet<uint>();
        for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
            ids.Add(scene.Indices[i]);
        // MetaHuman's mouth UVs dedicate horizontal atlas bands to each tooth row.
        // Other mouth islands are gum or internal tissue and keep their source tint unless explicitly changed.
        if (ids.Count(id => id < uv.Length && uv[id].Y is >= .62f and <= .795f) < 24 ||
            ids.Count(id => id < uv.Length && uv[id].Y is >= .805f and <= .99f) < 24)
            return scene.Vertices;
        var vertices = (Vertex[])scene.Vertices.Clone();
        foreach (uint id in ids)
        {
            if (id >= uv.Length)
                continue;
            var vertex = scene.Vertices[id];
            float v = uv[id].Y;
            float crown = v >= .80f ? 1 - Smooth(.919f, .950f, v) :
                v >= .616f ? Smooth(.685f, .717f, v) : 0;
            float plaqueBand = 4 * crown * (1 - crown);
            float tongue = Math.Clamp((EnamelBase.Y - vertex.Color.Y) / (EnamelBase.Y - .095f), 0, 1);
            var enamelColor = enamel ? EnamelBase * settings.TeethColor : vertex.Color;
            var gumColor = gums ? GumBase * settings.GumColor : vertex.Color;
            var crownColor = Vector3.Lerp(enamelColor, PlaqueBase * settings.PlaqueColor, plaque * plaqueBand);
            var tinted = Vector3.Lerp(gumColor, crownColor, crown);
            vertices[id] = vertex with { Color = Vector3.Lerp(tinted, vertex.Color, tongue) };
        }
        return vertices;
    }

    private static float Smooth(float min, float max, float value)
    {
        float t = Math.Clamp((value - min) / (max - min), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static void AddStrand(Vertex[] input, List<Vertex> vertices, List<uint> indices,
        Strand strand, Vector3 dye)
    {
        Span<Vector3> points = stackalloc Vector3[Rings];
        for (int i = 0; i < Rings; i++)
            points[i] = strand.Samples[i].Position(input);
        Vector3 root = points[0], tip = points[^1];
        if (Vector3.DistanceSquared(root, tip) < .00000004f)
            return;
        uint first = (uint)vertices.Count;
        for (int i = 0; i < Rings; i++)
        {
            float t = i / (Rings - 1f);
            var chord = Vector3.Lerp(root, tip, t);
            points[i] = chord + (points[i] - chord) * strand.Curl;
        }
        Vector3 right = Vector3.Zero;
        for (int i = 0; i < Rings; i++)
        {
            float t = i / (Rings - 1f);
            Vector3 tangent = points[Math.Min(i + 1, Rings - 1)] - points[Math.Max(i - 1, 0)];
            if (tangent.LengthSquared() < 1e-10f)
                tangent = tip - root;
            tangent = Vector3.Normalize(tangent);
            right -= Vector3.Dot(right, tangent) * tangent;
            if (right.LengthSquared() < .001f)
                right = Vector3.Cross(tangent, Math.Abs(tangent.X) < .85f ? Vector3.UnitX : Vector3.UnitY);
            right = Vector3.Normalize(right);
            var up = Vector3.Cross(tangent, right);
            float radius = strand.Radius * (1 - .96f * t);
            Vector3 tint = dye * (strand.Brightness * (.86f + .20f * t));
            vertices.Add(new(points[i] + right * radius, right, tint));
            vertices.Add(new(points[i] + up * radius, up, tint));
            vertices.Add(new(points[i] - right * radius, -right, tint));
            vertices.Add(new(points[i] - up * radius, -up, tint));
        }
        for (uint ring = 0; ring < Rings - 1; ring++)
        {
            for (uint side = 0; side < Sides; side++)
            {
                uint a = first + ring * Sides + side;
                uint b = first + ring * Sides + (side + 1) % Sides;
                indices.Add(a);
                indices.Add(b);
                indices.Add(a + Sides);
                indices.Add(b);
                indices.Add(b + Sides);
                indices.Add(a + Sides);
            }
        }
    }

    private readonly record struct SurfacePoint(uint A, uint B, uint C, Vector3 Weight)
    {
        internal Vector3 Position(Vertex[] vertices) => vertices[A].Position * Weight.X +
            vertices[B].Position * Weight.Y + vertices[C].Position * Weight.Z;
    }

    private readonly record struct Triangle(uint A, uint B, uint C)
    {
        internal bool Bind(Vector2[] uv, Vector2 point, out SurfacePoint sample)
        {
            var a = uv[A];
            var b = uv[B] - a;
            var c = uv[C] - a;
            var d = point - a;
            float det = b.X * c.Y - b.Y * c.X;
            sample = default;
            if (Math.Abs(det) < 1e-9f)
                return false;
            float y = (d.X * c.Y - d.Y * c.X) / det;
            float z = (b.X * d.Y - b.Y * d.X) / det;
            float x = 1 - y - z;
            if (x < -.001f || y < -.001f || z < -.001f)
                return false;
            sample = new(A, B, C, new(x, y, z));
            return true;
        }
    }

    private sealed record Card(Triangle[] Triangles, Vector2 Min, Vector2 Max);
    private sealed record Strand(SurfacePoint[] Samples, float Radius, float Curl, float Brightness);
    private readonly record struct Style(float Density, float Length, float Radius, float Curl, int PerCard);

    private sealed class LashAtlas
    {
        private readonly Vector2[] uv;
        private readonly Card[] cards;
        private readonly Dictionary<LashStyle, Strand[]> cache = new();

        internal LashAtlas(Scene scene, Vector2[] uv, MeshPart[] parts)
        {
            this.uv = uv;
            var triangles = new List<Triangle>();
            var parents = new Dictionary<uint, uint>();
            foreach (var part in parts)
            {
                for (int i = part.FirstIndex; i + 2 < part.FirstIndex + part.IndexCount; i += 3)
                {
                    uint a = scene.Indices[i], b = scene.Indices[i + 1], c = scene.Indices[i + 2];
                    if (a >= uv.Length || b >= uv.Length || c >= uv.Length)
                        continue;
                    Connect(a, b);
                    Connect(b, c);
                    triangles.Add(new(a, b, c));
                }
            }
            var atlas = new List<Card>();
            foreach (var island in triangles.GroupBy(triangle => Root(triangle.A)))
            {
                var min = new Vector2(float.PositiveInfinity);
                var max = new Vector2(float.NegativeInfinity);
                foreach (var triangle in island)
                {
                    min = Vector2.Min(min, Vector2.Min(uv[triangle.A], Vector2.Min(uv[triangle.B], uv[triangle.C])));
                    max = Vector2.Max(max, Vector2.Max(uv[triangle.A], Vector2.Max(uv[triangle.B], uv[triangle.C])));
                }
                if (max.X - min.X >= .002f && max.X - min.X < .08f &&
                    max.Y - min.Y >= .01f && max.Y - min.Y < .23f)
                    atlas.Add(new(island.ToArray(), min, max));
            }
            cards = atlas.ToArray();

            uint Root(uint id)
            {
                while (parents.TryGetValue(id, out uint parent))
                    id = parent;
                return id;
            }

            void Connect(uint a, uint b)
            {
                a = Root(a);
                b = Root(b);
                if (a != b)
                    parents[b] = a;
            }
        }

        internal Strand[] Strands(LashStyle style)
        {
            lock (cache)
            {
                if (!cache.TryGetValue(style, out var strands))
                    cache.Add(style, strands = Build(style));
                return strands;
            }
        }

        private Strand[] Build(LashStyle style)
        {
            Style profile = style switch
            {
                LashStyle.ShortSparse => new(.34f, .48f, .000105f, .85f, 1),
                LashStyle.ShortFine => new(.62f, .55f, .000083f, .95f, 1),
                LashStyle.ShortThin => new(.86f, .62f, .000099f, 1.0f, 1),
                LashStyle.LongSlightCurl => new(.70f, .88f, .000112f, 1.15f, 1),
                LashStyle.LongCurl => new(.88f, .91f, .000128f, 1.7f, 1),
                LashStyle.LongThickCurl => new(.98f, 1.0f, .000137f, 1.9f, 2),
                _ => default
            };
            var strands = new List<Strand>(cards.Length * profile.PerCard);
            for (int cardIndex = 0; cardIndex < cards.Length; cardIndex++)
            {
                if (Sample(cardIndex, 0) >= profile.Density)
                    continue;
                var card = cards[cardIndex];
                for (int lane = 0; lane < profile.PerCard; lane++)
                {
                    var samples = new SurfacePoint[Rings];
                    float variation = Sample(cardIndex, lane + 1);
                    float u = profile.PerCard == 1 ? .36f + .28f * variation : .31f + .38f * lane;
                    float length = profile.Length * (.80f + .18f * variation);
                    bool valid = true;
                    for (int i = 0; i < Rings; i++)
                    {
                        float t = i / (Rings - 1f);
                        Vector2 point = card.Min + (card.Max - card.Min) *
                            new Vector2(u + (variation - .5f) * .10f * t, .985f - length * t);
                        if (!Bind(card, point, out samples[i]))
                        {
                            valid = false;
                            break;
                        }
                    }
                    if (valid)
                        strands.Add(new(samples, profile.Radius, profile.Curl, .80f + .38f * variation));
                }
            }
            return strands.ToArray();
        }

        private bool Bind(Card card, Vector2 point, out SurfacePoint sample)
        {
            foreach (var triangle in card.Triangles)
                if (triangle.Bind(uv, point, out sample))
                    return true;
            sample = default;
            return false;
        }

        private static float Sample(int card, int lane)
        {
            uint value = (uint)(card + 1) * 0x9e3779b9u ^ (uint)(lane + 1) * 0x85ebca6bu;
            value ^= value >> 16;
            value *= 0x7feb352du;
            value ^= value >> 15;
            return (value & 0xffffu) / 65536f;
        }
    }
}
