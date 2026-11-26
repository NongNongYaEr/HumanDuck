using System.Numerics;

namespace HumanDuck;

internal sealed class FusionBody
{
    private readonly record struct PointSpec(FusionBodyRegion Region, uint Position, string Label,
        Vector3 Reference, Vector3 Radius);
    private readonly record struct Handle(FusionBodyRegion Region, int Vertex, Vector3 Center, Vector3 Radius);
    internal readonly record struct PointOnBody(FusionBodyRegion Region, Point Position, int Vertex);

    // The installed 5.8 body's PCA metadata maps combined-lod0 landmarks to body_lod0_mesh.
    // Neck is the one region on the head prefix of the combined mesh. Radii are local falloffs in metres.
    private static readonly PointSpec[] Layout =
    [
        new(FusionBodyRegion.Pelvis, 21523, "骨盆", new(0,.87f,.12f), new(.19f,.16f,.23f)),
        new(FusionBodyRegion.SpineLower, 21511, "腰腹", new(0,1f,.12f), new(.24f,.16f,.23f)),
        new(FusionBodyRegion.SpineUpper, 21885, "胸部", new(0,1.14f,.12f), new(.24f,.17f,.23f)),
        new(FusionBodyRegion.Back, 3789, "背部", new(0,1.16f,-.085f), new(.25f,.19f,.18f)),
        new(FusionBodyRegion.Shoulders, 3, "肩背", new(0,1.29f,-.082f), new(.29f,.17f,.19f)),
        new(FusionBodyRegion.Neck, 17978, "颈部", new(0,1.33f,.039f), new(.12f,.13f,.14f)),
        new(FusionBodyRegion.UpperArmLeft, 22770, "左上臂", new(.22f,1.16f,.015f), new(.16f,.17f,.14f)),
        new(FusionBodyRegion.UpperArmRight, 15129, "右上臂", new(-.22f,1.16f,.015f), new(.16f,.17f,.14f)),
        new(FusionBodyRegion.ElbowLeft, 21795, "左肘", new(.287f,1.05f,-.045f), new(.115f,.12f,.13f)),
        new(FusionBodyRegion.ElbowRight, 14179, "右肘", new(-.287f,1.05f,-.045f), new(.115f,.12f,.13f)),
        new(FusionBodyRegion.ForearmLeft, 18570, "左前臂", new(.32f,1.02f,.06f), new(.14f,.13f,.13f)),
        new(FusionBodyRegion.ForearmRight, 10974, "右前臂", new(-.32f,1.02f,.06f), new(.14f,.13f,.13f)),
        new(FusionBodyRegion.HandLeft, 2282, "左手", new(.408f,.915f,.187f), new(.093f,.11f,.13f)),
        new(FusionBodyRegion.HandRight, 6874, "右手", new(-.413f,.915f,.186f), new(.093f,.11f,.13f)),
        new(FusionBodyRegion.ThighLeft, 17389, "左大腿", new(.095f,.612f,.108f), new(.145f,.24f,.18f)),
        new(FusionBodyRegion.ThighRight, 9793, "右大腿", new(-.095f,.612f,.108f), new(.145f,.24f,.18f)),
        new(FusionBodyRegion.KneeLeft, 17635, "左膝", new(.12f,.441f,.065f), new(.13f,.16f,.15f)),
        new(FusionBodyRegion.KneeRight, 10039, "右膝", new(-.12f,.441f,.065f), new(.13f,.16f,.15f)),
        new(FusionBodyRegion.CalfLeft, 17949, "左小腿", new(.14f,.237f,.034f), new(.13f,.205f,.15f)),
        new(FusionBodyRegion.CalfRight, 10351, "右小腿", new(-.14f,.237f,.034f), new(.13f,.205f,.15f)),
        new(FusionBodyRegion.FootLeft, 19234, "左脚", new(.136f,.056f,.077f), new(.13f,.12f,.19f)),
        new(FusionBodyRegion.FootRight, 11636, "右脚", new(-.136f,.056f,.077f), new(.13f,.12f,.19f)),
        new(FusionBodyRegion.Gluteus, 22756, "臀部", new(0,.892f,-.074f), new(.22f,.185f,.19f)),
        new(FusionBodyRegion.Groin, 77, "胯部", new(0,.813f,.11f), new(.16f,.15f,.19f)),
        new(FusionBodyRegion.WristLeft, 20992, "左腕", new(.41f,.941f,.127f), new(.084f,.093f,.115f)),
        new(FusionBodyRegion.WristRight, 13398, "右腕", new(-.41f,.941f,.127f), new(.084f,.093f,.115f))
    ];

    private readonly Handle[] handles;
    private Scene? projectedScene;
    private Camera projectedCamera;
    private Size projectedSize;
    private PointOnBody[] projectedPoints = [];

    internal static int Count => Layout.Length;
    internal bool UsesTemplateVertices { get; }

    internal FusionBody(Scene faceA, Scene faceB, Scene bodyA, Scene bodyB, DnaDocument head, DnaDocument body,
        bool headUsesTemplate, float collarA, float collarB, CancellationToken token)
    {
        const int neck = (int)FusionBodyRegion.Neck;
        var mapped = body.FusionSurfaceVertices(Layout.Where(point => point.Region != FusionBodyRegion.Neck)
            .Select(point => point.Position).ToArray());
        int[]? headNeck = headUsesTemplate ? head.FusionSurfaceVertices([Layout[neck].Position]) : null;
        float scale = Math.Clamp(((bodyA.Maximum.Y - bodyA.Minimum.Y) + (bodyB.Maximum.Y - bodyB.Minimum.Y)) / 2 / 1.35f, .55f, 1.6f);
        if (headNeck is { } exact &&
            MathF.Abs(faceA.Vertices[exact[0]].Position.Y - collarA) > .14f * scale)
            headNeck = null;
        UsesTemplateVertices = mapped is not null && headNeck is not null;
        var fallback = mapped is null || headNeck is null ? BodySurface(bodyA) : [];
        var used = new HashSet<int>(mapped ?? []);
        handles = new Handle[Layout.Length];
        int bodyIndex = 0;
        for (int i = 0; i < Layout.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = Layout[i];
            bool onHead = i == neck && headNeck is not null;
            int index = onHead ? headNeck![0] : i != neck && mapped is not null ? mapped[bodyIndex++] : Nearest(point);
            var center = onHead
                ? (faceA.Vertices[index].Position + faceB.Vertices[index].Position) / 2
                : (bodyA.Vertices[index].Position + bodyB.Vertices[index].Position) / 2;
            if (i == neck)
                center.Y = (collarA + collarB) / 2 - .084f * scale;
            handles[i] = new(point.Region, onHead ? index : faceA.Vertices.Length + index, center, point.Radius * scale);
        }

        int Nearest(PointSpec point)
        {
            var extent = bodyA.Maximum - bodyA.Minimum;
            var midpoint = (bodyA.Maximum + bodyA.Minimum) / 2;
            var target = new Vector3(midpoint.X + point.Reference.X * extent.X / .90f,
                bodyA.Minimum.Y + point.Reference.Y * extent.Y / 1.38f,
                midpoint.Z + (point.Reference.Z - .04f) * extent.Z / .32f);
            int best = -1;
            float distance = float.PositiveInfinity;
            foreach (int vertex in fallback)
            {
                float score = Vector3.DistanceSquared(bodyA.Vertices[vertex].Position, target);
                if (score < distance && !used.Contains(vertex))
                    (best, distance) = (vertex, score);
            }
            if (best < 0)
                throw new InvalidDataException("身体网格缺少可用于融合的表面点。");
            used.Add(best);
            return best;
        }
    }

    private static int[] BodySurface(Scene body)
    {
        var part = body.Parts.Single(part => part.Node == "body_lod0_mesh");
        return body.Indices.Skip(part.FirstIndex).Take(part.IndexCount).Distinct().Select(index => (int)index).ToArray();
    }

    internal FusionInfluence[] Influences(FusionRatios ratios)
    {
        if (ratios.BodyRegions == default)
            return [];
        var result = new List<FusionInfluence>();
        foreach (var handle in handles)
        {
            var mix = ratios.MixAt(handle.Region);
            if (mix != ratios.BodyMix)
                result.Add(new(handle.Center, Vector3.One / handle.Radius,
                    new Vector2(mix.Second - ratios.Body, mix.Third - ratios.ThirdBody) * .01f));
        }
        return [.. result];
    }

    internal IEnumerable<(FusionHandle Handle, FusionPaletteVolume Volume)> PaletteVolumes() =>
        handles.Select(handle => (new FusionHandle(handle.Region), new FusionPaletteVolume(handle.Center, Vector3.One / handle.Radius)));

    internal (Vector3 Center, Vector3 Radius) RegionGeometry(FusionBodyRegion region, Scene scene)
    {
        var handle = handles[(int)region];
        return (scene.Vertices[handle.Vertex].Position, handle.Radius);
    }

    internal PointOnBody[] Project(Scene scene, Camera camera, Size size)
    {
        if (ReferenceEquals(scene, projectedScene) && camera == projectedCamera && size == projectedSize)
            return projectedPoints;
        var points = new List<PointOnBody>(handles.Length);
        foreach (var handle in handles)
        {
            if ((uint)handle.Vertex >= (uint)scene.Vertices.Length)
                continue;
            var vertex = scene.Vertices[handle.Vertex];
            var towardCamera = camera.Eye - vertex.Position;
            if (Vector3.Dot(vertex.Normal, towardCamera) <= .05f * towardCamera.Length() ||
                camera.Project(vertex.Position, size) is not { } position)
                continue;
            points.Add(new(handle.Region, position, handle.Vertex));
        }
        projectedScene = scene;
        projectedCamera = camera;
        projectedSize = size;
        return projectedPoints = [.. points];
    }

    internal static bool CanSelect(PointOnBody point, Scene scene, Camera camera, Size size)
    {
        if (SurfacePoint.Pick(scene, camera, size, point.Position) is not { } hit)
            return true;
        var eye = camera.Eye;
        return Vector3.Distance(eye, hit.Position(scene)) >=
            Vector3.Distance(eye, scene.Vertices[point.Vertex].Position) - .012f;
    }

    internal static string Label(FusionBodyRegion region) => Layout[(int)region].Label;

    internal static FusionBodyRegion Mirror(FusionBodyRegion region) => region switch
    {
        FusionBodyRegion.UpperArmLeft => FusionBodyRegion.UpperArmRight, FusionBodyRegion.UpperArmRight => FusionBodyRegion.UpperArmLeft,
        FusionBodyRegion.ElbowLeft => FusionBodyRegion.ElbowRight, FusionBodyRegion.ElbowRight => FusionBodyRegion.ElbowLeft,
        FusionBodyRegion.ForearmLeft => FusionBodyRegion.ForearmRight, FusionBodyRegion.ForearmRight => FusionBodyRegion.ForearmLeft,
        FusionBodyRegion.HandLeft => FusionBodyRegion.HandRight, FusionBodyRegion.HandRight => FusionBodyRegion.HandLeft,
        FusionBodyRegion.ThighLeft => FusionBodyRegion.ThighRight, FusionBodyRegion.ThighRight => FusionBodyRegion.ThighLeft,
        FusionBodyRegion.KneeLeft => FusionBodyRegion.KneeRight, FusionBodyRegion.KneeRight => FusionBodyRegion.KneeLeft,
        FusionBodyRegion.CalfLeft => FusionBodyRegion.CalfRight, FusionBodyRegion.CalfRight => FusionBodyRegion.CalfLeft,
        FusionBodyRegion.FootLeft => FusionBodyRegion.FootRight, FusionBodyRegion.FootRight => FusionBodyRegion.FootLeft,
        FusionBodyRegion.WristLeft => FusionBodyRegion.WristRight, FusionBodyRegion.WristRight => FusionBodyRegion.WristLeft,
        _ => region
    };
}
