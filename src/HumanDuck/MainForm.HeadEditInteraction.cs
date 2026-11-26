using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private static readonly Vector3[] HeadAxes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly (int First, int Second, int Normal)[] HeadPlanes = [(0, 1, 2), (0, 2, 1), (1, 2, 0)];
    private const float HeadAxisLength = .024f;

    private readonly record struct HeadGizmoHandle(int Index, int Color, Point[] Pixels);

    private void StartHeadDrag(HeadEditor editor, Point pixel)
    {
        if (headDrag is not null || worker is null)
            return;
        if (editor.State.Operations.Length >= HeadEditing.MaxOperations)
        {
            status.Text = "本次塑形已达到上限，请先应用，再继续编辑";
            return;
        }
        var visible = worker.VisibleScene;
        var mode = headEditPanel.Mode;
        var axis = headEditPanel.AxisMask;
        if (editor.Sculpt)
            editor.Pin = HitHeadPin(editor, visible, pixel);
        else
        {
            var gizmo = HitHeadGizmo(editor, visible, pixel, mode);
            if (gizmo >= 0)
            {
                axis = HeadEditPanel.ConstraintMask(gizmo);
                headEditPanel.SetConstraintHandle(gizmo);
            }
            else if (gizmo == -1)
            {
                var pickedRegion = HitHeadRegion(editor, visible, pixel);
                bool selecting = mode == HeadEditMode.Scale ||
                    (mode != HeadEditMode.ScreenMove && pickedRegion != editor.Region);
                editor.Region = pickedRegion;
                if (selecting)
                {
                    editor.HoverGizmo = -1;
                    if (pickedRegion.HasValue)
                    {
                        headLandmarkPress = pixel;
                        CharacterToolInputSurface.Capture = true;
                    }
                    RefreshHeadEditPanel();
                    Draw();
                    return;
                }
            }
        }
        RefreshHeadEditPanel();
        if (CurrentHeadTarget(editor, visible) is not { } target ||
            camera.Project(target.Center, ViewSize) is not { } pivot)
        {
            Draw();
            return;
        }

        bool statistics = editor.Sculpt && editor.State.UsesStatisticalDrag;
        var statisticalTargets = statistics ? CaptureStatisticalDrag(editor, visible, headEditPanel.Symmetric) : null;
        if (statistics && statisticalTargets is null)
            return;
        bool paired = statisticalTargets is not null ? statisticalTargets.Length > 1 : editor.Sculpt
            ? Math.Abs(target.Center.X - editor.MirrorX) > .002f
            : editor.Region is { } region && FusionFace.Mirror(region) != region;
        var center = target.Center;
        float proportion = editor.State.Proportion;
        if (proportion != 1 && editor.ProportionFrame is { } frame)
            center = HeadEditing.UnscalePoint(center, proportion, frame);
        var radius = Vector3.Clamp(target.Radius, new(.002f), Vector3.One);
        var op = new HeadEditOperation(center, radius, Vector3.Zero, Quaternion.Identity, 1,
            editor.MirrorX, headEditPanel.Symmetric && paired ? 1u : 0u);
        headDrag = new(pixel, pivot, camera, ViewSize, mode, axis, target.Center, proportion, op,
            headEditPanel.Symmetric, headEditPanel.Speed) { Statistical = statisticalTargets };
        if (editor.Sculpt && editor.Pin is { } pin && statisticalTargets is null)
            headDrag.SculptPin = new(pin, op.Symmetric == 1 ? MirrorHeadVertex(editor, pin) : null);
        CharacterToolInputSurface.Capture = true;
        UpdateHeadEditControls();
        Draw();
    }

    private void MoveHeadDrag(HeadEditor editor, HeadEditDrag active, Point pixel)
    {
        var delta = new Point(pixel.X - active.Start.X, pixel.Y - active.Start.Y);
        var op = active.Operation;
        if (Math.Abs(delta.X) >= 2 || Math.Abs(delta.Y) >= 2)
        {
            var translation = Vector3.Zero;
            var rotation = Quaternion.Identity;
            float scale = 1;
            if (active.Mode is HeadEditMode.ScreenMove or HeadEditMode.AxisMove)
            {
                translation = active.Camera.DragOnPlane(active.DisplayCenter, delta, active.Size);
                if (active.Mode == HeadEditMode.AxisMove)
                    translation = ConstrainHeadTranslation(active, translation, delta);
                translation *= active.Speed / active.Proportion;
                if (active.Statistical is null)
                    translation = Vector3.Clamp(translation, -op.Radius * .45f, op.Radius * .45f);
                if (active.Symmetric && op.Symmetric == 0)
                    translation.X = 0;
            }
            else if (active.Mode == HeadEditMode.Rotate)
            {
                float angle = Math.Clamp(HeadDragAngle(active, pixel, delta) * active.Speed / .20f, -.45f, .45f);
                if (!active.Symmetric || op.Symmetric != 0 || active.Axis == Vector3.UnitX)
                    rotation = Quaternion.CreateFromAxisAngle(active.Axis, angle);
            }
            else
            {
                float change = delta.X - delta.Y;
                scale = Math.Clamp(1 + change * .006f * active.Speed / .20f, .75f, 1.25f);
            }
            op = op with { Translation = translation, Rotation = rotation, Scale = scale };
        }
        HeadEditOperation? draft = op == active.Operation ? null : op;
        if (active.Draft == draft)
            return;
        active.Draft = draft;
        if (active.Statistical is { } targets)
        {
            active.StatisticalPreview = draft is { } move ? StatisticalDragState(editor, targets, move.Translation) : editor.State;
            Draw();
        }
        RequestHeadPreview(editor);
    }

    private static Vector3 ConstrainHeadTranslation(HeadEditDrag active, Vector3 planeDelta, Point pixelDelta)
    {
        var movement = new Vector2(pixelDelta.X, pixelDelta.Y);
        if (active.Axis.X + active.Axis.Y + active.Axis.Z == 2)
        {
            var first = active.Axis.X > 0 ? Vector3.UnitX : Vector3.UnitY;
            var second = active.Axis.Z > 0 ? Vector3.UnitZ : Vector3.UnitY;
            var a = ProjectAxis(first);
            var b = ProjectAxis(second);
            if (a is { } u && b is { } v && MathF.Abs(Cross(u, v)) >= 16)
                return HeadAxisLength * (first * Cross(movement, v) + second * Cross(u, movement)) / Cross(u, v);
            return planeDelta * active.Axis;
        }
        if (ProjectAxis(active.Axis) is not { } projected)
            return planeDelta * active.Axis;
        float lengthSquared = projected.LengthSquared();
        float offset = lengthSquared >= 16
            ? Vector2.Dot(movement, projected) * HeadAxisLength / lengthSquared
            : (pixelDelta.X * active.Camera.ScreenXSign - pixelDelta.Y) * .0005f;
        return active.Axis * offset;

        Vector2? ProjectAxis(Vector3 axis) =>
            active.Camera.Project(active.DisplayCenter + axis * HeadAxisLength, active.Size) is { } tip
                ? new Vector2(tip.X - active.Pivot.X, tip.Y - active.Pivot.Y) : null;
    }

    private static float HeadDragAngle(HeadEditDrag active, Point pixel, Point delta)
    {
        if (PixelDistance(active.Start, active.Pivot) < 8)
            return Math.Clamp((delta.X * active.Camera.ScreenXSign - delta.Y) * .01f, -.45f, .45f);
        var first = new Vector2(active.Start.X - active.Pivot.X, active.Pivot.Y - active.Start.Y);
        var last = new Vector2(pixel.X - active.Pivot.X, active.Pivot.Y - pixel.Y);
        float angle = MathF.Atan2(first.X * last.Y - first.Y * last.X, Vector2.Dot(first, last));
        float sign = Vector3.Dot(active.Axis, active.Camera.Eye - active.Camera.Target) < 0 ? -1 : 1;
        return Math.Clamp(angle * sign * active.Camera.ScreenXSign, -.45f, .45f);
    }

    private bool EndHeadDrag(bool commit)
    {
        if (headDrag is not { } active || headEditor is not { } editor)
            return false;
        headDrag = null;
        editor.HoverGizmo = -1;
        if (active.Mode == HeadEditMode.ScreenMove)
        {
            editor.HoverPin = null;
            editor.HoverRegion = null;
        }
        CharacterToolInputSurface.Capture = false;
        if (active.Statistical is not null)
        {
            if (commit && active.StatisticalPreview is { } final && final != editor.State)
                editor.PendingStatistics = final;
            UpdateHeadEditControls();
            if (active.StatisticalPreview is not null)
                RequestHeadPreview(editor);
            else
                Draw();
            return true;
        }
        UpdateHeadEditControls();
        if (commit && active.Draft is { } op)
        {
            var state = editor.State;
            var pins = state.ManualPins ?? [];
            SculptPin[]? tracked = active.SculptPin is { } pin && pins.Length == state.Operations.Length
                ? [.. pins, pin] : null;
            ChangeHeadState(editor, state with { Operations = [.. state.Operations, op], ManualPins = tracked });
        }
        else if (active.Draft is not null)
            RequestHeadPreview(editor);
        else
            Draw();
        return true;
    }

    internal bool ToggleHeadLandmark(Point pixel)
    {
        if (headEditor is not { Sculpt: true } editor || worker is null || busy || headDrag is not null ||
            !CanManipulateHeadPreview(editor) || editor.PreviewRevision != editor.PresentedRevision)
            return false;
        var visible = worker.VisibleScene;
        if ((HitHeadPin(editor, visible, pixel) ?? PickHeadVertex(editor, visible, pixel)) is not { } vertex)
            return false;
        int mirror = MirrorHeadVertex(editor, vertex);
        var pins = editor.State.Pins;
        var statistics = editor.State.Statistics;
        if (pins.Contains(vertex))
        {
            pins = pins.Where(pin => pin != vertex && pin != mirror).ToArray();
            if (editor.State.UsesStatisticalDrag && statistics is { Length: > 0 })
            {
                var document = editor.Original.Document;
                int? first = document.TryGetHeadRawVertexIndex(vertex);
                int? second = document.TryGetHeadRawVertexIndex(mirror);
                if (statistics.Any(target => target.RawVertexId == first || target.RawVertexId == second))
                    statistics = statistics.Where(target => target.RawVertexId != first && target.RawVertexId != second).ToArray();
            }
        }
        else
        {
            pins = pins.Append(vertex).Append(mirror).Distinct().ToArray();
            if (pins.Length > 112)
            {
                status.Text = "最多保留 112 个雕刻点，可用 Ctrl＋点击移除";
                return false;
            }
        }
        editor.PickPreview = null;
        ChangeHeadState(editor, editor.State with { Pins = pins, Statistics = statistics });
        return true;
    }

    private void PreviewHeadHover(HeadEditor editor, Point? pixel, bool control)
    {
        var visible = worker!.VisibleScene;
        int? pin = null, pick = null;
        FusionRegion? region = null;
        int gizmo = -1;
        if (pixel is { } p && editor.Sculpt)
        {
            pin = HitHeadPin(editor, visible, p);
            if (control)
            {
                pick = pin ?? PickHeadVertex(editor, visible, p);
                pin = null;
            }
        }
        else if (pixel is { } point)
        {
            gizmo = HitHeadGizmo(editor, visible, point, headEditPanel.Mode);
            if (gizmo == -1)
                region = HitHeadRegion(editor, visible, point);
        }
        if (editor.PickPreview == pick && editor.HoverPin == pin && editor.HoverRegion == region && editor.HoverGizmo == gizmo)
            return;
        editor.PickPreview = pick;
        editor.HoverPin = pin;
        editor.HoverRegion = region;
        editor.HoverGizmo = gizmo;
        Draw();
    }

    private int? PickHeadVertex(HeadEditor editor, Scene visible, Point pixel)
    {
        if (SurfacePoint.Pick(visible, camera, ViewSize, pixel) is not { } hit ||
            hit.Triangle < editor.Skin.FirstIndex || hit.Triangle >= editor.Skin.FirstIndex + editor.Skin.IndexCount)
            return null;
        var position = hit.Position(visible);
        int closest = (int)visible.Indices[hit.Triangle];
        for (int corner = 1; corner < 3; corner++)
        {
            int candidate = (int)visible.Indices[hit.Triangle + corner];
            if (Vector3.DistanceSquared(visible.Vertices[candidate].Position, position) <
                Vector3.DistanceSquared(visible.Vertices[closest].Position, position))
                closest = candidate;
        }
        return closest;
    }

    private static int MirrorHeadVertex(HeadEditor editor, int vertex)
    {
        if (editor.Regions.MirrorHeadSculptVertex(vertex) is { } paired)
            return paired;
        var position = editor.Baseline.Vertices[vertex].Position;
        if (Math.Abs(position.X - editor.MirrorX) <= .002f)
            return vertex;
        position.X = 2 * editor.MirrorX - position.X;
        float closest = .014f * .014f;
        int result = vertex;
        foreach (int index in editor.SkinVertices)
        {
            var distance = Vector3.DistanceSquared(editor.Baseline.Vertices[index].Position, position);
            if (distance < closest)
            {
                closest = distance;
                result = index;
            }
        }
        return result;
    }

    private int? HitHeadPin(HeadEditor editor, Scene visible, Point pixel) =>
        ProjectHeadPins(editor, visible)
            .Where(point => PixelDistance(point.Position, pixel) <= HeadMarkerRadius() + LogicalToDeviceUnits(5))
            .OrderBy(point => PixelDistance(point.Position, pixel))
            .Where(point => IsHeadPinVisible(point, visible))
            .Select(point => (int?)point.Vertex).FirstOrDefault();

    private FusionRegion? HitHeadRegion(HeadEditor editor, Scene visible, Point pixel) =>
        editor.Regions.Project(visible, camera, ViewSize)
            .Where(point => PixelDistance(point.Position, pixel) <= HeadMarkerRadius() + LogicalToDeviceUnits(6))
            .OrderBy(point => PixelDistance(point.Position, pixel))
            .Where(point => FusionFace.CanSelect(point, visible, camera, ViewSize))
            .Select(point => (FusionRegion?)point.Region).FirstOrDefault();

    private IEnumerable<(int Vertex, Point Position)> ProjectHeadPins(HeadEditor editor, Scene visible)
    {
        foreach (int index in editor.State.Pins)
        {
            var vertex = visible.Vertices[index];
            if (Vector3.Dot(vertex.Normal, camera.Eye - vertex.Position) > 0 &&
                camera.Project(vertex.Position, ViewSize) is { } point)
                yield return (index, point);
        }
    }

    private bool IsHeadPinVisible((int Vertex, Point Position) pin, Scene visible) =>
        FusionFace.CanSelect(new(FusionRegion.Nose, pin.Position, pin.Vertex), visible, camera, ViewSize);

    private HeadTarget? CurrentHeadTarget(HeadEditor editor, Scene visible)
    {
        if (editor.Sculpt && editor.Pin is { } pin)
            return new(visible.Vertices[pin].Position, new(headEditPanel.Radius));
        if (!editor.Sculpt && editor.Region is { } region)
        {
            var (center, radius) = editor.Regions.RegionGeometry(region, visible);
            return new(center, radius);
        }
        return null;
    }

    // -1 misses, -2 is uniform scale, 0..2 are axes, 3..5 are planes.
    private int HitHeadGizmo(HeadEditor editor, Scene visible, Point pixel, HeadEditMode mode)
    {
        if (mode == HeadEditMode.ScreenMove || CurrentHeadTarget(editor, visible) is not { } target)
            return -1;
        var center = target.Center;
        if (camera.Project(center, ViewSize) is not { } pivot)
            return -1;
        if (mode == HeadEditMode.Scale)
        {
            int extent = HeadScaleHalfExtent();
            return Math.Abs(pixel.X - pivot.X) <= extent && Math.Abs(pixel.Y - pivot.Y) <= extent ? -2 : -1;
        }
        var handles = HeadGizmoPaths(center, mode).ToArray();
        if (mode == HeadEditMode.AxisMove)
        {
            foreach (var handle in handles)
                if (handle.Index >= HeadAxes.Length && InsideHeadPlane(pixel, handle.Pixels))
                    return handle.Index;
            if (PixelDistance(pixel, pivot) <= HeadMarkerRadius() + LogicalToDeviceUnits(2))
                return -1;
        }
        float closest = LogicalToDeviceUnits(8);
        int result = -1;
        foreach (var handle in handles)
        {
            var (index, _, points) = handle;
            if (index >= HeadAxes.Length)
                continue;
            for (int i = 1; i < points.Length; i++)
            {
                float distance = SegmentDistance(pixel, points[i - 1], points[i]);
                if (distance < closest)
                {
                    closest = distance;
                    result = index;
                }
            }
        }
        return result;
    }

    private ViewportMarker[] HeadEditMarkers(HeadEditor editor, Scene visible, bool updatedDrag = false)
    {
        var points = new List<ViewportMarker>(88);
        int radius = HeadMarkerRadius();
        var drag = headDrag;
        bool direct = headEditPanel.Mode == HeadEditMode.ScreenMove;
        bool showOthers = drag is null || !headEditPanel.HideDuringDrag || direct && (updatedDrag || drag.PreviewPresented);
        if (editor.Sculpt)
        {
            var activePin = drag is null ? editor.HoverPin : editor.Pin;
            foreach (var (vertex, position) in ProjectHeadPins(editor, visible))
                if ((showOthers || vertex == editor.Pin) && vertex != editor.PickPreview && IsHeadPinVisible((vertex, position), visible))
                    points.Add(new(position.X, position.Y, (vertex == activePin ? 2600 : 2500) + radius));
            if (editor.PickPreview is { } candidate && visible.Vertices[candidate] is { } vertexAt &&
                camera.Project(vertexAt.Position, ViewSize) is { } p)
            {
                if (editor.State.Pins.Contains(candidate))
                    points.Add(new(p.X, p.Y, 2400 + radius));
                else if (camera.Project(vertexAt.Position + vertexAt.Normal * .05f, ViewSize) is { } tip)
                {
                    points.Add(new(p.X, p.Y, 3300));
                    points.Add(new(tip.X, tip.Y, 3310));
                }
            }
            if (drag is { Statistical: { Length: > 0 } targets, Draft: { } draft } &&
                editor.Statistical is { } session)
            {
                var targetPosition = ScenePoint(ConstrainStatisticalTarget(session, targets[0], draft.Translation));
                if (camera.Project(targetPosition, ViewSize) is { } goal)
                    points.Add(new(goal.X, goal.Y, 1000 + radius + 3));
            }
        }
        else
        {
            var activeRegion = !direct || drag is null ? editor.HoverRegion : editor.Region;
            foreach (var point in editor.Regions.Project(visible, camera, ViewSize))
                if (showOthers || point.Region == editor.Region)
                    points.Add(new(point.Position.X, point.Position.Y,
                        (point.Region == activeRegion || !direct && point.Region == editor.Region ? 2600 : 2300) + radius));
        }
        if (!editor.Sculpt && CurrentHeadTarget(editor, visible) is { } target)
        {
            var mode = headEditPanel.Mode;
            if (mode == HeadEditMode.Scale && camera.Project(target.Center, ViewSize) is { } center)
            {
                bool active = editor.HoverGizmo == -2 || headDrag is { Mode: HeadEditMode.Scale };
                points.Add(new(center.X, center.Y, (active ? 3500 : 3400) + HeadScaleHalfExtent()));
            }
            else if (mode is HeadEditMode.AxisMove or HeadEditMode.Rotate)
            {
                foreach (var (index, color, path) in HeadGizmoPaths(target.Center, mode))
                {
                    for (int i = 0; i < path.Length; i++)
                        points.Add(new(path[i].X, path[i].Y, (i == 0 ? 3100 : 3110) + color));
                    if (mode == HeadEditMode.AxisMove && index < HeadAxes.Length)
                        points.Add(new(path[^1].X, path[^1].Y, 3200 + color));
                    if (editor.HoverGizmo == index && index >= HeadAxes.Length)
                    {
                        var focus = new Point((path[0].X + path[2].X) / 2, (path[0].Y + path[2].Y) / 2);
                        points.Add(new(focus.X, focus.Y, 1000 + Math.Max(3, LogicalToDeviceUnits(4))));
                    }
                }
            }
        }
        return points.ToArray();
    }

    private int HeadScaleHalfExtent() => Math.Clamp(LogicalToDeviceUnits((int)MathF.Round(9 * headEditPanel.MarkerSize)), 3, 24);

    private int HeadMarkerRadius() => Math.Clamp(LogicalToDeviceUnits((int)MathF.Round(6 * headEditPanel.MarkerSize)), 3, 24);

    private IEnumerable<HeadGizmoHandle> HeadGizmoPaths(Vector3 center, HeadEditMode mode)
    {
        if (camera.Project(center, ViewSize) is not { } origin)
            yield break;
        float size = headEditPanel.MarkerSize;
        if (mode == HeadEditMode.AxisMove)
        {
            for (int plane = 0; plane < HeadPlanes.Length; plane++)
            {
                var (first, second, normal) = HeadPlanes[plane];
                var u = HeadAxes[first];
                var v = HeadAxes[second];
                float near = .0085f * size, far = .015f * size;
                if (camera.Project(center + near * u + near * v, ViewSize) is { } p0 &&
                    camera.Project(center + far * u + near * v, ViewSize) is { } p1 &&
                    camera.Project(center + far * u + far * v, ViewSize) is { } p2 &&
                    camera.Project(center + near * u + far * v, ViewSize) is { } p3 &&
                    MathF.Abs(Cross(Delta(p1, p0), Delta(p3, p0))) >= 14)
                    yield return new(HeadAxes.Length + plane, normal, [p0, p1, p2, p3, p0]);
            }
        }
        for (int axis = 0; axis < HeadAxes.Length; axis++)
        {
            if (mode == HeadEditMode.AxisMove)
            {
                if (camera.Project(center + HeadAxes[axis] * (HeadAxisLength * size), ViewSize) is { } tip &&
                    PixelDistance(origin, tip) >= 4)
                    yield return new(axis, axis, [origin, tip]);
                continue;
            }
            var tangent = HeadAxes[(axis + 1) % 3];
            var bitangent = HeadAxes[(axis + 2) % 3];
            var ring = new List<Point>(21);
            for (int segment = 0; segment <= 20; segment++)
            {
                float angle = segment * MathF.Tau / 20;
                var point = center + .026f * size * (tangent * MathF.Cos(angle) + bitangent * MathF.Sin(angle));
                if (camera.Project(point, ViewSize) is { } projected)
                    ring.Add(projected);
            }
            if (ring.Count == 21)
                yield return new(axis, axis, ring.ToArray());
        }
    }

    private static float PixelDistance(Point a, Point b) => Vector2.Distance(new(a.X, a.Y), new(b.X, b.Y));

    private static bool InsideHeadPlane(Point pixel, Point[] path)
    {
        float first = Cross(Delta(path[1], path[0]), Delta(pixel, path[0]));
        for (int i = 1; i < path.Length - 1; i++)
        {
            float side = Cross(Delta(path[i + 1], path[i]), Delta(pixel, path[i]));
            if (first * side < 0)
                return false;
            if (first == 0)
                first = side;
        }
        return true;
    }

    private static Vector2 Delta(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static float SegmentDistance(Point p, Point a, Point b)
    {
        var segment = new Vector2(b.X - a.X, b.Y - a.Y);
        var local = new Vector2(p.X - a.X, p.Y - a.Y);
        float position = Math.Clamp(Vector2.Dot(local, segment) / Math.Max(1, segment.LengthSquared()), 0, 1);
        return (local - segment * position).Length();
    }
}
