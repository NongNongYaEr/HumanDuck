using System.Numerics;

namespace HumanDuck;

internal sealed class SculptEyeGlobe
{
    private readonly Scene scene;
    private readonly WardrobeSurface surface;

    internal SculptEyeGlobe(Scene scene, MeshPart part, CancellationToken token)
    {
        this.scene = scene;
        surface = new(scene, part, token);
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (uint index in scene.Indices.AsSpan(part.FirstIndex, part.IndexCount))
        {
            var point = scene.Vertices[index].Position;
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        Center = (min + max) / 2;
    }

    internal Vector3 Center { get; }

    internal float SignedDistance(Vector3 point)
    {
        var hit = surface.Closest(point);
        var a = scene.Vertices[hit.A].Position;
        var normal = Vector3.Cross(scene.Vertices[hit.B].Position - a, scene.Vertices[hit.C].Position - a);
        return MathF.CopySign(MathF.Sqrt(hit.DistanceSquared),
            Vector3.Dot(normal, hit.Position - Center) * Vector3.Dot(normal, point - hit.Position));
    }
}
