using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal static class HeadTextureTransfer
{
    internal sealed record Result(Scene SourcePreview, string Detail);
    private sealed record Triangle(int A, int B, int C, Vector2 Origin, Vector2 AB, Vector2 AC, float Area, int Left, int Right);
    private static readonly byte[] Encoded = Enumerable.Range(0, 4097).Select(i =>
    {
        float v = i / 4096f;
        return (byte)MathF.Round(255 * (v <= .0031308f ? 12.92f * v : 1.055f * MathF.Pow(v, 1 / 2.4f) - .055f));
    }).ToArray();

    internal static Result Apply(DnaDocument head, FitComparison fit, CancellationToken token)
    {
        var input = GlbReader.Read(fit.SourceFile, token, readBaseColor: true, headReference: true);
        var warning = string.Join(" ", input.Warnings.Where(w => w.StartsWith("部分原头基础色未转移")));
        if (input.GlbColors is not { } colors)
            return new(fit.Source, warning.Length > 0 ? warning : "原头没有内嵌基础色贴图");
        var source = fit.Regions.AlignSource(input, fit.Stats.YawDegrees, token);
        var preview = GlbBaseColors.Preview(source, token);
        var target = head.WithSurfaceLayout(head.EvaluateNeutralWithoutWardrobe());
        var skin = target.Parts.First(p => p.Node == "head_lod0_mesh");
        if (SurfaceRendering.FaceMapTile(target) is not { } tile)
            return new(preview, "当前头部缺少可用的皮肤 UV，已保留模板材质");

        var layers = new GlbColorLayer?[source.Vertices.Length];
        foreach (var layer in colors.Layers) Array.Fill(layers, layer, layer.First, layer.Count);
        var surface = new WardrobeSurface(source, new("参考头", "", 0, source.Indices.Length), token);
        int size = Math.Clamp(colors.Layers.Max(l => Math.Max(l.Image.Width, l.Image.Height)), 256, 2048);
        var rows = TrianglesByRow(target, skin, tile, size, token);
        var pixels = new int[size * size];
        var maps = head.MaterialMaps ?? MaterialOverrides.Empty;
        var existing = maps.Face?.BaseColor;
        var fallback = MaterialSkinTone.Reference(new(new(BaseColor: colors.Layers[0].Image))) ?? new Vector3(.5f, .31f, .23f);
        long transferred = 0;
        Parallel.For(0, size, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, y =>
        {
            int covered = 0;
            foreach (var tri in rows[y])
            {
                var a = target.Vertices[tri.A];
                var b = target.Vertices[tri.B];
                var c = target.Vertices[tri.C];
                for (int x = tri.Left; x <= tri.Right; x++)
                {
                    Vector2 p = new Vector2(x + .5f, y + .5f) - tri.Origin;
                    float wb = Cross(p, tri.AC) / tri.Area, wc = Cross(tri.AB, p) / tri.Area, wa = 1 - wb - wc;
                    if (wa < -1e-5f || wb < -1e-5f || wc < -1e-5f) continue;
                    var point = a.Position * wa + b.Position * wb + c.Position * wc;
                    var hit = surface.Closest(point);
                    Vector3 color = existing is null ? fallback : MaterialSkinTone.SampleBaseColor(existing,
                        new((x + .5f) / size, 1 - (y + .5f) / size));
                    if (layers[hit.A] is { } layer && hit.DistanceSquared < .025f * .025f)
                    {
                        var w = hit.Barycentric;
                        var sa = source.Vertices[hit.A];
                        var sb = source.Vertices[hit.B];
                        var sc = source.Vertices[hit.C];
                        float facing = Vector3.Dot(a.Normal * wa + b.Normal * wb + c.Normal * wc,
                            sa.Normal * w.X + sb.Normal * w.Y + sc.Normal * w.Z);
                        float weight = Math.Clamp((.025f - MathF.Sqrt(hit.DistanceSquared)) / .013f, 0, 1)
                            * Math.Clamp((facing + .15f) / .55f, 0, 1);
                        var uv = colors.Uvs[hit.A] * w.X + colors.Uvs[hit.B] * w.Y + colors.Uvs[hit.C] * w.Z;
                        var factor = sa.Color * w.X + sb.Color * w.Y + sc.Color * w.Z;
                        color = Vector3.Lerp(color, layer.Sample(uv) * factor, weight);
                        if (weight > .5f) covered++;
                    }
                    pixels[y * size + x] = Pack(color);
                }
            }
            Interlocked.Add(ref transferred, covered);
        });
        if (transferred == 0) return new(preview, "头部与贴图表面缺少重合，已保留模板材质");
        PadIslands(pixels, size, Pack(fallback), token);
        var baked = Encode(pixels, size, token);
        var updated = maps.With(MaterialTextureRegion.Face, MaterialTextureKind.BaseColor, baked) with { Enabled = true };
        updated.ValidateBudget();
        head.MaterialMaps = updated;
        return new(preview, $"已还原原头基础色 · {size} × {size}" + (warning.Length == 0 ? "" : "\n" + warning));
    }

    // The UE comparison mesh carries vertex colors. Sample UV midpoints so fine brows and lip edges
    // survive that display path. Picking, skinning and the archived mesh still use the original triangles.
    internal static (Vertex[], uint[]) PreviewMesh(Scene scene, Scene display)
    {
        var skin = display.Parts.FirstOrDefault(p => p.Node == "head_lod0_mesh");
        if (skin is null || scene.MaterialMaps?.Face?.BaseColor is not { } texture ||
            SurfaceRendering.FaceMapTile(scene) is not { } tile ||
            display.Vertices.Length + skin.IndexCount > 400000 || display.Indices.Length + 3 * skin.IndexCount > 2400000)
            return (display.Vertices, display.Indices);
        var gain = MaterialSkinTone.PreviewGain(scene.Surface?.Skin, scene.MaterialMaps);
        var vertices = new List<Vertex>(display.Vertices);
        var edges = new Dictionary<(uint, uint), uint>();
        var indices = new uint[display.Indices.Length + 3 * skin.IndexCount];
        int pos = skin.FirstIndex;
        Array.Copy(display.Indices, indices, pos);
        int end = skin.FirstIndex + skin.IndexCount;
        for (int i = pos; i < end; i += 3)
        {
            uint a = display.Indices[i], b = display.Indices[i + 1], c = display.Indices[i + 2];
            uint ab = Middle(a, b), bc = Middle(b, c), ca = Middle(c, a);
            Emit(a, ab, ca); Emit(ab, b, bc); Emit(ca, bc, c); Emit(ab, bc, ca);
        }
        Array.Copy(display.Indices, end, indices, pos, display.Indices.Length - end);
        return (vertices.ToArray(), indices);

        void Emit(uint a, uint b, uint c)
        {
            indices[pos++] = a; indices[pos++] = b; indices[pos++] = c;
        }

        uint Middle(uint a, uint b)
        {
            var key = a < b ? (a, b) : (b, a);
            if (edges.TryGetValue(key, out var id)) return id;
            var left = display.Vertices[a];
            var right = display.Vertices[b];
            Vector2 u = scene.SurfaceUvs[a] - tile, v = scene.SurfaceUvs[b] - tile;
            var midColor = MaterialSkinTone.SampleBaseColor(texture, (u + v) * .5f);
            var ends = (MaterialSkinTone.SampleBaseColor(texture, u) + MaterialSkinTone.SampleBaseColor(texture, v)) * .5f;
            var color = Vector3.Clamp((left.Color + right.Color) * .5f + (midColor - ends) * gain, Vector3.Zero, Vector3.One);
            var normal = left.Normal + right.Normal;
            id = (uint)vertices.Count;
            vertices.Add(new((left.Position + right.Position) * .5f,
                normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : left.Normal, color));
            edges.Add(key, id);
            return id;
        }
    }

    private static List<Triangle>[] TrianglesByRow(Scene mesh, MeshPart skin, Vector2 tile, int size, CancellationToken token)
    {
        var rows = Enumerable.Range(0, size).Select(_ => new List<Triangle>()).ToArray();
        Vector2 Pixel(int i)
        {
            var uv = mesh.SurfaceUvs[i] - tile;
            return new(uv.X * size, (1 - uv.Y) * size);
        }
        for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i += 3)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            int a = (int)mesh.Indices[i], b = (int)mesh.Indices[i + 1], c = (int)mesh.Indices[i + 2];
            var p = Pixel(a); var q = Pixel(b); var r = Pixel(c);
            var ab = q - p; var ac = r - p;
            float area = Cross(ab, ac);
            if (MathF.Abs(area) < 1e-6f) continue;
            var min = Vector2.Min(p, Vector2.Min(q, r)) - new Vector2(.5f);
            var max = Vector2.Max(p, Vector2.Max(q, r)) - new Vector2(.5f);
            var tri = new Triangle(a, b, c, p, ab, ac, area, Math.Max(0, (int)Math.Ceiling(min.X)), Math.Min(size-1, (int)Math.Floor(max.X)));
            for (int y = Math.Max(0, (int)Math.Ceiling(min.Y)); y <= Math.Min(size-1, (int)Math.Floor(max.Y)); y++)
                rows[y].Add(tri);
        }
        return rows;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static int Pack(Vector3 color)
    {
        static int Channel(float v) => Encoded[(int)MathF.Round(Math.Clamp(v, 0, 1) * 4096)];
        return unchecked((int)0xff000000) | Channel(color.X) << 16 | Channel(color.Y) << 8 | Channel(color.Z);
    }

    private static void PadIslands(int[] pixels, int size, int fallback, CancellationToken token)
    {
        var previous = new int[pixels.Length];
        for (int pass = 0; pass < 8; pass++)
        {
            token.ThrowIfCancellationRequested();
            Array.Copy(pixels, previous, pixels.Length);
            for (int i = 0; i < pixels.Length; i++)
            {
                if (previous[i] != 0) continue;
                int x = i % size;
                if (x > 0 && previous[i-1] != 0) pixels[i] = previous[i-1];
                else if (x + 1 < size && previous[i+1] != 0) pixels[i] = previous[i+1];
                else if (i >= size && previous[i-size] != 0) pixels[i] = previous[i-size];
                else if (i + size < pixels.Length) pixels[i] = previous[i+size];
            }
        }
        for (int i = 0; i < pixels.Length; i++)
            if (pixels[i] == 0) pixels[i] = fallback;
    }

    private static MaterialTexture Encode(int[] pixels, int size, CancellationToken token)
    {
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < size; y++)
                Marshal.Copy(pixels, y * size, data.Scan0 + data.Stride * y, size);
        }
        finally { bitmap.UnlockBits(data); }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return MaterialTexture.Decode("Restored_Face_BaseColor.png", stream.ToArray(), token);
    }
}
