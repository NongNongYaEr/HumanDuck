using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripSplitButton headEditMenu = new("人物编辑") { Name = "openCharacterWorkspace" };
    private readonly ToolStripMenuItem blendCharacter = new("人物融合");
    private readonly ToolStripMenuItem shapeBody = new("身体参数");
    private readonly ToolStripMenuItem transformHead = new("头部变换");
    private readonly ToolStripMenuItem sculptHead = new("头部雕刻");
    private readonly HeadEditPanel headEditPanel = new();
    private HeadEditor? headEditor;
    private HeadEditDrag? headDrag;
    private Point? headLandmarkPress;
    private Task? headPreviewTask;

    private readonly record struct SculptPin(int Vertex, int? Mirrored);
    private sealed record HeadEditState(HeadEditOperation[] Operations, int[] Pins, float Strength = 1, float Proportion = 1,
        bool NeckAligned = false, StatisticalHeadConstraint[]? Statistics = null, float? GlobalDelta = null,
        SculptPin[]? ManualPins = null, bool ContinueWithLocalSculpt = false)
    {
        internal bool UsesStatisticalDrag => Statistics is not null && !ContinueWithLocalSculpt;
        internal bool HasStatisticalShape => Strength != 0 && Statistics is { Length: > 0 };
        internal bool HasManualShape => NeckAligned || Proportion != 1 || Operations.Length != 0 || Statistics is not null;
        internal bool HasShape => GlobalDelta.HasValue || NeckAligned || Proportion != 1 ||
            (Strength != 0 && Operations.Length != 0) || HasStatisticalShape;
    }

    private sealed record HeadEditBase(DnaDocument Document, Scene Neutral, float LockBelow, HeadProportionFrame? ProportionFrame);

    private sealed class HeadEditor(HeadEditBase original, FusionFace regions, MeshPart skin, int[] skinVertices,
        float mirrorX, HeadEditState initialState,
        Scene previousScene, Camera previousCamera, Scene? previewBody)
    {
        internal HeadEditBase Original { get; } = original;
        internal Scene Baseline => Original.Neutral;
        internal FusionFace Regions { get; } = regions;
        internal MeshPart Skin { get; } = skin;
        internal int[] SkinVertices { get; } = skinVertices;
        internal float MirrorX { get; } = mirrorX;
        internal float LockBelow => BaseFor(State.NeckAligned).LockBelow;
        internal HeadProportionFrame? ProportionFrame => BaseFor(State.NeckAligned).ProportionFrame;
        internal HeadEditState InitialState { get; } = initialState;
        internal Scene PreviousScene { get; } = previousScene;
        internal Camera PreviousCamera { get; } = previousCamera;
        internal Scene? PreviewBody { get; } = previewBody;
        internal HeadEditState State = initialState;
        internal HeadEditState? ProportionPreview;
        internal HeadEditState? PendingStatistics;
        internal HeadEditBase? Alignment;
        internal NeckAlignmentResult? AlignmentResult;
        internal string? AlignmentError;
        internal HeadStatisticalSession? Statistical;
        internal string? StatisticalError;
        internal readonly Stack<HeadEditState> Undo = new(), Redo = new();
        internal bool Sculpt;
        internal FusionRegion? Region, HoverRegion;
        internal int HoverGizmo = -1;
        internal int? Pin, HoverPin, PickPreview;
        internal int PreviewRevision, PresentedRevision;
        internal bool HasChanges => State.Statistics is { Length: > 0 } ||
            (State with { Statistics = null }) != InitialState;

        internal HeadEditBase BaseFor(bool aligned) => aligned
            ? Alignment ?? throw new InvalidOperationException("缺少已对齐的头部 DNA。")
            : Original;
    }

    private sealed record HeadEditDrag(Point Start, Point Pivot, Camera Camera, Size Size,
        HeadEditMode Mode, Vector3 Axis, Vector3 DisplayCenter, float Proportion, HeadEditOperation Operation,
        bool Symmetric, float Speed)
    {
        internal HeadEditOperation? Draft;
        internal bool PreviewPresented;
        internal SculptPin? SculptPin;
        internal StatisticalDragTarget[]? Statistical;
        internal HeadEditState? StatisticalPreview;
    }

    private readonly record struct HeadTarget(Vector3 Center, Vector3 Radius);

    private void WireHeadEditing()
    {
        headEditMenu.DropDownItems.AddRange([blendCharacter, transformHead, sculptHead, shapeBody, editMouth]);
        foreach (var (item, icon) in new (ToolStripItem, StudioIcon)[]
        {
            (blendCharacter, StudioIcon.Blend), (transformHead, StudioIcon.Transform), (sculptHead, StudioIcon.HeadSculpt),
            (shapeBody, StudioIcon.Body), (editMouth, StudioIcon.Teeth)
        })
            StudioIcons.SetToolIcon(item, icon, StudioStyle.Muted);
        StyleMenu(headEditMenu);
        blendCharacter.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Blend);
        shapeBody.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Body);
        transformHead.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Transform);
        sculptHead.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Sculpt);
        headEditPanel.FrameRequested += side =>
        {
            if (headEditor is { } editor && !busy && headDrag is null)
            {
                camera = FrameHeadEditor(editor.Baseline) with { Yaw = side ? MathF.PI / 2 : 0 };
                Draw();
            }
        };
        headEditPanel.ParametersChanged += (strength, proportion) =>
        {
            if (headEditor is { ProportionPreview: null } editor && !editor.State.GlobalDelta.HasValue && !busy && headDrag is null)
                ChangeHeadState(editor, editor.State with
                {
                    Strength = strength, Proportion = editor.State.Statistics is null ? proportion : 1
                });
        };
        headEditPanel.ProportionDragStarted += BeginHeadProportionDrag;
        headEditPanel.ProportionDragged += PreviewHeadProportion;
        headEditPanel.ProportionDragFinished += EndHeadProportionDrag;
        headEditPanel.GlobalDeltaChanged += value =>
        {
            if (headEditor is { } editor && !busy && headDrag is null && !editor.State.HasManualShape &&
                editor.Original.Document.GlobalFitResidual is { } residual)
                ChangeHeadState(editor, editor.State with { GlobalDelta = value == residual.Value ? null : value });
        };
        headEditPanel.ResetParametersRequested += () =>
        {
            if (headEditor is { } editor && !busy && headDrag is null)
                ChangeHeadState(editor, editor.State with { Strength = 1, Proportion = 1,
                    GlobalDelta = editor.Original.Document.GlobalFitResidual is { Value: < 1 } && !editor.State.HasManualShape ? 1 : null });
        };
        headEditPanel.PreviewChanged += SetHeadEditPreview;
        headEditPanel.AlignNeckRequested += () => _ = AlignHeadNeckAsync();
        headEditPanel.StatisticalRequested += active => _ = SetHeadStatisticalModeAsync(active);
        headEditPanel.ModeChanged += () =>
        {
            if (headEditor is { } editor && headDrag is null)
                editor.HoverGizmo = -1;
            Draw();
        };
        headEditPanel.HistoryRequested += StepHeadHistory;
        headEditPanel.ResetRequested += () =>
        {
            if (headEditor is { } editor && !busy && headDrag is null)
                ChangeHeadState(editor, editor.InitialState);
        };
        headEditPanel.ApplyRequested += () => _ = ApplyHeadEditAsync();
        headEditPanel.CancelRequested += () => _ = CancelHeadEditAsync();

        WireHeadViewportEditing(viewport);
        KeyDown += (_, e) => RefreshHeadControlHover(e.KeyCode, pressed: true);
        KeyUp += (_, e) => RefreshHeadControlHover(e.KeyCode, pressed: false);
    }

    private void WireHeadViewportEditing(Panel surface)
    {
        surface.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || headEditor is not { ProportionPreview: null } editor || busy || dragging || uploading || lightModifier ||
                !CanManipulateHeadPreview(editor) || editor.PreviewRevision != editor.PresentedRevision ||
                ModifierKeys.HasFlag(Keys.Alt))
                return;
            surface.Focus();
            if (editor.Sculpt && ModifierKeys.HasFlag(Keys.Control))
            {
                headLandmarkPress = e.Location;
                surface.Capture = true;
                PreviewHeadHover(editor, e.Location, control: true);
            }
            else
                StartHeadDrag(editor, e.Location);
        };
        surface.MouseMove += (_, e) =>
        {
            if (headEditor is not { ProportionPreview: null } editor || busy || dragging || !CanManipulateHeadPreview(editor))
                return;
            if (headDrag is { } active && surface.Capture)
                MoveHeadDrag(editor, active, e.Location);
            else
                PreviewHeadHover(editor, e.Location, (ModifierKeys & (Keys.Control | Keys.Alt)) == Keys.Control);
        };
        surface.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || headEditor is not { } editor)
                return;
            if (headLandmarkPress is { } start)
            {
                CancelHeadLandmarkPress();
                if (editor.Sculpt && CanManipulateHeadPreview(editor) && PixelDistance(start, e.Location) <= LogicalToDeviceUnits(6))
                    ToggleHeadLandmark(e.Location);
            }
            else if (headDrag is { } active)
            {
                MoveHeadDrag(editor, active, e.Location);
                EndHeadDrag(commit: true);
            }
        };
        surface.MouseCaptureChanged += (_, _) =>
        {
            if (!transferringEmbeddedToolCapture && !surface.Capture && ReferenceEquals(surface, CharacterToolInputSurface))
            {
                headLandmarkPress = null;
                if (headDrag is not null)
                    EndHeadDrag(commit: false);
            }
        };
        surface.MouseLeave += (_, _) =>
        {
            if (headEditor is { } editor && headDrag is null)
                PreviewHeadHover(editor, null, control: false);
        };
    }

    private bool CancelHeadLandmarkPress()
    {
        if (headLandmarkPress is null)
            return false;
        headLandmarkPress = null;
        CharacterToolInputSurface.Capture = false;
        return true;
    }

    private void RefreshHeadControlHover(Keys key, bool pressed)
    {
        if (key is not (Keys.ControlKey or Keys.LControlKey or Keys.RControlKey) ||
            headEditor is not { Sculpt: true, ProportionPreview: null } editor || busy || headDrag is not null || !CanManipulateHeadPreview(editor))
            return;
        var input = CharacterToolInputSurface;
        Point pixel = input.PointToClient(Cursor.Position);
        PreviewHeadHover(editor, input.ClientRectangle.Contains(pixel) ? pixel : null,
            pressed && !ModifierKeys.HasFlag(Keys.Alt));
    }

    internal Task BeginHeadEditAsync(bool sculpt)
    {
        if (headEditor is { PendingStatistics: null, ProportionPreview: null } editor && !busy && !closing && !viewportFailed && headDrag is null)
        {
            if (!sculpt && editor.State.Statistics is { Length: > 0 })
                return SelectCharacterToolAsync(CharacterTool.Transform);
            if (!sculpt && editor.State.Statistics is not null)
                ChangeHeadState(editor, editor.State with { Statistics = null });
            SetHeadTool(editor, sculpt);
            return Task.CompletedTask;
        }
        return CanImport && markingAnchor is null && dna is { } document
            ? operationTask = OpenHeadEditorAsync(document, sculpt) : Task.CompletedTask;
    }

    private async Task OpenHeadEditorAsync(DnaDocument document, bool sculpt)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取中性头部与塑形区域", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            var previousScene = worker!.VisibleScene;
            var previousCamera = camera;
            var character = wholeCharacter;
            var editor = await Task.Run(() =>
            {
                var baseline = document.Evaluate(document.NeutralControls());
                var skin = baseline.Parts.Single(part => part.Node.Equals("head_lod0_mesh", StringComparison.OrdinalIgnoreCase));
                var vertices = baseline.Indices.Skip(skin.FirstIndex).Take(skin.IndexCount)
                    .Select(index => (int)index).Distinct().ToArray();
                var landmarks = document.FusionLandmarks();
                var regions = new FusionFace(baseline, document);
                float lockBelow = HeadEditing.LockBelow(baseline, current.Token, character is not null);
                HeadProportionFrame? proportion = null;
                try { proportion = document.ReadHeadProportionFrame(current.Token); }
                catch (InvalidDataException) { }
                var pins = regions.HeadSculptVertices().Where(i => baseline.Vertices[i].Position.Y > lockBelow + .005f)
                    .Distinct().ToArray();
                return new HeadEditor(new(document, baseline, lockBelow, proportion), regions, skin, vertices,
                    (landmarks[1].X + landmarks[2].X) * .5f,
                    new([], pins), previousScene, previousCamera,
                    character?.WithBodyAppearance(character.NeutralBody, baseline.Surface, baseline.MaterialMaps));
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            headEditPanel.BeginSession(editor.ProportionFrame.HasValue);
            uploading = true;
            OpenCharacterWorkspace();
            var framed = previousCamera != Camera.Empty ? previousCamera : FrameHeadEditor(editor.Baseline);
            await worker.ShowAsync(HeadEditScene(editor, editor.Baseline), ViewSize, framed);
            if (closing)
                return;
            headEditor = editor;
            camera = framed;
            SetHeadTool(editor, sculpt);
        }
        catch (OperationCanceledException) { status.Text = "已取消打开头部编辑"; }
        catch (Exception error)
        {
            status.Text = "头部编辑打开失败";
            if (!closing)
                ShowError(error.Message, "头部编辑", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private Camera FrameHeadEditor(Scene head)
    {
        var minimum = head.Minimum;
        minimum.Y += (head.Maximum.Y - minimum.Y) * .29f;
        return Camera.FrameFront(minimum, head.Maximum, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX);
    }

    private void SetHeadTool(HeadEditor editor, bool sculpt)
    {
        CancelHeadLandmarkPress();
        editor.Sculpt = sculpt;
        editor.Region = editor.HoverRegion = null;
        editor.HoverGizmo = -1;
        editor.Pin = editor.HoverPin = editor.PickPreview = null;
        headEditPanel.SetTool(sculpt);
        info.Text = "左键空白环绕 · 中键平移 · 右键／滚轮缩放 · F 聚焦";
        status.Text = sculpt ? "Ctrl＋点击设置雕刻点，拖动标记调整局部" : "拖动头部区域，调整中性形状";
        RefreshHeadEditPanel();
        Draw();
    }

    private void UpdateHeadEditControls()
    {
        headEditPanel.Enabled = headEditor is { PendingStatistics: null } && !busy;
        if (headEditPanel.SetDragActive(headDrag is not null, headEditor?.ProportionPreview is not null))
            RefreshHeadEditPanel();
        transformHead.Checked = headEditor is { Sculpt: false };
        sculptHead.Checked = headEditor is { Sculpt: true };
    }

    private void BeginHeadProportionDrag()
    {
        if (headEditor is not { ProportionPreview: null, PendingStatistics: null, ProportionFrame: not null } editor ||
            busy || closing || viewportFailed || headDrag is not null || headLandmarkPress is not null ||
            editor.State.Statistics is not null || editor.State.GlobalDelta.HasValue)
            return;
        editor.ProportionPreview = editor.State;
        UpdateHeadEditControls();
    }

    private void PreviewHeadProportion(float value)
    {
        if (headEditor is not { ProportionPreview: { } draft } editor || draft.Proportion == value)
            return;
        editor.ProportionPreview = draft with { Proportion = value };
        RequestHeadPreview(editor);
    }

    private void EndHeadProportionDrag(bool commit, float value)
    {
        if (headEditor is not { ProportionPreview: not null } editor)
            return;
        editor.ProportionPreview = null;
        UpdateHeadEditControls();
        if (commit && !busy && !closing && !viewportFailed && editor.State.Proportion != value)
            ChangeHeadState(editor, editor.State with { Proportion = value });
        else
            RequestHeadPreview(editor);
    }

    private void RefreshHeadEditPanel()
    {
        if (headEditor is not { } editor)
            return;
        string selected = editor.Sculpt ? $"{editor.State.Pins.Length} 个雕刻点" :
            editor.Region is { } region ? FusionFace.Name(region) : "选择面部区域";
        int edits = (editor.State.Statistics?.Length ?? 0) + editor.State.Operations.Length;
        headEditPanel.Display(selected, edits, editor.Undo.Count != 0, editor.Redo.Count != 0,
            editor.State != editor.InitialState, CanApplyHeadDraft(editor), editor.State.Strength, editor.State.Proportion);
        DisplayHeadNeckAlignment(editor);
        DisplayHeadStatistics(editor);
        var residual = editor.Original.Document.GlobalFitResidual;
        headEditPanel.DisplayGlobalDelta(editor.State.GlobalDelta ?? residual?.Value, editor.State.GlobalDelta.HasValue,
            residual is not null && !editor.State.HasManualShape);
        UpdateCharacterWorkspace();
    }

    private void ChangeHeadState(HeadEditor editor, HeadEditState next)
    {
        if (editor.PendingStatistics is not null || editor.State == next)
            return;
        var previous = editor.State;
        RecordHeadState(editor, previous);
        ShowHeadState(editor, next, previous);
    }

    private static void RecordHeadState(HeadEditor editor, HeadEditState previous)
    {
        editor.Undo.Push(previous);
        editor.Redo.Clear();
    }

    private void ShowHeadState(HeadEditor editor, HeadEditState next, HeadEditState previous)
    {
        editor.State = next;
        if (next.ContinueWithLocalSculpt != previous.ContinueWithLocalSculpt)
            status.Text = next.ContinueWithLocalSculpt ? "已保留统计形状 · 普通雕刻" : next.UsesStatisticalDrag
                ? "统计塑形已启用 · 拖动预览，松手确认" : "普通雕刻 · 拖动标记塑形";
        if (editor.Pin is { } pin && !next.Pins.Contains(pin))
            editor.Pin = null;
        editor.StatisticalError = null;
        if (next.Statistics is not null && !editor.Sculpt)
            SetHeadTool(editor, sculpt: true);
        else
            RefreshHeadEditPanel();
        if (ReferenceEquals(next.Operations, previous.Operations) && next.Strength == previous.Strength &&
            next.Proportion == previous.Proportion && next.NeckAligned == previous.NeckAligned &&
            next.GlobalDelta == previous.GlobalDelta && ReferenceEquals(next.Statistics, previous.Statistics))
            Draw();
        else
            RequestHeadPreview(editor);
    }

    private static HeadEditOperation[] EffectiveHeadOperations(HeadEditOperation[] operations, float strength)
    {
        if (strength == 0)
            return [];
        if (strength == 1)
            return operations;
        return Array.ConvertAll(operations, edit => edit with { Translation = edit.Translation * strength,
            Rotation = Quaternion.Slerp(Quaternion.Identity, edit.Rotation, strength),
            Scale = 1 + (edit.Scale - 1) * strength });
    }

    private void StepHeadHistory(bool redo)
    {
        if (headEditor is not { PendingStatistics: null, ProportionPreview: null } editor || busy || headDrag is not null)
            return;
        var from = redo ? editor.Redo : editor.Undo;
        var to = redo ? editor.Undo : editor.Redo;
        if (!from.TryPop(out var next))
            return;
        var previous = editor.State;
        to.Push(previous);
        ShowHeadState(editor, next, previous);
    }

    private void RequestHeadPreview(HeadEditor editor)
    {
        editor.PreviewRevision++;
        if (headPreviewTask is not { IsCompleted: false })
            headPreviewTask = RenderHeadPreviewAsync(editor);
    }

    private async Task RenderHeadPreviewAsync(HeadEditor editor)
    {
        try
        {
            int revision;
            do
            {
                if (closing || busy || viewportFailed || headEditor != editor)
                    return;
                revision = editor.PreviewRevision;
                var drag = headDrag;
                var live = drag is { Statistical: not null } ? drag : null;
                var pending = editor.PendingStatistics;
                var state = live?.StatisticalPreview ?? pending ?? editor.ProportionPreview ?? editor.State;
                var operations = EffectiveHeadOperations(
                    drag is { Statistical: null, Draft: { } draft } ? [.. state.Operations, draft] : state.Operations, state.Strength);
                var request = GetHeadEditPreviewRequest(editor);
                Scene preview;
                try { preview = await BuildHeadEditPreviewAsync(editor, operations, state, request, live is not null || pending is not null); }
                catch (OperationCanceledException) when (closing || busy || editor.PreviewRevision != revision)
                {
                    continue;
                }
                catch (InvalidDataException) when (state.GlobalDelta.HasValue && editor.PreviewRevision != revision)
                {
                    continue;
                }
                catch (InvalidDataException) when (live is not null)
                {
                    // A transient cursor position may be unsafe. Leave the last valid view in place.
                    continue;
                }
                catch (InvalidDataException error) when (pending is not null && ReferenceEquals(editor.PendingStatistics, pending))
                {
                    editor.PendingStatistics = null;
                    UpdateHeadEditControls();
                    status.Text = $"本次统计拖动未应用 · {error.Message}";
                    editor.PreviewRevision++;
                    continue;
                }
                if (closing || busy || viewportFailed || headEditor != editor)
                    return;
                // Complete an in-flight frame during the same capture even if a newer mouse move is pending.
                // A finished or replaced capture can never publish another frame.
                if (live is not null ? !ReferenceEquals(headDrag, live) : editor.PreviewRevision != revision)
                    continue;
                await worker!.ShowAsync(preview, ViewSize, camera, request.CanEdit && !state.GlobalDelta.HasValue
                    ? HeadEditMarkers(editor, preview, drag is not null) : null);
                if (closing || viewportFailed || headEditor != editor)
                    return;
                if (drag is { Mode: HeadEditMode.ScreenMove, PreviewPresented: false } && ReferenceEquals(headDrag, drag))
                {
                    drag.PreviewPresented = true;
                    // Replace any redraw queued during this upload with markers for the new scene.
                    Draw();
                }
                RefreshViewportBoneControls();
                editor.PresentedRevision = revision;
                HeadEditPreviewPresented(editor, request);
                if (live is not null)
                    continue;
                if (pending is not null && ReferenceEquals(editor.PendingStatistics, pending))
                {
                    AcceptStatisticalDrag(editor, pending);
                    UpdateHeadEditControls();
                }
                ClearTransientStatistics(editor);
                RefreshHeadEditPanel();
                headEditPanel.SetPreviewStatus(request.CanEdit ? "" :
                    request.Before ? "正在对照编辑前 · 返回中性可继续拖动" : "正在检查表情 · 返回中性可继续拖动");
                if (state.GlobalDelta.HasValue && request.CanEdit)
                    headEditPanel.SetPreviewStatus("全局拟合残差预览 · 应用后可继续局部塑形");
            } while (!closing && !busy && headEditor == editor && editor.PreviewRevision != revision);
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                editor.PendingStatistics = null;
                ClearTransientStatistics(editor);
                UpdateHeadEditControls();
                status.Text = "头部预览失败";
                headEditPanel.SetPreviewStatus(error.Message);
                if (editor.State.HasStatisticalShape)
                {
                    editor.StatisticalError = error.Message;
                    RefreshHeadEditPanel();
                }
            }
        }
    }

    internal Task ApplyHeadEditAsync() => headEditor is { ProportionPreview: null } editor && dna is not null &&
        !busy && !closing && !viewportFailed && headDrag is null && CanApplyHeadDraft(editor)
        ? operationTask = CommitHeadEditAsync(editor) : Task.CompletedTask;

    private async Task CommitHeadEditAsync(HeadEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备写入本地塑形 DNA", keepLiveUnreal: true);
        string? scratch = null;
        DnaDocument? pending = null;
        try
        {
            CancelHeadEditPreviewWork();
            if (headPreviewTask is { } previewing)
                await previewing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var pose = dnaControls.Snapshot();
            var bodyPose = bodyPosePanel.Pose;
            var character = wholeCharacter;
            var state = editor.State;
            var input = editor.BaseFor(state.NeckAligned);
            float proportion = state.Proportion;
            var operations = EffectiveHeadOperations(state.Operations, state.Strength);
            bool alignmentOnly = state.NeckAligned && operations.Length == 0 && proportion == 1;
            var statistical = FindStatisticalDraft(editor, state);
            if (state.GlobalDelta is { } residualValue)
            {
                scratch = CreateFitScratch();
                var fullFit = baselineDna;
                pending = await Task.Run(() => input.Document.ApplyGlobalFitResidual(scratch, residualValue,
                    current.Token, progressSink, fullFit), current.Token);
                scratch = null;
            }
            else if (statistical is not null)
            {
                scratch = CreateFitScratch();
                pending = await Task.Run(() => WriteStatisticalSculptDraft(input, character, operations, statistical,
                    scratch, current.Token, progressSink), current.Token);
                scratch = null;
            }
            else if (!alignmentOnly)
            {
                scratch = CreateFitScratch();
                var glbReference = baselineDna ?? input.Document;
                var pins = state.ManualPins;
                var sculptResidual = input.Document.GlobalFitResidual;
                bool identity = sculptResidual?.Version == 1;
                bool canPreserveSculpt = editor.Sculpt && !state.NeckAligned && proportion == 1 &&
                    (identity || sculptResidual?.IsGlb == true && fitComparison is not null) && pins?.Length == operations.Length;
                pending = await Task.Run(() =>
                {
                    string? identityScratch = null;
                    DnaDocument? createdReference = null, edited = null;
                    try
                    {
                        var fullFit = glbReference;
                        if (canPreserveSculpt && identity)
                        {
                            if (input.Document.IdentitySculptBaseline is { } storedReference)
                                fullFit = storedReference;
                            else
                            {
                                identityScratch = CreateFitScratch();
                                fullFit = createdReference = input.Document.ApplyGlobalFitResidual(identityScratch, 1, current.Token);
                                identityScratch = null;
                            }
                        }
                        var recipe = canPreserveSculpt ? HeadSculptResidualRecipe.TryAppend(fullFit, input.Document, input.Neutral, operations,
                            pins!.Select(pin => pin.Vertex).ToArray(), pins!.Select(pin => pin.Mirrored).ToArray(),
                            input.LockBelow, current.Token) : null;
                        if (canPreserveSculpt && recipe is null && (identity || input.Document.GlobalFitSculptRecipe is not null))
                            throw new InvalidDataException("此雕刻点或影响范围无法随拟合残差重放。已保留上一次应用的头部和当前草稿。");
                        edited = input.Document.EditHead(scratch, operations, input.LockBelow,
                            current.Token, progressSink, proportion, input.ProportionFrame, character?.Body);
                        if (recipe is not null)
                        {
                            edited.GlobalFitResidual = sculptResidual;
                            edited.GlobalFitSculptRecipe = recipe;
                            if (createdReference is not null)
                            {
                                edited.OwnIdentitySculptBaseline(createdReference);
                                createdReference = null;
                            }
                            else if (identity)
                                edited.ShareIdentitySculptBaseline(input.Document);
                        }
                        var result = edited;
                        edited = null;
                        return result;
                    }
                    finally
                    {
                        edited?.Dispose();
                        createdReference?.Dispose();
                        if (identityScratch is not null)
                            DnaDocument.DeleteScratch(identityScratch);
                    }
                }, current.Token);
                scratch = null;
            }
            UpdateCharacterProgress(current, new(94, "重读头部 DNA 并验证领口"));
            var candidate = pending ?? input.Document;
            bool assembled = showWholeCharacter && character is not null;
            var (face, visible) = await Task.Run(() =>
            {
                if (state.GlobalDelta.HasValue)
                {
                    ValidateGlobalDelta(input, candidate, character, current.Token);
                    character?.InvalidateCollar();
                }
                else if (statistical is not null && operations.Length == 0)
                    ValidateStatisticalHead(input, candidate, statistical.Neutral, character, current.Token);
                else if (statistical is null)
                    ValidateHeadEdit(input, candidate, character, operations, proportion, current.Token);
                if (assembled)
                    return character!.Evaluate(candidate, pose, bodyPose);
                var head = candidate.Evaluate(pose);
                return (head, head);
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(visible, ViewSize, camera);
            if (closing)
                return;

            bool keepPrevious = false;
            bool hadGlbFit = input.Document.GlobalFitResidual?.IsGlb == true;
            bool keptFit = fitComparison is not null && candidate.GlobalFitResidual?.IsGlb == true;
            if (keptFit && candidate.GlobalFitResidual is { } residual)
            {
                if (state.GlobalDelta.HasValue)
                    ForgetAppliedFaceContours();
                if (residual.Value == 1 && candidate.GlobalFitSculptRecipe is null)
                {
                    baselineDna?.Dispose();
                    baselineDna = null;
                }
                else if (baselineDna is null)
                {
                    baselineDna = dna;
                    keepPrevious = true;
                }
                anchorResult = "";
                reviewViewRequested = reviewViewDisplayed = LatestFitView;
                fitReviewPanel.ShowView(LatestFitView);
            }
            else
                keepPrevious = PrepareFitForContinuedHeadEdit();
            var stagedRole = EmbeddedGeometryRole(visible);
            resumeLumenAfterEmbeddedEdit |= stagedRole is null && EmbeddedCharacterMatches;
            embeddedWardrobeDetached = false;
            BindFace(candidate, pose, keepPrevious);
            if (character is not null)
                RetainEmbeddedGeometryRole(stagedRole, candidate, character);
            if (fitComparison is not null)
                UpdateAnchorPanel();
            if (alignmentOnly)
                editor.Alignment = null;
            if (state.NeckAligned)
                character?.InvalidateCollar();
            pending = null;
            scene = face;
            showOriginalCharacter = false;
            currentLibraryCharacter = null;
            if (!keptFit)
                displayedName = $"{displayedName ?? "人物"} · {(state.GlobalDelta.HasValue ? "全局拟合残差" : alignmentOnly ? "颈部对齐" : "塑形")}";
            Text = $"Human鸭 — {displayedName}";
            poseDirty = false;
            ShowParts(visible);
            CloseHeadEditor(editor);
            status.Text = candidate.GlobalFitSculptRecipe is not null ? "已应用 · 可继续调整残差和已保留的局部雕刻" :
                state.GlobalDelta.HasValue ? "已应用全局拟合残差 · 可继续塑形或保存" :
                hadGlbFit ? "已应用塑形副本 · 本次修改合入 DNA，已收起残差参数" :
                alignmentOnly ? "已应用颈部对齐 · 可另存 DNA 或保存到人物库" :
                "已应用塑形副本 · 可另存 DNA 或保存到人物库";
        }
        catch (OperationCanceledException) { status.Text = "已取消写入，可继续塑形"; }
        catch (Exception error)
        {
            status.Text = "头部塑形应用失败";
            if (!closing)
                ShowError(error.Message, "应用塑形", error);
        }
        finally
        {
            pending?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
            uploading = false;
            EndOperation();
            if (headEditor == editor && !closing && !viewportFailed)
                RequestHeadPreview(editor);
        }
    }

    private static void ValidateHeadBinding(HeadEditBase input, DnaDocument candidate, Scene neutral)
    {
        var before = input.Document.Metadata;
        var after = candidate.Metadata;
        if (before.Generation != after.Generation || before.Version != after.Version ||
            before.LodCount != after.LodCount || before.JointCount != after.JointCount ||
            before.BlendShapeCount != after.BlendShapeCount || !before.Controls.SequenceEqual(after.Controls) ||
            !input.Neutral.Indices.AsSpan().SequenceEqual(neutral.Indices) ||
            !input.Neutral.Parts.SequenceEqual(neutral.Parts))
            throw new InvalidDataException("重读后的 DNA 拓扑或绑定与编辑前不同。");
    }

    private static void ValidateHeadEdit(HeadEditBase input, DnaDocument candidate,
        WholeCharacter? character, HeadEditOperation[] operations, float proportion, CancellationToken token)
    {
        var neutral = candidate.Evaluate(candidate.NeutralControls());
        ValidateHeadBinding(input, candidate, neutral);
        var expected = HeadEditing.Preview(input.Neutral, operations, input.LockBelow, token, proportion, input.ProportionFrame);
        if (neutral.Vertices.Length != expected.Vertices.Length)
            throw new InvalidDataException("重读后的 DNA 顶点数量与预览不同。");
        for (int i = 0; i < neutral.Vertices.Length; i++)
        {
            if (Vector3.DistanceSquared(neutral.Vertices[i].Position, expected.Vertices[i].Position) > .00002f * .00002f)
                throw new InvalidDataException("重读后的 DNA 形状与编辑预览不同。");
        }
        if (character is not null && WholeCharacter.SeamGapMm(character.NeutralBody, neutral, token) >
            WholeCharacter.SeamToleranceMm)
            throw new InvalidDataException("塑形后头身领口未对齐。");
    }

    internal Task CancelHeadEditAsync() => headEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeHeadEditAsync(editor) : Task.CompletedTask;

    private async Task RestoreBeforeHeadEditAsync(HeadEditor editor)
    {
        headEditPanel.CancelProportionDrag();
        CancelHeadLandmarkPress();
        EndHeadDrag(commit: false);
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复塑形前的预览", keepLiveUnreal: true);
        try
        {
            CancelHeadEditPreviewWork();
            if (headPreviewTask is { } previewing)
                await previewing;
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(editor.PreviousScene, ViewSize, editor.PreviousCamera);
            camera = editor.PreviousCamera;
            CloseHeadEditor(editor);
            status.Text = "已退出头部编辑";
        }
        catch (Exception error)
        {
            if (!closing)
                ShowError(error.Message, "退出头部编辑", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
            if (headEditor == editor && !closing && !viewportFailed)
                RequestHeadPreview(editor);
        }
    }

    private void CloseHeadEditor(HeadEditor editor)
    {
        headEditor = null;
        CancelHeadLandmarkPress();
        ReleaseHeadEditPreview(editor);
        info.Text = Hint;
    }
}
