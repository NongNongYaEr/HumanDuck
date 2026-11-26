using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly SurfaceSculptPanel sculptPanel = new();
    private readonly ToolStripMenuItem surfaceSculptMenu = new("自由雕刻") { Name = "openSurfaceSculpt" };
    private readonly ToolStripButton sculptShortcut = new("自由雕刻") { Name = "workflowFreeSculpt",
        ToolTipText = "直接进入自由雕刻", Enabled = false };
    private readonly System.Windows.Forms.Timer sculptAirbrush = new() { Interval = 55 };
    private SculptSession? sculptSession;
    private Task? sculptPreviewTask;
    private float sculptCursorPressure = 1;
    private (Vector3 Min, Vector3 Max)? sculptBeforeStroke;

    private sealed record SculptRegion(DnaDocument Document, DnaSculptBasis Basis, SurfaceSculpt Tool);
    private sealed record SculptPlacements(SculptDentalPlacement Dental, SculptEyePlacement Eyes);
    private readonly record struct SculptAction(SurfaceSculpt? Tool, SculptPlacements? Before = null, SculptPlacements? After = null);
    private sealed record DentalGesture(SculptDentalPlacement Before, bool WasSaved);
    private readonly record struct SculptTarget(SculptRegion Region, SculptHit Hit, bool Body, SurfaceSculpt? Skin = null)
    {
        internal SurfaceSculpt Tool => Skin ?? Region.Tool;
    }

    private sealed partial class SculptSession(DnaDocument head, WholeCharacter? character, Scene original, Camera previousCamera,
        ViewportWardrobeVisibility clothing, SculptRegion face, SculptRegion? body, Scene neutral, SculptSkinSurface? skin)
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter? Character { get; } = character;
        internal Scene Original { get; } = original;
        internal Camera PreviousCamera { get; } = previousCamera;
        internal ViewportWardrobeVisibility Clothing { get; } = clothing;
        internal SculptRegion Face { get; } = face;
        internal SculptRegion? Body { get; } = body;
        internal Scene Neutral { get; } = neutral;
        internal SculptSkinSurface? Skin { get; } = skin;
        internal SculptDentition? Dentition { get; init; }
        internal SculptEyeFit? EyeFit { get; init; }
        internal SculptDentalPlacement Dental;
        internal SculptEyePlacement Eyes;
        internal SculptPlacements Placements => new(Dental, Eyes);
        internal DentalGesture? DentalDrag;
        internal SurfaceSculpt? StrokeTool;
        internal Scene Preview = neutral;
        internal bool BodySelected = body is not null, Compare, StrokeFinishing, DraftSaved;
        internal bool PaintingMask, StrokeHadNoEffect, StrokeWasLimited;
        internal SculptBrush StrokeBrush;
        internal int Pose;
        internal int Revision, Presented, StrokeId;
        internal int EditVersion, ProjectSavedVersion;
        internal SculptTarget? Cursor;
        internal Vector3? BindingMarker;
        internal (Vector3 Position, float Weight)[] MaskPoints = [];
        internal readonly Stack<SculptAction> Undo = new(), Redo = new();
        internal SculptRegion Active => BodySelected && Body is { } current ? current : Face;
        internal bool Dirty => Face.Tool.HasChanges || Body?.Tool.HasChanges == true || !Dental.IsEmpty || !Eyes.IsEmpty;
        internal bool HasDraft => Dirty || Face.Tool.HasMask || Body?.Tool.HasMask == true;
    }

    private bool SculptStrokeActive => sculptSession?.StrokeTool?.StrokeActive == true;
    private bool CanUseSculptViewport => !RequireUnrealViewport || EmbeddedLumenVisible || liveUnrealOverlay is { DirectInput: true };
    private bool CanApplySculptDraft => sculptSession is { Dirty: true, Compare: false, StrokeFinishing: false, Pose: 0 } editor &&
        !SculptStrokeActive && editor.DentalDrag is null && editor.Revision == editor.Presented;
    private bool CanSaveSculptDraft => !busy && !closing &&
        sculptSession is { Body: not null, StrokeFinishing: false, DentalDrag: null } editor && !SculptStrokeActive &&
        (editor.HasDraft || CurrentSavedSculptDraft is not null);
    private bool HasUnsavedSculptDraft => sculptSession is { DraftSaved: false } editor &&
        (editor.HasDraft || CurrentSavedSculptDraft is not null);

    private void WireSurfaceSculpt()
    {
        headEditMenu.DropDownItems.Add(surfaceSculptMenu);
        StudioIcons.SetToolIcon(surfaceSculptMenu, StudioIcon.Brush, StudioStyle.Muted);
        StyleMenu(headEditMenu);
        surfaceSculptMenu.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.FreeSculpt);
        sculptShortcut.Click += (_, _) => surfaceSculptMenu.PerformClick();
        sculptPanel.AreaRequested += SelectSculptArea;
        sculptPanel.SculptScopeMenuRequested += OpenSculptScopes;
        sculptPanel.ClothingRequested += hide =>
        {
            if (sculptSession is not { } editor)
                return;
            SetViewportWardrobeVisibility(hide ? editor.Clothing & ~ViewportWardrobeVisibility.Clothing :
                editor.Clothing | ViewportWardrobeVisibility.Clothing);
            Draw();
        };
        sculptPanel.CompareRequested += compare =>
        {
            if (sculptSession is not { } editor)
                return;
            editor.Compare = compare;
            editor.Cursor = null;
            CharacterToolInputSurface.Cursor = Cursors.Default;
            RequestSculptPreview(editor);
            UpdateCharacterWorkspace();
        };
        sculptPanel.BrushCursorChanged += Draw;
        sculptPanel.MouthRegionChanged += SelectSculptMouthRegion;
        sculptPanel.QuickClayRequested += _ =>
        {
            sculptResultPreview = false;
            UpdateSculptDisplay();
        };
        sculptPanel.HistoryRequested += StepSculptHistory;
        WireSculptDentition();
        sculptPanel.AttachmentFitRequested += () => _ = OpenSculptAttachmentFitAsync();
        sculptPanel.PoseRequested += mode =>
        {
            if (sculptSession is not { } editor || busy || SculptStrokeActive)
                return;
            editor.Pose = mode;
            status.Text = $"自由雕刻 · {sculptPanel.PreviewPoseName}";
            editor.Cursor = null;
            CharacterToolInputSurface.Cursor = Cursors.Default;
            RequestSculptPreview(editor);
            _ = RefreshSculptPoseEditingAsync(editor);
            UpdateCharacterWorkspace();
        };
        sculptPanel.PoseGrabRequested += () =>
        {
            if (sculptSession is { } editor)
                _ = RefreshSculptPoseEditingAsync(editor);
        };
        sculptPanel.ClearMaskRequested += () => EditSculptMask(invert: false);
        sculptPanel.InvertMaskRequested += () => EditSculptMask(invert: true);
        void EditSculptMask(bool invert)
        {
            if (sculptSession is not { Compare: false, Pose: 0 } editor || SculptStrokeActive)
                return;
            var tool = SculptSkinTool(editor) ?? editor.Active.Tool;
            if (invert ? tool.InvertMask() : tool.ClearMask())
            {
                RecordSculptAction(editor, tool);
                RefreshSculptMask(editor);
            }
        }
        sculptPanel.ApplyRequested += () => _ = ApplySculptAsync();
        sculptPanel.SaveDraftRequested += () => _ = ChooseLibraryNameAsync(asNew: CurrentSavedSculptDraft is null);
        sculptPanel.CancelRequested += () => _ = LeaveSculptPanelAsync();
        sculptPanel.ExportRequested += () => ChooseSculptExchange(import: false);
        sculptPanel.ImportRequested += () => ChooseSculptExchange(import: true);
        sculptAirbrush.Tick += (_, _) =>
        {
            if (sculptSession is { StrokeTool: { } tool } editor &&
                tool.TickStroke(UseTemporarySculptSmooth(editor, editor.StrokeBrush)))
                RequestSculptPreview(editor);
        };
        Disposed += (_, _) => sculptAirbrush.Dispose();
        WireSculptViewport(viewport);
    }

    private void WireSculptViewport(Panel surface)
    {
        surface.MouseDown += (_, e) => Begin(e, 1);
        surface.MouseMove += (_, e) => Move(e, 1);
        surface.MouseUp += (_, e) => End(e, 1);
        if (surface is SculptPointerSurface penSurface)
        {
            MouseButtons penButton = MouseButtons.None;
            float lastPressure = 1;
            bool pendingPen = false;
            penSurface.SculptPointer = input =>
            {
                if (sculptSession is null || !ReferenceEquals(surface, CharacterToolInputSurface) || !CanUseSculptViewport)
                    return false;
                float pressure = sculptPanel.PenPressure(input.Pressure);
                switch (input.Phase)
                {
                    case SculptPointerPhase.Press:
                        penButton = input.Barrel ? MouseButtons.Middle : MouseButtons.Left;
                        lastPressure = pressure;
                        var press = new MouseEventArgs(penButton, 1, input.Point.X, input.Point.Y, 0);
                        if (penButton == MouseButtons.Middle)
                            penSurface.SendMouseDown(press);
                        else if (pressure > 0 || !sculptPanel.PenPressureActive || input.Eraser)
                            Begin(press, pressure, input.Eraser);
                        else
                            pendingPen = true;
                        break;
                    case SculptPointerPhase.Move:
                        var move = new MouseEventArgs(penButton, 0, input.Point.X, input.Point.Y, 0);
                        if (penButton == MouseButtons.Middle)
                            penSurface.SendMouseMove(move);
                        else
                        {
                            if (pendingPen && input.InContact && pressure > 0)
                            {
                                pendingPen = false;
                                Begin(move, pressure, input.Eraser);
                            }
                            if (input.InContact && pressure > 0)
                                lastPressure = pressure;
                            Move(move, input.InContact ? pressure : 1);
                        }
                        break;
                    case SculptPointerPhase.Release:
                        var release = new MouseEventArgs(penButton, 1, input.Point.X, input.Point.Y, 0);
                        if (penButton == MouseButtons.Middle)
                            penSurface.SendMouseUp(release);
                        else
                            End(release, lastPressure);
                        penButton = MouseButtons.None;
                        pendingPen = false;
                        break;
                    case SculptPointerPhase.Cancel:
                        penButton = MouseButtons.None;
                        pendingPen = false;
                        CancelSculptModal();
                        CancelSculptMaskSelection();
                        FinishSculptStroke(commit: false);
                        if (navigationSurface == surface)
                            surface.Capture = false;
                        break;
                }
                return true;
            };
        }

        void Begin(MouseEventArgs e, float pressure, bool erase = false, bool playCurve = false)
        {
            if (sculptSession is not null && ReferenceEquals(surface, CharacterToolInputSurface))
            {
                SetSculptShelfKeys(SculptShelfKeys.None);
                surface.Focus();
                if (!playCurve && e.Button == MouseButtons.Right && CancelSculptCurve())
                {
                    handledSculptPress = e;
                    return;
                }
                if (HandleSculptModalDown(surface, e))
                {
                    handledSculptPress = e;
                    return;
                }
            }
            if (e.Button != MouseButtons.Left || sculptSession is not { } editor ||
                busy || uploading || dragging || SculptStrokeActive || lightModifier || ModifierKeys.HasFlag(Keys.Alt) ||
                !ReferenceEquals(surface, CharacterToolInputSurface) || !CanUseSculptViewport)
                return;
            if (StartSculptMaskSelection(surface, e))
                return;
            if (!playCurve && sculptCurve is { } curve)
            {
                handledSculptPress = e;
                if (curve.Size != ViewSize || curve.Camera != camera)
                {
                    CancelSculptCurve();
                    return;
                }
                if (curve.Control is null)
                {
                    sculptCurve = curve with { Control = e.Location, Hover = e.Location };
                    sculptPanel.SetMessage("单击设定曲线终点，右键或 Esc 取消。");
                    Draw();
                    return;
                }
                sculptCurve = null;
                Begin(new MouseEventArgs(MouseButtons.Left, 1, curve.Start.X, curve.Start.Y, 0), pressure, erase, playCurve: true);
                if (!SculptStrokeActive)
                    return;
                var control = curve.Control.Value;
                int length = Math.Abs(control.X - curve.Start.X) + Math.Abs(control.Y - curve.Start.Y) +
                    Math.Abs(e.X - control.X) + Math.Abs(e.Y - control.Y);
                int steps = Math.Clamp(length / 3, 8, 160);
                var tool = editor.StrokeTool!;
                bool changed = false;
                for (int i = 1; i <= steps; i++)
                    changed |= tool.MoveStroke(EvaluateSculptCurve(curve.Start, control, e.Location, (float)i / steps), pressure);
                if (changed)
                    UpdateSculptCursor(editor, e.Location);
                FinishSculptStroke(commit: true, geometryChanged: changed && !editor.PaintingMask);
                return;
            }
            if (PickSculptTarget(editor, e.Location) is not { } target)
                return;
            if (!editor.EditingShape || editor.Compare || !IsSculptTargetAllowed(target))
            {
                sculptPanel.SetMessage(!editor.EditingShape ? "选择中性，或启用当前姿态的抓取。" : editor.Compare ?
                    "关闭「编辑前」即可继续雕刻。" : target.Body ?
                    "落点在身体。范围可改为「自动」或「身体」。" : "落点在头部。范围可改为「自动」或「头部」。");
                return;
            }
            if (editor.Pose != 0 && editor.Revision != editor.Presented)
            {
                sculptPanel.SetMessage("正在更新当前姿态。");
                return;
            }
            var settings = sculptPanel.Settings(ModifierKeys, target.Body);
            if (erase && sculptPanel.MouthRegion == SculptMouthRegion.Auto)
                settings = settings with { Brush = SculptBrush.Mask, Invert = true };
            bool temporarySmooth = !playCurve && UseTemporarySculptSmooth(editor, settings.Brush);
            if (editor.Pose != 0 && (!target.Region.Tool.EditingInPose || !SurfaceSculpt.SupportsPoseBrush(settings)))
            {
                sculptPanel.SetMessage("姿态下可抓取和画遮罩。切回中性可使用其它笔刷和口部工具。");
                return;
            }
            if (settings.StrokeMethod == SculptStrokeMethod.Curve)
            {
                if (!temporarySmooth && !erase && !playCurve && !SurfaceSculpt.IsAnchoredBrush(settings.Brush))
                {
                    handledSculptPress = e;
                    sculptCurve = new(e.Location, null, e.Location, camera, ViewSize);
                    sculptPanel.SetMessage("单击设定曲线控制点，右键或 Esc 取消。");
                    Draw();
                    return;
                }
                settings = settings with { StrokeMethod = SculptStrokeMethod.Spacing };
            }
            if (sculptPanel.SelectedMouthArea is not null)
            {
                if (target.Body || !target.Region.Tool.TryPick(camera, ViewSize, e.Location, settings.MouthRegion, out var lipHit))
                {
                    string location = "其他头部表面";
                    if (target.Body)
                        location = "身体";
                    else if (sculptPanel.SelectedLip is not null)
                    {
                        bool upper = settings.MouthRegion == SculptMouthRegion.UpperLip;
                        var opposite = upper ? SculptMouthRegion.LowerLip : SculptMouthRegion.UpperLip;
                        if (target.Region.Tool.TryPick(camera, ViewSize, e.Location, opposite, out SculptHit _))
                            location = upper ? "下唇" : "上唇";
                    }
                    string surfaceName = sculptPanel.SelectedLip is { } lip ? $"{lip}可见的唇面" : "可见的唇面";
                    sculptPanel.SetMessage($"落点在{location}。请在{surfaceName}按住左键。", error: true);
                    return;
                }
                target = target with { Hit = lipHit };
            }
            if (!target.Tool.BeginStroke(settings, camera, ViewSize, e.Location, pressure, temporarySmooth))
                return;
            editor.StrokeTool = target.Tool;
            sculptCursorPressure = pressure;
            sculptBeforeStroke = sculptLastStroke;
            RememberSculptStroke(target, settings, pressure, start: true);
            SetActiveSculptRegion(editor, target.Body);
            editor.StrokeFinishing = false;
            editor.StrokeHadNoEffect = false;
            editor.StrokeWasLimited = false;
            editor.StrokeId++;
            editor.StrokeBrush = settings.Brush;
            editor.PaintingMask = settings.Brush == SculptBrush.Mask;
            if (!editor.PaintingMask && settings.StrokeMethod == SculptStrokeMethod.Airbrush &&
                !SurfaceSculpt.IsAnchoredBrush(settings.Brush))
                sculptAirbrush.Start();
            if (sculptPanel.SelectedMouthArea is not null)
                sculptPanel.SetMessage(SculptStartHint());
            surface.Focus();
            surface.Capture = true;
            if (settings.Brush is SculptBrush.Roll or SculptBrush.MouthDepth)
            {
                editor.Cursor = target;
                surface.Cursor = Cursors.Cross;
                Draw();
            }
            else
                UpdateSculptCursor(editor, e.Location);
            if (settings.Brush == SculptBrush.Mask)
                RefreshSculptMask(editor);
            else if (temporarySmooth || !SurfaceSculpt.IsAnchoredBrush(settings.Brush))
                RequestSculptPreview(editor);
            UpdateCharacterWorkspace();
        }
        void Move(MouseEventArgs e, float pressure)
        {
            if (sculptSession is not { Compare: false, EditingShape: true } editor || busy || dragging ||
                !ReferenceEquals(surface, CharacterToolInputSurface))
                return;
            if (HandleSculptModalMove(surface, e.Location) || MoveSculptMaskSelection(surface, e.Location))
                return;
            if (sculptCurve is { } curve)
            {
                sculptCurve = curve with { Hover = e.Location };
                Draw();
                return;
            }
            sculptCursorPressure = pressure;
            bool changed = surface.Capture && editor.StrokeTool?.MoveStroke(e.Location, pressure,
                UseTemporarySculptSmooth(editor, editor.StrokeBrush)) == true;
            if (changed)
            {
                if (editor.PaintingMask)
                    RefreshSculptMask(editor);
                else
                    RequestSculptPreview(editor);
            }
            UpdateSculptCursor(editor, e.Location);
            if (changed && editor.Cursor is { } target)
                RememberSculptStroke(target, sculptPanel.Settings(ModifierKeys, target.Body), pressure, start: false);
        }
        void End(MouseEventArgs e, float pressure)
        {
            if (FinishSculptBox(surface, e) ||
                e.Button == MouseButtons.Left && EndSculptMaskSelection(surface, e.Location, commit: true))
                return;
            if (e.Button == MouseButtons.Left && SculptStrokeActive && sculptSession is { } editor)
            {
                bool changed = editor.StrokeTool!.MoveStroke(e.Location, pressure, UseTemporarySculptSmooth(editor, editor.StrokeBrush));
                FinishSculptStroke(commit: true, geometryChanged: changed && !editor.PaintingMask);
                if (editor.StrokeBrush is SculptBrush.Roll or SculptBrush.MouthDepth)
                    UpdateSculptCursor(editor, e.Location);
            }
        }
        surface.MouseCaptureChanged += (_, _) =>
        {
            if (!transferringEmbeddedToolCapture && !surface.Capture && ReferenceEquals(surface, CharacterToolInputSurface))
            {
                if (sculptAdjustmentSurface == surface || sculptBoxSurface == surface)
                    CancelSculptModal();
                if (SculptMaskSelectionActive)
                    CancelSculptMaskSelection();
                FinishSculptStroke(commit: false);
            }
        };
        surface.MouseLeave += (_, _) =>
        {
            if (!SculptStrokeActive && sculptSession is { Cursor: not null } editor)
            {
                editor.Cursor = null;
                surface.Cursor = Cursors.Default;
                Draw();
            }
        };
    }

    private bool UseTemporarySculptSmooth(SculptSession editor, SculptBrush brush) => editor.Pose == 0 &&
        brush is not (SculptBrush.Smooth or SculptBrush.Mask or SculptBrush.Roll or SculptBrush.MouthDepth) &&
        ModifierKeys.HasFlag(Keys.Shift);

    private void UpdateSculptCursor(SculptSession editor, Point point)
    {
        if (SculptStrokeActive && editor.StrokeBrush is (SculptBrush.Roll or SculptBrush.MouthDepth))
            return;
        SculptTarget? next;
        if (sculptPanel.MouthRegion == SculptMouthRegion.Auto)
            next = PickSculptTarget(editor, point);
        else
        {
            var face = editor.Face;
            next = face.Tool.TryPick(camera, ViewSize, point, sculptPanel.MouthRegion, out var lip)
                ? new(face, lip, Body: false) : null;
        }
        if (next is { } target && (!IsSculptTargetAllowed(target) || SculptStrokeActive && target.Tool != editor.StrokeTool))
            next = null;
        if (!Nullable.Equals(editor.Cursor, next))
        {
            editor.Cursor = next;
            CharacterToolInputSurface.Cursor = next.HasValue ? Cursors.Cross : Cursors.Default;
            Draw();
        }
    }

    private SculptTarget? PickSculptTarget(SculptSession editor, Point point)
    {
        var size = ViewSize;
        if (SculptSkinTool(editor) is { } tool)
        {
            if (!tool.TryPick(camera, size, point, SculptMouthRegion.Auto, out var skinHit, out int triangle))
                return null;
            bool onBody = editor.Skin!.IsBodyTriangle(triangle);
            return new(onBody ? editor.Body! : editor.Face, skinHit, onBody, tool);
        }
        bool headHit = editor.Face.Tool.TryPick(camera, size, point, out var head);
        if (editor.Body is { } body && body.Tool.TryPick(camera, size, point, out var hit) &&
            (!headHit || Vector3.DistanceSquared(camera.Eye, hit.Position) < Vector3.DistanceSquared(camera.Eye, head.Position)))
            return new(body, hit, Body: true);
        return headHit ? new(editor.Face, head, Body: false) : null;
    }

    private SurfaceSculpt? SculptSkinTool(SculptSession editor) => editor.Pose == 0 &&
        sculptPanel.Area == SculptArea.Auto && sculptPanel.MouthRegion == SculptMouthRegion.Auto &&
        !sculptPanel.ProtectRig && !sculptPanel.FaceSetOnly && editor.Face.Tool.SculptTriangleVisibility is null &&
        editor.Body?.Tool.SculptTriangleVisibility is null ? editor.Skin?.Tool : null;

    private bool IsSculptTargetAllowed(SculptTarget target) => sculptPanel.Area switch
    {
        SculptArea.Head => !target.Body,
        SculptArea.Body => target.Body,
        _ => true
    };

    private bool BlocksSculptOrbit(Panel surface, Point point) => !lightModifier && !ModifierKeys.HasFlag(Keys.Alt) &&
        sculptSession is { } editor && ReferenceEquals(surface, CharacterToolInputSurface) &&
        PickSculptTarget(editor, point).HasValue;

    private bool FinishSculptStroke(bool commit, bool geometryChanged = false)
    {
        if (sculptSession is not { StrokeTool: { StrokeActive: true } tool } editor)
            return false;
        bool dragged = tool.StrokePointerMoved;
        bool changed = tool.EndStroke(commit);
        editor.StrokeTool = null;
        sculptAirbrush.Stop();
        sculptCursorPressure = 1;
        if (!commit || !changed)
            sculptLastStroke = sculptBeforeStroke;
        sculptBeforeStroke = null;
        editor.StrokeWasLimited = tool.LastStrokeLimited;
        editor.StrokeHadNoEffect = commit && !changed && (editor.StrokeBrush != SculptBrush.Grab || dragged);
        if (changed && commit)
            RecordSculptAction(editor, tool);
        CharacterToolInputSurface.Capture = false;
        RefreshSculptMask(editor);
        if (geometryChanged || !commit && changed && !editor.PaintingMask)
            RequestSculptPreview(editor);
        editor.StrokeFinishing = editor.Presented != editor.Revision;
        if (!editor.StrokeFinishing)
            FinishSculptPreview(editor, editor.Face.Tool.CopyOffsets(), editor.Body?.Tool.CopyOffsets());
        UpdateCharacterWorkspace();
        return true;
    }

    private void SelectSculptArea(SculptArea area)
    {
        if (sculptSession is not { } editor || SculptStrokeActive)
            return;
        editor.Cursor = null;
        editor.StrokeHadNoEffect = false;
        editor.StrokeWasLimited = false;
        CharacterToolInputSurface.Cursor = Cursors.Default;
        if (area != SculptArea.Auto || sculptPanel.SelectedMouthArea is not null)
        {
            bool body = area == SculptArea.Body;
            if (body != editor.BodySelected)
            {
                SetActiveSculptRegion(editor, body);
                FrameSculptArea(editor);
                RefreshSculptMeasurements(editor, editor.Face.Tool.CopyOffsets(), editor.Body?.Tool.CopyOffsets());
            }
        }
        sculptPanel.SetMessage(SculptStartHint());
        RefreshSculptMask(editor);
        UpdateCharacterWorkspace();
    }

    private void SelectSculptMouthRegion()
    {
        if (sculptSession is not { } editor || SculptStrokeActive)
            return;
        editor.Cursor = null;
        editor.StrokeHadNoEffect = false;
        editor.StrokeWasLimited = false;
        CharacterToolInputSurface.Cursor = Cursors.Default;
        if (sculptPanel.SelectedMouthArea is not null && editor.BodySelected)
        {
            SetActiveSculptRegion(editor, body: false);
            FrameSculptArea(editor);
        }
        sculptPanel.SetMessage(SculptStartHint());
        RefreshSculptMask(editor);
        UpdateCharacterWorkspace();
    }

    private string SculptStartHint() => sculptPanel.MouthRegion switch
    {
        SculptMouthRegion.WholeMouth => "在可见的唇面按住左键。向上拖前移，向下拖后移。",
        SculptMouthRegion.UpperLip or SculptMouthRegion.LowerLip =>
            $"在{sculptPanel.SelectedLip}可见的唇面按住左键拖动。松手保留本笔形状。",
        _ => sculptSession is { Body: not null, Skin: null } && sculptPanel.Area == SculptArea.Auto
            ? "当前头身的接缝无法对应，可以分别编辑并保存雕刻稿。"
            : "在模型表面按住左键拖动。松手保留本笔形状。"
    };

    private void SetActiveSculptRegion(SculptSession editor, bool body)
    {
        if (editor.BodySelected == body)
            return;
        editor.BodySelected = body;
        sculptPanel.SetBrushArea(body);
        if (!body)
            sculptPanel.SetMeasurements("");
    }

    private void FrameSculptArea(SculptSession editor)
    {
        var framing = editor.BodySelected ? CharacterViewportFrame.Body : CharacterViewportFrame.Face;
        if (CharacterViewFraming.TryCreate(framing, editor.Preview, editor.Body?.Document, ViewSize, out var next, viewportLens, camera.MirrorX))
            camera = camera.IsOrthographic ? next.ToggleProjection(ViewSize) : next;
        else
            camera = camera.FrameBounds(editor.Preview.Minimum, editor.Preview.Maximum, ViewSize);
        UpdateViewportFraming();
        Draw();
    }

    private Task OpenSculptAsync() => CanImport && dna is { } head
        ? operationTask = OpenSculptEditorAsync(head, wholeCharacter, CurrentSavedSculptDraft) : Task.CompletedTask;

    private async Task OpenSculptEditorAsync(DnaDocument head, WholeCharacter? character, SculptDraft? savedDraft = null)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取自由雕刻的中性网格", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } pending)
                await pending;
            var original = worker!.VisibleScene;
            var previousCamera = camera;
            var clothing = PreviewWardrobeVisibility;
            var editor = await Task.Run(async () =>
            {
                var token = current.Token;
                var neutral = head.NeutralControls();
                var (face, body) = character is null ? (head.Evaluate(neutral), (Scene?)null) : character.EvaluatePose(head, neutral, default);
                SculptRegion faceRegion;
                SculptRegion? bodyRegion = null;
                if (body is not null && character is not null)
                {
                    // Each region reads its own DNA handle and builds independent brush acceleration structures.
                    var regions = await Task.WhenAll(
                        Task.Run(() => PrepareSculptRegion(head, face, true, token), token),
                        Task.Run(() => PrepareSculptRegion(character.Body, body, false, token), token));
                    faceRegion = regions[0];
                    bodyRegion = regions[1];
                }
                else
                    faceRegion = PrepareSculptRegion(head, face, true, token);
                var faceBasis = faceRegion.Basis;
                var bodyBasis = bodyRegion?.Basis;
                var seam = bodyBasis is null ? null : SculptSkinSurface.MatchSeam(faceBasis, bodyBasis);
                var neutralScene = body is null ? face : WholeCharacter.Assemble(face, body);
                var skin = seam is null ? null : new SculptSkinSurface(neutralScene, face.Vertices.Length, faceBasis,
                    bodyBasis!, faceRegion.Tool, bodyRegion!.Tool, seam, token);
                var draft = new SculptSession(head, character, original, previousCamera, clothing, faceRegion, bodyRegion,
                    neutralScene, skin)
                {
                    Dentition = SculptDentition.Create(head, face, token),
                    EyeFit = SculptEyeFit.Create(head, face, faceBasis, faceRegion.Tool, token)
                };
                if (savedDraft is not null && bodyRegion is not null)
                {
                    savedDraft.Head.CheckBasis(faceBasis);
                    savedDraft.Body.CheckBasis(bodyRegion.Basis);
                    if (!savedDraft.Dental.IsEmpty && draft.Dentition is null)
                        throw new InvalidDataException("雕刻稿的牙列与当前牙齿绑定无法对应。");
                    draft.Dental = savedDraft.Dental;
                    if (!savedDraft.Eyes.IsEmpty && draft.EyeFit is null)
                        throw new InvalidDataException("雕刻稿的眼部适配与当前头部绑定无法对应。");
                    draft.Eyes = savedDraft.Eyes;
                    if (skin is not null)
                        skin.Tool.ReplaceOffsets(skin.Join(savedDraft.Head.Offsets, savedDraft.Body.Offsets, checkSeam: true),
                            skin.Join(savedDraft.Head.Mask, savedDraft.Body.Mask, checkSeam: true), record: false);
                    else
                    {
                        faceRegion.Tool.ReplaceOffsets(savedDraft.Head.Offsets, savedDraft.Head.Mask, record: false);
                        bodyRegion.Tool.ReplaceOffsets(savedDraft.Body.Offsets, savedDraft.Body.Mask, record: false);
                    }
                    faceRegion.Tool.RememberRestoreShape();
                    bodyRegion.Tool.RememberRestoreShape();
                    skin?.Tool.RememberRestoreShape();
                    draft.DraftSaved = true;
                }
                return draft;
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing)
                return;
            OpenCharacterWorkspace();
            sculptSession = editor;
            bool firstSculpt = !sculptDisplayInitialized;
            sculptDisplayInitialized = true;
            sculptResultPreview = false;
            sculptPanel.Begin(editor.BodySelected, editor.Body is not null, !clothing.HasFlag(ViewportWardrobeVisibility.Clothing),
                editor.Face.Tool.SupportsLipSculpt, useQuickClay: firstSculpt ? true : null);
            sculptPanel.BeginDentalPlacement(editor.Dentition is not null, editor.Dental);
            UpdateSculptDisplay();
            await worker.ShowAsync(editor.Neutral, ViewSize, camera);
            CharacterToolInputSurface.Focus();
            sculptPanel.SetMessage("拖动模型表面。松手保留本笔形状。");
            RefreshSculptMeasurements(editor, editor.Face.Tool.CopyOffsets(), editor.Body?.Tool.CopyOffsets());
            if (editor.DraftSaved)
            {
                RefreshSculptMask(editor);
                RequestSculptPreview(editor);
            }
            status.Text = editor.DraftSaved ? "已恢复保存的整人雕刻稿" : "自由雕刻 · 中性姿态";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开自由雕刻"; }
        catch (Exception error)
        {
            sculptSession = null;
            UpdateSculptDisplay();
            status.Text = "无法打开自由雕刻";
            if (!closing)
                ShowError(error.Message, "自由雕刻", error);
        }
        finally { EndOperation(); }
    }

    private static SculptRegion PrepareSculptRegion(DnaDocument document, Scene neutral, bool face, CancellationToken token)
    {
        var basis = document.ReadSculptBasis(token) with { PolygonEdges = document.ReadSculptPolygonEdges() };
        var poses = face ? SurfaceSculpt.FacePoses.Build(document, basis, token) : null;
        return new(document, basis, new(neutral, basis, 0, token, poses, protectBoundary: false, twoSidedHits: true));
    }

    private void RequestSculptPreview(SculptSession editor)
    {
        editor.BindingMarker = null;
        editor.Revision++;
        if (sculptPreviewTask is not { IsCompleted: false })
            sculptPreviewTask = PumpSculptPreviewAsync(editor);
    }

    private async Task PumpSculptPreviewAsync(SculptSession editor)
    {
        try
        {
            while (!closing && ReferenceEquals(sculptSession, editor) && editor.Presented != editor.Revision)
            {
                int revision = editor.Revision;
                int strokeId = editor.StrokeId;
                bool compare = editor.Compare;
                int pose = editor.Pose;
                var placements = editor.Placements;
                var face = editor.Face.Tool.PreviewOffsets();
                var body = editor.Body?.Tool.PreviewOffsets();
                var joined = pose == 0 && !compare ? editor.Skin?.Tool.PreviewOffsets() : null;
                var faceVisibility = editor.Face.Tool.SculptTriangleVisibility;
                var bodyVisibility = editor.Body?.Tool.SculptTriangleVisibility;
                bool isolate = faceVisibility is not null || bodyVisibility is not null;
                var next = await Task.Run(() =>
                {
                    var built = pose != 0 ? BuildSculptPose(editor, pose, compare ? null : face, compare ? null : body) :
                        compare ? editor.Neutral : joined is not null ? editor.Skin!.Tool.BuildPreview(joined) : BuildSculptScene(editor, face, body);
                    if (!compare)
                        built = BuildSculptAttachments(editor, built, placements, face, posed: pose != 0);
                    return isolate ? BuildFilteredSculptPreview(editor, built, faceVisibility, bodyVisibility) : built;
                });
                if (closing || !ReferenceEquals(sculptSession, editor))
                    return;
                if (editor.Compare != compare || editor.Pose != pose || revision != editor.Revision &&
                    (!SculptStrokeActive || strokeId != editor.StrokeId))
                    continue;
                if (!EmbeddedLumenVisible && !(RequireUnrealViewport && liveUnrealOverlay is not null))
                    await worker!.ShowAsync(next, ViewSize, camera);
                editor.Preview = next;
                editor.PreviewWithSculptIsolation = isolate;
                editor.Presented = revision;
                Draw();
                if (EmbeddedLumenVisible)
                    TickEmbeddedWorkspace();
                if (editor.Presented == editor.Revision && !SculptStrokeActive)
                    FinishSculptPreview(editor, face, body);
            }
        }
        catch (Exception error) when (!closing)
        {
            editor.StrokeFinishing = false;
            sculptPanel.SetMessage(error.Message, error: true);
            UpdateCharacterWorkspace();
        }
    }

    private void FinishSculptPreview(SculptSession editor, Vector3[] face, Vector3[]? body)
    {
        editor.StrokeFinishing = false;
        RefreshSculptMeasurements(editor, face, body);
        if (editor.StrokeHadNoEffect)
            sculptPanel.SetMessage(editor.StrokeWasLimited
                ? "这一笔触到了网格保护上限。可缩小笔刷，或从相邻的皮肤面起笔。"
                : editor.StrokeBrush == SculptBrush.MouthDepth
                    ? "这一笔未产生变化。请向上或向下拖动，或检查唇部遮罩。"
                    : "这一笔未产生变化。可换落点，或检查遮罩和笔刷范围。");
        else if (editor.Pose != 0)
            sculptPanel.SetMessage(editor.EditingShape ? "姿态下抓取 · 更改写入中性形状，回到中性后应用"
                : "动作检查 · 切回中性或启用姿态抓取");
        else if (editor.StrokeWasLimited)
            sculptPanel.SetMessage(editor.StrokeBrush == SculptBrush.MouthDepth
                ? "已保留这笔通过校验的形状。可减小拖动幅度。"
                : "已保留这笔可用形变。局部网格接近翻折，可用小笔刷分次调整。");
        else if (!editor.Compare && SculptScopeHint(editor) is { } scope)
            sculptPanel.SetMessage(editor.Dirty ? $"{scope} · 有雕刻草稿可应用" : scope);
        else if (!editor.Compare)
            sculptPanel.SetMessage(editor.Dirty ? $"{(sculptPanel.SelectedMouthArea ?? (editor.BodySelected ? "身体" : "头部"))}雕刻草稿 · 可继续雕刻或应用" :
                SculptStartHint());
        UpdateCharacterWorkspace();
    }

    private static Scene BuildSculptScene(SculptSession editor, Vector3[] face, Vector3[]? body)
    {
        if (editor.Skin is { } skin && body is not null)
            return skin.Tool.BuildPreview(skin.Join(face, body));
        var head = editor.Face.Tool.BuildPreview(face);
        if (editor.Body is not { } region || body is null)
            return head;
        var torso = region.Tool.BuildPreview(body);
        var vertices = new Vertex[head.Vertices.Length + torso.Vertices.Length];
        head.Vertices.CopyTo(vertices, 0);
        torso.Vertices.CopyTo(vertices, head.Vertices.Length);
        Vector3[] rest = editor.Neutral.RestPositions;
        if (rest.Length == vertices.Length && head.RestPositions.Length == head.Vertices.Length &&
            torso.RestPositions.Length == torso.Vertices.Length)
        {
            rest = new Vector3[vertices.Length];
            head.RestPositions.CopyTo(rest, 0);
            torso.RestPositions.CopyTo(rest, head.Vertices.Length);
        }
        return editor.Neutral with
        {
            Vertices = vertices, RestPositions = rest,
            Minimum = Vector3.Min(head.Minimum, torso.Minimum), Maximum = Vector3.Max(head.Maximum, torso.Maximum),
            LiveFace = head.LiveFace,
            LiveBody = torso.LiveBody is { } layout ? layout with { VertexStart = head.Vertices.Length + layout.VertexStart } : null
        };
    }

    private static Scene BuildSculptPose(SculptSession editor, int mode, Vector3[]? faceOffsets, Vector3[]? bodyOffsets,
        (Scene Head, Scene? Body)? evaluated = null)
    {
        var (faceScene, bodyScene) = evaluated ?? EvaluateSculptPose(editor, mode);
        if (editor.Body is not { } body || bodyScene is null)
            return PoseRegion(editor.Face, faceScene, faceOffsets);
        return WholeCharacter.Assemble(PoseRegion(editor.Face, faceScene, faceOffsets), PoseRegion(body, bodyScene, bodyOffsets));

        static Scene PoseRegion(SculptRegion region, Scene posed, Vector3[]? offsets)
        {
            if (offsets is null || offsets.All(offset => offset == Vector3.Zero))
                return posed;
            var neutralEdit = region.Tool.BuildPreview(offsets);
            var layout = neutralEdit.LiveBody ?? neutralEdit.LiveFace;
            var palette = (posed.BodyRig ?? posed.FaceRig)?.SkinTransforms;
            if (palette is null)
                return posed with { LiveBody = neutralEdit.LiveBody, LiveFace = neutralEdit.LiveFace };
            var weights = region.Document.ReadDccSkinWeights(CancellationToken.None);
            var vertices = (Vertex[])posed.Vertices.Clone();
            for (int render = 0; render < region.Basis.RenderToRaw.Length; render++)
            {
                int raw = region.Basis.RenderToRaw[render];
                if (raw < 0 || offsets[raw] == Vector3.Zero)
                    continue;
                Vector3 shift = Vector3.Zero;
                var original = vertices[render];
                foreach (var influence in weights.At(render))
                    shift += Vector3.TransformNormal(offsets[raw], palette[influence.Joint]) * influence.Weight;
                vertices[render] = original with { Position = original.Position + shift };
            }
            return posed with { Vertices = vertices, LiveFace = neutralEdit.LiveFace, LiveBody = neutralEdit.LiveBody,
                RestPositions = layout?.Rest ?? posed.RestPositions };
        }
    }

    private void StepSculptHistory(bool redo)
    {
        if (sculptSession is not { Compare: false, StrokeFinishing: false, DentalDrag: null } editor || busy || SculptStrokeActive)
            return;
        var from = redo ? editor.Redo : editor.Undo;
        if (from.TryPeek(out var action) && (action.Tool is null || editor.EditingShape && action.Tool.Undo(redo)))
        {
            if ((redo ? action.After : action.Before) is { } placements)
            {
                editor.Dental = placements.Dental;
                editor.Eyes = placements.Eyes;
                sculptPanel.DisplayDentalPlacement(editor.Dental);
            }
            editor.DraftSaved = false;
            editor.EditVersion++;
            editor.StrokeHadNoEffect = false;
            editor.StrokeWasLimited = false;
            from.Pop();
            (redo ? editor.Undo : editor.Redo).Push(action);
            RefreshSculptMask(editor);
            RequestSculptPreview(editor);
            UpdateCharacterWorkspace();
        }
    }

    private static void RecordSculptAction(SculptSession editor, SculptRegion region) => RecordSculptAction(editor, region.Tool);

    private static void RecordSculptAction(SculptSession editor, SurfaceSculpt tool) =>
        RecordSculptAction(editor, new SculptAction(tool));

    private static void RecordSculptAction(SculptSession editor, SculptAction action)
    {
        editor.DraftSaved = false;
        editor.EditVersion++;
        editor.Undo.Push(action);
        editor.Redo.Clear();
    }

    private void RefreshSculptMask(SculptSession editor)
    {
        var markers = new List<(Vector3 Position, float Weight)>();
        if (sculptPanel.Area != SculptArea.Body)
            editor.Face.Tool.AppendMaskMarkers(markers, 450);
        if (sculptPanel.Area != SculptArea.Head && editor.Body is { } body)
            body.Tool.AppendMaskMarkers(markers, 450);
        editor.MaskPoints = [.. markers];
        Draw();
        UpdateSculptPanel();
    }

    private void UpdateSculptPanel()
    {
        if (sculptSession is not { } editor)
            return;
        sculptPanel.Display(!busy && !closing && !characterWorkspaceSwitching, editor.Body is not null,
            SculptStrokeActive || editor.StrokeFinishing, editor.Compare, CanApplySculptDraft,
            !editor.Compare && editor.Undo.Count > 0, !editor.Compare && editor.Redo.Count > 0, posed: editor.Pose != 0,
            poseGrabReady: editor.EditingShape, poseGrabAvailable: editor.Pose is 2 or 3 or 4,
            canSaveDraft: CanSaveSculptDraft, canFitAttachments: CanFitSculptAttachments(editor), unsaved: HasUnsavedSculptDraft);
    }

    private Task ApplySculptAsync() => CanApplySculptDraft && sculptSession is { } editor && !busy && !closing
        ? operationTask = CommitSculptAsync(editor) : Task.CompletedTask;

    private Task CancelSculptAsync() => sculptSession is { } editor && !busy && !closing && !SculptStrokeActive
        ? operationTask = RestoreSculptAsync(editor) : Task.CompletedTask;

    private async Task LeaveSculptPanelAsync()
    {
        if (sculptSession is not { StrokeFinishing: false, DentalDrag: null } editor || busy || closing || SculptStrokeActive)
            return;
        bool saved = false;
        if (HasUnsavedSculptDraft)
        {
            using var notice = new StudioNoticeDialog("退出自由雕刻", "本次雕刻还有未保存的修改。放弃后将退出雕刻并清除本次撤销记录。",
                accept: "放弃本次雕刻", preferCancel: true, cancelText: "继续雕刻", secondary: CanSaveSculptDraft ? "存稿到人物库…" : null);
            var choice = notice.ShowDialog(this);
            if (choice == DialogResult.Yes)
            {
                saved = await ChooseLibraryNameAsync(asNew: CurrentSavedSculptDraft is null);
                if (!saved || sculptSession != editor || HasUnsavedSculptDraft)
                    return;
            }
            else if (choice != DialogResult.OK)
                return;
        }
        await CancelSculptAsync();
        if (saved && sculptSession is null && !closing)
            status.Text = $"雕刻稿已保存到人物库 · {currentLibraryCharacter?.Name}";
    }

    private async Task RestoreSculptAsync(SculptSession editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复雕刻前的预览", keepLiveUnreal: true);
        try
        {
            if (sculptPreviewTask is { } pending)
                await pending;
            if (closing)
                return;
            await worker!.ShowAsync(editor.Original, ViewSize, editor.PreviousCamera);
            camera = editor.PreviousCamera;
            CloseSculptEditor(editor);
            status.Text = "已取消本次雕刻";
        }
        catch (Exception error) when (!closing)
        {
            sculptPanel.SetMessage(error.Message, error: true);
            status.Text = "雕刻草稿已保留";
        }
        finally { EndOperation(); }
    }

    private void CloseSculptEditor(SculptSession editor)
    {
        CharacterToolInputSurface.Cursor = Cursors.Default;
        sculptSession = null;
        SetViewportWardrobeVisibility(editor.Clothing);
        UpdateSculptDisplay();
        embeddedToolsDirty = true;
        info.Text = Hint;
    }

    private void UpdateSculptDisplay()
    {
        embeddedGroomsVisible = null;
        if (liveUnrealSession is { } live)
            live.SculptDisplay = CurrentLiveSculptDisplay;
        RefreshEffectiveWardrobeVisibility();
        UpdateEffectiveViewportDisplay();
        Draw();
    }

    private sealed record SculptBindingOutput(DnaDocument Head, WholeCharacter? Character, Scene Face,
        Scene Visible, WholeFitReview? Review, float FitMm, SculptBindingComparison? Comparison, bool BodyFit);

    private async Task CommitSculptAsync(SculptSession editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "生成并校验绑定 DNA", keepLiveUnreal: true);
        DnaDocument? candidateHead = null, candidateBody = null;
        string? headPath = null, bodyPath = null;
        var choice = SculptBindingChoice.Edit;
        try
        {
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var faceOffsets = editor.Face.Tool.CopyOffsets();
            var bodyOffsets = editor.Body?.Tool.CopyOffsets();
            var dental = editor.Dental;
            var eyes = editor.Eyes;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            editor.BindingMarker = null;
            float fitLimit = .25f;
            while (true)
            {
                var headCheck = new SculptBindingCheck(fitLimit);
                var bodyCheck = new SculptBindingCheck(fitLimit);
                SculptBindingOutput draft;
                try
                {
                    draft = await Task.Run(() => BuildBinding(headCheck, bodyCheck), current.Token);
                }
                catch (Exception error) when (error is not OperationCanceledException && !closing)
                {
                    System.Diagnostics.Trace.WriteLine(error);
                    ReleaseCandidates();
                    var invalid = error as SculptBindingException;
                    bool retry = fitLimit < 1f && invalid is { Issue.Lod: 0 } &&
                        (invalid.Issue.Pose == SculptBindingPose.Neutral ||
                            !invalid.Body && SculptBindingPreviewPose(invalid.Issue.Pose) != SculptPreviewPose.Neutral);
                    sculptPanel.SetMessage(invalid is null ? error.Message : SculptBindingDetails(invalid.Body, invalid.Issue), error: true);
                    choice = await ReviewSculptBindingAsync(editor, invalid is null ? null : (invalid.Body, invalid.Issue),
                        error.Message, null, null, retry, current.Token);
                    if (choice != SculptBindingChoice.Retry)
                    {
                        status.Text = "雕刻草稿已保留";
                        break;
                    }
                    fitLimit = 1f;
                    progress.Value = 0;
                    progress.Visible = cancel.Enabled = true;
                    status.Text = "正在尝试更大矫正";
                    continue;
                }

                if (draft.Comparison is not null)
                {
                    var issue = draft.BodyFit ? bodyCheck.Issue : headCheck.Issue;
                    choice = await ReviewSculptBindingAsync(editor, issue.Pose == SculptBindingPose.None ? null : (draft.BodyFit, issue),
                        null, draft.FitMm, draft.Comparison, false, current.Token);
                    if (choice != SculptBindingChoice.Bind)
                    {
                        sculptPanel.SetMessage("已回到原雕刻稿，可继续编辑。");
                        status.Text = "雕刻草稿已保留";
                        break;
                    }
                }
                current.Token.ThrowIfCancellationRequested();
                await AdoptBindingAsync(draft);
                break;
            }

            SculptBindingOutput BuildBinding(SculptBindingCheck headCheck, SculptBindingCheck bodyCheck)
            {
                var token = current.Token;
                var seam = SculptSeamSegment.FromHead(editor.Face.Basis, faceOffsets);
                if (editor.Body is { } sourceBody && editor.Skin is null && bodyOffsets is not null &&
                    (seam.Length > 0 || sourceBody.Basis.CollarVertices.Any(vertex => bodyOffsets[vertex] != Vector3.Zero)))
                    throw new InvalidDataException("当前头身的接缝无法对应。可保存当前雕刻稿，底图对齐后再生成绑定 DNA。");
                var boundFace = editor.Face.Tool.HasChanges || !dental.IsEmpty || !eyes.IsEmpty ? new Vector3[faceOffsets.Length] : null;
                var boundBody = editor.Body is { Tool.HasChanges: true } && bodyOffsets is not null
                    ? new Vector3[bodyOffsets.Length] : null;
                if (boundFace is not null)
                    candidateHead = editor.Head.ApplySculptOffsets(headPath = CreateFitScratch(), editor.Face.Basis, faceOffsets,
                        token, progressSink, seam, dental, boundFace, headCheck, eyes);
                if (boundBody is not null)
                    candidateBody = editor.Body!.Document.ApplySculptOffsets(bodyPath = CreateFitScratch(), editor.Body.Basis,
                        bodyOffsets!, token, progressSink, seam, boundOffsets: boundBody, check: bodyCheck);
                var head = candidateHead ?? editor.Head;
                var neutralFace = head.Evaluate(head.NeutralControls());
                float headFitMm = candidateHead is null ? 0 : editor.Face.Basis.ValidateSculptReadback(
                    faceOffsets, boundFace!, candidateHead, token);
                float bodyFitMm = 0;
                if (!dental.IsEmpty)
                    editor.Dentition!.ValidateReadback(editor.Neutral, neutralFace, dental);
                if (!eyes.IsEmpty)
                    editor.EyeFit!.ValidateReadback(editor.Neutral, neutralFace, eyes, boundFace!);
                var character = editor.Character;
                WholeFitReview? updatedReview = null;
                if (character is not null)
                {
                    var body = candidateBody?.Evaluate(candidateBody.NeutralControls()) ?? character.NeutralBody;
                    if (candidateBody is not null)
                    {
                        bodyFitMm = editor.Body!.Basis.ValidateSculptReadback( bodyOffsets!, boundBody!, candidateBody, token);
                        if (character.Review is { } review)
                        {
                            // The legacy fit summary requires a complete head-to-floor scene.
                            updatedReview = review;
                            try
                            {
                                var measured = BodyProfile.Measure(WholeCharacter.Assemble(neutralFace, body), token).Dimensions;
                                updatedReview = review with { Reference = review.Reference with { Fitted = measured } };
                            }
                            catch (InvalidDataException)
                            {
                                // This import comparison is optional for a bound sculpt with an atypical silhouette.
                            }
                        }
                        character = new WholeCharacter(candidateBody, body, character.Template, character.BeforeMm, character.AfterMm)
                        {
                            Fusion = character.Fusion, FusionBase = character.FusionBase, MatchedToImportedHead = character.MatchedToImportedHead
                        };
                    }
                    WholeCharacter.ValidateSculptSeam(editor.Head, editor.Body!.Document, head, character, neutralFace,
                        body, seam.Length > 0, token);
                    var (face, visible) = character.Evaluate(head, controls, pose);
                    return Result(face, visible);
                }
                var preview = head.Evaluate(controls);
                return Result(preview, preview);

                SculptBindingOutput Result(Scene face, Scene visible)
                {
                    float fitMm = MathF.Max(headFitMm, bodyFitMm);
                    SculptBindingComparison? comparison = null;
                    bool bodyFit = bodyCheck.Issue.Pose != SculptBindingPose.None &&
                        (bodyFitMm > headFitMm || headCheck.Issue.Pose == SculptBindingPose.None);
                    if (headCheck.Issue.Pose != SculptBindingPose.None || bodyCheck.Issue.Pose != SculptBindingPose.None)
                    {
                        var expression = SculptBindingPreviewPose(headCheck.Issue.Pose);
                        if (!bodyFit && expression != SculptPreviewPose.Neutral)
                        {
                            var authored = BuildSculptPose(editor, (int)expression, faceOffsets, bodyOffsets);
                            authored = BuildSculptAttachments(editor, authored, editor.Placements, faceOffsets, posed: true);
                            var posedControls = SculptPoseControls(head, expression);
                            var corrected = character is null ? head.Evaluate(posedControls) :
                                character.Evaluate(head, posedControls, default).Preview;
                            var anchor = PosedBindingAnchor(headCheck.Issue, editor.Face.Basis, corrected);
                            // The review shows the evaluated geometry, including any corrective changes in the candidate DNA.
                            comparison = new(Filter(authored with { FaceRig = null }), Filter(corrected with { FaceRig = null }), anchor);
                        }
                        else
                        {
                            var corrected = BuildSculptScene(editor, boundFace ?? faceOffsets, boundBody ?? bodyOffsets);
                            corrected = BuildSculptAttachments(editor, corrected, editor.Placements, boundFace ?? faceOffsets, posed: false);
                            comparison = new(null, Filter(corrected), null);
                        }
                    }
                    return new(head, character, face, visible, updatedReview, fitMm, comparison, bodyFit);

                    Scene Filter(Scene preview) => editor.PreviewWithSculptIsolation
                        ? BuildFilteredSculptPreview(editor, preview, editor.Face.Tool.SculptTriangleVisibility,
                            editor.Body?.Tool.SculptTriangleVisibility) : preview;
                }
            }

            async Task AdoptBindingAsync(SculptBindingOutput draft)
            {
                uploading = true;
                cancel.Enabled = false;
                await worker!.ShowAsync(draft.Visible, ViewSize, camera);
                if (closing)
                    return;

                var role = EmbeddedGeometryRole(draft.Visible);
                resumeLumenAfterEmbeddedEdit |= role is null && EmbeddedCharacterMatches;
                embeddedWardrobeDetached = false;
                if (candidateHead is not null)
                {
                    bool keepPrevious = PrepareFitForContinuedHeadEdit();
                    BindFace(candidateHead, controls, keepPrevious);
                    candidateHead = null;
                    headPath = null;
                    draft.Character?.InvalidateCollar();
                    if (fitComparison is not null)
                        UpdateAnchorPanel();
                }
                if (candidateBody is not null && editor.Character is { } previous && draft.Character is { } changed)
                {
                    changed.Review = draft.Review;
                    previous.Review = null;
                    wholeCharacter = changed;
                    candidateBody = null;
                    bodyPath = null;
                    previous.Dispose();
                }
                if (draft.Character is { } assembled)
                    RetainEmbeddedGeometryRole(role, draft.Head, assembled);
                if (draft.Character?.Review is { } currentReview)
                    BindWholeMeasures(currentReview, select: false);
                currentLibraryCharacter = null;
                savedLibrarySculpt = null;
                projectSculpt = null;
                scene = draft.Face;
                showWholeCharacter = draft.Character is not null;
                showOriginalCharacter = poseDirty = false;
                ShowParts(draft.Visible);
                CloseSculptEditor(editor);
                status.Text = draft.FitMm >= .001f
                    ? $"已生成绑定 DNA · 局部拟合最大 {draft.FitMm:F3} mm · 可另存人物或导出"
                    : "已生成绑定 DNA · 可另存人物或导出";
            }
        }
        catch (OperationCanceledException) { sculptPanel.SetMessage("已取消应用，可继续雕刻。"); }
        catch (Exception error) when (!closing)
        {
            System.Diagnostics.Trace.WriteLine(error);
            sculptPanel.SetMessage(error.Message, error: true);
            status.Text = "雕刻草稿已保留";
        }
        finally
        {
            ReleaseCandidates();
            uploading = false;
            EndOperation();
        }
        if (!closing && sculptSession == editor)
        {
            if (choice == SculptBindingChoice.SaveDraft)
                await ChooseLibraryNameAsync(asNew: true);
            else if (choice == SculptBindingChoice.Undo)
                StepSculptHistory(redo: false);
        }

        void ReleaseCandidates()
        {
            candidateHead?.Dispose();
            candidateBody?.Dispose();
            if (headPath is not null)
                DnaDocument.DeleteScratch(headPath);
            if (bodyPath is not null)
                DnaDocument.DeleteScratch(bodyPath);
            candidateHead = candidateBody = null;
            headPath = bodyPath = null;
        }
    }

    private static void ValidateSculptReadback(DnaSculptBasis basis, Vector3[] offsets, DnaDocument candidate,
        CancellationToken token) => basis.ValidateSculptReadback(offsets, offsets, candidate, token);

    private void RefreshSculptMeasurements(SculptSession editor, Vector3[] face, Vector3[]? body)
    {
        if (editor.Body is not { } region || body is null || !editor.BodySelected)
        {
            sculptPanel.SetMeasurements("");
            return;
        }
        _ = ReadMeasurementsAsync();

        async Task ReadMeasurementsAsync()
        {
            int revision = editor.Revision;
            string? result = await Task.Run(() =>
            {
                try
                {
                    var head = editor.Head.ReadMeasurementMesh();
                    var skin = region.Document.ReadMeasurementMesh();
                    if (head.Positions.Length != face.Length || skin.Positions.Length != body.Length)
                        return null;
                    ApplyOffsets(head.Positions, face);
                    ApplyOffsets(skin.Positions, body);
                    string[] names = ["Bicep", "Waist"];
                    var values = ExactBodyMeasurement.RequireAtlas().Measure(head.Positions,
                        new(head.Positions.Length, (int)head.PolygonCount, head.TopologySignature), skin.Positions,
                        new(skin.Positions.Length, (int)skin.PolygonCount, skin.TopologySignature), names: names);
                    return string.Join("  ·  ", names.Where(values.ContainsKey)
                        .Select(name => $"{(name == "Bicep" ? "上臂围" : "腰围")} {values[name]:0.00} cm"));
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
                {
                    return null;
                }
            });
            if (!closing && ReferenceEquals(sculptSession, editor) && editor.Revision == revision && editor.BodySelected)
                sculptPanel.SetMeasurements(result ?? "当前人物没有可用的尺寸读数。");
        }

        static void ApplyOffsets(Vector3[] positions, Vector3[] offsets)
        {
            for (int index = 0; index < positions.Length; index++)
                positions[index] += new Vector3(-offsets[index].X, offsets[index].Y, offsets[index].Z) * 100;
        }
    }

    private ViewportGuideSegment[]? SculptBrushGuides()
    {
        var binding = SculptBindingGuides();
        if (SculptReviewActive)
            return binding;
        if ((SculptBoxGuides() ?? SculptMaskSelectionGuides() ?? SculptCurveGuides()) is { } modal)
            return modal;
        if (sculptSession is not null && !sculptOverlaysVisible)
            return [];
        if (SculptRadiusGuides() is { } radiusGuides)
            return radiusGuides;
        if (sculptSession is not { Compare: false, EditingShape: true, Cursor: { } target } || dragging)
            return binding.Length == 0 ? null : binding;
        var hit = target.Hit;
        var settings = sculptPanel.Settings(ModifierKeys, target.Body);
        if (sculptSession.StrokeTool?.ActiveStrokeSettings is { Brush: SculptBrush.Smooth } ||
            !SculptStrokeActive && UseTemporarySculptSmooth(sculptSession, settings.Brush))
            settings = SurfaceSculpt.TemporarySmooth(settings);
        float radius = SurfaceSculpt.ResolveRadius(settings, camera, ViewSize, hit.Position, sculptCursorPressure);
        if (settings.Brush == SculptBrush.MouthDepth)
        {
            var direction = new List<ViewportGuideSegment>(5);
            float arrowLength = camera.DragOnPlane(hit.Position, new Point(0, 15), ViewSize).Length();
            AddVerticalDirection(direction, hit, arrowLength);
            direction.AddRange(binding);
            return direction.ToArray();
        }
        var guides = new List<ViewportGuideSegment>(100);
        guides.AddRange(binding);
        AddRing(hit, radius, dashed: false);
        if (settings.Brush == SculptBrush.Roll)
            AddVerticalDirection(guides, hit, radius * .26f);
        float core = SurfaceSculpt.FalloffCore(settings);
        if (core > 0)
            AddRing(hit, radius * core, dashed: true);
        if (settings.Symmetric)
        {
            var tool = target.Tool;
            if (tool.TryMirrorHit(hit, settings.MouthRegion, out var mirror, radius) &&
                tool.IsVisibleHit(mirror, camera) &&
                Vector3.DistanceSquared(hit.Position, mirror.Position) > .000001f)
                AddRing(mirror, radius, dashed: true);
        }
        return guides.ToArray();

        void AddVerticalDirection(List<ViewportGuideSegment> segments, SculptHit point, float arrow)
        {
            var normal = Vector3.Normalize(camera.Eye - camera.Target);
            var up = camera.Up;
            var side = Vector3.Cross(up, normal);
            var centre = point.Position + normal * .0005f;
            var first = centre - up * arrow;
            var last = centre + up * arrow;
            segments.Add(new(first, last));
            float wing = arrow * .45f;
            segments.Add(new(first, first + (up - side) * wing));
            segments.Add(new(first, first + (up + side) * wing));
            segments.Add(new(last, last - (up - side) * wing));
            segments.Add(new(last, last - (up + side) * wing));
        }

        void AddRing(SculptHit point, float radius, bool dashed)
        {
            var normal = settings.Falloff == SculptFalloff.Sphere ? Vector3.Normalize(camera.Eye - camera.Target) : point.Normal;
            var across = Vector3.Normalize(Vector3.Cross(MathF.Abs(normal.Y) > .8f ? Vector3.UnitX : Vector3.UnitY, normal));
            var up = Vector3.Cross(normal, across);
            var centre = point.Position + normal * .0005f;
            var previous = centre + across * radius;
            const int sides = 40;
            for (int step = 0; step < sides; step++)
            {
                float angle = (step + 1) * (MathF.Tau / sides);
                var next = centre + (across * MathF.Cos(angle) + up * MathF.Sin(angle)) * radius;
                if (!dashed || (step & 1) == 0)
                    guides.Add(new(previous, next));
                previous = next;
            }
        }
    }

    private ViewportMarker[]? SculptMaskMarkers(Camera view, Size size)
    {
        if (sculptSession is not { Compare: false, EditingShape: true } editor || !sculptPanel.ShowMask || !sculptOverlaysVisible)
            return null;
        return editor.MaskPoints
            .Select(point => (Screen: view.Project(point.Position, size), point.Weight))
            .Where(point => point.Screen.HasValue)
            .Select(point => new ViewportMarker(point.Screen!.Value.X, point.Screen.Value.Y, 2203 + (int)(point.Weight * 4)))
            .ToArray();
    }

    private void ChooseSculptExchange(bool import)
    {
        if (sculptSession is not { Compare: false, StrokeFinishing: false, Pose: 0 } editor || SculptStrokeActive || busy)
            return;
        using FileDialog dialog = import ? new OpenFileDialog { CheckFileExists = true } : new SaveFileDialog
        {
            AddExtension = true, DefaultExt = "hdsculpt", FileName = editor.BodySelected ? "身体-雕刻底稿" : "头部-雕刻底稿"
        };
        dialog.Filter = SculptExchange.Filter;
        dialog.Title = import ? "选择雕刻底稿或 Blender 回传" : "导出雕刻底稿";
        if (dialog.ShowDialog(this) == DialogResult.OK)
            operationTask = RunSculptExchangeAsync(editor, dialog.FileName, import);
    }

    private async Task RunSculptExchangeAsync(SculptSession editor, string path, bool import)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, import ? "验证雕刻文件" : "准备雕刻底稿", keepLiveUnreal: true);
        try
        {
            var region = editor.Active;
            string mesh = editor.BodySelected ? "body" : "head";
            var offsets = region.Tool.CopyOffsets();
            string? helper = null;
            var returned = await Task.Run(() =>
            {
                var token = current.Token;
                var basis = region.Basis;
                var positions = basis.Positions.Select((point, index) => point + offsets[index]).ToArray();
                string revision = FitProject.HashFile(region.Document.Source, token);
                if (!import)
                {
                    helper = SculptExchange.Export(path, mesh, basis, positions, revision, token);
                    return null;
                }
                var result = SculptExchange.Import(path, mesh, basis, positions, revision, token);
                return result.Select((point, index) => point == positions[index] ? offsets[index] :
                    point - basis.Positions[index]).ToArray();
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing)
                return;
            if (returned is not null && region.Tool.ReplaceOffsets(returned))
            {
                RecordSculptAction(editor, region);
                RefreshSculptMask(editor);
                RequestSculptPreview(editor);
                sculptPanel.SetMessage("已读入雕刻 · 可对比、撤销或应用");
            }
            else
                sculptPanel.SetMessage(import ? "文件形状与当前雕刻一致。" : $"已导出底稿及 {helper}。");
        }
        catch (OperationCanceledException) { sculptPanel.SetMessage("已取消雕刻交换。"); }
        catch (Exception error) when (!closing) { sculptPanel.SetMessage(error.Message, error: true); }
        finally { EndOperation(); }
    }
}
