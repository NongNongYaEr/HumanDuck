using System.Numerics;

namespace HumanDuck;

internal static partial class WardrobeGeometry
{
    private sealed class Builder
    {
        internal List<Vertex> Vertices { get; } = [];
        internal List<uint> Indices { get; } = [];
        internal List<WardrobeWeights> Weights { get; } = [];

        internal int Add(Vector3 position, Vector3 normal, Vector3 color, WardrobeWeights skin)
        {
            int index = Vertices.Count;
            Vertices.Add(new(position, Unit(normal, Vector3.UnitY), Vector3.Clamp(color, Vector3.Zero, Vector3.One)));
            Weights.Add(skin);
            return index;
        }

        internal void Triangle(int a, int b, int c)
        {
            if (a == b || b == c || c == a)
                return;
            var first = Vertices[a];
            var second = Vertices[b];
            var third = Vertices[c];
            var cross = Vector3.Cross(second.Position - first.Position, third.Position - first.Position);
            if (cross.LengthSquared() < 1e-19f)
                return;
            if (Vector3.Dot(cross, first.Normal + second.Normal + third.Normal) < 0)
                (b, c) = (c, b);
            Indices.Add((uint)a);
            Indices.Add((uint)b);
            Indices.Add((uint)c);
        }

        internal WardrobePiece Finish(WardrobeSlot slot, string name, WardrobeJoint[] skeleton)
        {
            if (Indices.Count < 18)
                throw new InvalidDataException("服饰几何和当前中性角色的匹配点不足。");
            return new(slot, name, Vertices.ToArray(), Indices.ToArray(), Weights.ToArray(), skeleton);
        }
    }

    private readonly record struct Box(Vector3 Min, Vector3 Max)
    {
        internal Vector3 Center => (Min + Max) / 2;
        internal Vector3 Size => Max - Min;
    }

    private readonly record struct ClothPoint(Vertex Vertex, WardrobeWeights Weights, float Mask);
    private readonly record struct Arm(Vector3 Shoulder, Vector3 Elbow, Vector3 Wrist)
    {
        internal float Upper => Vector3.Distance(Shoulder, Elbow);
        internal float Lower => Vector3.Distance(Elbow, Wrist);

        internal float Along(Vector3 p)
        {
            var upper = Unit(Elbow - Shoulder, Vector3.UnitX);
            var lower = Unit(Wrist - Elbow, upper);
            return Vector3.Dot(p - Elbow, upper + lower) <= 0
                ? Vector3.Dot(p - Shoulder, upper)
                : Upper + Vector3.Dot(p - Elbow, lower);
        }
    }

    internal static WardrobePiece Build(WardrobeSlot slot, WardrobeChoice choice, Scene neutral, DnaDocument rig,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!float.IsFinite(choice.Fit) || choice.Fit is < -1 or > 1 ||
            !SurfaceValues.Colors(choice.Color))
            throw new InvalidDataException("服饰颜色或松紧参数超出范围。");
        string meshName = slot.UsesBody() ? "body_lod0_mesh" : "head_lod0_mesh";
        var part = neutral.Parts.FirstOrDefault(part => part.Node == meshName) ??
            throw new InvalidDataException(slot.UsesBody() ? "佩戴衣物需要中性身体 DNA。" : "佩戴头部配饰需要中性头部 DNA。");
        var skeleton = rig.ReadWardrobeSkeleton();
        if (skeleton.Length == 0)
            throw new InvalidDataException("DNA 缺少服饰绑定所需的骨骼。");

        if (slot == WardrobeSlot.Hair)
        {
            var surface = new WardrobeSurface(neutral, part, token);
            var reference = Hair(choice with { Style = choice.Local is null ? choice.Style : "sweep" },
                neutral, part, rig, skeleton, surface, token);
            return choice.Local is null ? reference : FitLocal(slot, choice, reference, neutral, surface, [], token);
        }

        var weights = rig.ReadWardrobeWeights();
        if (weights.Length != neutral.Vertices.Length)
            throw new InvalidDataException("中性皮肤与服饰绑定的顶点布局不一致。");
        var skinSurface = new WardrobeSurface(neutral, part, token);
        if (slot.IsFacialFiber())
            return FacialFibers(slot, choice, neutral, skeleton, weights, skinSurface, token);
        if (choice.Local is null)
            return BuildCloth(choice.Style);
        var garment = BuildCloth(slot == WardrobeSlot.Top ? "tee" : "shorts");
        return FitLocal(slot, choice, garment, neutral, skinSurface, weights, token, BuildCloth);

        WardrobePiece BuildCloth(string style) =>
            Cloth(slot, choice with { Style = style }, neutral, part, skeleton, weights, skinSurface, token);
    }

    private static WardrobePiece Cloth(WardrobeSlot slot, WardrobeChoice choice, Scene scene, MeshPart mesh,
        WardrobeJoint[] skeleton, WardrobeWeights[] weights, WardrobeSurface surface, CancellationToken token)
    {
        bool top = slot == WardrobeSlot.Top;
        string name = (slot, choice.Style) switch
        {
            (WardrobeSlot.Top, "tee") => "短袖 T 恤",
            (WardrobeSlot.Top, "tank") => "无袖背心",
            (WardrobeSlot.Top, "long-sleeve") => "长袖上衣",
            (WardrobeSlot.Bottom, "shorts") => "休闲短裤",
            (WardrobeSlot.Bottom, "pants") => "锥形长裤",
            _ => throw new InvalidDataException("当前衣橱不支持该服装款式。")
        };
        var pelvis = Point(skeleton, "pelvis");
        var neck = Point(skeleton, "neck_01");
        var leftArm = new Arm(Point(skeleton, "upperarm_l"), Point(skeleton, "lowerarm_l"), Point(skeleton, "hand_l"));
        var rightArm = new Arm(Point(skeleton, "upperarm_r"), Point(skeleton, "lowerarm_r"), Point(skeleton, "hand_r"));
        if (leftArm.Shoulder.X > rightArm.Shoulder.X)
            (leftArm, rightArm) = (rightArm, leftArm);
        float shoulder = (leftArm.Shoulder.Y + rightArm.Shoulder.Y) / 2;
        float torso = shoulder - pelvis.Y;
        float shoulderWidth = rightArm.Shoulder.X - leftArm.Shoulder.X;
        if (torso is < .13f or > .62f || shoulderWidth is < .13f or > .65f)
            throw new InvalidDataException("中性身体肩部或躯干尺度超出服装适配范围。");
        float hem = pelvis.Y - torso * (choice.Style == "long-sleeve" ? .13f : .095f);
        float waist = pelvis.Y + torso * .18f;
        float knee = (Point(skeleton, "calf_l").Y + Point(skeleton, "calf_r").Y) / 2;
        float ankle = (Point(skeleton, "foot_l").Y + Point(skeleton, "foot_r").Y) / 2;
        float cuffs = choice.Style == "pants" ? ankle + torso * .11f : Mix(knee, pelvis.Y, .23f);
        var inArm = ArmMembership(skeleton);
        var original = new int[scene.Vertices.Length];
        Array.Fill(original, -1);
        var byPosition = new Dictionary<Vector3, int>();
        var source = new List<ClothPoint>();
        int end = mesh.FirstIndex + mesh.IndexCount;
        for (int i = mesh.FirstIndex; i < end; i++)
        {
            if ((i & 2047) == 0)
                token.ThrowIfCancellationRequested();
            int index = (int)scene.Indices[i];
            if (original[index] >= 0)
                continue;
            var vertex = scene.Vertices[index];
            if (byPosition.TryGetValue(vertex.Position, out int welded))
            {
                var point = source[welded];
                source[welded] = point with { Vertex = point.Vertex with { Normal = point.Vertex.Normal + vertex.Normal } };
            }
            else
            {
                welded = source.Count;
                byPosition.Add(vertex.Position, welded);
                source.Add(new(vertex, weights[index], Mask(vertex.Position, ArmWeight(weights[index], inArm))));
            }
            original[index] = welded;
        }

        float chestBase = pelvis.Y + torso * .19f, chestTop = shoulder - torso * .035f;
        float bustY = (chestBase + chestTop) / 2, bustZ = float.NegativeInfinity;
        if (top)
        {
            foreach (var item in source)
            {
                var p = item.Vertex.Position;
                if (p.Y >= chestBase && p.Y <= chestTop && MathF.Abs(p.X - pelvis.X) < shoulderWidth * .43f && p.Z > bustZ)
                {
                    bustY = p.Y;
                    bustZ = p.Z;
                }
            }
        }

        var builder = new Builder();
        var existing = new Dictionary<(int A, int B), int>();
        Span<int> triangle = stackalloc int[3];
        Span<int> polygon = stackalloc int[4];
        for (int i = mesh.FirstIndex; i < end; i += 3)
        {
            if ((i & 2047) == 0)
                token.ThrowIfCancellationRequested();
            for (int j = 0; j < 3; j++)
                triangle[j] = original[scene.Indices[i + j]];
            int count = 0;
            for (int j = 0; j < 3; j++)
            {
                int a = triangle[j], b = triangle[(j + 1) % 3];
                bool inside = source[a].Mask >= 0, next = source[b].Mask >= 0;
                if (inside)
                    polygon[count++] = VertexAt(a, a);
                if (inside != next)
                    polygon[count++] = VertexAt(Math.Min(a, b), Math.Max(a, b));
            }
            for (int j = 1; j + 1 < count; j++)
                builder.Triangle(polygon[0], polygon[j], polygon[j + 1]);
        }
        var piece = builder.Finish(slot, name, skeleton);
        RebuildNormals(piece.Vertices, piece.Indices);
        return piece;

        float Mask(Vector3 p, float armWeight)
        {
            if (!top)
                return Math.Min(Math.Min(waist - p.Y, p.Y - cuffs), (.36f - armWeight) * .16f);
            float x = MathF.Abs(p.X - neck.X) / (shoulderWidth * .42f);
            float neckline = shoulder + torso * .16f - MathF.Sqrt(MathF.Max(0, 1 - x * x)) * torso *
                (choice.Style == "tank" ? .245f : .175f) * Smooth(neck.Z - .005f, neck.Z + .085f, p.Z);
            var arm = p.X < pelvis.X ? leftArm : rightArm;
            float sleeve = choice.Style switch
            {
                "tank" => -arm.Upper * .18f,
                "long-sleeve" => arm.Upper + arm.Lower * .88f,
                _ => arm.Upper * .43f
            };
            float body = Math.Min(p.Y - hem, ((choice.Style == "tank" ? .46f : .63f) - armWeight) * .16f);
            float armPart = Math.Min(sleeve - arm.Along(p), (armWeight - .30f) * .16f);
            return Math.Min(neckline - p.Y, Math.Max(body, armPart));
        }

        int VertexAt(int a, int b)
        {
            if (existing.TryGetValue((a, b), out int index))
                return index;
            var first = source[a];
            var second = source[b];
            float t = a == b ? 0 : Math.Clamp(first.Mask / (first.Mask - second.Mask), 0, 1);
            var p = Vector3.Lerp(first.Vertex.Position, second.Vertex.Position, t);
            var n = Unit(Vector3.Lerp(first.Vertex.Normal, second.Vertex.Normal, t), Vector3.UnitY);
            float mask = Mix(first.Mask, second.Mask, t);
            float edge = 1 - Smooth(.001f, .011f, mask);
            float ribs = MathF.Sin(p.Y * 105 + MathF.Sin(p.X * 39) * .6f);
            // Separate the shirt hem from the overlapping waistband even when
            // the two garments have opposite fit settings.
            float clearance = top ? .0094f + choice.Fit * .0022f : .0052f + choice.Fit * .0015f;
            float drape = Drape(p);
            var tint = choice.TrimColor is { } trim ? Vector3.Lerp(choice.Color, trim, edge) : choice.Color;
            var color = tint * (.94f + edge * .10f + ribs * .024f);
            var skin = a == b ? first.Weights : BlendWeights(first.Weights, second.Weights, default, new(1 - t, t, 0));
            var offset = n * clearance + Vector3.UnitZ * drape;
            var place = p + offset;
            if (DistanceFromSkin(place) < .0004f)
            {
                foreach (float fraction in ReducedClearances)
                {
                    var candidate = p + offset * fraction;
                    if (DistanceFromSkin(candidate) >= .0004f)
                    {
                        place = candidate;
                        break;
                    }
                }
            }
            index = builder.Add(place, n, color, skin);
            existing.Add((a, b), index);
            return index;
        }

        float Drape(Vector3 p)
        {
            if (!top || p.Y <= chestBase || p.Y >= chestTop || p.Z < pelvis.Z + .020f)
                return 0;
            float dy = p.Y - bustY;
            float envelope = bustZ - .63f * (MathF.Sqrt(dy * dy + .017f * .017f) - .017f);
            float coverage = Smooth(chestBase, chestBase + torso * .16f, p.Y) *
                (1 - Smooth(chestTop - torso * .11f, chestTop, p.Y)) *
                (1 - Smooth(shoulderWidth * .23f, shoulderWidth * .45f, MathF.Abs(p.X - pelvis.X))) *
                Smooth(pelvis.Z + .021f, pelvis.Z + .064f, p.Z);
            float lift = Math.Clamp(envelope - p.Z - .009f, 0, .040f);
            return lift * Smooth(0, .009f, lift) * coverage;
        }

        float DistanceFromSkin(Vector3 p)
        {
            var hit = surface.Closest(p);
            return Vector3.Dot(p - hit.Position, SurfaceNormal(scene, hit));
        }
    }

    private static readonly float[] ReducedClearances = [.76f, .55f, .37f, .22f, .12f];

    private static WardrobePiece FitLocal(WardrobeSlot slot, WardrobeChoice choice, WardrobePiece reference,
        Scene neutral, WardrobeSurface surface, WardrobeWeights[] weights, CancellationToken token,
        Func<string, WardrobePiece>? buildCloth = null)
    {
        var local = choice.Local!;
        if (!local.ValidShape || local.Indices.Any(index => index >= local.Vertices.Length))
            throw new InvalidDataException("本地服饰需要完整三角网格，最多 6 万个顶点和 8 万个三角形。");
        var source = Bounds(local.Vertices);
        var target = Bounds(reference.Vertices);
        if (source.Size.X <= 1e-5f || source.Size.Y <= 1e-5f || source.Size.Z <= 1e-5f)
            throw new InvalidDataException("本地服饰需要 Y 向上并具备三维尺寸。");
        bool aligned = AlreadyPlaced(slot, source, target, neutral);
        if (!aligned && buildCloth is not null)
            target = ClosestFitProfile(slot, source, target, buildCloth, token);
        float autoScale = MathF.Sqrt(target.Size.X * target.Size.Z / (source.Size.X * source.Size.Z));
        float scale = (aligned ? 1 : autoScale) * (1 + .04f * choice.Fit);
        var origin = source.Center;
        origin.Y = slot == WardrobeSlot.Hair ? source.Min.Y : source.Max.Y;
        var anchor = aligned ? origin : target.Center;
        if (!aligned)
            anchor.Y = slot == WardrobeSlot.Hair ? target.Min.Y : target.Max.Y;

        var vertices = new Vertex[local.Vertices.Length];
        var binding = new WardrobeWeights[vertices.Length];
        var offsets = new Vector3[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 511) == 0)
                token.ThrowIfCancellationRequested();
            var input = local.Vertices[i];
            var p = aligned && scale == 1 ? input.Position : anchor + (input.Position - origin) * scale;
            var hit = surface.Closest(p);
            var normal = SurfaceNormal(neutral, hit);
            float outside = Vector3.Dot(p - hit.Position, normal);
            if (slot != WardrobeSlot.Hair && (hit.DistanceSquared > .14f * .14f || outside < -.047f))
                throw new InvalidDataException("本地衣物离中性身体过远或陷入身体过深。请按角色的 A 姿势对齐再导入。");
            float clearance = slot == WardrobeSlot.Hair ? .0008f : .00045f;
            float adjustment = Math.Max(0, clearance - outside);
            if (hit.DistanceSquared < .055f * .055f || slot != WardrobeSlot.Hair)
                offsets[i] = normal * adjustment;
            vertices[i] = input with { Position = p, Color = input.Color * choice.Color };
            binding[i] = slot == WardrobeSlot.Hair ? reference.Weights[0] :
                BlendWeights(weights[hit.A], weights[hit.B], weights[hit.C], hit.Barycentric);
        }
        var indices = (uint[])local.Indices.Clone();
        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = (int)indices[i], b = (int)indices[i + 1], c = (int)indices[i + 2];
            var u = vertices[b].Position - vertices[a].Position;
            var v = vertices[c].Position - vertices[a].Position;
            var before = Vector3.Cross(u, v);
            var after = Vector3.Cross(u + offsets[b] - offsets[a], v + offsets[c] - offsets[a]);
            if (before.LengthSquared() > 1e-14f && Vector3.Dot(before, after) <= 0)
                throw new InvalidDataException("自动贴合会翻折本地服饰的三角形。请检查服饰尺寸、朝向和中性姿势。");
        }
        if (offsets.Any(offset => offset != Vector3.Zero))
        {
            for (int i = 0; i < vertices.Length; i++)
                vertices[i] = vertices[i] with { Position = vertices[i].Position + offsets[i] };
            RebuildNormals(vertices, indices);
        }
        return new(slot, local.Name, vertices, indices, binding, reference.Skeleton);
    }

    private static bool AlreadyPlaced(WardrobeSlot slot, Box source, Box target, Scene neutral)
    {
        if (slot == WardrobeSlot.Hair)
            return Vector3.Distance(source.Center, target.Center) < .055f &&
                source.Size.X / target.Size.X is > .65f and < 1.7f && source.Size.Y / target.Size.Y is > .55f and < 2;

        // A sleeve or trouser leg can change overall width/height without
        // changing the placement of the shoulders or waistband.
        var delta = Vector3.Abs(source.Center - target.Center);
        var margin = new Vector3(.060f, .048f, .070f);
        var lower = neutral.Minimum - margin;
        var upper = neutral.Maximum + margin;
        return delta.X < .055f && delta.Z < .075f && MathF.Abs(source.Max.Y - target.Max.Y) < .067f &&
            source.Size.X > target.Size.X * .55f && source.Size.Y > target.Size.Y * .45f &&
            source.Min.X >= lower.X && source.Min.Y >= lower.Y && source.Min.Z >= lower.Z &&
            source.Max.X <= upper.X && source.Max.Y <= upper.Y && source.Max.Z <= upper.Z;
    }

    private static Box ClosestFitProfile(WardrobeSlot slot, Box source, Box initial,
        Func<string, WardrobePiece> buildCloth, CancellationToken token)
    {
        string[] styles = slot == WardrobeSlot.Top ? ["tank", "long-sleeve"] : ["pants"];
        var best = initial;
        float distance = ProportionDistance(initial);
        foreach (var style in styles)
        {
            token.ThrowIfCancellationRequested();
            var candidate = Bounds(buildCloth(style).Vertices);
            float next = ProportionDistance(candidate);
            if (next < distance)
            {
                distance = next;
                best = candidate;
            }
        }
        return best;

        float ProportionDistance(Box profile)
        {
            var src = source.Size / source.Size.X;
            var dst = profile.Size / profile.Size.X;
            return MathF.Abs(MathF.Log(src.Y / dst.Y)) + .70f * MathF.Abs(MathF.Log(src.Z / dst.Z));
        }
    }

    private static Vector3 SurfaceNormal(Scene scene, WardrobeSurface.Hit hit)
    {
        var weights = hit.Barycentric;
        return Unit(scene.Vertices[hit.A].Normal * weights.X + scene.Vertices[hit.B].Normal * weights.Y +
            scene.Vertices[hit.C].Normal * weights.Z, Vector3.UnitY);
    }

    private static void RebuildNormals(Vertex[] vertices, uint[] indices)
    {
        var normals = new Vector3[vertices.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
            var n = Vector3.Cross(vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position);
            normals[a] += n;
            normals[b] += n;
            normals[c] += n;
        }
        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = vertices[i] with { Normal = Unit(normals[i], vertices[i].Normal) };
    }

    private static bool[] ArmMembership(WardrobeJoint[] skeleton)
    {
        var left = FindJoint(skeleton, "upperarm_l");
        var right = FindJoint(skeleton, "upperarm_r");
        var result = new bool[skeleton.Length];
        for (int i = 0; i < skeleton.Length; i++)
        {
            int j = i;
            while (j >= 0 && j != left && j != right)
                j = skeleton[j].Parent;
            result[i] = j >= 0;
        }
        return result;
    }

    private static float ArmWeight(WardrobeWeights weights, bool[] inArm)
    {
        float total = 0;
        for (int i = 0; i < 8; i++)
            if (weights.Weight(i) > 0 && inArm[weights.Joint(i)])
                total += weights.Weight(i);
        return total;
    }

    private static WardrobeWeights BlendWeights(WardrobeWeights a, WardrobeWeights b, WardrobeWeights c, Vector3 blend)
    {
        Span<WardrobeWeights> input = stackalloc WardrobeWeights[3] { a, b, c };
        Span<ushort> ids = stackalloc ushort[24];
        Span<float> values = stackalloc float[24];
        int count = 0;
        for (int source = 0; source < 3; source++)
        {
            for (int j = 0; j < 8; j++)
            {
                float weight = input[source].Weight(j) * blend[source];
                if (weight <= 0)
                    continue;
                ushort id = input[source].Joint(j);
                int i = ids[..count].IndexOf(id);
                if (i < 0)
                {
                    ids[count] = id;
                    values[count++] = weight;
                }
                else
                    values[i] += weight;
            }
        }
        float total = 0;
        int kept = Math.Min(count, 8);
        for (int i = 0; i < kept; i++)
        {
            int best = i;
            for (int j = i + 1; j < count; j++)
                if (values[j] > values[best] || (values[j] == values[best] && ids[j] < ids[best]))
                    best = j;
            (ids[i], ids[best]) = (ids[best], ids[i]);
            (values[i], values[best]) = (values[best], values[i]);
            total += values[i];
        }
        var result = new WardrobeWeights();
        for (int i = 0; i < kept; i++)
            result.Set(i, ids[i], values[i] / total);
        return result;
    }

    private static Box Bounds(Vertex[] vertices)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var vertex in vertices)
        {
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }
        return new(min, max);
    }

    private static int FindJoint(WardrobeJoint[] skeleton, string name)
    {
        int index = Array.FindIndex(skeleton, joint => joint.Name == name);
        return index >= 0 ? index : throw new InvalidDataException($"服饰绑定需要 {name} 骨骼。");
    }

    private static Vector3 Point(WardrobeJoint[] skeleton, string name)
    {
        var m = skeleton[FindJoint(skeleton, name)].NeutralWorld;
        return new(m[12], m[13], m[14]);
    }

    private static Vector3 Unit(Vector3 value, Vector3 fallback) =>
        value.LengthSquared() > 1e-12f ? Vector3.Normalize(value) : fallback;

    private static float Mix(float a, float b, float t) => a + (b - a) * t;

    private static float Smooth(float from, float to, float value)
    {
        float t = Math.Clamp((value - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
