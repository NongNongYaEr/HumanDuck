using System.Numerics;

namespace HumanDuck;

internal enum FusionDragScope { Point, Family, Both }

internal readonly record struct FusionHandle(FusionRegion? Face, FusionBodyRegion? Body)
{
    internal FusionHandle(FusionRegion face) : this(face, null) { }
    internal FusionHandle(FusionBodyRegion body) : this(null, body) { }
    internal string Name => Body is { } body ? FusionBody.Label(body) : FusionFace.Name(Face!.Value);
    internal FusionMix Mix(FusionRatios ratios) => Body is { } body ? ratios.MixAt(body) : ratios.MixAt(Face!.Value);
    internal FusionMix Base(FusionRatios ratios) => Body.HasValue ? ratios.BodyMix : ratios.FaceMix;
    internal FusionHandle Mirror() => Body is { } body ? new(FusionBody.Mirror(body)) : new(FusionFace.Mirror(Face!.Value));
    internal FusionRatios Reset(FusionRatios ratios) => Body is { } body
        ? ratios.WithRegion(body, ratios.BodyMix) : ratios.WithRegion(Face!.Value, ratios.FaceMix);
}

internal sealed partial class MainForm
{
    // Calibrated against the reference circle-to-face ratio at the default framing.
    private const float FusionInfluenceRadius = .066f;
    private const float FusionBodyInfluenceRadius = .17f;

    private sealed record FusionDrag(FusionHandle Handle, FusionRatios Before, FusionPalette StartingPalette, FusionDragScope Scope, Point Pointer,
        Point Center, int Radius, int HandleRadius, int Vertex, bool Symmetric,
        FusionBlendMode HeadMode, FusionBlendMode BodyMode, int[] Sources,
        IReadOnlySet<int> HeadLocked, IReadOnlySet<int> BodyLocked)
    {
        internal Point Current = Pointer;
        internal bool PrimaryIsBody => Scope != FusionDragScope.Both && Handle.Body.HasValue;
        internal string ScopeName => Scope switch
        {
            FusionDragScope.Both => "头部与身体",
            FusionDragScope.Family => Handle.Body.HasValue ? "整个身体" : "整个头部",
            _ => Handle.Name
        };
    }

    private FusionHandle? selectedFusionPoint, hoveredFusionPoint;
    private FusionDrag? fusionDrag;
    private sealed record FusionSourceState(FusionPresetSlots Slots, FusionRatios Initial, FusionDirectionLayout? Directions);
    private sealed record FusionHistory(FusionRatios Ratios, FusionSourceState? SourceState = null);
    private readonly Stack<FusionHistory> fusionUndo = new(), fusionRedo = new();

    private FusionHistory CaptureFusionSources() => new(fusionEditor is null ? default : fusionPanel.Ratios,
        new(fusionPresetSlots, fusionEditor?.InitialRatios ?? default, fusionEditor is null ? null : fusionData.CaptureDirections()));

    private void WireFusionPoints()
    {
        viewportLayout.PointsVisibilityChanged += RedrawFusionPoints;
        fusionPanel.ManipulatorChanged += () =>
        {
            SelectFusionPoint();
            RedrawFusionPoints();
        };
        fusionPanel.BlendModeChanged += () =>
        {
            fusionData.SetDragModes(fusionPanel.HeadBlendMode, fusionPanel.BodyBlendMode);
            SelectFusionPoint();
        };
        fusionPanel.BodyWeightEditCompleted += RecordFusionChange;
        fusionPanel.BodyScrubbingChanged += active =>
        {
            fusionData.HoldFilteredRows(active);
            if (!active) RequestSettledFusionLook();
        };
        fusionPanel.HistoryRequested += redo => StepFusionHistory(redo);
        fusionPanel.ResetPointRequested += () =>
        {
            if (fusionData.EditingScope().Point is { } point && fusionDrag is null && !fusionPanel.BodyWeightEditing)
            {
                var before = fusionPanel.Ratios;
                var mode = point.Body.HasValue ? fusionPanel.BodyBlendMode : fusionPanel.HeadBlendMode;
                bool symmetric = fusionPanel.Symmetric;
                var next = before.Palette is { } palette
                    ? palette.Edit(mode, track => track.Reset(point, point.Body.HasValue, symmetric)).ToRatios()
                    : before.EditTracks(mode, track =>
                {
                    var reset = point.Reset(track);
                    return symmetric ? point.Mirror().Reset(reset) : reset;
                });
                SetFusionRatios(next);
                RecordFusionChange(before);
            }
        };
        fusionPanel.ResetFaceRequested += () =>
        {
            if (fusionEditor is not { } editor || fusionDrag is not null || fusionPanel.BodyWeightEditing)
                return;
            int baseline = editor.Data.EmbeddedBase is null ? 50 : 0;
            var before = fusionPanel.Ratios;
            SetFusionRatios(before.Palette is { } palette ? palette.Edit(fusionPanel.HeadBlendMode, track =>
                track.Reset(null, false, false, FusionPercentages.FromLegacy(new(baseline, 0), palette.Count))).ToRatios() :
                before.EditTracks(fusionPanel.HeadBlendMode, track =>
                    track with { Face = baseline, ThirdFace = 0, Regions = default, ThirdRegions = default }));
            RecordFusionChange(before);
        };
        fusionPanel.ResetBodyRequested += () =>
        {
            if (fusionEditor is not { } editor || fusionDrag is not null || fusionPanel.BodyWeightEditing)
                return;
            int baseline = editor.Data.EmbeddedBase is null ? 50 : 0;
            var before = fusionPanel.Ratios;
            SetFusionRatios(before.Palette is { } palette ? palette.Edit(fusionPanel.BodyBlendMode, track =>
                track.Reset(null, true, false, FusionPercentages.FromLegacy(new(baseline, 0), palette.Count))).ToRatios() :
                before.EditTracks(fusionPanel.BodyBlendMode, track =>
                    track with { Body = baseline, ThirdBody = 0, BodyRegions = default }));
            RecordFusionChange(before);
        };
        WireFusionViewportEditing(viewport);
    }

    private void WireFusionViewportEditing(Panel surface)
    {
        if (!ReferenceEquals(surface, viewport))
            WireFusionSettledPreview(surface);
        surface.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && !lightModifier &&
                (ModifierKeys & (Keys.Control | Keys.Alt)) != (Keys.Control | Keys.Alt))
                BeginFusionPointDrag(e.Location, ModifierKeys);
        };
        surface.MouseMove += (_, e) =>
        {
            if (fusionDrag is { } active)
            {
                if (surface.Capture)
                    MoveFusionPoint(active, e.Location);
                return;
            }
            if (!rotatingLight && UpdateFusionHover(e.Location))
                RedrawFusionPoints();
        };
        surface.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || fusionDrag is not { } active)
                return;
            MoveFusionPoint(active, e.Location);
            EndFusionPointDrag();
        };
        surface.MouseCaptureChanged += (_, _) =>
        {
            if (!transferringEmbeddedToolCapture && fusionDrag is not null && !surface.Capture &&
                ReferenceEquals(surface, CharacterToolInputSurface))
                EndFusionPointDrag();
        };
        surface.MouseLeave += (_, _) =>
        {
            if (fusionDrag is not null || hoveredFusionPoint is null)
                return;
            hoveredFusionPoint = null;
            fusionPanel.HintPoint(null);
            surface.Cursor = Cursors.Default;
            RedrawFusionPoints();
        };
    }

    private bool BeginFusionPointDrag(Point cursor, Keys modifiers)
    {
        if (fusionEditor is not { } editor || busy || uploading || dragging || fusionDrag is not null || fusionPanel.BodyWeightEditing ||
            LocateFusionHandle(cursor, checkDepth: true) is not { } point)
            return false;
        bool body = point.Handle.Body.HasValue;
        var scope = !modifiers.HasFlag(Keys.Shift) ? FusionDragScope.Point :
            modifiers.HasFlag(Keys.Control) ? FusionDragScope.Both : FusionDragScope.Family;
        var size = ViewSize;
        var position = worker!.VisibleScene.Vertices[point.Vertex].Position;
        int handleRadius = FusionPointRadius(camera, size, position, body);
        int sideRoom = Math.Min(point.Position.X, size.Width - point.Position.X);
        int verticalRoom = Math.Min(point.Position.Y, size.Height - point.Position.Y);
        int room = Math.Min(sideRoom, verticalRoom) - handleRadius - 2;
        float projected = camera.ProjectRadius(position, InfluenceRadius(body), size);
        int radius = (int)Math.Clamp(Math.Min(room, projected), 18, 512);
        var modelPoint = scope == FusionDragScope.Point ? (FusionHandle?)point.Handle : null;
        var directions = fusionData.VisibleDirections(body && scope != FusionDragScope.Both);
        selectedFusionPoint = point.Handle;
        var before = fusionPanel.Ratios;
        fusionDrag = new(point.Handle, before, FusionPalette.Read(before, editor.Data.SourceCount), scope, cursor, point.Position, radius, handleRadius,
            point.Vertex, fusionPanel.Symmetric,
            fusionPanel.HeadBlendMode, fusionPanel.BodyBlendMode, directions,
            fusionData.Locked(modelPoint, false, fusionPanel.HeadBlendMode),
            fusionData.Locked(modelPoint, true, fusionPanel.BodyBlendMode));
        CharacterToolInputSurface.Focus();
        CharacterToolInputSurface.Capture = true;
        SelectFusionPoint();
        fusionData.ShowScope(point.Handle, scope, dragActive: true);
        RedrawFusionPoints();
        return true;
    }

    private void MoveFusionPoint(FusionDrag active, Point cursor)
    {
        active.Current = cursor;
        if (fusionEditor is not { } editor) return;
        var data = editor.Data;
        var (target, strength) = FusionCircle.Influence(active.Pointer, cursor, active.Radius, active.Sources, data.SourceCount);
        if (strength <= 0)
        {
            SetFusionRatios(active.Before);
            return;
        }
        var palette = active.StartingPalette;
        if (active.Scope == FusionDragScope.Both)
        {
            palette = Apply(palette, null, false);
            palette = Apply(palette, null, true);
        }
        else
            palette = Apply(palette, active.Scope == FusionDragScope.Point ? active.Handle : null, active.Handle.Body.HasValue);
        SetFusionRatios(palette.ToRatios());

        FusionPalette Apply(FusionPalette current, FusionHandle? point, bool body)
        {
            var available = data.CanBlendSources(body);
            return current.Edit(body ? active.BodyMode : active.HeadMode, track => track.Edit(point, body, active.Symmetric,
                row => row.Toward(target, strength, available, body ? active.BodyLocked : active.HeadLocked)));
        }
    }

    private void SetFusionRatios(FusionRatios ratios)
    {
        fusionPanel.SetRatios(ratios);
        RedrawFusionPoints();
    }

    private void SelectFusionPoint() => fusionPanel.SelectPoint(fusionDrag?.Handle ?? fusionData.EditingScope().Point,
        fusionDrag?.Scope ?? FusionDragScope.Point);

    private bool CancelFusionPointDrag()
    {
        if (fusionData.CancelShareDrag() || fusionPanel.PresetBoard.Ring.CancelMix()) return true;
        if (fusionDrag is not { } active)
            return false;
        EndFusionPointDrag(record: false);
        SetFusionRatios(active.Before);
        viewportLayout.Feedback.ShowOutcome(new("已撤回拖动", active.ScopeName, "已撤回", StudioStyle.Accent));
        return true;
    }

    private void EndFusionPointDrag(bool record = true)
    {
        var active = fusionDrag;
        fusionDrag = null;
        CharacterToolInputSurface.Capture = false;
        if (active is not null)
            fusionData.ShowScope(active.Handle, active.Scope, dragActive: false);
        SelectFusionPoint();
        if (active is not null)
            UpdateFusionHover(active.Current);
        RedrawFusionPoints();
        if (record && active is not null && fusionPanel.Ratios != active.Before)
        {
            RecordFusionChange(active.Before);
            viewportLayout.Feedback.ShowOutcome(new("已保留配比", $"{active.ScopeName} · Ctrl+Z 撤销",
                "配比已保留", StudioStyle.Accent));
        }
    }

    private void RecordFusionChange(FusionRatios before)
    {
        if (before == fusionPanel.Ratios)
            return;
        fusionUndo.Push(new(before));
        fusionRedo.Clear();
        UpdateFusionHistory();
    }

    private bool StepFusionHistory(bool redo)
    {
        var from = redo ? fusionRedo : fusionUndo;
        var to = redo ? fusionUndo : fusionRedo;
        if (!CanChooseFusionPreset || !from.TryPeek(out var next))
            return false;
        if (next.SourceState is not null)
        {
            operationTask = RestoreFusionSourcesAsync(next, from, to, redo);
            return true;
        }
        from.Pop();
        to.Push(new(fusionPanel.Ratios));
        SetFusionRatios(next.Ratios);
        UpdateFusionHistory();
        string action = redo ? "已重做" : "已撤销";
        viewportLayout.Feedback.ShowOutcome(new(action, "融合配比已更新", action, StudioStyle.Accent));
        return true;
    }

    private void UpdateFusionHistory() => fusionPanel.SetHistory(fusionUndo.Count > 0, fusionRedo.Count > 0);

    private async Task RestoreFusionSourcesAsync(FusionHistory target, Stack<FusionHistory> from, Stack<FusionHistory> to, bool redo)
    {
        var previous = CaptureFusionSources();
        var saved = target.SourceState!;
        if (!await PreviewFusionPresetSlotsAsync(saved.Slots, preserveRatios: true, restore: target))
        {
            if (!closing) fusionPanel.PresetBoard.SetHint(status.Text ?? "无法恢复融合来源。");
            UpdateFusionHistory();
            return;
        }
        if (closing || !fusionSelectionOpen) return;
        fusionPresetSlots = saved.Slots;
        if (fusionEditor is not null)
            fusionData.RestoreDirections(saved.Directions ?? new(null, null));
        from.Pop();
        to.Push(previous);
        ShowFusionPresetSlots();
        UpdateFusionHistory();
        viewportLayout.Feedback.ShowOutcome(new(redo ? "已重做" : "已撤销", "融合来源和配比已恢复", "来源已恢复", StudioStyle.Accent));
    }

    private bool UpdateFusionHover(Point cursor)
    {
        bool body = fusionEditor?.Framing == FusionFraming.Whole;
        var hit = CharacterToolInputSurface.ClientRectangle.Contains(cursor)
            ? LocateFusionHandle(cursor, checkDepth: body)?.Handle : null;
        if (hit == hoveredFusionPoint)
            return false;
        hoveredFusionPoint = hit;
        fusionPanel.HintPoint(hit);
        CharacterToolInputSurface.Cursor = hit.HasValue ? Cursors.SizeAll : Cursors.Default;
        return true;
    }

    private float InfluenceRadius(bool body) => (body ? FusionBodyInfluenceRadius : FusionInfluenceRadius) * fusionPanel.PointRadius / 5f;

    private int FusionPointRadius(Camera view, Size size, Vector3 position, bool body = false) =>
        (int)Math.Clamp(view.ProjectRadius(position, InfluenceRadius(body) / 10, size), body ? 4 : 3, 24);

    private (FusionHandle Handle, Point Position, int Vertex)? LocateFusionHandle(Point cursor, bool checkDepth = false)
    {
        var face = HitFusionPoint(cursor, checkDepth);
        var body = HitBodyFusionPoint(cursor, checkDepth);
        if (face is { } headPoint)
        {
            if (body is not { } bodyPoint || CloserToCursor(headPoint, bodyPoint))
                return (new(headPoint.Region), headPoint.Position, headPoint.Vertex);
        }
        return body is { } chosen ? (new FusionHandle(chosen.Region), chosen.Position, chosen.Vertex) : null;

        bool CloserToCursor(FusionFace.PointOnFace head, FusionBody.PointOnBody figure)
        {
            float faceDistance = PixelDistance(cursor, head.Position);
            float bodyDistance = PixelDistance(cursor, figure.Position);
            if (faceDistance != bodyDistance)
                return faceDistance < bodyDistance;
            var vertices = worker!.VisibleScene.Vertices;
            var eye = camera.Eye;
            return Vector3.DistanceSquared(eye, vertices[head.Vertex].Position) <
                Vector3.DistanceSquared(eye, vertices[figure.Vertex].Position);
        }
    }

    private FusionFace.PointOnFace? HitFusionPoint(Point cursor, bool checkDepth = false)
    {
        if (fusionEditor is not { Framing: FusionFraming.Face or FusionFraming.Whole } editor || worker is null || busy || dragging ||
            !viewportLayout.ShowPoints)
            return null;
        int best = int.MaxValue;
        FusionFace.PointOnFace? hit = null;
        var scene = worker.VisibleScene;
        var size = ViewSize;
        foreach (var point in editor.Data.FaceControls.Project(scene, camera, size))
        {
            int x = point.Position.X - cursor.X, y = point.Position.Y - cursor.Y;
            int distance = x * x + y * y;
            int limit = FusionPointRadius(camera, size, scene.Vertices[point.Vertex].Position) + LogicalToDeviceUnits(4);
            if (distance <= limit * limit && distance < best &&
                (!checkDepth || FusionFace.CanSelect(point, scene, camera, size)))
            {
                best = distance;
                hit = point;
            }
        }
        return hit;
    }

    private FusionBody.PointOnBody? HitBodyFusionPoint(Point cursor, bool checkDepth = false)
    {
        if (fusionEditor is not { Framing: FusionFraming.Whole } editor || worker is null || busy || dragging ||
            !viewportLayout.ShowPoints)
            return null;
        int best = int.MaxValue;
        FusionBody.PointOnBody? hit = null;
        var scene = worker.VisibleScene;
        var size = ViewSize;
        foreach (var point in editor.Data.BodyControls.Project(scene, camera, size))
        {
            int x = point.Position.X - cursor.X, y = point.Position.Y - cursor.Y;
            int distance = x * x + y * y;
            int limit = FusionPointRadius(camera, size, scene.Vertices[point.Vertex].Position, body: true) + LogicalToDeviceUnits(4);
            if (distance <= limit * limit && distance < best &&
                (!checkDepth || FusionBody.CanSelect(point, scene, camera, size)))
            {
                best = distance;
                hit = point;
            }
        }
        return hit;
    }

    private ViewportMarker[]? FusionMarkers(FusionEditor editor, Scene scene, Camera camera, Size size)
    {
        if (!viewportLayout.ShowPoints || editor.Framing == FusionFraming.Neck)
            return null;
        var active = fusionDrag;
        var points = new List<ViewportMarker>();
        var selected = fusionData.EditingScope().Point;
        if (active is null)
        {
            if (editor.Framing == FusionFraming.Whole)
                foreach (var point in editor.Data.BodyControls.Project(scene, camera, size))
                    AddPoint(new(point.Region), point.Position, point.Vertex);
            foreach (var point in editor.Data.FaceControls.Project(scene, camera, size))
                AddPoint(new(point.Region), point.Position, point.Vertex);
        }
        if (active is not null)
        {
            points.Add(new(active.Center.X, active.Center.Y, 1000 + active.Radius));
            int gripRadius = Math.Clamp(active.HandleRadius / 2, 4, 10);
            for (int i = 0; i < active.Sources.Length; i++)
            {
                var slot = FusionDirectionPoint(active, i);
                const int style = 2100;
                points.Add(new(slot.X, slot.Y, style + gripRadius));
            }
            int filled = 2000 + gripRadius;
            points.Add(new(active.Center.X, active.Center.Y, filled));
            var grip = FusionCircle.Grip(active.Center, active.Pointer, active.Current, active.Radius);
            if (grip != active.Center)
                points.Add(new(grip.X, grip.Y, filled));
        }
        return points.ToArray();

        void AddPoint(FusionHandle handle, Point position, int vertex)
        {
            if (vertex == active?.Vertex)
                return;
            int radius = FusionPointRadius(camera, size, scene.Vertices[vertex].Position, handle.Body.HasValue);
            bool emphasized = active is null && (handle == hoveredFusionPoint || handle == selected);
            int drawn = emphasized ? radius : Math.Max(3, (int)Math.Round(radius * .6f));
            points.Add(new(position.X, position.Y, 300 + 2 * drawn + (emphasized ? 1 : 0)));
        }
    }

    private void RedrawFusionPoints()
    {
        embeddedToolsDirty = true;
        UpdateFusionPortraits();
        if (fusionEditor is { } editor && worker is { } view && !closing && !uploading && !viewportFailed)
        {
            if (liveUnrealOverlay is not null)
                RefreshLiveUnrealTools();
            else
                view.Redraw(ViewSize, camera, FusionMarkers(editor, view.VisibleScene, camera, ViewSize));
        }
    }

    private static Point FusionDirectionPoint(FusionDrag active, int direction) =>
        FusionCircle.Slot(active.Center, active.Radius, direction, active.Sources.Length);

    private sealed record RingMix(FusionRatios Before, FusionPalette Start, FusionHandle? Point, bool Body,
        FusionBlendMode Mode, int[] Order, bool[] Available, IReadOnlySet<int> Locked, bool Symmetric, int Radius);
    private RingMix? ringMix;

    private bool BeginRingMix()
    {
        if (!CanChooseFusionPreset || fusionEditor is not { } editor) return false;
        var (point, body, mode) = fusionData.EditingScope();
        var before = fusionPanel.Ratios;
        ringMix = new(before, FusionPalette.Read(before, editor.Data.SourceCount), point, body, mode,
            fusionData.VisibleDirections(body), editor.Data.CanBlendSources(body), fusionData.Locked(point, body, mode),
            fusionPanel.Symmetric, fusionPanel.PresetBoard.Ring.Radius);
        fusionData.HoldFilteredRows(true);
        return true;
    }

    private void MoveRingMix(Point offset)
    {
        if (ringMix is not { } mix) return;
        var (shares, strength) = FusionCircle.Influence(Point.Empty, offset, mix.Radius, mix.Order, mix.Start.Count);
        var palette = strength == 0 ? mix.Start : mix.Start.Edit(mix.Mode, layer => layer.Edit(mix.Point, mix.Body,
            mix.Symmetric, row => row.Toward(shares, strength, mix.Available, mix.Locked)));
        SetFusionRatios(strength == 0 ? mix.Before : palette.ToRatios());
        var grip = FusionCircle.Grip(Point.Empty, Point.Empty, offset, mix.Radius);
        var track = palette.ForMode(mix.Mode);
        var weights = mix.Point is { } point ? track.At(point) : track.Default(mix.Body);
        fusionPanel.PresetBoard.ShowDirectionMotion(new(new PointF((float)grip.X / mix.Radius, (float)grip.Y / mix.Radius),
            weights, strength == 0 ? -1 : mix.Order.MaxBy(index => shares[index]), mix.Point?.Name ?? (mix.Body ? "身体" : "头部")));
    }

    private void FinishRingMix(bool commit)
    {
        if (ringMix is not { } mix) return;
        ringMix = null;
        fusionPanel.PresetBoard.ShowDirectionMotion(null);
        if (!commit) SetFusionRatios(mix.Before);
        else if (fusionPanel.Ratios != mix.Before) RecordFusionChange(mix.Before);
        fusionData.HoldFilteredRows(false);
        RefreshFusionDirectionRing();
        RequestSettledFusionLook();
    }

    private void RefreshFusionDirectionRing()
    {
        if (fusionEditor is not { } editor) return;
        var sources = editor.Data.AllSources;
        if (!fusionData.MatchesSources(sources)) return;
        var (point, body, mode) = fusionData.EditingScope();
        if (fusionDrag is { } active)
        {
            body = active.PrimaryIsBody;
            mode = body ? active.BodyMode : active.HeadMode;
        }
        int[] order = fusionData.Directions(body);
        var board = fusionPanel.PresetBoard;
        board.ShowDirections(sources, order, fusionData.Page(body, order.Length), body);
        board.Ring.ShowReadout(fusionData.ReadWeights(point, body, mode), point?.Name ?? (body ? "身体" : "头部"),
            fusionData.InspectedSource);
    }

    private void UpdateFusionPortraits()
    {
        var board = fusionPanel.PresetBoard;
        var feedback = viewportLayout.Feedback;
        if (closing || viewportFailed || !viewportLayout.ShowPoints || fusionEditor is not { } editor || fusionDrag is not { } active)
        {
            fusionPortraits.Hide();
            if (ringMix is null) board.ShowDirectionMotion(null);
            feedback.ShowGesture(null);
            bool showPoint = viewportLayout.ShowPoints && fusionEditor is { Framing: not FusionFraming.Neck };
            feedback.ShowHover(showPoint ? hoveredFusionPoint?.Name : null, showPoint ? fusionData.EditingScope().Point?.Name : null);
            if (!closing && !viewportFailed)
                RefreshFusionDirectionRing();
            return;
        }
        var entries = editor.Data.AllSources;
        var palette = FusionPalette.Read(fusionPanel.Ratios, entries.Length);
        bool body = active.PrimaryIsBody;
        var mode = body ? active.BodyMode : active.HeadMode;
        var displayed = Weights(palette, mode, body);
        var motion = FusionCircle.Influence(active.Pointer, active.Current, active.Radius, active.Sources, entries.Length);
        int highlighted = motion.Strength > 0 ? active.Sources.MaxBy(source => motion.Shares[source]) : -1;
        RefreshFusionDirectionRing();
        var grip = FusionCircle.Grip(active.Center, active.Pointer, active.Current, active.Radius);
        board.ShowDirectionMotion(new(new PointF((grip.X - active.Center.X) / (float)active.Radius,
            (grip.Y - active.Center.Y) / (float)active.Radius), displayed, highlighted, active.ScopeName));
        feedback.ShowGesture(GestureMessage());
        var surface = CharacterToolInputSurface;
        int min = Math.Clamp(active.Radius / 2, surface.LogicalToDeviceUnits(24), surface.LogicalToDeviceUnits(46));
        int growth = surface.LogicalToDeviceUnits(24);
        var portraits = active.Sources.Select((source, direction) =>
        {
            var entry = entries[source];
            int diameter = min + (int)Math.Round(growth * motion.Strength * motion.Shares[source]);
            return new FusionPortrait(FusionDirectionPoint(active, direction), diameter, entry.Name, displayed[source],
                FusionDataPanel.Tint(source), board.Portrait(entry));
        }).ToArray();
        fusionPortraits.Show(this, surface, portraits);

        FusionPercentages Weights(FusionPalette mix, FusionBlendMode track, bool forBody)
        {
            var layer = mix.ForMode(track);
            return active.Scope == FusionDragScope.Point ? layer.At(active.Handle) : layer.Default(forBody);
        }

        FusionFeedbackMessage GestureMessage()
        {
            string scope = active.ScopeName;
            if (highlighted < 0)
                return new(scope, "拖向头像 · Esc 撤回", scope, StudioStyle.Accent);

            string source = highlighted == 0 ? "底模" : entries[highlighted].Name;
            Color tint = FusionDataPanel.Tint(highlighted);
            int share = displayed[highlighted];
            if (active.Scope == FusionDragScope.Both)
            {
                int bodyShare = Weights(palette, active.BodyMode, true)[highlighted];
                return new($"头 {share}% / 身 {bodyShare}%", $"{source} · Esc 撤回", $"头{share}% 身{bodyShare}%", tint);
            }
            string locked = (body ? active.BodyLocked : active.HeadLocked).Contains(highlighted) ? " · 已锁定" : "";
            if (mode == FusionBlendMode.Both)
            {
                int bone = Weights(palette, FusionBlendMode.Skeleton, body)[highlighted];
                if (bone != share)
                    return new($"形状 {share}% / 骨架 {bone}%", $"{scope} · {source}{locked}", $"形{share}% 骨{bone}%", tint);
            }
            int before = Weights(active.StartingPalette, mode, body)[highlighted];
            string track = mode == FusionBlendMode.Shape ? " · 形状" : mode == FusionBlendMode.Skeleton ? " · 骨架" : "";
            return new($"{scope} {before}% → {share}%", $"{source}{track}{locked} · Esc 撤回", $"{scope} {share}%", tint);
        }

    }
}
