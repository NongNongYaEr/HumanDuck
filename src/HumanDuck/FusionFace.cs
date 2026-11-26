using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum FusionRegion
{
    Nose, Mouth, Chin, EarLeft, EarRight, EyeLeft, EyeRight, CheekLeft, CheekRight, SkullBack,
    SkullSideLeft, SkullSideRight, ForeheadLeft, ForeheadRight, Forehead, CheekboneLeft,
    CheekboneRight, JawLeft, JawRight, Jaw, SkullTop
}

internal readonly record struct FusionPair(int? Left, int? Right);

internal readonly record struct FusionFaceWeights(int? Forehead, int? Eyes, int? Nose, int? Mouth, int? Cheeks, int? Chin,
    FusionPair Eye = default, FusionPair Cheek = default, FusionPair Ear = default,
    FusionPair SkullSide = default, FusionPair BrowSide = default, FusionPair Cheekbone = default,
    FusionPair JawSide = default, int? SkullBack = null, int? SkullTop = null, int? Jaw = null)
{
    // Older library records store the two eyes and cheeks as one value per pair.
    internal int? LegacyAt(FusionRegion region) => region switch
    {
        FusionRegion.EyeLeft or FusionRegion.EyeRight => Eyes,
        FusionRegion.CheekLeft or FusionRegion.CheekRight => Cheeks,
        _ => null
    };

    internal int? At(FusionRegion region) => region switch
    {
        FusionRegion.Forehead => Forehead, FusionRegion.Nose => Nose, FusionRegion.Mouth => Mouth, FusionRegion.Chin => Chin,
        FusionRegion.EyeLeft => Eye.Left ?? Eyes, FusionRegion.EyeRight => Eye.Right ?? Eyes,
        FusionRegion.CheekLeft => Cheek.Left ?? Cheeks, FusionRegion.CheekRight => Cheek.Right ?? Cheeks,
        FusionRegion.EarLeft => Ear.Left, FusionRegion.EarRight => Ear.Right,
        FusionRegion.SkullSideLeft => SkullSide.Left, FusionRegion.SkullSideRight => SkullSide.Right,
        FusionRegion.ForeheadLeft => BrowSide.Left, FusionRegion.ForeheadRight => BrowSide.Right,
        FusionRegion.CheekboneLeft => Cheekbone.Left, FusionRegion.CheekboneRight => Cheekbone.Right,
        FusionRegion.JawLeft => JawSide.Left, FusionRegion.JawRight => JawSide.Right,
        FusionRegion.SkullBack => SkullBack, FusionRegion.SkullTop => SkullTop, FusionRegion.Jaw => Jaw,
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    internal FusionFaceWeights Set(FusionRegion region, int? value) => region switch
    {
        FusionRegion.Forehead => this with { Forehead = value },
        FusionRegion.Nose => this with { Nose = value },
        FusionRegion.Mouth => this with { Mouth = value },
        FusionRegion.Chin => this with { Chin = value },
        FusionRegion.EyeLeft => this with { Eye = Eye with { Left = value } },
        FusionRegion.EyeRight => this with { Eye = Eye with { Right = value } },
        FusionRegion.CheekLeft => this with { Cheek = Cheek with { Left = value } },
        FusionRegion.CheekRight => this with { Cheek = Cheek with { Right = value } },
        FusionRegion.EarLeft => this with { Ear = Ear with { Left = value } },
        FusionRegion.EarRight => this with { Ear = Ear with { Right = value } },
        FusionRegion.SkullSideLeft => this with { SkullSide = SkullSide with { Left = value } },
        FusionRegion.SkullSideRight => this with { SkullSide = SkullSide with { Right = value } },
        FusionRegion.ForeheadLeft => this with { BrowSide = BrowSide with { Left = value } },
        FusionRegion.ForeheadRight => this with { BrowSide = BrowSide with { Right = value } },
        FusionRegion.CheekboneLeft => this with { Cheekbone = Cheekbone with { Left = value } },
        FusionRegion.CheekboneRight => this with { Cheekbone = Cheekbone with { Right = value } },
        FusionRegion.JawLeft => this with { JawSide = JawSide with { Left = value } },
        FusionRegion.JawRight => this with { JawSide = JawSide with { Right = value } },
        FusionRegion.SkullBack => this with { SkullBack = value },
        FusionRegion.SkullTop => this with { SkullTop = value },
        FusionRegion.Jaw => this with { Jaw = value },
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionInfluence(Vector3 Center, Vector3 InverseRadius, Vector2 Delta)
{
    internal static Vector2 Offset(Vector3 position, FusionInfluence[] regions)
    {
        Vector2 delta = Vector2.Zero;
        float total = 0;
        foreach (var region in regions)
        {
            var offset = (position - region.Center) * region.InverseRadius;
            float weight = Math.Max(0, 1 - offset.LengthSquared());
            weight *= weight;
            delta += weight * region.Delta;
            total += weight;
        }
        return delta / Math.Max(1, total);
    }
}

internal sealed class FusionFace
{
    private sealed record Handle(FusionRegion Region, int Vertex, Vector3 Center, Vector3 InverseRadius);
    internal readonly record struct PointOnFace(FusionRegion Region, Point Position, int Vertex);
    // MetaHuman 5.8 Blend gizmos are indexed in the neutral head's DNA position order.
    // Radii are HumanDuck's local falloff, in units of the neutral eye separation.
    private static readonly (FusionRegion Region, uint Position, Vector3 Radius)[] Layout =
    [
        (FusionRegion.Nose, 2931, new(.48f, .50f, .61f)),
        (FusionRegion.Mouth, 2907, new(.77f, .47f, .83f)),
        (FusionRegion.Chin, 2974, new(.68f, .47f, .67f)),
        (FusionRegion.EarLeft, 8390, new(.40f, .65f, .52f)),
        (FusionRegion.EarRight, 14368, new(.40f, .65f, .52f)),
        (FusionRegion.EyeLeft, 9293, new(.51f, .46f, .93f)),
        (FusionRegion.EyeRight, 15276, new(.51f, .46f, .93f)),
        (FusionRegion.CheekLeft, 5363, new(.53f, .52f, .67f)),
        (FusionRegion.CheekRight, 2292, new(.53f, .52f, .67f)),
        (FusionRegion.SkullBack, 6004, new(1.08f, .97f, .68f)),
        (FusionRegion.SkullSideLeft, 23228, new(.60f, .82f, .86f)),
        (FusionRegion.SkullSideRight, 20215, new(.60f, .82f, .86f)),
        (FusionRegion.ForeheadLeft, 10070, new(.54f, .56f, .61f)),
        (FusionRegion.ForeheadRight, 16068, new(.54f, .56f, .61f)),
        (FusionRegion.Forehead, 2951, new(.83f, .57f, .65f)),
        (FusionRegion.CheekboneLeft, 23071, new(.45f, .47f, .71f)),
        (FusionRegion.CheekboneRight, 20058, new(.45f, .47f, .71f)),
        (FusionRegion.JawLeft, 10481, new(.49f, .55f, .70f)),
        (FusionRegion.JawRight, 16486, new(.49f, .55f, .70f)),
        (FusionRegion.Jaw, 17039, new(.81f, .48f, .78f)),
        (FusionRegion.SkullTop, 2960, new(1.04f, .67f, .91f))
    ];

    internal static Vector3 AuthoredHeadAnchor(FusionRegion region, Vector3[] positions) =>
        positions[Layout.First(handle => handle.Region == region).Position];

    // UE 5.8.4 Face/IdentityTemplate/landmarks_config.json in ordinal landmark name order.
    // Sculpt landmarks and Blend gizmos address the same DNA position space independently.
    private static readonly uint[] DefaultSculptPositions =
    [
        2168, 2268, 2298, 2471, 2879, 2909, 2935, 2949, 2982, 50,
        2049, 596, 2988, 3022, 3027, 3033, 3121, 3667, 3891, 4019,
        4050, 4384, 820, 5111, 5117, 5118, 5120, 5239, 5339, 5369,
        5542, 6099, 6135, 948, 6405, 7518, 7547, 7636, 8020, 8143,
        9819, 9921, 10731, 10985, 979, 11424, 11754, 12040, 12074, 12352,
        12691, 13500, 13529, 13612, 14000, 1313, 14121, 15811, 15919, 16044,
        16642, 16739, 16958, 17004, 17088, 17148, 2040, 17468, 17810, 19098,
        19575, 20038, 20238, 22111, 22588, 23051, 23251, 2046, 2047
    ];
    // Only the mirror partners of the default landmarks, indexed into DefaultSculptPositions.
    private static readonly byte[] DefaultSculptMirror =
    [
        27, 28, 29, 30, 4, 5, 6, 7, 8, 16, 26, 17, 12, 13, 14, 15,
        9, 11, 22, 33, 44, 55, 18, 66, 77, 78, 10, 0, 1, 2, 3, 47,
        48, 19, 49, 51, 52, 53, 54, 56, 57, 58, 61, 63, 20, 67, 68, 31,
        32, 34, 50, 35, 36, 37, 38, 21, 39, 40, 41, 59, 60, 42, 62, 43,
        64, 65, 23, 45, 46, 73, 74, 75, 76, 69, 70, 71, 72, 24, 25
    ];
    private readonly Handle[] handles;
    private readonly int[]? sculptVertices;
    private Scene? projectedScene;
    private Camera projectedCamera;
    private Size projectedSize;
    private PointOnFace[] projectedPoints = [];
    internal bool UsesTemplateVertices { get; }
    internal static int Count => Layout.Length;

    internal FusionFace(Scene face, DnaDocument head) : this(face, face, head, head) =>
        sculptVertices = ReadDefaultSculptVertices(head);

    internal IEnumerable<int> HeadSculptVertices() => sculptVertices ?? handles.Select(handle => handle.Vertex);

    internal int? MirrorHeadSculptVertex(int vertex)
    {
        if (sculptVertices is null)
            return null;
        int index = Array.IndexOf(sculptVertices, vertex);
        return index >= 0 ? sculptVertices[DefaultSculptMirror[index]] : null;
    }

    private static int[]? ReadDefaultSculptVertices(DnaDocument head)
    {
        try
        {
            var mesh = head.ReadMeasurementMesh();
            var topology = new BodyDnaTopology(mesh.Positions.Length, checked((int)mesh.PolygonCount), mesh.TopologySignature);
            if (topology != BodyMeasurementAtlas.HeadTopology)
                return null;

            // The native surface mapping accepts at most 64 raw position IDs per query.
            var first = head.FusionSurfaceVertices(DefaultSculptPositions[..64]);
            var rest = head.FusionSurfaceVertices(DefaultSculptPositions[64..]);
            return first is not null && rest is not null ? [.. first, .. rest] : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal (Vector3 Center, Vector3 Radius) RegionGeometry(FusionRegion region, Scene face)
    {
        var handle = handles[(int)region];
        return (face.Vertices[handle.Vertex].Position, Vector3.One / handle.InverseRadius);
    }

    internal FusionFace(Scene first, Scene second, DnaDocument headA, DnaDocument headB)
    {
        var a = headA.FusionLandmarks();
        var b = headB.FusionLandmarks();
        float scale = Math.Clamp((Vector3.Distance(a[1], a[2]) + Vector3.Distance(b[1], b[2])) / 2, .036f, .1f);
        var mapped = headA.FusionSurfaceVertices(Layout.Select(item => item.Position).ToArray());
        UsesTemplateVertices = mapped is not null && MatchesTemplate(first, mapped, a, scale);
        var vertices = UsesTemplateVertices ? mapped! : LocateLegacyVertices(first, a);
        handles = new Handle[Layout.Length];
        for (int i = 0; i < handles.Length; i++)
        {
            var (region, _, radius) = Layout[i];
            int vertex = vertices[i];
            var center = (first.Vertices[vertex].Position + second.Vertices[vertex].Position) / 2;
            if (region == FusionRegion.Nose)
                center = (center + (a[3] + b[3]) / 2) / 2;
            handles[i] = new(region, vertex, center, Vector3.One / (radius * scale));
        }
    }

    private static bool MatchesTemplate(Scene scene, int[] vertices, Vector3[] features, float scale)
    {
        bool Near(FusionRegion region, int feature, float distance) =>
            Vector3.Distance(scene.Vertices[vertices[(int)region]].Position, features[feature]) < distance * scale;
        return Near(FusionRegion.Nose, 3, .60f) && Near(FusionRegion.Mouth, 4, .62f) &&
            Near(FusionRegion.Chin, 7, .71f) && Near(FusionRegion.EyeLeft, 1, .72f) && Near(FusionRegion.EyeRight, 2, .72f);
    }

    private static int[] LocateLegacyVertices(Scene first, Vector3[] joints)
    {
        var skin = first.Parts.Single(part => part.Node.Equals("head_lod0_mesh", StringComparison.OrdinalIgnoreCase));
        var indices = first.Indices.AsSpan(skin.FirstIndex, skin.IndexCount);
        var lo = new Vector3(float.PositiveInfinity);
        var hi = new Vector3(float.NegativeInfinity);
        foreach (int index in indices)
        {
            lo = Vector3.Min(lo, first.Vertices[index].Position);
            hi = Vector3.Max(hi, first.Vertices[index].Position);
        }
        Vector3 Bounds(float x, float y, float z) => lo + (hi - lo) * new Vector3(x, y, z);
        bool leftIsPositive = joints[1].X > joints[2].X;
        float Side(bool left, float outer) => left == leftIsPositive ? outer : 1 - outer;
        Vector3[] targets =
        [
            joints[3], joints[4], joints[7],
            Bounds(Side(true, .96f), .66f, .48f), Bounds(Side(false, .96f), .66f, .48f),
            joints[1], joints[2], joints[5], joints[6], Bounds(.5f, .78f, .02f),
            Bounds(Side(true, .91f), .87f, .42f), Bounds(Side(false, .91f), .87f, .42f),
            Bounds(Side(true, .68f), .86f, .82f), Bounds(Side(false, .68f), .86f, .82f), joints[0],
            Bounds(Side(true, .83f), .67f, .73f), Bounds(Side(false, .83f), .67f, .73f),
            Bounds(Side(true, .78f), .50f, .54f), Bounds(Side(false, .78f), .50f, .54f),
            Bounds(.5f, .42f, .70f), Bounds(.5f, .995f, .46f)
        ];
        var vertices = new int[Layout.Length];
        var used = new HashSet<int>();
        for (int i = 0; i < vertices.Length; i++)
        {
            int best = -1;
            float distance = float.PositiveInfinity;
            foreach (int vertex in indices)
            {
                var v = first.Vertices[vertex];
                var offset = v.Position - targets[i];
                float score = offset.LengthSquared();
                if (score < distance && !used.Contains(vertex))
                {
                    best = vertex;
                    distance = score;
                }
            }
            if (best < 0)
                throw new InvalidDataException("无法在模板头部表面定位融合点。");
            vertices[i] = best;
            used.Add(best);
        }
        return vertices;
    }

    internal FusionInfluence[] Influences(FusionRatios ratios)
    {
        var influences = new List<FusionInfluence>(handles.Length);
        foreach (var handle in handles)
        {
            var mix = ratios.MixAt(handle.Region);
            if (mix != ratios.FaceMix)
                influences.Add(new(handle.Center, handle.InverseRadius,
                    new Vector2(mix.Second - ratios.Face, mix.Third - ratios.ThirdFace) * .01f));
        }
        return influences.ToArray();
    }

    internal IEnumerable<(FusionHandle Handle, FusionPaletteVolume Volume)> PaletteVolumes() =>
        handles.Select(handle => (new FusionHandle(handle.Region), new FusionPaletteVolume(handle.Center, handle.InverseRadius)));

    internal PointOnFace[] Project(Scene scene, Camera camera, Size size)
    {
        if (ReferenceEquals(scene, projectedScene) && camera == projectedCamera && size == projectedSize)
            return projectedPoints;
        var projected = new List<PointOnFace>(handles.Length);
        var eye = camera.Eye;
        foreach (var handle in handles)
        {
            if ((uint)handle.Vertex >= (uint)scene.Vertices.Length)
                continue;
            var v = scene.Vertices[handle.Vertex];
            var toCamera = eye - v.Position;
            if (Vector3.Dot(v.Normal, toCamera) <= .05f * toCamera.Length() || camera.Project(v.Position, size) is not { } p)
                continue;
            var point = new PointOnFace(handle.Region, p, handle.Vertex);
            if (handle.Region is not (FusionRegion.Jaw or FusionRegion.EarLeft or FusionRegion.EarRight) ||
                CanSelect(point, scene, camera, size))
                projected.Add(point);
        }
        projectedScene = scene;
        projectedCamera = camera;
        projectedSize = size;
        return projectedPoints = projected.ToArray();
    }

    internal static bool CanSelect(PointOnFace point, Scene scene, Camera camera, Size size)
    {
        if (SurfacePoint.Pick(scene, camera, size, point.Position) is not { } hit)
            return true;
        var eye = camera.Eye;
        float targetDistance = Vector3.Distance(eye, scene.Vertices[point.Vertex].Position);
        return Vector3.Distance(eye, hit.Position(scene)) >= targetDistance - .006f;
    }

    internal static FusionRegion Mirror(FusionRegion region) => region switch
    {
        FusionRegion.EarLeft => FusionRegion.EarRight, FusionRegion.EarRight => FusionRegion.EarLeft,
        FusionRegion.EyeLeft => FusionRegion.EyeRight, FusionRegion.EyeRight => FusionRegion.EyeLeft,
        FusionRegion.CheekLeft => FusionRegion.CheekRight, FusionRegion.CheekRight => FusionRegion.CheekLeft,
        FusionRegion.SkullSideLeft => FusionRegion.SkullSideRight, FusionRegion.SkullSideRight => FusionRegion.SkullSideLeft,
        FusionRegion.ForeheadLeft => FusionRegion.ForeheadRight, FusionRegion.ForeheadRight => FusionRegion.ForeheadLeft,
        FusionRegion.CheekboneLeft => FusionRegion.CheekboneRight, FusionRegion.CheekboneRight => FusionRegion.CheekboneLeft,
        FusionRegion.JawLeft => FusionRegion.JawRight, FusionRegion.JawRight => FusionRegion.JawLeft,
        _ => region
    };

    internal static string Name(FusionRegion region) => region switch
    {
        FusionRegion.Nose => "鼻部", FusionRegion.Mouth => "嘴部", FusionRegion.Chin => "下巴",
        FusionRegion.EarLeft => "左耳", FusionRegion.EarRight => "右耳",
        FusionRegion.EyeLeft => "左眼", FusionRegion.EyeRight => "右眼",
        FusionRegion.CheekLeft => "左脸颊", FusionRegion.CheekRight => "右脸颊",
        FusionRegion.SkullBack => "后脑", FusionRegion.SkullTop => "头顶",
        FusionRegion.SkullSideLeft => "左侧颅骨", FusionRegion.SkullSideRight => "右侧颅骨",
        FusionRegion.Forehead => "额头中部", FusionRegion.ForeheadLeft => "左额", FusionRegion.ForeheadRight => "右额",
        FusionRegion.CheekboneLeft => "左颧骨", FusionRegion.CheekboneRight => "右颧骨",
        FusionRegion.JawLeft => "左下颌", FusionRegion.JawRight => "右下颌", _ => "下颌根部"
    };
}
