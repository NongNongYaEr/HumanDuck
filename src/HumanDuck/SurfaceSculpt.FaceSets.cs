using System.Numerics;

namespace HumanDuck;

internal enum SculptFaceSet
{
    Head, Forehead, Eyelids, Nose, Cheeks, Ears, Jaw, SkullBack, UpperLip, LowerLip, MouthCorner, InnerMouth, Neck,
    Body, Torso, Pelvis, Shoulders, UpperArms, Forearms, Hands, Thighs, Calves, Feet
}

internal enum SculptMaskOperation { Clear, Invert, Grow, Shrink, Smooth, Sharpen, FromFaceSet }

internal sealed partial class SurfaceSculpt
{
    private SculptFaceSet[]? sculptFaceSets;
    private SurfaceIndex? sculptRestSymmetry;
    private Dictionary<(int, int, int), int>? sculptRenderTriangles;
    private sealed record TriangleSelection(bool[] Triangles, bool[] Vertices);
    private volatile TriangleSelection? sculptSelection;
    private bool[]? visibleSculptTriangles => sculptSelection?.Triangles;
    private bool[]? visibleSculptVertices => sculptSelection?.Vertices;
    private static readonly bool[] HiddenSculptRegion = [];
    private static readonly TriangleSelection HiddenSelection = new(HiddenSculptRegion, HiddenSculptRegion);
    internal bool[]? SculptTriangleVisibility => visibleSculptTriangles;
    internal int SculptPreviewVertexCount => neutral.Vertices.Length;

    internal bool ConfigureSculptVisibility(SculptFaceSet? only, IReadOnlySet<SculptFaceSet> hidden, bool hideRegion)
    {
        if (hideRegion)
        {
            sculptSelection = HiddenSelection;
            return false;
        }
        if (only is null && hidden.Count == 0)
        {
            sculptSelection = null;
            return true;
        }
        var groups = GetSculptFaceSets();
        var triangles = new bool[groups.Length];
        var vertices = new bool[positions.Length];
        bool any = false, all = true;
        for (int triangle = 0; triangle < triangles.Length; triangle++)
        {
            var group = groups[triangle];
            bool visible = (only is null || group == only.Value) && !hidden.Contains(group);
            triangles[triangle] = visible;
            all &= visible;
            if (!visible)
                continue;
            any = true;
            foreach (int vertex in basis.Triangles.AsSpan(triangle * 3, 3))
                vertices[vertex] = true;
        }
        sculptSelection = all ? null : new(triangles, vertices);
        return any;
    }

    internal bool IsSculptVertexVisible(int vertex)
    {
        var visible = visibleSculptVertices;
        return visible is null || visible.Length > 0 && visible[vertex];
    }

    internal bool InSculptFaceSet(int vertex, int triangle)
    {
        var groups = GetSculptFaceSets();
        var group = groups[triangle];
        foreach (int adjacent in incident[vertex])
            if (groups[adjacent / 3] == group)
                return true;
        return false;
    }

    private bool SameSculptFaceSet(int first, int second)
    {
        var groups = GetSculptFaceSets();
        return groups[first] == groups[second];
    }

    private bool IsInSculptStrokeScope(Stroke active, int vertex) => IsSculptVertexVisible(vertex) &&
        (!active.Settings.FaceSetOnly || active.FaceSetTriangle < 0 || InSculptFaceSet(vertex, active.FaceSetTriangle) ||
            active.MirrorFaceSetTriangle >= 0 && InSculptFaceSet(vertex, active.MirrorFaceSetTriangle));

    internal bool TryPickFaceSet(Camera camera, Size size, Point pixel, out SculptFaceSet group)
    {
        group = default;
        if (!TryPickSurface(camera, size, new(pixel.X, pixel.Y), out var pick))
            return false;
        group = GetSculptFaceSets()[pick.Triangle];
        return true;
    }

    internal IEnumerable<SculptFaceSet> SculptFaceSets() => GetSculptFaceSets().Distinct().Order();

    internal bool TrySculptVisibleBounds(out Vector3 minimum, out Vector3 maximum)
    {
        minimum = new(float.PositiveInfinity);
        maximum = new(float.NegativeInfinity);
        if (visibleSculptVertices == HiddenSculptRegion)
            return false;
        for (int vertex = 0; vertex < positions.Length; vertex++)
        {
            if (!IsSculptVertexVisible(vertex))
                continue;
            minimum = Vector3.Min(minimum, positions[vertex]);
            maximum = Vector3.Max(maximum, positions[vertex]);
        }
        return float.IsFinite(minimum.X);
    }

    // A posed assembly can reorder parts or replace the containing index array while keeping this skin intact.
    private sealed record FilteredSkinPart(ReadOnlyMemory<uint> Source, uint VertexStart, bool[] Selection, uint[] Result);
    private volatile FilteredSkinPart? lastFilteredSkin;

    internal uint[] FilterPreviewTriangles(ReadOnlyMemory<uint> source, uint vertexStart, bool[] visibility)
    {
        var last = lastFilteredSkin;
        if (last is not null && last.Selection == visibility && last.VertexStart == vertexStart &&
            (source.Equals(last.Source) || source.Span.SequenceEqual(last.Source.Span)))
            return last.Result;

        var scratch = System.Buffers.ArrayPool<uint>.Shared.Rent(source.Length);
        try
        {
            int written = 0;
            var indices = source.Span;
            for (int i = 0; i < indices.Length; i += 3)
            {
                uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
                if (!IsSculptPreviewTriangleVisible(a - vertexStart, b - vertexStart, c - vertexStart, visibility))
                    continue;
                scratch[written++] = a;
                scratch[written++] = b;
                scratch[written++] = c;
            }
            var result = scratch.AsSpan(0, written).ToArray();
            lastFilteredSkin = new(source, vertexStart, visibility, result);
            return result;
        }
        finally { System.Buffers.ArrayPool<uint>.Shared.Return(scratch); }
    }

    internal bool IsSculptPreviewTriangleVisible(uint a, uint b, uint c, bool[]? visibility)
    {
        if (visibility is null)
            return true;
        if (visibility.Length == 0)
            return false;
        int first = RenderToRaw(a);
        var selected = sculptSelection;
        if (first < 0 || selected?.Triangles == visibility && !selected.Vertices[first])
            return false;
        int second = RenderToRaw(b), third = RenderToRaw(c);
        if (second < 0 || third < 0)
            return false;
        if (first != second && second != third && third != first && incident[first].Length <= 32)
        {
            // Mesh adjacency is already in basis order, so duplicates use the same first face as the dictionary.
            // Highly connected or degenerate corners fall back to indexed lookup.
            foreach (int index in incident[first])
            {
                int x = basis.Triangles[index], y = basis.Triangles[index + 1], z = basis.Triangles[index + 2];
                if (x == first) x = z;
                else if (y == first) y = z;
                if (x == second && y == third || x == third && y == second)
                    return visibility[index / 3];
            }
            return false;
        }
        if (sculptRenderTriangles is null)
        {
            var lookup = new Dictionary<(int, int, int), int>();
            for (int i = 0; i < basis.Triangles.Length; i += 3)
                lookup.TryAdd(SculptTriangleKey(basis.Triangles[i], basis.Triangles[i + 1], basis.Triangles[i + 2]), i / 3);
            sculptRenderTriangles = lookup;
        }
        return sculptRenderTriangles.TryGetValue(SculptTriangleKey(first, second, third), out int triangle) && visibility[triangle];

        int RenderToRaw(uint index) => index >= renderOffset && index - renderOffset < basis.RenderToRaw.Length
            ? basis.RenderToRaw[(int)index - renderOffset] : -1;
    }

    private static (int, int, int) SculptTriangleKey(int a, int b, int c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return (a, b, c);
    }

    internal bool EditSculptMask(SculptMaskOperation operation, SculptFaceSet? group = null)
    {
        if (stroke is not null)
            return false;
        var old = operation is SculptMaskOperation.Grow or SculptMaskOperation.Shrink or SculptMaskOperation.Smooth
            ? CopyMask() : null;
        bool[]? groupVertices = null;
        if (operation == SculptMaskOperation.FromFaceSet && group is { } selected)
        {
            groupVertices = new bool[mask.Length];
            var sets = GetSculptFaceSets();
            for (int triangle = 0; triangle < sets.Length; triangle++)
                if (sets[triangle] == selected)
                    foreach (int vertex in basis.Triangles.AsSpan(triangle * 3, 3))
                        groupVertices[vertex] = true;
        }
        return Replace((vertex, offset, weight) => new(offset, IsSculptVertexVisible(vertex)
            ? operation switch
            {
                SculptMaskOperation.Clear => 0,
                SculptMaskOperation.Invert => 1 - weight,
                SculptMaskOperation.Grow or SculptMaskOperation.Shrink or SculptMaskOperation.Smooth =>
                    FilterMaskNeighbours(vertex, operation, old!),
                SculptMaskOperation.Sharpen => Math.Clamp(.5f + (weight - .5f) * 1.5f, 0, 1),
                SculptMaskOperation.FromFaceSet when groupVertices?[vertex] == true => 1,
                _ => weight
            } : weight));
    }

    private float FilterMaskNeighbours(int vertex, SculptMaskOperation operation, float[] input)
    {
        float weight = input[vertex];
        float value = weight;
        int count = 1;
        foreach (int neighbour in neighbours[vertex])
        {
            if (!IsSculptVertexVisible(neighbour))
                continue;
            value = operation switch
            {
                SculptMaskOperation.Grow => MathF.Max(value, input[neighbour]),
                SculptMaskOperation.Shrink => MathF.Min(value, input[neighbour]),
                _ => value + input[neighbour]
            };
            count++;
        }
        return operation == SculptMaskOperation.Smooth ? value / count : value;
    }

    internal bool ApplyScreenMask(Camera camera, Size size, Rectangle bounds, Point[]? polygon, bool subtract)
    {
        if (bounds.Width < 2 || bounds.Height < 2 || polygon is { Length: < 3 } || stroke is not null)
            return false;
        var projection = camera.Matrix(size);
        return Replace((vertex, offset, weight) =>
        {
            var point = positions[vertex];
            if (!IsSculptVertexVisible(vertex) || Project(point) is not { } pixel ||
                !bounds.Contains(pixel) || polygon is not null && !PointInPolygon(polygon, pixel) ||
                !IsVisibleHit(new(point, CurrentNormal(vertex)), camera))
                return new(offset, weight);
            return new(offset, subtract ? 0 : 1);
        });

        Point? Project(Vector3 point)
        {
            var clip = Vector4.Transform(new Vector4(point, 1), projection);
            if (!(clip.W > 0 && clip.Z >= 0 && clip.Z <= clip.W &&
                MathF.Abs(clip.X) < clip.W && MathF.Abs(clip.Y) < clip.W))
                return null;
            return new((int)((clip.X / clip.W + 1) * size.Width * .5f),
                (int)((1 - clip.Y / clip.W) * size.Height * .5f));
        }
    }

    internal bool CopySculptToOppositeSide(bool fromLeft)
    {
        if (stroke is not null || !HasChanges)
            return false;
        // The lookup belongs to the rest mesh, so a strong sculpture on the
        // source side does not shift the search away from its original match.
        var rest = sculptRestSymmetry ??= new SurfaceIndex(basis.Positions, authoredNormals, basis.Triangles, default);
        var edits = new List<BrushEdit>();
        int sourceSide = fromLeft ? -1 : 1;
        for (int vertex = 0; vertex < positions.Length; vertex++)
        {
            float sideDistance = (MirrorPlaneX - basis.Positions[vertex].X) * sourceSide;
            float influence = SmoothStep(Math.Clamp(sideDistance / .005f, 0, 1)) * (1 - mask[vertex]) * protection[vertex];
            if (influence <= 0 || !IsSculptVertexVisible(vertex) ||
                !rest.Closest(ReflectPoint(basis.Positions[vertex]), Reflect(authoredNormals[vertex]), .015f,
                    MirrorPlaneX, sourceSide, out int triangle, out var weight, out _))
                continue;
            ReadOnlySpan<int> corners = basis.Triangles.AsSpan(triangle * 3, 3);
            var source = offsets[corners[0]] * weight.X + offsets[corners[1]] * weight.Y + offsets[corners[2]] * weight.Z;
            var target = Vector3.Lerp(offsets[vertex], Reflect(source), influence);
            if (target != offsets[vertex])
                edits.Add(new(vertex, target, mask[vertex]));
        }
        faceShapeCheck?.Protect(edits, positions, offsets, start: null, includeHalfPurse: true, preserveField: true);
        var changes = new List<Change>(edits.Count);
        foreach (var edit in edits)
            Set(edit.Vertex, edit.Offset, edit.Mask, changes);
        Record([.. changes]);
        return changes.Count > 0;
    }

    private static bool PointInPolygon(Point[] polygon, Point pixel)
    {
        bool inside = false;
        for (int i = 0, previous = polygon.Length - 1; i < polygon.Length; previous = i++)
        {
            var a = polygon[previous];
            var b = polygon[i];
            if ((a.Y > pixel.Y) != (b.Y > pixel.Y) &&
                pixel.X < a.X + (float)(pixel.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y))
                inside = !inside;
        }
        return inside;
    }

    private SculptFaceSet[] GetSculptFaceSets()
    {
        if (sculptFaceSets is { } existing)
            return existing;
        var groups = new SculptFaceSet[basis.Triangles.Length / 3];
        bool isBody = neutral.BodyRig is not null && neutral.FaceRig is null ||
            neutral.Parts.Any(part => part.Node.StartsWith("body_lod0", StringComparison.Ordinal));
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var position in basis.Positions)
        {
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
        }
        var extent = Vector3.Max(maximum - minimum, new(.0001f));
        var middle = (maximum + minimum) * .5f;
        var joints = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        if (neutral.BodyRig is { } rig)
            for (int i = 0; i < rig.Joints.Length && i < rig.Positions.Length; i++)
                joints.TryAdd(rig.Joints[i].Name, rig.Positions[i]);
        bool bodyGroups = isBody && joints.ContainsKey("upperarm_l") && joints.ContainsKey("upperarm_r") &&
            joints.ContainsKey("calf_l") && joints.ContainsKey("calf_r");
        bool headGroups = !isBody && (neutral.SurfaceLandmarks.Length == 8 || faceContacts is not null);
        var eye = neutral.SurfaceLandmarks.Length == 8
            ? (neutral.SurfaceLandmarks[1] + neutral.SurfaceLandmarks[2]) * .5f : middle;
        if (neutral.SurfaceLandmarks.Length != 8 && faceContacts is not null)
        {
            eye = Vector3.Zero;
            var rim = SculptFaceProtection.EyelidRim;
            foreach (int vertex in rim)
                eye += basis.Positions[vertex];
            eye /= rim.Length;
        }
        var leftEar = faceContacts is null ? default : FusionFace.AuthoredHeadAnchor(FusionRegion.EarLeft, basis.Positions);
        var rightEar = faceContacts is null ? default : FusionFace.AuthoredHeadAnchor(FusionRegion.EarRight, basis.Positions);
        var nose = faceContacts is null ? default : FusionFace.AuthoredHeadAnchor(FusionRegion.Nose, basis.Positions);
        for (int triangle = 0; triangle < groups.Length; triangle++)
        {
            int first = triangle * 3;
            var p = (basis.Positions[basis.Triangles[first]] + basis.Positions[basis.Triangles[first + 1]] +
                basis.Positions[basis.Triangles[first + 2]]) / 3;
            groups[triangle] = isBody ? bodyGroups ? BodyGroup(p) : SculptFaceSet.Body :
                headGroups ? HeadGroup(triangle, p) : SculptFaceSet.Head;
        }
        return sculptFaceSets = groups;

        SculptFaceSet HeadGroup(int triangle, Vector3 p)
        {
            float height = (p.Y - minimum.Y) / extent.Y;
            float side = MathF.Abs(p.X - MirrorPlaneX) / (extent.X * .5f);
            if (faceContacts is { SupportsLipSculpt: true } contacts)
            {
                if (contacts.MouthCornerInfluence(p, basis.Positions) > .2f)
                    return SculptFaceSet.MouthCorner;
                if (contacts.ContainsLipTriangle(SculptMouthRegion.UpperLip, triangle))
                    return SculptFaceSet.UpperLip;
                if (contacts.ContainsLipTriangle(SculptMouthRegion.LowerLip, triangle))
                    return SculptFaceSet.LowerLip;
                if (contacts.IsMouthTriangle(triangle))
                    return SculptFaceSet.InnerMouth;
                var corners = basis.Triangles.AsSpan(triangle * 3, 3);
                if (contacts.IsEyelidVertex(corners[0]) || contacts.IsEyelidVertex(corners[1]) ||
                    contacts.IsEyelidVertex(corners[2]))
                    return SculptFaceSet.Eyelids;
                if (side > .54f && (InAnchor(p, leftEar, new(.025f, .043f, .030f)) ||
                    InAnchor(p, rightEar, new(.025f, .043f, .030f))))
                    return SculptFaceSet.Ears;
                if (InAnchor(p, nose, new(.027f, .045f, .035f)))
                    return SculptFaceSet.Nose;
            }
            if (height < .29f)
                return SculptFaceSet.Neck;
            if (side > .77f && height is > .35f and < .75f)
                return SculptFaceSet.Ears;
            if (faceContacts is null)
            {
                if (p.Z > middle.Z && MathF.Abs(p.Y - eye.Y) < extent.Y * .058f && side is > .16f and < .70f)
                    return SculptFaceSet.Eyelids;
                if (p.Z > eye.Z + extent.Z * .012f && side < .28f && p.Y < eye.Y + extent.Y * .04f &&
                    p.Y > eye.Y - extent.Y * .19f)
                    return SculptFaceSet.Nose;
            }
            if (p.Z < middle.Z && p.Y > eye.Y - extent.Y * .17f)
                return SculptFaceSet.SkullBack;
            if (p.Y > eye.Y + extent.Y * .07f)
                return SculptFaceSet.Forehead;
            return height < .46f || p.Z < middle.Z ? SculptFaceSet.Jaw : SculptFaceSet.Cheeks;
        }

        static bool InAnchor(Vector3 point, Vector3 anchor, Vector3 radii) =>
            ((point - anchor) / radii).LengthSquared() <= 1;

        SculptFaceSet BodyGroup(Vector3 p)
        {
            string suffix = MathF.Abs(p.X - joints["upperarm_l"].X) <= MathF.Abs(p.X - joints["upperarm_r"].X)
                ? "_l" : "_r";
            var shoulder = joints["upperarm" + suffix];
            var elbow = joints.GetValueOrDefault("lowerarm" + suffix, shoulder);
            var wrist = joints.GetValueOrDefault("hand" + suffix, elbow);
            var knee = joints["calf" + suffix];
            var foot = joints.GetValueOrDefault("foot" + suffix, knee);
            var hips = joints.GetValueOrDefault("pelvis", middle);
            float outside = MathF.Abs(p.X - MirrorPlaneX);
            float armSide = MathF.Abs(shoulder.X - MirrorPlaneX);
            if (outside > armSide * .90f && p.Y > wrist.Y - .13f)
            {
                if (p.Y < wrist.Y + .015f && outside >= MathF.Abs(wrist.X - MirrorPlaneX) - .03f)
                    return SculptFaceSet.Hands;
                if (p.Y <= elbow.Y + .02f)
                    return SculptFaceSet.Forearms;
                return p.Y >= shoulder.Y - .053f ? SculptFaceSet.Shoulders : SculptFaceSet.UpperArms;
            }
            if (p.Y <= foot.Y + .027f)
                return SculptFaceSet.Feet;
            if (p.Y < knee.Y + .015f)
                return SculptFaceSet.Calves;
            if (p.Y < hips.Y - .09f)
                return SculptFaceSet.Thighs;
            if (p.Y < hips.Y + .085f)
                return SculptFaceSet.Pelvis;
            if (p.Y > shoulder.Y + .04f && outside < armSide * .60f)
                return SculptFaceSet.Neck;
            return SculptFaceSet.Torso;
        }
    }
}
