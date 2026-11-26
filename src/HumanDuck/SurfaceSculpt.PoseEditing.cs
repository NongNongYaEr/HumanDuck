using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    internal sealed record PoseSculptGeometry(ulong Topology, Vector3[] Positions, Vector3[] Normals,
        Matrix4x4[] Forward, Matrix4x4[] Inverse, bool[] Movable);

    private sealed class PosedSculptSurface(PoseSculptGeometry geometry, Vector3[] points, Vector3[] originalNormals,
        SurfaceIndex index)
    {
        internal readonly PoseSculptGeometry Geometry = geometry;
        internal readonly Vector3[] Positions = points;
        internal readonly Vector3[] OriginalNormals = originalNormals;
        internal readonly Vector3[] CurrentNormals = (Vector3[])geometry.Normals.Clone();
        internal readonly bool[] NormalDirty = new bool[points.Length];
        internal readonly SurfaceIndex Index = index;
    }

    private PosedSculptSurface? editingPose;
    private SurfaceIndex PickIndex => editingPose?.Index ?? index;
    private Vector3[] PickPositions => editingPose?.Positions ?? positions;
    private Vector3[] PickBasisPositions => editingPose?.Geometry.Positions ?? basis.Positions;
    private Vector3[] PickAuthoredNormals => editingPose?.Geometry.Normals ?? authoredNormals;

    internal bool EditingInPose => editingPose is not null;
    internal Vector3 SculptPreviewPosition(int vertex) => PickPositions[vertex];
    internal static bool SupportsPoseBrush(SculptSettings settings) =>
        settings.MouthRegion == SculptMouthRegion.Auto && settings.Brush is SculptBrush.Grab or SculptBrush.Mask;

    internal static PoseSculptGeometry BuildPoseGeometry(Scene uneditedPose, DnaSculptBasis basis,
        DccSkinWeights weights, CancellationToken token = default)
    {
        var skin = (uneditedPose.BodyRig ?? uneditedPose.FaceRig)?.SkinTransforms ??
            throw new InvalidDataException("当前姿态没有可用于雕刻的蒙皮矩阵。");
        int count = basis.Positions.Length;
        if (uneditedPose.Vertices.Length < basis.RenderToRaw.Length || weights.Offsets.Length <= basis.RenderToRaw.Length)
            throw new InvalidDataException("当前姿态的蒙皮顶点与雕刻拓扑不对应。");
        var posed = new Vector3[count];
        var normals = new Vector3[count];
        var forward = new Matrix4x4[count];
        var inverse = new Matrix4x4[count];
        var movable = new bool[count];
        var seen = new bool[count];
        for (int render = 0; render < basis.RenderToRaw.Length; render++)
        {
            if ((render & 511) == 0)
                token.ThrowIfCancellationRequested();
            int raw = basis.RenderToRaw[render];
            if (raw < 0)
                continue;
            var vertex = uneditedPose.Vertices[render];
            normals[raw] += vertex.Normal;
            if (seen[raw])
                continue;
            seen[raw] = true;
            posed[raw] = vertex.Position;
            var sum = new Matrix4x4 { M44 = 1 };
            bool skinned = false;
            foreach (var influence in weights.At(render))
            {
                if (influence.Joint >= skin.Length || !float.IsFinite(influence.Weight) || influence.Weight < 0)
                    throw new InvalidDataException("当前姿态的顶点蒙皮权重无效。");
                var joint = skin[influence.Joint];
                float w = influence.Weight;
                sum.M11 += joint.M11 * w; sum.M12 += joint.M12 * w; sum.M13 += joint.M13 * w;
                sum.M21 += joint.M21 * w; sum.M22 += joint.M22 * w; sum.M23 += joint.M23 * w;
                sum.M31 += joint.M31 * w; sum.M32 += joint.M32 * w; sum.M33 += joint.M33 * w;
                skinned |= w > 0;
            }
            forward[raw] = sum;
            float magnitude = LinearMagnitude(sum);
            if (skinned && Matrix4x4.Invert(sum, out var undo) &&
                magnitude * LinearMagnitude(undo) < 128)
            {
                inverse[raw] = undo;
                movable[raw] = true;
            }
        }
        if (basis.Triangles.Any(raw => !seen[raw]) || !movable.Any(value => value))
            throw new InvalidDataException("当前姿态无法稳定还原为中性雕刻网格。");
        for (int raw = 0; raw < count; raw++)
            normals[raw] = Unit(normals[raw], Vector3.UnitY);
        return new(basis.TopologySignature, posed, normals, forward, inverse, movable);

        static float LinearMagnitude(Matrix4x4 matrix) =>
            new Vector3(matrix.M11, matrix.M12, matrix.M13).Length() +
            new Vector3(matrix.M21, matrix.M22, matrix.M23).Length() +
            new Vector3(matrix.M31, matrix.M32, matrix.M33).Length();
    }

    internal void SetEditingPose(PoseSculptGeometry? geometry)
    {
        if (stroke is not null)
            throw new InvalidOperationException("请先完成当前笔画再切换姿态。");
        if (ReferenceEquals(editingPose?.Geometry, geometry))
            return;
        if (geometry is null)
        {
            editingPose = null;
            return;
        }
        if (geometry.Topology != basis.TopologySignature || geometry.Positions.Length != offsets.Length)
            throw new InvalidDataException("姿态与当前雕刻网格无法对应。");
        var points = new Vector3[offsets.Length];
        var original = new Vector3[offsets.Length];
        for (int vertex = 0; vertex < offsets.Length; vertex++)
            points[vertex] = PosePoint(geometry, vertex, offsets[vertex]);
        for (int corner = 0; corner < basis.Triangles.Length; corner += 3)
        {
            int a = basis.Triangles[corner], b = basis.Triangles[corner + 1], c = basis.Triangles[corner + 2];
            var normal = FaceNormal(geometry.Positions, a, b, c);
            original[a] += normal;
            original[b] += normal;
            original[c] += normal;
        }
        var candidate = new PosedSculptSurface(geometry, points, original,
            new SurfaceIndex(points, geometry.Normals, basis.Triangles, default));
        Array.Fill(candidate.NormalDirty, true);
        editingPose = candidate;
    }

    private static Vector3 PosePoint(PoseSculptGeometry geometry, int vertex, Vector3 offset) =>
        geometry.Positions[vertex] + Vector3.TransformNormal(offset, geometry.Forward[vertex]);

    private bool CanMoveVertexInPose(int vertex) => editingPose?.Geometry.Movable[vertex] != false;

    private void UpdateEditingPose(int vertex, Vector3 offset)
    {
        if (editingPose is not { } posed)
            return;
        posed.Positions[vertex] = PosePoint(posed.Geometry, vertex, offset);
        posed.NormalDirty[vertex] = true;
        foreach (int adjacent in neighbours[vertex])
            posed.NormalDirty[adjacent] = true;
        foreach (int triangle in incident[vertex])
            posed.Index.MarkDirty(triangle / 3);
    }

    private Vector3 PickNormal(int vertex)
    {
        if (editingPose is not { } posed)
            return CurrentNormal(vertex);
        if (!posed.NormalDirty[vertex])
            return posed.CurrentNormals[vertex];
        var normal = Vector3.Zero;
        foreach (int triangle in incident[vertex])
            normal += FaceNormal(posed.Positions, basis.Triangles[triangle], basis.Triangles[triangle + 1], basis.Triangles[triangle + 2]);
        var original = posed.OriginalNormals[vertex];
        var authored = posed.Geometry.Normals[vertex];
        float sign = Vector3.Dot(original, authored) < 0 ? -1 : 1;
        posed.NormalDirty[vertex] = false;
        return posed.CurrentNormals[vertex] = Unit(authored + sign * (Unit(normal, authored) - Unit(original, authored)), authored);
    }

    private SculptHit BindingHit(TrianglePick pick)
    {
        if (editingPose is null)
            return pick.Hit;
        int start = pick.Triangle * 3;
        int a = basis.Triangles[start], b = basis.Triangles[start + 1], c = basis.Triangles[start + 2];
        var weights = pick.Barycentric;
        return new(positions[a] * weights.X + positions[b] * weights.Y + positions[c] * weights.Z,
            Unit(CurrentNormal(a) * weights.X + CurrentNormal(b) * weights.Y + CurrentNormal(c) * weights.Z, Vector3.UnitY));
    }

    private Vector3 BindingDelta(TrianglePick pick, Vector3 displacement)
    {
        if (editingPose is not { } posed)
            return displacement;
        var total = Vector3.Zero;
        float usable = 0;
        for (int corner = 0; corner < 3; corner++)
        {
            int vertex = basis.Triangles[pick.Triangle * 3 + corner];
            if (!posed.Geometry.Movable[vertex])
                continue;
            float weight = pick.Barycentric[corner];
            total += Vector3.TransformNormal(displacement, posed.Geometry.Inverse[vertex]) * weight;
            usable += weight;
        }
        return usable > 0 ? total / usable : Vector3.Zero;
    }

    private bool TryMirrorBrushPick(TrianglePick source, float radius, SculptMouthRegion region, out TrianglePick mirror)
    {
        if (!TryMirrorPick(BindingHit(source), radius, out mirror, region))
            return false;
        if (editingPose is not { } posed)
            return true;
        int corner = mirror.Triangle * 3;
        var weights = mirror.Barycentric;
        int a = basis.Triangles[corner], b = basis.Triangles[corner + 1], c = basis.Triangles[corner + 2];
        mirror = mirror with
        {
            Hit = new(posed.Positions[a] * weights.X + posed.Positions[b] * weights.Y + posed.Positions[c] * weights.Z,
                Unit(PickNormal(a) * weights.X + PickNormal(b) * weights.Y + PickNormal(c) * weights.Z, mirror.Hit.Normal))
        };
        return true;
    }

    private bool TryMirrorPosedHit(SculptHit hit, float radius, SculptMouthRegion region, out TrianglePick mirror)
    {
        mirror = default;
        return editingPose is { } posed && posed.Index.Closest(hit.Position, hit.Normal, .001f, 0, 0,
            out int triangle, out var weights, out _, allowed: null, visible: visibleSculptTriangles) &&
            TryMirrorBrushPick(new(triangle, hit, weights), radius, region, out mirror);
    }

    private bool LimitPoseEdits(Stroke active, List<BrushEdit> edits)
    {
        if (editingPose is not { } posed || active.Settings.Brush == SculptBrush.Mask || edits.Count == 0)
            return false;
        var candidates = new Dictionary<int, Vector3>(edits.Count);
        var affected = new HashSet<int>();
        foreach (var edit in edits)
        {
            candidates[edit.Vertex] = edit.Offset;
            foreach (int triangle in incident[edit.Vertex])
                affected.Add(triangle);
        }
        if (Safe(1))
            return false;
        float accepted = 0, rejected = 1;
        for (int pass = 0; pass < 9; pass++)
        {
            float test = (accepted + rejected) * .5f;
            if (Safe(test))
                accepted = test;
            else
                rejected = test;
        }
        for (int i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            edits[i] = edit with { Offset = Vector3.Lerp(Original(edit.Vertex), edit.Offset, accepted) };
        }
        return true;

        Vector3 Original(int vertex) => active.Prior.TryGetValue(vertex, out var prior) ? prior.Offset : offsets[vertex];
        Vector3 Candidate(int vertex, float fraction) => candidates.TryGetValue(vertex, out var next)
            ? Vector3.Lerp(Original(vertex), next, fraction) : offsets[vertex];
        bool Safe(float fraction)
        {
            foreach (int triangle in affected)
            {
                int a = basis.Triangles[triangle], b = basis.Triangles[triangle + 1], c = basis.Triangles[triangle + 2];
                if (!SafeNormal(PosePoint(posed.Geometry, a, Original(a)), PosePoint(posed.Geometry, b, Original(b)),
                    PosePoint(posed.Geometry, c, Original(c)), PosePoint(posed.Geometry, a, Candidate(a, fraction)),
                    PosePoint(posed.Geometry, b, Candidate(b, fraction)), PosePoint(posed.Geometry, c, Candidate(c, fraction))) ||
                    !SafeNormal(basis.Positions[a] + Original(a), basis.Positions[b] + Original(b), basis.Positions[c] + Original(c),
                        basis.Positions[a] + Candidate(a, fraction), basis.Positions[b] + Candidate(b, fraction), basis.Positions[c] + Candidate(c, fraction)))
                    return false;
            }
            return true;
        }

        static bool SafeNormal(Vector3 a, Vector3 b, Vector3 c, Vector3 nextA, Vector3 nextB, Vector3 nextC)
        {
            var previous = Vector3.Cross(b - a, c - a);
            float area = previous.LengthSquared();
            var next = Vector3.Cross(nextB - nextA, nextC - nextA);
            return area <= 1e-18f || Vector3.Dot(previous, next) > 0 && next.LengthSquared() >= area * .01f;
        }
    }
}
