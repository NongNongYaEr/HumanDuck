using System.Numerics;

namespace HumanDuck;

internal enum SculptBrush
{
    Grab, Smooth, Inflate, Mask, Roll, MouthDepth,
    Draw, DrawSharp, ClayStrips, Pinch, Crease, ScrapeFill, Flatten, ElasticGrab, ContourGrab, Relax, Scale, Rotate,
    Nudge, FineCrease, Restore
}
internal enum SculptFalloff { Surface, Sphere, Projected }
internal enum SculptFalloffCurve { Existing, Smooth, Sharp, Linear, Round, Constant }
internal enum SculptStrokeMethod { Spacing, Stamp, Airbrush, Curve }
internal enum SculptDirection { Free, X, Y, Z, Normal }
internal enum SculptMouthRegion { Auto, UpperLip, LowerLip, WholeMouth }

internal readonly record struct SculptSettings(SculptBrush Brush, float RadiusMetres, float Strength,
    bool Symmetric, bool Invert = false, float Hardness = .35f, bool FrontOnly = true,
    SculptFalloff Falloff = SculptFalloff.Surface, SculptMouthRegion MouthRegion = SculptMouthRegion.Auto,
    SculptFalloffCurve Curve = SculptFalloffCurve.Existing, SculptStrokeMethod StrokeMethod = SculptStrokeMethod.Spacing,
    float Spacing = .16f, float StabilizePixels = 0, bool PressureRadius = false, bool PressureStrength = false,
    float RadiusPixels = 0, SculptDirection Direction = SculptDirection.Free, bool PreserveVolume = false,
    bool FaceSetOnly = false, bool IgnoreOcclusion = false, bool ProtectRig = true);

internal readonly record struct SculptHit(Vector3 Position, Vector3 Normal);

internal sealed partial class SurfaceSculpt
{
    private readonly Scene neutral;
    private readonly DnaSculptBasis basis;
    private readonly int renderOffset;
    private readonly Vector3[] positions, offsets, originalNormals, authoredNormals;
    private readonly Vector3[] workingNormals;
    private readonly bool[] normalsDirty;
    private readonly float[] mask, protection;
    private readonly float[] surfaceArea;
    private readonly int[][] neighbours, incident;
    private readonly FairingEdge[][] fairingEdges;
    private readonly SurfaceIndex index;
    private readonly FaceShapeCheck? faceShapeCheck;
    private readonly FaceContacts? faceContacts;
    private readonly bool protectBoundary, twoSidedHits;
    private readonly Stack<Change[]> undo = new(), redo = new();
    private Stroke? stroke;
    private Vector3[]? restoreOffsets;
    private SculptSettings strokeBrush;
    private Point strokePointer;
    private bool strokeWasLimited;
    private int changedVertices, maskedVertices;

    private readonly record struct Change(int Vertex, Vector3 Before, Vector3 After, float MaskBefore, float MaskAfter);
    private readonly record struct Prior(Vector3 Offset, float Mask);
    private readonly record struct GrabWeight(int Vertex, float Direct, float Mirror);
    private readonly record struct BrushEdit(int Vertex, Vector3 Offset, float Mask);

    private sealed class Stroke(SculptSettings settings, Camera camera, Size size, Point first, SculptHit hit,
        float spacing, float pressure, Dictionary<int, Prior>? history)
    {
        internal readonly SculptSettings Settings = settings;
        internal SculptSettings BrushSettings = settings;
        internal readonly Camera Camera = camera;
        internal readonly Size Size = size;
        internal readonly Point First = first;
        internal readonly SculptHit Hit = hit;
        internal readonly float Spacing = spacing;
        internal readonly Dictionary<int, Prior> Prior = [];
        internal Dictionary<int, Prior> History => history ?? Prior;
        internal readonly List<BrushEdit> Edits = [];
        internal FairingStroke? Fairing;
        internal GrabWeight[] Grab = [];
        internal GrabWeight[] CornerGrab = [];
        internal Dictionary<int, Vector3>? NudgeNormals;
        internal LipRollPoint[] Roll = [];
        internal MouthDepthPoint[] MouthDepth = [];
        internal Vector2 Last = new(first.X, first.Y);
        internal Vector2 Motion;
        internal float Pressure = pressure;
        internal Vector3 DabTangent;
        internal SculptHit? MirroredDab, DirectPlane, MirrorPlane;
        internal TrianglePick PoseStart;
        internal float Travel, CornerInfluence;
        internal bool Limited, MouthStroke, ProtectBroadGrab;
        internal int FaceSetTriangle = -1, MirrorFaceSetTriangle = -1;
    }

    internal SurfaceSculpt(Scene neutral, DnaSculptBasis basis, int renderOffset, CancellationToken token,
        FacePoses? facePoses = null, bool protectBoundary = true, bool twoSidedHits = false)
    {
        if (basis.Positions.Length == 0 || basis.Triangles.Length == 0 || basis.Triangles.Length % 3 != 0 ||
            renderOffset < 0 || basis.RenderToRaw.Length > neutral.Vertices.Length - renderOffset ||
            basis.Triangles.Any(i => (uint)i >= (uint)basis.Positions.Length) ||
            basis.RenderToRaw.Any(i => i < -1 || i >= basis.Positions.Length) ||
            basis.CollarVertices.Any(i => (uint)i >= (uint)basis.Positions.Length))
            throw new InvalidDataException("雕刻顶点与当前人物的中性网格无法对应。");

        this.neutral = neutral;
        this.basis = basis;
        this.renderOffset = renderOffset;
        this.protectBoundary = protectBoundary;
        this.twoSidedHits = twoSidedHits;
        positions = (Vector3[])basis.Positions.Clone();
        offsets = new Vector3[positions.Length];
        mask = new float[positions.Length];
        surfaceArea = new float[positions.Length];
        authoredNormals = new Vector3[positions.Length];
        originalNormals = new Vector3[positions.Length];
        normalsDirty = new bool[positions.Length];
        var edges = Enumerable.Range(0, positions.Length).Select(_ => new HashSet<int>()).ToArray();
        var triangles = Enumerable.Range(0, positions.Length).Select(_ => new List<int>()).ToArray();
        for (int i = 0; i < basis.RenderToRaw.Length; i++)
        {
            int raw = basis.RenderToRaw[i];
            if (raw >= 0)
                authoredNormals[raw] += neutral.Vertices[renderOffset + i].Normal;
        }
        for (int triangle = 0; triangle < basis.Triangles.Length; triangle += 3)
        {
            if ((triangle & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int a = basis.Triangles[triangle], b = basis.Triangles[triangle + 1], c = basis.Triangles[triangle + 2];
            if (a == b || b == c || c == a)
                continue;
            var normal = FaceNormal(basis.Positions, a, b, c);
            float area = normal.Length();
            foreach (int vertex in basis.Triangles.AsSpan(triangle, 3))
            {
                triangles[vertex].Add(triangle);
                originalNormals[vertex] += normal;
                surfaceArea[vertex] += area;
            }
            Connect(a, b);
            Connect(b, c);
            Connect(c, a);
        }
        neighbours = Array.ConvertAll(edges, items =>
        {
            var sorted = items.ToArray();
            Array.Sort(sorted);
            return sorted;
        });
        incident = Array.ConvertAll(triangles, items => items.ToArray());
        var polygonEdges = basis.PolygonEdges;
        fairingEdges = new FairingEdge[neighbours.Length][];
        var edgeBuffer = new FairingEdge[neighbours.Max(row => row.Length)];
        for (int vertex = 0; vertex < neighbours.Length; vertex++)
        {
            if ((vertex & 1023) == 0) token.ThrowIfCancellationRequested();
            int count = 0;
            foreach (int other in neighbours[vertex])
                if (polygonEdges is not { Count: > 0 } || polygonEdges.Contains(SculptMeshEdge.Between(vertex, other)))
                    edgeBuffer[count++] = new(other, Vector3.Distance(basis.Positions[vertex], basis.Positions[other]));
            fairingEdges[vertex] = edgeBuffer[..count];
        }
        for (int i = 0; i < authoredNormals.Length; i++)
            authoredNormals[i] = Unit(authoredNormals[i], Unit(originalNormals[i], Vector3.UnitY));
        workingNormals = (Vector3[])authoredNormals.Clone();
        protection = protectBoundary ? CollarProtection(token) : new float[positions.Length];
        if (!protectBoundary)
            Array.Fill(protection, 1);
        if (facePoses is not null)
        {
            if (SculptFaceProtection.Supports(basis))
                faceContacts = new(neutral, basis, neighbours, token);
            faceShapeCheck = new(basis, incident, neighbours, faceContacts, facePoses);
        }
        MirrorPlaneX = FindMirrorPlane(neutral, basis);
        index = new SurfaceIndex(positions, authoredNormals, basis.Triangles, token);

        void Connect(int a, int b)
        {
            edges[a].Add(b);
            edges[b].Add(a);
        }
    }

    internal bool CanUndo => stroke is null && undo.Count > 0;
    internal bool CanRedo => stroke is null && redo.Count > 0;
    internal bool HasChanges => changedVertices > 0;
    internal bool HasMask => maskedVertices > 0;
    internal bool StrokeActive => stroke is not null;
    internal Point LastStrokePointer => strokePointer;
    internal SculptSettings? ActiveStrokeSettings => stroke?.Settings;
    internal bool SupportsLipSculpt => faceContacts?.SupportsLipSculpt == true;
    internal bool LastStrokeLimited { get; private set; }
    internal bool StrokePointerMoved => stroke is { } active && strokePointer != active.First;
    internal float MirrorPlaneX { get; }
    internal Action<int, Vector3, float>? SharedVertexChanged { get; set; }
    // Published arrays are read-only snapshots. Editing on the UI thread never mutates a worker's snapshot.
    private Vector3[]? previewOffsets;
    internal Vector3[] PreviewOffsets() => previewOffsets ??= CopyOffsets();
    internal Vector3[] CopyOffsets() => (Vector3[])offsets.Clone();
    internal float[] CopyMask() => (float[])mask.Clone();

    internal float[] EyelidDistances(float radius, CancellationToken token) =>
        EyelidDistances(SculptFaceProtection.EyelidRim, radius, token);

    internal float[] EyelidDistances(ReadOnlySpan<int> rim, float radius, CancellationToken token) =>
        SculptFaceProtection.Distances(basis, neighbours, rim, radius, token);

    internal void AppendMaskMarkers(List<(Vector3 Position, float Weight)> markers, int limit)
    {
        const float threshold = .12f;
        int visible = 0;
        for (int vertex = 0; vertex < mask.Length; vertex++)
            if (mask[vertex] > threshold && IsSculptVertexVisible(vertex))
                visible++;
        if (visible == 0)
            return;
        int stride = (visible + limit - 1) / limit;
        int shown = 0;
        for (int vertex = 0; vertex < mask.Length; vertex++)
            if (mask[vertex] > threshold && IsSculptVertexVisible(vertex) && shown++ % stride == 0)
                markers.Add((SculptPreviewPosition(vertex), mask[vertex]));
    }

    internal bool TryPick(Camera camera, Size size, Point pixel, out SculptHit hit) =>
        TryPick(camera, size, pixel, SculptMouthRegion.Auto, out hit);

    internal bool TryPick(Camera camera, Size size, Point pixel, SculptMouthRegion region, out SculptHit hit)
        => TryPick(camera, size, pixel, region, out hit, out _);

    internal bool TryPick(Camera camera, Size size, Point pixel, SculptMouthRegion region, out SculptHit hit, out int triangle)
    {
        hit = default;
        triangle = -1;
        if (!TryPickSurface(camera, size, new(pixel.X, pixel.Y), out var pick, region))
            return false;
        hit = pick.Hit;
        triangle = pick.Triangle;
        return true;
    }

    internal bool TryPickTriangle(Camera camera, Size size, Point pixel, out int triangle, out Vector3 barycentric) =>
        TryPickTriangle(camera, size, pixel, SculptMouthRegion.Auto, out triangle, out barycentric);

    internal bool TryPickTriangle(Camera camera, Size size, Point pixel, SculptMouthRegion region, out int triangle, out Vector3 barycentric)
    {
        bool hit = TryPickSurface(camera, size, new(pixel.X, pixel.Y), out var pick, region);
        triangle = pick.Triangle;
        barycentric = pick.Barycentric;
        return hit;
    }

    internal bool TryMirrorHit(SculptHit hit, out SculptHit mirror, float radiusMetres = .09f) =>
        TryMirrorHit(hit, SculptMouthRegion.Auto, out mirror, radiusMetres);

    internal bool TryMirrorHit(SculptHit hit, SculptMouthRegion region, out SculptHit mirror, float radiusMetres = .09f)
    {
        if (EditingInPose ? TryMirrorPosedHit(hit, radiusMetres, region, out var pick) :
            TryMirrorPick(hit, radiusMetres, out pick, region))
        {
            mirror = pick.Hit;
            return true;
        }
        mirror = default;
        return false;
    }

    internal bool IsVisibleHit(SculptHit hit, Camera camera)
    {
        var eye = camera.RayEyeAt(hit.Position);
        Vector3 direction = hit.Position - eye;
        float depth = direction.Length();
        return depth > .001f && Vector3.Dot(hit.Normal, direction) < 0 &&
            !PickIndex.Raycast(eye, direction / depth, depth - .001f, out _, out _, out _, visibleSculptTriangles);
    }

    internal static bool IsAnchoredBrush(SculptBrush brush) => brush is SculptBrush.Grab or SculptBrush.Roll or
        SculptBrush.MouthDepth or SculptBrush.ElasticGrab or SculptBrush.ContourGrab or SculptBrush.Scale or SculptBrush.Rotate or SculptBrush.Nudge;

    internal static float ResolveRadius(SculptSettings settings, Camera camera, Size size, Vector3 position, float pressure = 1)
    {
        float radius = settings.RadiusMetres;
        if (settings.RadiusPixels > 0)
        {
            float pixelsPerMetre = camera.ProjectRadius(position, 1, size);
            if (pixelsPerMetre > 0 && float.IsFinite(pixelsPerMetre))
                radius = settings.RadiusPixels / pixelsPerMetre;
        }
        return radius * (settings.PressureRadius ? PressureRadiusFactor(pressure) : 1);
    }

    private static float PressureRadiusFactor(float pressure) => .12f + .88f * Math.Clamp(pressure, 0, 1);

    private static SculptSettings DabSettings(SculptSettings settings, Camera camera, Size size, Vector3 position, float pressure) =>
        settings with
        {
            RadiusMetres = ResolveRadius(settings, camera, size, position, pressure),
            Strength = settings.Strength * (settings.PressureStrength ? Math.Clamp(pressure, 0, 1) : 1)
        };

    internal static SculptSettings TemporarySmooth(SculptSettings settings) => settings with
    {
        Brush = SculptBrush.Smooth,
        Invert = false,
        StrokeMethod = SculptStrokeMethod.Spacing
    };

    internal bool BeginStroke(SculptSettings settings, Camera camera, Size size, Point pixel, float pressure = 1,
        bool temporarySmooth = false)
    {
        if (stroke is not null || !float.IsFinite(settings.RadiusMetres) || settings.RadiusMetres <= 0 ||
            !float.IsFinite(settings.Strength) || settings.Strength <= 0 || !float.IsFinite(settings.Hardness) ||
            !float.IsFinite(settings.RadiusPixels) || !float.IsFinite(settings.Spacing) ||
            !float.IsFinite(settings.StabilizePixels) || !float.IsFinite(pressure) || pressure <= 0 ||
            EditingInPose && !SupportsPoseBrush(settings) ||
            settings.Brush == SculptBrush.Roll && settings.MouthRegion is not (SculptMouthRegion.UpperLip or SculptMouthRegion.LowerLip) ||
            (settings.Brush == SculptBrush.MouthDepth) != (settings.MouthRegion == SculptMouthRegion.WholeMouth) ||
            !TryPickSurface(camera, size, new(pixel.X, pixel.Y), out var pick, settings.MouthRegion))
            return false;
        strokeBrush = settings;
        strokePointer = pixel;
        strokeWasLimited = false;
        if (temporarySmooth)
            settings = TemporarySmooth(settings);
        StartStrokeSegment(settings, camera, size, pixel, pressure, pick, previous: null);
        return true;
    }

    private bool StartStrokeSegment(SculptSettings settings, Camera camera, Size size, Point pixel, float pressure,
        TrianglePick pick, Stroke? previous)
    {
        float baseRadius = ResolveRadius(settings, camera, size, pick.Hit.Position);
        float projectedSpacing = camera.ProjectRadius(pick.Hit.Position, baseRadius, size) * Math.Clamp(settings.Spacing, .02f, 2);
        float spacing = settings.Spacing == .16f && settings.Brush is not (SculptBrush.ClayStrips or SculptBrush.FineCrease) &&
            !(faceShapeCheck is not null && settings.Brush == SculptBrush.Inflate)
            ? Math.Clamp(projectedSpacing, 2, 18) : MathF.Max(projectedSpacing, 1);
        bool anchored = IsAnchoredBrush(settings.Brush);
        var effective = DabSettings(settings, camera, size, pick.Hit.Position, pressure);
        var next = new Stroke(anchored ? effective : settings, camera, size, pixel, pick.Hit, spacing, pressure, previous?.History)
        {
            BrushSettings = effective,
            PoseStart = pick,
            MouthStroke = settings.ProtectRig && HitsMouth(pick)
        };
        stroke = next;
        if (settings.Brush is SculptBrush.Smooth or SculptBrush.Relax)
            next.Fairing = new(settings.Brush == SculptBrush.Relax ? (Vector3[])positions.Clone() : null);
        if (settings.Brush == SculptBrush.Roll)
            PrepareLipRoll(next, pick);
        else if (settings.Brush == SculptBrush.MouthDepth)
            PrepareMouthDepth(next);
        else if (anchored)
        {
            next.Grab = GrabWeights(expandCorner: false);
            if (settings.Brush == SculptBrush.Nudge)
                next.NudgeNormals = next.Grab.ToDictionary(weight => weight.Vertex, weight => CurrentNormal(weight.Vertex));
            next.ProtectBroadGrab = settings.ProtectRig && faceShapeCheck is not null && !EditingInPose && settings.Brush == SculptBrush.Grab &&
                settings.MouthRegion == SculptMouthRegion.Auto && effective.RadiusMetres >= (next.MouthStroke ? .04f : .025f);
            if (next.ProtectBroadGrab)
                FeatherFaceGrab(next.Grab, effective.RadiusMetres);
            if (settings.ProtectRig && !EditingInPose && settings.Brush == SculptBrush.Grab && !settings.Invert && settings.MouthRegion == SculptMouthRegion.Auto)
                next.CornerInfluence = faceContacts?.MouthCornerInfluence(pick.Hit.Position, positions) ?? 0;
            if (next.CornerInfluence > 0)
            {
                next.CornerGrab = GrabWeights(expandCorner: true);
                if (next.ProtectBroadGrab)
                    FeatherFaceGrab(next.CornerGrab, effective.RadiusMetres);
            }
            foreach (var weight in next.Grab.Concat(next.CornerGrab))
                Remember(next, weight.Vertex);
        }
        // A resumed brush starts from the current mesh. Only temporary smoothing
        // lays a first dab when a held stroke changes brushes.
        else if (previous is null || settings.Brush == SculptBrush.Smooth)
            return Dab(next, pick, pressure);
        return false;

        GrabWeight[] GrabWeights(bool expandCorner) => BrushWeights(next, pick, expandCorner)
            .Where(weight => mask[weight.Vertex] < 1 && protection[weight.Vertex] > 0 && CanMoveVertexInPose(weight.Vertex)).ToArray();
    }

    internal bool MoveStroke(Point pixel, float pressure = 1, bool temporarySmooth = false)
    {
        if (stroke is not { } active || !float.IsFinite(pressure) || pressure <= 0)
            return false;
        bool changed = false;
        var previousPixel = strokePointer;
        strokePointer = pixel;
        var requested = temporarySmooth ? TemporarySmooth(strokeBrush) : strokeBrush;
        if (requested.Brush != active.Settings.Brush)
        {
            if (previousPixel == pixel)
                return false;
            var anchor = previousPixel;
            if (!TryPickSurface(active.Camera, active.Size, new(anchor.X, anchor.Y), out var pick, requested.MouthRegion))
            {
                anchor = pixel;
                if (!TryPickSurface(active.Camera, active.Size, new(anchor.X, anchor.Y), out pick, requested.MouthRegion))
                    return false;
            }
            strokeWasLimited |= active.Limited;
            changed = StartStrokeSegment(requested, active.Camera, active.Size, anchor, pressure, pick, active);
            active = stroke!;
        }
        var settings = active.Settings;
        var end = new Vector2(pixel.X, pixel.Y);
        if (settings.Brush == SculptBrush.Roll)
            return MoveLipRoll(active, pixel);
        if (settings.Brush == SculptBrush.MouthDepth)
            return MoveMouthDepth(active, pixel);
        if (IsAnchoredBrush(settings.Brush))
        {
            if (end == active.Last)
                return changed;
            active.Last = end;
            var delta = new Point(pixel.X - active.First.X, pixel.Y - active.First.Y);
            var displacement = active.Camera.DragOnPlane(active.Hit.Position, delta, active.Size);
            if (settings.Invert && settings.Brush is SculptBrush.Grab or SculptBrush.ElasticGrab or SculptBrush.ContourGrab)
            {
                var normal = active.Hit.Normal;
                var screenNormal = active.Camera.ProjectAxis(normal);
                float projected = screenNormal.LengthSquared();
                float normalMove = projected > .16f ? Vector3.Dot(normal, displacement) / projected :
                    -delta.Y * active.Camera.DragOnPlane(active.Hit.Position, new(1, 0), active.Size).Length();
                displacement = normal * normalMove;
            }
            displacement *= settings.Strength;
            if (!EditingInPose || settings.Direction == SculptDirection.Normal)
                displacement = RestrictDirection(displacement, settings.Direction, active.Hit.Normal);
            float rear = 0;
            if (active.CornerInfluence > 0 && displacement.Z < 0)
            {
                // Backward motion presses the folded lip and oral wall toward the teeth.
                // Increase resistance smoothly with compression while retaining the drag direction.
                rear = SmoothStep(Math.Clamp(-2 * displacement.Z / displacement.Length(), 0, 1));
                const float compressionDistance = .00027f;
                float response = 1 / MathF.Sqrt(1 - displacement.Z / compressionDistance);
                displacement *= 1 - rear * active.CornerInfluence * (1 - response);
            }
            var mirrored = Reflect(BindingDelta(active.PoseStart, displacement));
            var edits = active.Edits;
            edits.Clear();
            var weights = BlendGrabWeights(active, rear);
            edits.EnsureCapacity(weights.Length);
            foreach (var weight in weights)
            {
                int vertex = weight.Vertex;
                float sum = weight.Direct + weight.Mirror;
                var directMove = editingPose is { } posed
                    ? Vector3.TransformNormal(displacement, posed.Geometry.Inverse[vertex])
                    : AnchoredMove(active, vertex, delta, displacement, mirrored: false);
                var mirrorMove = settings.Brush is SculptBrush.Scale or SculptBrush.Rotate or SculptBrush.ElasticGrab or SculptBrush.Nudge
                    ? AnchoredMove(active, vertex, delta, displacement, mirrored: true) : mirrored;
                var move = (directMove * weight.Direct + mirrorMove * weight.Mirror) *
                    (MathF.Max(weight.Direct, weight.Mirror) / sum);
                if (EditingInPose && settings.Direction is SculptDirection.X or SculptDirection.Y or SculptDirection.Z)
                    move = RestrictDirection(move, settings.Direction, active.Hit.Normal);
                if (settings.Symmetric)
                    move.X *= MirrorPlaneWeight(vertex, settings.RadiusMetres);
                edits.Add(new(vertex, active.Prior[vertex].Offset + move * ((1 - mask[vertex]) * protection[vertex]), mask[vertex]));
            }
            return ApplyBrushEdits(active, edits, rear);
        }

        if (settings.StrokeMethod == SculptStrokeMethod.Stamp)
            return false;
        if (settings.StabilizePixels > 0)
        {
            var lead = end - active.Last;
            float gap = lead.Length();
            if (gap <= settings.StabilizePixels)
            {
                active.Pressure = pressure;
                return changed;
            }
            end -= lead * (settings.StabilizePixels / gap);
        }
        var segment = end - active.Last;
        float length = segment.Length();
        if (settings.StrokeMethod == SculptStrokeMethod.Airbrush)
        {
            active.Last = end;
            active.Pressure = pressure;
            if (length > 0)
                active.Motion = segment / length;
            return false;
        }
        if (length > 0)
        {
            active.Motion = Vector2.Normalize(segment);
            float step = StrokeSpacing(active, active.Pressure);
            float travelled = MathF.Max(0, step - active.Travel);
            float lastDab = -active.Travel;
            while (travelled <= length)
            {
                float fraction = travelled / length;
                float samplePressure = active.Pressure + (pressure - active.Pressure) * fraction;
                var point = active.Last + segment * fraction;
                if (TryPickSurface(active.Camera, active.Size, point, out var pick, settings.MouthRegion))
                    changed |= Dab(active, pick, samplePressure);
                lastDab = travelled;
                travelled += StrokeSpacing(active, samplePressure);
            }
            active.Travel = Math.Clamp(length - lastDab, 0, StrokeSpacing(active, pressure));
            active.Last = end;
        }
        active.Pressure = pressure;
        return changed;
    }

    private static float StrokeSpacing(Stroke active, float pressure) =>
        active.Settings.PressureRadius ? MathF.Max(1, active.Spacing * PressureRadiusFactor(pressure)) : active.Spacing;

    internal bool TickStroke(bool temporarySmooth = false) => !temporarySmooth &&
        stroke is { Settings.StrokeMethod: SculptStrokeMethod.Airbrush } active &&
        !IsAnchoredBrush(active.Settings.Brush) &&
        TryPickSurface(active.Camera, active.Size, active.Last, out var pick, active.Settings.MouthRegion) &&
        Dab(active, pick, active.Pressure);

    internal bool EndStroke(bool commit)
    {
        if (stroke is not { } active)
            return false;
        stroke = null;
        LastStrokeLimited = commit && (strokeWasLimited || active.Limited);
        var changes = active.History.Select(item => new Change(item.Key, item.Value.Offset, offsets[item.Key],
            item.Value.Mask, mask[item.Key])).Where(Changed).ToArray();
        if (commit)
            Record(changes);
        else
            Apply(changes, after: false);
        return changes.Length > 0;
    }

    internal bool Undo(bool isRedo)
    {
        var source = isRedo ? redo : undo;
        if (stroke is not null || !source.TryPop(out var changes))
            return false;
        Apply(changes, isRedo);
        (isRedo ? undo : redo).Push(changes);
        return true;
    }

    internal bool Reset() => Replace((_, _, _) => default);
    internal void RememberRestoreShape() => restoreOffsets = HasChanges ? CopyOffsets() : null;
    internal bool ClearMask() => EditSculptMask(SculptMaskOperation.Clear);
    internal bool InvertMask() => EditSculptMask(SculptMaskOperation.Invert);

    internal bool ReplaceOffsets(Vector3[] next, float[]? nextMask = null, bool record = true)
    {
        if (next.Length != offsets.Length || next.Any(offset => !float.IsFinite(offset.LengthSquared())) ||
            protectBoundary && basis.CollarVertices.Any(vertex => next[vertex] != Vector3.Zero) ||
            nextMask is not null && (nextMask.Length != offsets.Length || nextMask.Any(value => !float.IsFinite(value) || value is < 0 or > 1)))
            throw new InvalidDataException("雕刻位移与原始顶点或头颈接缝不匹配。");
        return Replace((vertex, _, oldMask) => new(next[vertex], nextMask?[vertex] ?? oldMask), record);
    }

    internal void SetSharedVertex(int vertex, Vector3 offset, float newMask) => Set(vertex, offset, newMask, notify: false);

    private bool Replace(Func<int, Vector3, float, Prior> update, bool record = true)
    {
        if (stroke is not null)
            return false;
        var changes = record ? new List<Change>() : null;
        bool changed = false;
        for (int vertex = 0; vertex < positions.Length; vertex++)
        {
            var next = update(vertex, offsets[vertex], mask[vertex]);
            changed |= Set(vertex, next.Offset, next.Mask, changes);
        }
        if (changes is not null)
            Record([.. changes]);
        return changed;
    }

    private static bool Changed(Change change) => change.Before != change.After || change.MaskBefore != change.MaskAfter;

    private void Record(Change[] changes)
    {
        if (changes.Length == 0)
            return;
        undo.Push(changes);
        redo.Clear();
    }

    private void Apply(Change[] changes, bool after)
    {
        foreach (var change in changes)
            Set(change.Vertex, after ? change.After : change.Before, after ? change.MaskAfter : change.MaskBefore);
    }

    private bool Set(int vertex, Vector3 offset, float newMask, List<Change>? record = null, bool notify = true)
    {
        var before = offsets[vertex];
        float oldMask = mask[vertex];
        if (before == offset && oldMask == newMask)
            return false;
        record?.Add(new(vertex, before, offset, oldMask, newMask));
        maskedVertices += (newMask == 0 ? 0 : 1) - (oldMask == 0 ? 0 : 1);
        mask[vertex] = newMask;
        if (before != offset)
        {
            changedVertices += (offset == Vector3.Zero ? 0 : 1) - (before == Vector3.Zero ? 0 : 1);
            previewOffsets = null;
            offsets[vertex] = offset;
            positions[vertex] = basis.Positions[vertex] + offset;
            normalsDirty[vertex] = true;
            foreach (int adjacent in neighbours[vertex])
                normalsDirty[adjacent] = true;
            foreach (int triangle in incident[vertex])
                index.MarkDirty(triangle / 3);
            UpdateEditingPose(vertex, offset);
        }
        if (notify)
            SharedVertexChanged?.Invoke(vertex, offset, newMask);
        return true;
    }

    private void Remember(Stroke active, int vertex)
    {
        var prior = new Prior(offsets[vertex], mask[vertex]);
        active.Prior.TryAdd(vertex, prior);
        if (active.History != active.Prior)
            active.History.TryAdd(vertex, prior);
    }

    private bool Dab(Stroke active, TrianglePick pick, float pressure)
    {
        var settings = DabSettings(active.Settings, active.Camera, active.Size, pick.Hit.Position, pressure);
        active.BrushSettings = settings;
        active.MouthStroke = HitsMouth(pick);
        if (settings.Brush is SculptBrush.ClayStrips or SculptBrush.FineCrease)
        {
            var motion = active.Motion;
            active.DabTangent = motion == Vector2.Zero ? Vector3.Zero : active.Camera.DragOnPlane(pick.Hit.Position,
                Point.Round(new PointF(motion.X * 64, motion.Y * 64)), active.Size);
        }
        var weights = BrushWeights(active, pick);
        PrepareBrushPlanes(active, pick, weights);
        var smoothedOffsets = active.Fairing is { SurfaceAtStart: null }
            ? PrepareSmoothedOffsets(weights, settings.RadiusMetres) : null;
        var next = active.Edits;
        next.Clear();
        next.EnsureCapacity(weights.Length);
        float direction = settings.Invert ? -1 : 1;
        float inflateStep = settings.RadiusMetres * (faceShapeCheck is null ? .11f : .045f);
        var mouthNormal = active.MouthStroke && settings.Brush == SculptBrush.Inflate ? MouthDabNormal(pick, settings.RadiusMetres) : default;
        foreach (var weight in weights)
        {
            int vertex = weight.Vertex;
            float influence = MathF.Max(weight.Direct, weight.Mirror) * settings.Strength;
            if (settings.Brush == SculptBrush.Mask)
            {
                float value = Math.Clamp(mask[vertex] + influence * direction * .32f, 0, 1);
                next.Add(new(vertex, offsets[vertex], value));
                continue;
            }
            influence *= (1 - mask[vertex]) * protection[vertex];
            if (influence <= 0)
                continue;
            if (settings.Brush == SculptBrush.Restore)
            {
                var target = restoreOffsets?[vertex] ?? Vector3.Zero;
                var before = offsets[vertex];
                if (before != target)
                    next.Add(new(vertex, influence >= 1 ? target : before + (target - before) * influence, mask[vertex]));
                continue;
            }
            Vector3 delta;
            if (active.Fairing is { } fairing)
                delta = FairingDelta(fairing, vertex, influence, smoothedOffsets);
            else
            {
                var normal = CurrentNormal(vertex);
                if (mouthNormal != Vector3.Zero && faceContacts!.IsMouthVertex(vertex))
                {
                    var coherent = weight.Direct >= weight.Mirror ? mouthNormal : Reflect(mouthNormal);
                    normal = Vector3.Lerp(coherent, normal, .25f);
                }
                delta = settings.Brush == SculptBrush.Inflate ? normal * (influence * direction * inflateStep) :
                    BrushDelta(active, pick, weight, normal, influence, direction);
            }
            if (settings.Symmetric)
                delta.X *= MirrorPlaneWeight(vertex, settings.RadiusMetres);
            next.Add(new(vertex, offsets[vertex] + delta, mask[vertex]));
        }

        if (settings.Brush == SculptBrush.Smooth && settings.PreserveVolume)
            CorrectSmoothingVolume(next, weights, settings);
        return ApplyBrushEdits(active, next);
    }

    private Vector3 MouthDabNormal(TrianglePick pick, float radius)
    {
        // Use the authored surface around the hit, so successive dabs do not amplify their own normal changes.
        var centre = pick.Hit.Position;
        float limit = radius * radius * .16f;
        var sum = Vector3.Zero;
        var count = 0;
        foreach (int vertex in SculptMouthSurface.OuterRim)
            if (Vector3.DistanceSquared(positions[vertex], centre) < limit &&
                Vector3.Dot(authoredNormals[vertex], pick.Hit.Normal) > 0)
            {
                sum += authoredNormals[vertex];
                count++;
            }
        return Unit(sum + pick.Hit.Normal * Math.Max(1, count / 2f), pick.Hit.Normal);
    }

    private bool HitsMouth(TrianglePick pick) => faceContacts?.HitsMouth(pick.Triangle, BindingHit(pick).Position, positions) == true;

    private bool ApplyBrushEdits(Stroke active, List<BrushEdit> edits, float rear = 0)
    {
        var guard = active.Settings.Brush != SculptBrush.Mask && active.Settings.ProtectRig ? faceShapeCheck : null;
        bool anchored = IsAnchoredBrush(active.Settings.Brush);
        bool wholeMouth = active.Settings.Brush == SculptBrush.MouthDepth;
        if (guard is not null)
        {
            if (active.Settings.MouthRegion == SculptMouthRegion.Auto && active.Settings.Brush != SculptBrush.Restore)
                faceContacts?.Couple(edits, offsets, mask, protection, anchored ? active.Prior : null, active.MouthStroke,
                    rear * active.CornerInfluence);
            if (wholeMouth)
                faceContacts?.Couple(edits, offsets, mask, protection, active.Prior, smoothMouth: false, cornerInfluence: 0);
            edits.RemoveAll(edit => !IsInSculptStrokeScope(active, edit.Vertex) || !CanMoveVertexInPose(edit.Vertex));
            if (active.CornerGrab.Length != 0 || EditingInPose && anchored)
            {
                var edited = edits.Select(edit => edit.Vertex).ToHashSet();
                foreach (var (vertex, prior) in active.Prior)
                    if (offsets[vertex] != prior.Offset && !edited.Contains(vertex))
                        edits.Add(new(vertex, prior.Offset, prior.Mask));
            }
        }
        if (active.Fairing is { } fairing)
        {
            edits.RemoveAll(edit => !IsInSculptStrokeScope(active, edit.Vertex));
            active.Limited |= ConstrainFairing(fairing, edits);
        }
        if (guard is not null)
            active.Limited = guard.Protect(edits, positions, offsets, anchored ? active.Prior : null,
                includeHalfPurse: active.Settings.Brush == SculptBrush.Roll || wholeMouth,
                preserveField: wholeMouth || active.ProtectBroadGrab,
                broadGrab: active.ProtectBroadGrab ? active : null) ||
                !anchored && active.Limited;

        if (EditingInPose)
        {
            edits.RemoveAll(edit => !IsInSculptStrokeScope(active, edit.Vertex));
            if (active.Settings.ProtectRig)
                active.Limited |= LimitPoseEdits(active, edits);
        }
        bool changed = false;
        foreach (var edit in edits)
        {
            if (!IsInSculptStrokeScope(active, edit.Vertex) ||
                edit.Offset == offsets[edit.Vertex] && edit.Mask == mask[edit.Vertex])
                continue;
            Remember(active, edit.Vertex);
            changed |= Set(edit.Vertex, edit.Offset, edit.Mask);
        }
        return changed;
    }

    private static GrabWeight[] BlendGrabWeights(Stroke active, float rear)
    {
        if (rear == 0 || active.CornerGrab.Length == 0)
            return active.Grab;
        if (rear == 1)
            return active.CornerGrab;
        var mixed = new Dictionary<int, GrabWeight>(active.CornerGrab.Length);
        float front = 1 - rear;
        foreach (var weight in active.Grab)
            mixed[weight.Vertex] = new(weight.Vertex, weight.Direct * front, weight.Mirror * front);
        foreach (var weight in active.CornerGrab)
        {
            var prior = mixed.GetValueOrDefault(weight.Vertex);
            mixed[weight.Vertex] = new(weight.Vertex, prior.Direct + weight.Direct * rear, prior.Mirror + weight.Mirror * rear);
        }
        return mixed.Values.ToArray();
    }

    private GrabWeight[] BrushWeights(Stroke active, TrianglePick pick, bool expandCorner = false)
    {
        var settings = active.BrushSettings;
        var samplePoints = PickPositions;
        float radius = settings.RadiusMetres;
        var weights = new Dictionary<int, GrabWeight>();
        bool sphere = settings.Falloff == SculptFalloff.Sphere;
        bool projected = settings.Falloff == SculptFalloff.Projected;
        bool connectedGrab = !settings.ProtectRig && !EditingInPose &&
            settings.Brush is SculptBrush.Grab or SculptBrush.ElasticGrab or SculptBrush.Nudge;
        float core = FalloffCore(settings);
        float hardness = Math.Clamp(settings.Hardness, 0, 1);
        float exponent = hardness < .35f ? .55f + hardness * (.45f / .35f) : 1 + (hardness - .35f) * (1.20f / .65f);
        active.MirroredDab = null;
        if (settings.FaceSetOnly && active.FaceSetTriangle < 0)
            active.FaceSetTriangle = pick.Triangle;
        if (!settings.FaceSetOnly || SameSculptFaceSet(pick.Triangle, active.FaceSetTriangle))
        {
            Sample(pick, mirrored: false);
            if (settings.Symmetric && TryMirrorBrushPick(pick, radius, settings.MouthRegion, out var mirror))
            {
                if (settings.FaceSetOnly && active.MirrorFaceSetTriangle < 0)
                    active.MirrorFaceSetTriangle = mirror.Triangle;
                if (!settings.FaceSetOnly || SameSculptFaceSet(mirror.Triangle, active.MirrorFaceSetTriangle))
                {
                    active.MirroredDab = mirror.Hit;
                    Sample(mirror, mirrored: true);
                }
            }
        }
        return weights.Values.ToArray();

        Vector3 EyeAt(Vector3 point, bool mirrored) => mirrored
            ? ReflectPoint(active.Camera.RayEyeAt(ReflectPoint(point))) : active.Camera.RayEyeAt(point);

        void Sample(TrianglePick centre, bool mirrored)
        {
            var contacts = settings.Brush == SculptBrush.Mask || !settings.ProtectRig ? null : faceContacts;
            bool mouthHit = contacts is not null && HitsMouth(centre);
            var bindHit = BindingHit(centre);
            // A grabbed mouth corner shares skin with both lips and the cheek. Give that
            // junction a soft outer transition so its visible contour can move together.
            float cornerInfluence = expandCorner
                ? contacts?.MouthCornerInfluence(bindHit.Position, positions) ?? 0 : 0;
            float support = radius + MathF.Min(radius * .80f, .014f) * cornerInfluence;
            float reach = projected ? support * 3 : sphere
                ? connectedGrab ? float.PositiveInfinity : support * (mouthHit ? 2 : 1.30f)
                : support;
            var view = projected ? Unit(centre.Hit.Position - EyeAt(centre.Hit.Position, mirrored), Vector3.UnitZ) : default;
            var direct = contacts?.DirectInfluence(bindHit.Position, positions, mouthHit) ?? (1f, 1f);
            var distances = new Dictionary<int, float>();
            var queue = new PriorityQueue<int, float>();
            var patch = connectedGrab && settings.FrontOnly ? new Dictionary<int, GrabPatchPoint>() : null;
            foreach (int vertex in basis.Triangles.AsSpan(centre.Triangle * 3, 3))
                Visit(vertex, Vector3.Distance(samplePoints[vertex], centre.Hit.Position));

            while (queue.TryDequeue(out int vertex, out float distance))
            {
                if (distance != distances[vertex])
                    continue;
                float radialDistance = BrushDistance(vertex, distance);
                float regionWeight = settings.MouthRegion == SculptMouthRegion.Auto ? 1 :
                    faceContacts!.LipMobility(settings.MouthRegion, vertex);
                if (radialDistance < support && regionWeight > 0)
                {
                    float facing = settings.FrontOnly
                        ? MathF.Max(FrontWeight(vertex, EyeAt(samplePoints[vertex], mirrored), settings.IgnoreOcclusion),
                            contacts?.ContactVisibility(vertex, direct, mouthHit) ?? 0)
                        : 1;
                    // Contact remains active even when the hit triangle is grazing or already folded.
                    if (!settings.ProtectRig && (connectedGrab || facing == 0) &&
                        basis.Triangles.AsSpan(centre.Triangle * 3, 3).Contains(vertex))
                        facing = 1;
                    if (facing > 0 || patch is not null)
                    {
                        float normalized = radialDistance / support;
                        float falloff = sphere ? SmoothStep(1 - MathF.Pow(Math.Clamp((normalized - core) / (1 - core), 0, 1),
                            .55f + MathF.Min(.35f, hardness) * (.45f / .35f))) :
                            SmoothStep(1 - MathF.Pow(normalized, exponent));
                        falloff = ShapeBrushFalloff(active, centre.Hit, vertex, normalized, core, falloff, mirrored);
                        if (patch is not null)
                            patch.Add(vertex, new(falloff * facing, falloff));
                        else
                            AddWeight(vertex, falloff * facing * regionWeight * (contacts?.Influence(vertex, direct) ?? 1));
                    }
                }
                foreach (int next in neighbours[vertex])
                    Visit(next, distance + Vector3.Distance(samplePoints[vertex], samplePoints[next]));
            }

            if (patch is not null)
            {
                FollowGrabPatch(patch, samplePoints, support);
                foreach (var (vertex, point) in patch)
                    AddWeight(vertex, point.Weight);
            }

            float BrushDistance(int vertex, float pathDistance)
            {
                var offset = samplePoints[vertex] - centre.Hit.Position;
                return projected ? (offset - view * Vector3.Dot(view, offset)).Length() : sphere ? offset.Length() : pathDistance;
            }

            void AddWeight(int vertex, float influence)
            {
                if (influence <= 0)
                    return;
                var item = weights.GetValueOrDefault(vertex);
                weights[vertex] = mirrored ? new(vertex, item.Direct, influence) : new(vertex, influence, item.Mirror);
            }

            void Visit(int vertex, float distance)
            {
                if (distance >= reach || distances.TryGetValue(vertex, out float prior) && prior <= distance ||
                    !IsSculptVertexVisible(vertex) ||
                    connectedGrab && (sphere || projected) && BrushDistance(vertex, distance) >= support ||
                    settings.FaceSetOnly && !InSculptFaceSet(vertex, centre.Triangle) ||
                    settings.MouthRegion != SculptMouthRegion.Auto &&
                    !faceContacts!.ContainsLipVertex(settings.MouthRegion, vertex))
                    return;
                distances[vertex] = distance;
                queue.Enqueue(vertex, distance);
            }
        }
    }

    internal static float FalloffCore(SculptSettings settings)
    {
        if (settings.Curve != SculptFalloffCurve.Existing)
            return Math.Clamp(settings.Hardness, 0, 1) * .75f;
        if (settings.Falloff == SculptFalloff.Sphere)
            return Math.Clamp((settings.Hardness - .35f) / .65f, 0, 1) * .72f;
        return .20f + .52f * settings.Hardness;
    }

    private float FrontWeight(int vertex, Vector3 eye, bool ignoreOcclusion)
    {
        var toPoint = PickPositions[vertex] - eye;
        float depth = toPoint.Length();
        if (depth <= 1e-5f)
            return 0;
        var direction = toPoint / depth;
        // Check front faces and a nearer triangle separately. The latter protects adjacent folded surfaces.
        float facing = Vector3.Dot(PickNormal(vertex), direction);
        if (facing >= .07f || !ignoreOcclusion && PickIndex.Raycast(eye, direction, depth - .0004f,
            out _, out _, out _, visibleSculptTriangles))
            return 0;
        return SmoothStep(1 - Math.Clamp(facing / .07f, 0, 1));
    }

    private readonly record struct TrianglePick(int Triangle, SculptHit Hit, Vector3 Barycentric);

    private bool TryPickSurface(Camera camera, Size size, Vector2 pixel, out TrianglePick pick,
        SculptMouthRegion region = SculptMouthRegion.Auto)
    {
        pick = default;
        if (pixel.X < 0 || pixel.X >= size.Width || pixel.Y < 0 || pixel.Y >= size.Height ||
            !Matrix4x4.Invert(camera.Matrix(size), out var inverse))
            return false;
        float x = (pixel.X + .5f) / size.Width * 2 - 1;
        float y = 1 - (pixel.Y + .5f) / size.Height * 2;
        var start = Unproject(0);
        bool infinite = float.IsPositiveInfinity(camera.ClipPlanes.Far);
        var ray = Unproject(infinite ? .5f : 1) - start;
        float length = ray.Length();
        if (!(length > 0) || !float.IsFinite(length))
            return false;
        var direction = ray / length;
        if (!PickIndex.Raycast(start, direction, infinite ? float.PositiveInfinity : length,
            out int triangle, out float distance, out var weights, visibleSculptTriangles))
            return false;
        if (region != SculptMouthRegion.Auto && faceContacts?.ContainsLipTriangle(region, triangle) != true)
            return false;
        int first = triangle * 3;
        int a = basis.Triangles[first], b = basis.Triangles[first + 1], c = basis.Triangles[first + 2];
        var triangleNormal = FaceNormal(PickPositions, a, b, c);
        var normalsForPick = PickAuthoredNormals;
        var authored = normalsForPick[a] + normalsForPick[b] + normalsForPick[c];
        if (Vector3.Dot(FaceNormal(PickBasisPositions, a, b, c), authored) < 0)
            triangleNormal = -triangleNormal;
        if (Vector3.Dot(triangleNormal, direction) >= 0)
        {
            if (!twoSidedHits)
                return false;
            triangleNormal = -triangleNormal;
        }
        var normal = Unit(PickNormal(a) * weights.X + PickNormal(b) * weights.Y + PickNormal(c) * weights.Z,
            Unit(triangleNormal, -direction));
        if (twoSidedHits && Vector3.Dot(normal, direction) >= 0)
            normal = Unit(triangleNormal, -direction);
        pick = new(triangle, new(start + direction * distance, normal), weights);
        return true;

        Vector3 Unproject(float depth)
        {
            var value = Vector4.Transform(new Vector4(x, y, depth, 1), inverse);
            return new Vector3(value.X, value.Y, value.Z) / value.W;
        }
    }

    private bool TryMirrorPick(SculptHit hit, float radius, out TrianglePick pick, SculptMouthRegion region = SculptMouthRegion.Auto)
    {
        pick = default;
        var position = ReflectPoint(hit.Position);
        var reflectedNormal = Reflect(hit.Normal);
        float range = Math.Clamp(radius * .5f, .008f, .045f);
        int side = MathF.Abs(position.X - MirrorPlaneX) < .00025f ? 0 : Math.Sign(position.X - MirrorPlaneX);
        var triangles = region == SculptMouthRegion.Auto ? null : faceContacts?.LipTriangles(region);
        if (region != SculptMouthRegion.Auto && triangles is null ||
            !index.Closest(position, reflectedNormal, range, MirrorPlaneX, side, out int triangle, out var weights, out var matched,
                triangles, visibleSculptTriangles))
            return false;
        var normal = HitNormal(triangle, weights, reflectedNormal);
        if (Vector3.Dot(normal, reflectedNormal) < .45f)
            return false;
        pick = new(triangle, new(matched, normal), weights);
        return true;
    }

    private Vector3 HitNormal(int triangle, Vector3 weights, Vector3 fallback)
    {
        int i = triangle * 3;
        return Unit(CurrentNormal(basis.Triangles[i]) * weights.X + CurrentNormal(basis.Triangles[i + 1]) * weights.Y +
            CurrentNormal(basis.Triangles[i + 2]) * weights.Z, fallback);
    }

    private Vector3 CurrentNormal(int vertex)
    {
        if (!normalsDirty[vertex])
            return workingNormals[vertex];
        var normal = Vector3.Zero;
        foreach (int i in incident[vertex])
            normal += FaceNormal(positions, basis.Triangles[i], basis.Triangles[i + 1], basis.Triangles[i + 2]);
        normalsDirty[vertex] = false;
        return workingNormals[vertex] = NormalWithChange(authoredNormals[vertex], vertex, normal);
    }

    private Vector3 NormalWithChange(Vector3 normal, int vertex, Vector3 changed)
    {
        var original = originalNormals[vertex];
        if (original == changed || original.LengthSquared() <= 1e-20f || changed.LengthSquared() <= 1e-20f)
            return normal;
        float sign = Vector3.Dot(authoredNormals[vertex], original) < 0 ? -1 : 1;
        return Unit(normal + sign * (Vector3.Normalize(changed) - Vector3.Normalize(original)), normal);
    }

    internal Scene BuildPreview(Vector3[] deltas, CancellationToken token = default)
    {
        if (deltas.Length != basis.Positions.Length)
            throw new ArgumentException("雕刻位移数量与网格不同。", nameof(deltas));
        if (deltas.All(delta => delta == Vector3.Zero))
            return neutral;
        var affected = new bool[deltas.Length];
        var normals = new Vector3[deltas.Length];
        for (int vertex = 0; vertex < deltas.Length; vertex++)
        {
            if ((vertex & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if (deltas[vertex] == Vector3.Zero)
                continue;
            affected[vertex] = true;
            foreach (int next in neighbours[vertex])
                affected[next] = true;
        }
        for (int vertex = 0; vertex < affected.Length; vertex++)
        {
            if (!affected[vertex])
                continue;
            var normal = Vector3.Zero;
            foreach (int i in incident[vertex])
            {
                var a = At(basis.Triangles[i]);
                var b = At(basis.Triangles[i + 1]);
                var c = At(basis.Triangles[i + 2]);
                normal += Vector3.Cross(b - a, c - a);
            }
            normals[vertex] = normal;
        }

        var vertices = (Vertex[])neutral.Vertices.Clone();
        int firstAffectedRender = int.MaxValue, lastAffectedRender = -1;
        var restPositions = neutral.RestPositions.Length == vertices.Length ? (Vector3[])neutral.RestPositions.Clone() : neutral.RestPositions;
        for (int i = 0; i < basis.RenderToRaw.Length; i++)
        {
            int raw = basis.RenderToRaw[i];
            if (raw < 0 || !affected[raw])
                continue;
            int render = renderOffset + i;
            firstAffectedRender = Math.Min(firstAffectedRender, render);
            lastAffectedRender = render;
            var current = vertices[render];
            vertices[render] = current with { Position = current.Position + deltas[raw],
                Normal = NormalWithChange(current.Normal, raw, normals[raw]) };
            if (restPositions.Length == vertices.Length)
                restPositions[render] += deltas[raw];
        }
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var vertex in vertices)
        {
            minimum = Vector3.Min(minimum, vertex.Position);
            maximum = Vector3.Max(maximum, vertex.Position);
        }
        return neutral with { Vertices = vertices, Minimum = minimum, Maximum = maximum, RestPositions = restPositions,
            LiveFace = UpdateLayout(neutral.LiveFace), LiveBody = UpdateLayout(neutral.LiveBody) };

        Vector3 At(int raw) => basis.Positions[raw] + deltas[raw];

        LiveVertexLayout? UpdateLayout(LiveVertexLayout? layout)
        {
            if (layout is not { Lod: 0 } || layout.VertexStart > lastAffectedRender ||
                layout.VertexStart + layout.Indices.Length <= firstAffectedRender)
                return layout;
            Vector3[]? rest = null, changedNormals = null;
            for (int i = 0; i < layout.Rest.Length; i++)
            {
                int local = layout.VertexStart + i - renderOffset;
                if ((uint)local >= (uint)basis.RenderToRaw.Length)
                    continue;
                int raw = basis.RenderToRaw[local];
                if (raw < 0 || !affected[raw])
                    continue;
                rest ??= (Vector3[])layout.Rest.Clone();
                changedNormals ??= (Vector3[])layout.Normals.Clone();
                rest[i] += deltas[raw];
                changedNormals[i] = NormalWithChange(changedNormals[i], raw, normals[raw]);
            }
            return rest is null ? layout : layout with { Rest = rest, Normals = changedNormals! };
        }
    }

    private float[] CollarProtection(CancellationToken token)
    {
        const float fade = .012f;
        var distances = new float[positions.Length];
        Array.Fill(distances, fade);
        var queue = new PriorityQueue<int, float>();
        foreach (int vertex in basis.CollarVertices)
        {
            distances[vertex] = 0;
            queue.Enqueue(vertex, 0);
        }
        while (queue.TryDequeue(out int vertex, out float distance))
        {
            token.ThrowIfCancellationRequested();
            if (distance != distances[vertex])
                continue;
            foreach (int next in neighbours[vertex])
            {
                float nextDistance = distance + Vector3.Distance(positions[vertex], positions[next]);
                if (nextDistance >= distances[next])
                    continue;
                distances[next] = nextDistance;
                queue.Enqueue(next, nextDistance);
            }
        }
        return Array.ConvertAll(distances, distance =>
        {
            float t = distance / fade;
            return t * t * (3 - 2 * t);
        });
    }

    private static float FindMirrorPlane(Scene scene, DnaSculptBasis basis)
    {
        var rig = scene.BodyRig ?? scene.FaceRig;
        if (rig is not null)
        {
            int neck = Array.FindIndex(rig.Joints, joint => joint.Name.Equals("neck_01", StringComparison.OrdinalIgnoreCase));
            if (neck >= 0 && neck < rig.Positions.Length && float.IsFinite(rig.Positions[neck].X))
                return rig.Positions[neck].X;
        }
        var centre = basis.CollarVertices.Length > 0
            ? basis.CollarVertices.Select(vertex => basis.Positions[vertex].X).ToArray()
            : Array.ConvertAll(basis.Positions, point => point.X);
        return (centre.Min() + centre.Max()) * .5f;
    }

    private float MirrorPlaneWeight(int vertex, float radius) =>
        SmoothStep(Math.Clamp(MathF.Abs(basis.Positions[vertex].X - MirrorPlaneX) / (radius * .2f), 0, 1));
    private Vector3 ReflectPoint(Vector3 value) => value with { X = 2 * MirrorPlaneX - value.X };
    private static Vector3 Reflect(Vector3 value) => value with { X = -value.X };
    private static float SmoothStep(float t) => t * t * (3 - 2 * t);
    private static Vector3 FaceNormal(Vector3[] points, int a, int b, int c) => Vector3.Cross(points[b] - points[a], points[c] - points[a]);
    private static Vector3 Unit(Vector3 value, Vector3 fallback) => value.LengthSquared() > 1e-20f ? Vector3.Normalize(value) : fallback;

    // A fixed hierarchy with bounds refitted only along branches touched by a stroke.
    internal static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out Vector3 weights)
    {
        var ab = b - a;
        var ac = c - a;
        var normal = Vector3.Cross(ab, ac);
        float area = normal.LengthSquared();
        if (area > 1e-20f)
        {
            var ap = p - a;
            float v = Vector3.Dot(Vector3.Cross(ap, ac), normal) / area;
            float w = Vector3.Dot(Vector3.Cross(ab, ap), normal) / area;
            if (v >= 0 && w >= 0 && v + w <= 1)
            {
                weights = new(1 - v - w, v, w);
                return a + ab * v + ac * w;
            }
        }
        float edgeAB = AlongEdge(a, b), edgeAC = AlongEdge(a, c), edgeBC = AlongEdge(b, c);
        var onAB = Vector3.Lerp(a, b, edgeAB);
        var onAC = Vector3.Lerp(a, c, edgeAC);
        var onBC = Vector3.Lerp(b, c, edgeBC);
        float dAB = Vector3.DistanceSquared(p, onAB), dAC = Vector3.DistanceSquared(p, onAC), dBC = Vector3.DistanceSquared(p, onBC);
        if (dAB <= dAC && dAB <= dBC)
        {
            weights = new(1 - edgeAB, edgeAB, 0);
            return onAB;
        }
        if (dAC <= dBC)
        {
            weights = new(1 - edgeAC, 0, edgeAC);
            return onAC;
        }
        weights = new(0, 1 - edgeBC, edgeBC);
        return onBC;

        float AlongEdge(Vector3 start, Vector3 end)
        {
            var edge = end - start;
            float length = edge.LengthSquared();
            return length > 1e-20f ? Math.Clamp(Vector3.Dot(p - start, edge) / length, 0, 1) : 0;
        }
    }

    private sealed class SurfaceIndex
    {
        private readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count, int Left, int Right, int Parent);
        private readonly Vector3[] points, normals;
        private readonly int[] corners, order, leaves;
        private readonly List<Node> nodes = [];
        private readonly bool[] dirty;

        internal SurfaceIndex(Vector3[] points, Vector3[] normals, int[] corners, CancellationToken token)
        {
            this.points = points;
            this.normals = normals;
            this.corners = corners;
            order = Enumerable.Range(0, corners.Length / 3).ToArray();
            leaves = new int[order.Length];
            var centres = Array.ConvertAll(order, triangle => (points[corners[triangle * 3]] +
                points[corners[triangle * 3 + 1]] + points[corners[triangle * 3 + 2]]) / 3);
            Build(0, order.Length, -1);
            dirty = new bool[nodes.Count];

            int Build(int start, int count, int parent)
            {
                token.ThrowIfCancellationRequested();
                int node = nodes.Count;
                nodes.Add(new(default, default, start, count, -1, -1, parent));
                if (count <= 12)
                {
                    for (int i = start; i < start + count; i++)
                        leaves[order[i]] = node;
                    nodes[node] = LeafBounds(nodes[node]);
                    return node;
                }
                var min = new Vector3(float.PositiveInfinity);
                var max = new Vector3(float.NegativeInfinity);
                for (int i = start; i < start + count; i++)
                {
                    min = Vector3.Min(min, centres[order[i]]);
                    max = Vector3.Max(max, centres[order[i]]);
                }
                var extent = max - min;
                int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
                Array.Sort(order, start, count, Comparer<int>.Create((a, b) => centres[a][axis].CompareTo(centres[b][axis])));
                int split = count / 2;
                int left = Build(start, split, node), right = Build(start + split, count - split, node);
                nodes[node] = Join(nodes[node] with { Left = left, Right = right, Count = 0 });
                return node;
            }
        }

        internal void MarkDirty(int triangle)
        {
            for (int node = leaves[triangle]; node >= 0 && !dirty[node]; node = nodes[node].Parent)
                dirty[node] = true;
        }

        private Node LeafBounds(Node node)
        {
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (int i = node.Start; i < node.Start + node.Count; i++)
                foreach (int corner in corners.AsSpan(order[i] * 3, 3))
                {
                    min = Vector3.Min(min, points[corner]);
                    max = Vector3.Max(max, points[corner]);
                }
            return node with { Min = min, Max = max };
        }

        private Node Join(Node node) => node with { Min = Vector3.Min(nodes[node.Left].Min, nodes[node.Right].Min),
            Max = Vector3.Max(nodes[node.Left].Max, nodes[node.Right].Max) };

        private void Refit(int id)
        {
            if (!dirty[id])
                return;
            var node = nodes[id];
            if (node.Count == 0)
            {
                Refit(node.Left);
                Refit(node.Right);
                nodes[id] = Join(node);
            }
            else
                nodes[id] = LeafBounds(node);
            dirty[id] = false;
        }

        internal bool Raycast(Vector3 start, Vector3 direction, float maximum, out int triangle, out float depth, out Vector3 weights,
            bool[]? visible = null)
        {
            Refit(0);
            triangle = -1;
            depth = maximum;
            weights = default;
            if (visible is { Length: 0 })
                return false;
            Span<int> stack = stackalloc int[64];
            int count = 1;
            stack[0] = 0;
            while (count > 0)
            {
                var node = nodes[stack[--count]];
                if (!HitsBounds(node, start, direction, depth))
                    continue;
                if (node.Count == 0)
                {
                    stack[count++] = node.Left;
                    stack[count++] = node.Right;
                    continue;
                }
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    if (visible is not null && !visible[order[i]])
                        continue;
                    int corner = order[i] * 3;
                    var a = points[corners[corner]];
                    var ab = points[corners[corner + 1]] - a;
                    var ac = points[corners[corner + 2]] - a;
                    var cross = Vector3.Cross(direction, ac);
                    float det = Vector3.Dot(ab, cross);
                    if (MathF.Abs(det) < 1e-12f)
                        continue;
                    var offset = start - a;
                    float u = Vector3.Dot(offset, cross) / det;
                    if (u < 0 || u > 1)
                        continue;
                    var q = Vector3.Cross(offset, ab);
                    float v = Vector3.Dot(direction, q) / det;
                    if (v < 0 || u + v > 1)
                        continue;
                    float distance = Vector3.Dot(ac, q) / det;
                    if (distance <= 0 || distance >= depth)
                        continue;
                    depth = distance;
                    weights = new(1 - u - v, u, v);
                    triangle = order[i];
                }
            }
            return triangle >= 0;
        }

        internal bool Closest(Vector3 origin, Vector3 facing, float range, float plane, int side,
            out int triangle, out Vector3 weights, out Vector3 hit, bool[]? allowed = null, bool[]? visible = null)
        {
            Refit(0);
            triangle = -1;
            weights = hit = default;
            if (visible is { Length: 0 })
                return false;
            float best = range * range;
            Span<int> stack = stackalloc int[64];
            int count = 1;
            stack[0] = 0;
            while (count > 0)
            {
                var node = nodes[stack[--count]];
                if (Distance(node) >= best)
                    continue;
                if (node.Count == 0)
                {
                    bool leftCloser = Distance(nodes[node.Left]) <= Distance(nodes[node.Right]);
                    stack[count++] = leftCloser ? node.Right : node.Left;
                    stack[count++] = leftCloser ? node.Left : node.Right;
                    continue;
                }
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    if (allowed is not null && !allowed[order[i]] || visible is not null && !visible[order[i]])
                        continue;
                    int corner = order[i] * 3;
                    int a = corners[corner], b = corners[corner + 1], c = corners[corner + 2];
                    if (Vector3.Dot(normals[a] + normals[b] + normals[c], facing) < .9f)
                        continue;
                    var point = ClosestPointOnTriangle(origin, points[a], points[b], points[c], out var barycentric);
                    if ((point.X - plane) * side < -.00025f)
                        continue;
                    float distance = Vector3.DistanceSquared(origin, point);
                    if (distance >= best)
                        continue;
                    best = distance;
                    triangle = order[i];
                    weights = barycentric;
                    hit = point;
                }
            }
            return triangle >= 0;

            float Distance(Node node) => Vector3.DistanceSquared(origin, Vector3.Clamp(origin, node.Min, node.Max));
        }

        private static bool HitsBounds(Node node, Vector3 start, Vector3 direction, float far)
        {
            float near = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                float speed = direction[axis];
                float lo = node.Min[axis] - start[axis], hi = node.Max[axis] - start[axis];
                if (MathF.Abs(speed) < 1e-8f)
                {
                    if (lo > 0 || hi < 0)
                        return false;
                    continue;
                }
                float a = lo / speed, b = hi / speed;
                near = MathF.Max(near, MathF.Min(a, b));
                far = MathF.Min(far, MathF.Max(a, b));
                if (near > far)
                    return false;
            }
            return true;
        }
    }
}
