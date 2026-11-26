using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal static class NativeOutfitThumbnail
{
    internal const int Size = 144;
    private const int TriangleLimit = 60_000;
    private const int WorkLimit = 6_000_000;
    private static readonly float[] Srgb = Enumerable.Range(0, 256).Select(value =>
    {
        float channel = value / 255f;
        return channel <= .04045f ? channel / 12.92f : MathF.Pow((channel + .055f) / 1.055f, 2.4f);
    }).ToArray();

    internal static Bitmap? Render(NativeOutfitViewportRequest request, CancellationToken token, out ThumbnailStats stats)
    {
        stats = default;
        var mesh = request.Mesh;
        if (mesh.Indices.Length is < 3 or > TriangleLimit * 3 || mesh.Rest.Length is < 3 or > TriangleLimit * 3)
            return null;
        token.ThrowIfCancellationRequested();
        var posed = request.Prepared.Pose(new(request, null));
        var views = new[] { .52f, -.52f, 0f, 1.05f, -1.05f, MathF.PI / 2, -MathF.PI / 2 }
            .Select(yaw => MeasureView(yaw, posed, mesh, token)).ToArray();
        var best = views.MaxBy(view => view.Score);
        var view = views[0].Score >= .65f * best.Score ? views[0] : best;
        if (!(view.Score > .003f) || !float.IsFinite(view.Size) || view.Size <= .000001f)
            return null;

        float scale = (Size - 24f) / view.Size;
        var center = (view.Minimum + view.Maximum) * .5f;
        var projected = mesh.OriginalVertices.Select(index =>
        {
            var vertex = posed[index];
            var point = Project(vertex.Position, view.Right) - center;
            return new Projected(new(Size * .5f + point.X * scale, Size * .5f - point.Y * scale),
                Vector3.Dot(vertex.Position, view.Forward), vertex.Normal);
        }).ToArray();
        var light = Vector3.Normalize(view.Forward * .8f + Vector3.UnitY * .5f + view.Right * .35f);
        var pixels = new int[Size * Size];
        var depth = new float[pixels.Length];
        Array.Fill(depth, float.NegativeInfinity);
        int work = 0;
        for (int sectionIndex = 0; sectionIndex < mesh.Sections.Length; sectionIndex++)
        {
            var section = mesh.Sections[sectionIndex];
            var tint = request.Tints[sectionIndex];
            var tintRgb = new Vector3(tint.X, tint.Y, tint.Z);
            for (int index = section.FirstIndex; index < section.FirstIndex + section.IndexCount; index += 3)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                uint a = mesh.Indices[index], b = mesh.Indices[index + 1], c = mesh.Indices[index + 2];
                var p = projected[a]; var q = projected[b]; var r = projected[c];
                float area = Cross(q.Point - p.Point, r.Point - p.Point);
                if (MathF.Abs(area) < .0001f) continue;
                var low = Vector2.Min(p.Point, Vector2.Min(q.Point, r.Point));
                var high = Vector2.Max(p.Point, Vector2.Max(q.Point, r.Point));
                int left = Math.Clamp((int)MathF.Floor(low.X), 0, Size - 1), right = Math.Clamp((int)MathF.Ceiling(high.X), 0, Size - 1);
                int top = Math.Clamp((int)MathF.Floor(low.Y), 0, Size - 1), bottom = Math.Clamp((int)MathF.Ceiling(high.Y), 0, Size - 1);
                work += (right - left + 1) * (bottom - top + 1);
                if (work > WorkLimit) return null;
                for (int y = top; y <= bottom; y++)
                    for (int x = left; x <= right; x++)
                    {
                        var sample = new Vector2(x + .5f, y + .5f);
                        float v = Cross(sample - p.Point, r.Point - p.Point) / area;
                        float w = Cross(q.Point - p.Point, sample - p.Point) / area;
                        float u = 1 - v - w;
                        if (MathF.Min(u, MathF.Min(v, w)) < -.00001f) continue;
                        float z = p.Depth * u + q.Depth * v + r.Depth * w;
                        int pixel = y * Size + x;
                        if (z <= depth[pixel]) continue;
                        depth[pixel] = z;
                        var normal = p.Normal * u + q.Normal * v + r.Normal * w;
                        float diffuse = normal.LengthSquared() > 1e-10f ? MathF.Abs(Vector3.Dot(Vector3.Normalize(normal), light)) : .5f;
                        var uv = mesh.EffectiveUvs[a] * u + mesh.EffectiveUvs[b] * v + mesh.EffectiveUvs[c] * w;
                        var linear = Sample(section.Texture, uv) * tintRgb * (.42f + .58f * diffuse);
                        pixels[pixel] = unchecked((int)0xff000000) | Display(linear.X) << 16 | Display(linear.Y) << 8 | Display(linear.Z);
                    }
            }
        }
        int foreground = pixels.Count(pixel => pixel != 0);
        if (foreground < 40) return null;
        stats = new(view.Yaw, foreground, work);
        var image = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
        try
        {
            var data = image.LockBits(new(0, 0, Size, Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int row = 0; row < Size; row++)
                    Marshal.Copy(pixels, row * Size, IntPtr.Add(data.Scan0, row * data.Stride), Size);
            }
            finally { image.UnlockBits(data); }
        }
        catch { image.Dispose(); throw; }
        return image;
    }

    private static View MeasureView(float yaw, Vertex[] posed, NativeOutfitViewportMesh mesh, CancellationToken token)
    {
        var right = new Vector3(MathF.Cos(yaw), 0, -MathF.Sin(yaw));
        var forward = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
        var points = mesh.OriginalVertices.Select(index => Project(posed[index].Position, right)).ToArray();
        Vector2 minimum = new(float.PositiveInfinity), maximum = new(float.NegativeInfinity);
        foreach (var point in points)
        {
            minimum = Vector2.Min(minimum, point);
            maximum = Vector2.Max(maximum, point);
        }
        float area = 0;
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var a = points[mesh.Indices[i]];
            area += MathF.Abs(Cross(points[mesh.Indices[i + 1]] - a, points[mesh.Indices[i + 2]] - a)) * .5f;
        }
        var extent = maximum - minimum;
        float size = MathF.Max(extent.X, extent.Y);
        return new(yaw, minimum, maximum, right, forward, size, size > 0 ? area / (size * size) : 0);
    }

    private static Vector2 Project(Vector3 point, Vector3 right) => new(-Vector3.Dot(point, right), point.Y);
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static Vector3 Sample(NativeOutfitViewportTexture texture, Vector2 uv)
    {
        float x = (uv.X - MathF.Floor(uv.X)) * texture.Width - .5f;
        float y = (uv.Y - MathF.Floor(uv.Y)) * texture.Height - .5f;
        int left = (int)MathF.Floor(x), top = (int)MathF.Floor(y);
        var near = Vector3.Lerp(Texel(left, top), Texel(left + 1, top), x - left);
        var far = Vector3.Lerp(Texel(left, top + 1), Texel(left + 1, top + 1), x - left);
        return Vector3.Lerp(near, far, y - top);

        Vector3 Texel(int col, int row)
        {
            int offset = ((row + texture.Height) % texture.Height * texture.Width + (col + texture.Width) % texture.Width) * 4;
            var rgba = texture.Rgba;
            return texture.Srgb ? new(Srgb[rgba[offset]], Srgb[rgba[offset + 1]], Srgb[rgba[offset + 2]]) :
                new Vector3(rgba[offset], rgba[offset + 1], rgba[offset + 2]) / 255;
        }
    }

    private static int Display(float linear)
    {
        float value = Math.Clamp(linear, 0, 1);
        float srgb = value <= .0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1 / 2.4f) - .055f;
        return Math.Clamp((int)MathF.Round(srgb * 255), 0, 255);
    }

    private readonly record struct View(float Yaw, Vector2 Minimum, Vector2 Maximum, Vector3 Right, Vector3 Forward, float Size, float Score);
    private readonly record struct Projected(Vector2 Point, float Depth, Vector3 Normal);
    internal readonly record struct ThumbnailStats(float Yaw, int Foreground, int TestedPixels);
}
