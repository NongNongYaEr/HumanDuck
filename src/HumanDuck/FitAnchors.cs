using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum FitReviewView { Baseline, Source, Corrected }

internal readonly record struct SurfacePoint(int Triangle, Vector3 Weights)
{
    internal Vector3 Position(Scene scene)
    {
        var indices = scene.Indices;
        return scene.Vertices[indices[Triangle]].Position * Weights.X +
            scene.Vertices[indices[Triangle + 1]].Position * Weights.Y +
            scene.Vertices[indices[Triangle + 2]].Position * Weights.Z;
    }

    internal static SurfacePoint? Pick(Scene scene, Camera camera, Size size, Point pixel)
    {
        if ((uint)pixel.X >= (uint)size.Width || (uint)pixel.Y >= (uint)size.Height ||
            !Matrix4x4.Invert(camera.Matrix(size), out var inverse))
            return null;
        float x = (pixel.X + 0.5f) / size.Width * 2 - 1;
        float y = 1 - (pixel.Y + 0.5f) / size.Height * 2;
        Vector3 Unproject(float z)
        {
            var v = Vector4.Transform(new Vector4(x, y, z, 1), inverse);
            return new Vector3(v.X, v.Y, v.Z) / v.W;
        }
        var start = Unproject(0);
        bool infiniteFar = float.IsPositiveInfinity(camera.ClipPlanes.Far);
        // At infinite far, the homogeneous point at depth 1 is a direction. Use a finite point along the same ray.
        var ray = Unproject(infiniteFar ? .5f : 1) - start;
        float rayLength = ray.Length();
        if (!(rayLength > 0) || !float.IsFinite(rayLength))
            return null;
        float closest = infiniteFar ? float.PositiveInfinity : rayLength;
        var direction = ray / rayLength;
        SurfacePoint? hit = null;
        var indices = scene.Indices;
        var vertices = scene.Vertices;
        for (int i = 0; i < indices.Length; i += 3)
        {
            var a = vertices[indices[i]].Position;
            var ab = vertices[indices[i + 1]].Position - a;
            var ac = vertices[indices[i + 2]].Position - a;
            var p = Vector3.Cross(direction, ac);
            float determinant = Vector3.Dot(ab, p);
            if (MathF.Abs(determinant) < 1e-12f)
                continue;
            var offset = start - a;
            float u = Vector3.Dot(offset, p) / determinant;
            if (u < 0 || u > 1)
                continue;
            var q = Vector3.Cross(offset, ab);
            float v = Vector3.Dot(direction, q) / determinant;
            if (v < 0 || u + v > 1)
                continue;
            float depth = Vector3.Dot(ac, q) / determinant;
            if (depth <= 0 || depth >= closest)
                continue;
            closest = depth;
            hit = new(i, new(1 - u - v, u, v));
        }
        return hit;
    }
}

internal readonly record struct FitAnchor(SurfacePoint Fitted, SurfacePoint Source);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct AnchorConstraint(Vector3 Before, Vector3 Target);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ViewportMarker(int X, int Y, int Style);
