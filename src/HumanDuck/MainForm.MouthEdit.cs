using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem editMouth = new("牙齿与睫毛…");
    private readonly MouthEditPanel mouthEditPanel = new() { Name = "mouthEditPanel" };
    private MouthEditor? mouthEditor;
    private CancellationTokenSource? mouthPreviewCancellation;
    private Task? mouthPreviewTask;
    private sealed record MouthGesture(ToothMeasure? Measure, MouthEditState Start);

    private sealed class MouthEditor(DnaDocument head, Scene previousScene, Camera previousCamera)
        : IDisposable
    {
        internal DnaDocument Head { get; } = head;
        internal Scene PreviousScene { get; } = previousScene;
        internal Camera PreviousCamera { get; } = previousCamera;
        internal MouthEditState Original { get; } = new(default, head.Appearance);
        internal MouthEditState State = new(default, head.Appearance);
        internal MouthEditState? Rendered;
        internal bool Reframe;
        internal DnaDocument? Shaped;
        internal TeethParameters ShapedParameters;
        internal readonly Stack<MouthEditState> Undo = new(), Redo = new();
        internal MouthGesture? Gesture;
        internal Task? GesturePreview;
        internal int PoseRevision;
        internal Task? PosePreview;
        internal bool CanApply => Gesture is null && State != Original && Rendered == State;

        public void Dispose() => Shaped?.Dispose();
    }

    private void WireMouthEditing()
    {
        editMouth.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Mouth);
        mouthEditPanel.ToothChanged += SetToothParameter;
        mouthEditPanel.ToothDragStarted += measure => StartMouthDrag(measure);
        mouthEditPanel.ToothDragged += UpdateToothDrag;
        mouthEditPanel.AppearanceDragStarted += () => StartMouthDrag(null);
        mouthEditPanel.AppearanceDragged += UpdateAppearanceDrag;
        mouthEditPanel.EditDragFinished += EndMouthDrag;
        mouthEditPanel.VariationChanged += value =>
        {
            if (mouthEditor is { } editor && !busy && !closing)
                ChangeMouthState(editor, editor.State with { Variation = value });
        };
        mouthEditPanel.AppearanceChanged += SetMouthAppearance;
        mouthEditPanel.HistoryRequested += StepMouthHistory;
        mouthEditPanel.ResetRequested += () =>
        {
            if (mouthEditor is { } editor && !busy)
                ChangeMouthState(editor, editor.Original);
        };
        mouthEditPanel.PageChanged += previous =>
        {
            if (mouthEditor is not { } editor || busy)
                return;
            RecordWorkspaceSubpage(CurrentWorkspacePage with { Mouth = previous });
            editor.Reframe = true;
            _ = RequestMouthPreview(editor, delay: 0);
        };
        mouthEditPanel.PoseChanged += RequestMouthPosePreview;
        mouthEditPanel.ApplyRequested += () => _ = ApplyMouthEditAsync();
        mouthEditPanel.CancelRequested += () => _ = CancelMouthEditAsync();
    }

    internal Task BeginMouthEditAsync(MouthPage page = MouthPage.TeethShape) =>
        CanImport && markingAnchor is null && dna is { } head && HasMouthMeshes(head)
            ? operationTask = OpenMouthEditorAsync(head, page) : Task.CompletedTask;

    private static bool HasMouthMeshes(DnaDocument head) => head.Metadata.Parts.Any(part =>
        part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase));

    private async Task OpenMouthEditorAsync(DnaDocument head, MouthPage page)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取牙齿、睫毛和面部绑定", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            var editor = new MouthEditor(head, worker!.VisibleScene, camera);
            mouthEditPanel.Begin(page, editor.Original, UnrealCharacterPackage.AuthoredLashStyle(head.WardrobeAppearance?.AuthoredGrooms));
            var values = MouthPreviewControls(head, page, mouthEditPanel.Jaw, mouthEditPanel.Blink);
            var character = EmbeddedCharacterMatches ? wholeCharacter : null;
            var (face, view) = await Task.Run(() => EvaluateMouth(head, character, values, default, editor.Original.Appearance),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            OpenCharacterWorkspace();
            var framed = FrameMouth(face, page);
            await worker.ShowAsync(view, ViewSize, framed, displayScene: ReferenceEquals(face, view) ? null : face);
            if (closing)
                return;
            camera = framed;
            editor.Rendered = editor.Original;
            mouthEditor = editor;
            mouthEditPanel.SetStatus("拖动操作点或选择睫毛款式，检查头部预览。");
            status.Text = "牙齿与睫毛 · 本地绑定";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开牙齿与睫毛"; }
        catch (Exception error)
        {
            status.Text = "无法打开牙齿与睫毛";
            if (!closing)
                ShowError(error.Message, "牙齿与睫毛", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal void SetToothParameter(ToothMeasure measure, float value)
    {
        if (mouthEditor is not { } editor || busy || closing || !float.IsFinite(value))
            return;
        float limited = Math.Clamp(value, TeethParameters.Minimum(measure), 1);
        ChangeMouthState(editor, editor.State with { Teeth = editor.State.Teeth.With(measure, limited) });
    }

    internal void SetMouthAppearance(MouthAppearance appearance)
    {
        if (mouthEditor is { } editor && !busy && !closing && appearance.IsValid)
            ChangeMouthState(editor, editor.State with { Appearance = appearance });
    }

    private void StartMouthDrag(ToothMeasure? measure)
    {
        if (mouthEditor is { Gesture: null } editor && !busy && !closing && !viewportFailed)
        {
            editor.Gesture = new(measure, editor.State);
            DisplayMouthState(editor);
        }
    }

    private void UpdateToothDrag(ToothMeasure measure, float delta)
    {
        if (mouthEditor is not { Gesture: { } gesture } editor || gesture.Measure != measure)
            return;
        float value = Math.Clamp(gesture.Start.Teeth[measure] + delta, TeethParameters.Minimum(measure), 1);
        UpdateMouthDrag(editor, gesture, gesture.Start with { Teeth = gesture.Start.Teeth.With(measure, value) });
    }

    private void UpdateAppearanceDrag(MouthAppearance appearance)
    {
        if (mouthEditor is { Gesture: { Measure: null } gesture } editor && appearance.IsValid)
            UpdateMouthDrag(editor, gesture, gesture.Start with { Appearance = appearance });
    }

    private void UpdateMouthDrag(MouthEditor editor, MouthGesture gesture, MouthEditState next)
    {
        if (busy || closing || viewportFailed || next == editor.State)
            return;
        editor.State = next;
        if (editor.GesturePreview is { IsCompleted: false })
            DisplayMouthState(editor);
        else
            editor.GesturePreview = RenderMouthDragAsync(editor, gesture);
    }

    private async Task RenderMouthDragAsync(MouthEditor editor, MouthGesture gesture)
    {
        while (mouthEditor == editor && ReferenceEquals(editor.Gesture, gesture) && !busy && !closing && !viewportFailed)
        {
            var attempted = await RequestMouthPreview(editor, delay: 35);
            if (attempted is null || editor.State == attempted || editor.State == editor.Rendered)
                return;
        }
    }

    private void EndMouthDrag(bool commit)
    {
        if (mouthEditor is not { Gesture: { } gesture } editor)
            return;
        editor.Gesture = null;
        editor.GesturePreview = null;
        if (!commit)
            editor.State = gesture.Start;
        else if (editor.State != gesture.Start)
        {
            editor.Undo.Push(gesture.Start);
            editor.Redo.Clear();
        }
        if (!busy && !closing && !viewportFailed)
            _ = RequestMouthPreview(editor, delay: 0);
    }

    private void RequestMouthPosePreview()
    {
        if (mouthEditor is not { Gesture: null } editor || busy || closing || viewportFailed)
            return;
        editor.PoseRevision++;
        if (editor.PosePreview is not { IsCompleted: false })
            editor.PosePreview = RenderMouthPoseAsync(editor);
    }

    private async Task RenderMouthPoseAsync(MouthEditor editor)
    {
        while (mouthEditor == editor && editor.Gesture is null && !busy && !closing && !viewportFailed)
        {
            int revision = editor.PoseRevision;
            await RequestMouthPreview(editor, delay: 0);
            if (editor.PoseRevision == revision)
                return;
        }
    }

    private void ChangeMouthState(MouthEditor editor, MouthEditState next)
    {
        if (editor.Gesture is not null || editor.State == next)
            return;
        editor.Undo.Push(editor.State);
        editor.Redo.Clear();
        editor.State = next;
        _ = RequestMouthPreview(editor, delay: 200);
    }

    private void StepMouthHistory(bool redo)
    {
        if (mouthEditor is not { Gesture: null } editor || busy)
            return;
        var from = redo ? editor.Redo : editor.Undo;
        var to = redo ? editor.Undo : editor.Redo;
        if (from.TryPop(out var state))
        {
            to.Push(editor.State);
            editor.State = state;
            _ = RequestMouthPreview(editor, delay: 0);
        }
    }

    private void DisplayMouthState(MouthEditor editor)
    {
        bool settled = editor.Gesture is null;
        mouthEditPanel.Display(editor.State, settled && editor.Undo.Count != 0, settled && editor.Redo.Count != 0,
            editor.State != editor.Original, editor.CanApply);
        UpdateCharacterWorkspace();
    }

    internal Task PreviewMouthEditAsync() => mouthEditor is { } editor && !busy && !closing
        ? RequestMouthPreview(editor, delay: 0) : Task.CompletedTask;

    private Task<MouthEditState?> RequestMouthPreview(MouthEditor editor, int delay)
    {
        mouthPreviewCancellation?.Cancel();
        var previous = mouthPreviewTask;
        var current = new CancellationTokenSource();
        mouthPreviewCancellation = current;
        DisplayMouthState(editor);
        var preview = RenderMouthPreviewAsync(editor, previous, delay, current);
        mouthPreviewTask = preview;
        return preview;
    }

    private async Task<MouthEditState?> RenderMouthPreviewAsync(MouthEditor editor, Task? previous, int delay,
        CancellationTokenSource current)
    {
        DnaDocument? candidate = null;
        MouthEditState? attempted = null;
        try
        {
            if (delay != 0)
                await Task.Delay(delay, current.Token);
            if (previous is not null)
                await previous;
            current.Token.ThrowIfCancellationRequested();
            if (mouthEditor != editor || busy || closing || viewportFailed)
                return null;

            var requested = editor.State;
            attempted = requested;
            var teeth = requested.ResolvedTeeth;
            var page = mouthEditPanel.Page;
            var controls = MouthPreviewControls(editor.Head, page, mouthEditPanel.Jaw, mouthEditPanel.Blink);
            if (teeth != default && editor.ShapedParameters != teeth)
            {
                mouthEditPanel.SetStatus("正在求解上下牙弓与牙冠…");
                var progressSink = new Progress<ImportProgress>(value =>
                {
                    if (mouthPreviewCancellation == current && !closing)
                        mouthEditPanel.SetStatus($"{value.Stage}  {value.Percent}%");
                });
                candidate = await Task.Run(() => BuildTeethDraft(editor.Head, teeth,
                    current.Token, progressSink), current.Token);
            }
            var head = teeth == default ? editor.Head : candidate ?? editor.Shaped!;
            var character = EmbeddedCharacterMatches ? wholeCharacter : null;
            var (face, view) = await Task.Run(() => EvaluateMouth(head, character, controls, default, requested.Appearance),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (editor.Gesture is not null && editor.State != requested)
                return attempted;
            bool reframe = editor.Reframe;
            var framed = reframe ? FrameMouth(face, page) : camera;
            await worker!.ShowAsync(view, ViewSize, framed, displayScene: ReferenceEquals(face, view) ? null : face);
            current.Token.ThrowIfCancellationRequested();
            if (reframe)
            {
                editor.Reframe = false;
                camera = framed;
            }
            if (candidate is not null)
            {
                editor.Shaped?.Dispose();
                editor.Shaped = candidate;
                editor.ShapedParameters = teeth;
                candidate = null;
            }
            editor.Rendered = requested;
            DisplayMouthState(editor);
            mouthEditPanel.SetStatus(editor.Gesture is not null ? "拖动中预览 · 松手完成本次调整。" :
                teeth == default ? "本地材质预览 · 张嘴和闭眼仅用于检查。" :
                "已重读候选 DNA · 可应用到当前人物。");
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closing && mouthPreviewCancellation == current)
            {
                mouthEditPanel.SetStatus(error.Message, error: true);
                status.Text = "牙齿与睫毛预览失败 · 右栏有详情";
            }
        }
        finally
        {
            candidate?.Dispose();
            if (mouthPreviewCancellation == current)
                mouthPreviewCancellation = null;
            current.Dispose();
        }
        return attempted;
    }

    private static DnaDocument BuildTeethDraft(DnaDocument head, TeethParameters parameters, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        string scratch = CreateFitScratch();
        DnaDocument? draft = null;
        try
        {
            draft = head.EditTeeth(scratch, parameters, token, progress);
            var before = head.Evaluate(head.NeutralControls());
            var after = draft.Evaluate(draft.NeutralControls());
            if (!SameBinding(head, draft) || before.Vertices.Length != after.Vertices.Length ||
                !before.Indices.AsSpan().SequenceEqual(after.Indices) || !before.Parts.SequenceEqual(after.Parts))
                throw new InvalidDataException("牙齿编辑后的 DNA 拓扑、LOD 或绑定与原人物不同。");
            foreach (var part in before.Parts)
            {
                if (part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase))
                    continue;
                token.ThrowIfCancellationRequested();
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
                {
                    uint vertex = before.Indices[i];
                    if (Vector3.DistanceSquared(before.Vertices[vertex].Position, after.Vertices[vertex].Position) > 1e-10f)
                        throw new InvalidDataException($"牙齿编辑影响了其他面部网格 {part.Node}。");
                }
            }
            var result = draft;
            draft = null;
            return result;
        }
        catch
        {
            draft?.Dispose();
            DnaDocument.DeleteScratch(scratch);
            throw;
        }
    }

    internal Task ApplyMouthEditAsync() => mouthEditor is { CanApply: true } editor && !busy && !closing && !viewportFailed
            ? operationTask = CommitMouthEditAsync(editor) : Task.CompletedTask;

    private async Task CommitMouthEditAsync(MouthEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "应用牙齿与睫毛，恢复之前的表情", keepLiveUnreal: true);
        try
        {
            await StopMouthPreviewAsync();
            var state = editor.State;
            var head = state.ResolvedTeeth == default ? editor.Head : editor.Shaped!;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            var character = showWholeCharacter ? wholeCharacter : null;
            var (face, preview) = await Task.Run(() => EvaluateMouth(head, character, controls, pose, state.Appearance), current.Token);
            var geometryRole = head != editor.Head && character is not null ? EmbeddedGeometryRole(preview) : null;
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(preview, ViewSize, editor.PreviousCamera);
            if (closing)
                return;
            bool replacedHead = head != editor.Head;
            bool keepEmbedded = !replacedHead && KeepEmbeddedAppearanceCommit || geometryRole is not null;
            resumeLumenAfterEmbeddedEdit |= EmbeddedCharacterMatches && !keepEmbedded;
            embeddedWardrobeDetached = keepEmbedded;
            bool keepPrevious = replacedHead && PrepareFitForContinuedHeadEdit();
            head.Appearance = state.Appearance;
            if (baselineDna is not null)
                baselineDna.Appearance = state.Appearance;
            if (replacedHead)
            {
                wholeCharacter?.InvalidateCollar();
                BindFace(head, controls, keepPrevious);
                if (character is not null)
                    RetainEmbeddedGeometryRole(geometryRole, head, character);
                if (fitComparison is not null)
                    UpdateAnchorPanel();
                editor.Shaped = null;
            }
            currentLibraryCharacter = null;
            scene = face;
            camera = editor.PreviousCamera;
            showOriginalCharacter = poseDirty = false;
            ShowParts(preview);
            CloseMouthEditor(editor);
            status.Text = "已应用牙齿与睫毛 · 可另存人物或导出 UE 角色包";
        }
        catch (OperationCanceledException) { status.Text = "已取消应用，可继续编辑牙齿与睫毛"; }
        catch (Exception error)
        {
            status.Text = "应用牙齿与睫毛失败";
            if (!closing)
                ShowError(error.Message, "牙齿与睫毛", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal Task CancelMouthEditAsync() => mouthEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeMouthEditAsync(editor) : Task.CompletedTask;

    private static (Scene Face, Scene View) EvaluateMouth(DnaDocument head, WholeCharacter? character, float[] controls,
        BodyPose pose, MouthAppearance appearance)
    {
        if (character is not null)
        {
            var (posed, figure) = character.EvaluatePose(head, controls, pose);
            var styled = posed with { Appearance = appearance };
            return (styled, WholeCharacter.Assemble(styled, figure));
        }
        var face = head.Evaluate(controls) with { Appearance = appearance };
        return (face, face);
    }

    private async Task RestoreBeforeMouthEditAsync(MouthEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复牙齿与睫毛编辑前的画面", keepLiveUnreal: true);
        try
        {
            mouthEditPanel.CancelDrag();
            await StopMouthPreviewAsync();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(editor.PreviousScene, ViewSize, editor.PreviousCamera);
            camera = editor.PreviousCamera;
            CloseMouthEditor(editor);
            status.Text = "已取消牙齿与睫毛编辑";
        }
        catch (Exception error)
        {
            if (!closing)
                ShowError(error.Message, "退出牙齿与睫毛", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private async Task StopMouthPreviewAsync()
    {
        mouthPreviewCancellation?.Cancel();
        if (mouthPreviewTask is { } previewing)
            await previewing;
    }

    private void CloseMouthEditor(MouthEditor editor)
    {
        editor.Dispose();
        mouthEditor = null;
        info.Text = Hint;
    }

    private Camera FrameMouth(Scene head, MouthPage page)
    {
        bool teeth = page is MouthPage.TeethShape or MouthPage.TeethMaterial;
        var parts = head.Parts.Where(part => teeth ? part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase) :
            part.Node.StartsWith("eyeLeft_", StringComparison.OrdinalIgnoreCase) ||
            part.Node.StartsWith("eyeRight_", StringComparison.OrdinalIgnoreCase)).ToArray();
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var part in parts)
            for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
            {
                var p = head.Vertices[head.Indices[i]].Position;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        if (parts.Length == 0 || !float.IsFinite(max.Y))
            return FrameHeadEditor(head);
        var center = (min + max) / 2;
        center.Z = max.Z;
        float faceHeight = Math.Clamp(head.Maximum.Y - head.Minimum.Y, .17f, .45f);
        var radius = (teeth ? new Vector3(.34f, .21f, .25f) : new Vector3(.35f, .17f, .25f)) * faceHeight;
        return Camera.FrameFront(center - radius, center + radius, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX);
    }

    private static float[] MouthPreviewControls(DnaDocument head, MouthPage page, float jaw, bool blink)
    {
        var values = head.NeutralControls();
        bool teeth = page is MouthPage.TeethShape or MouthPage.TeethMaterial;
        for (int i = 0; i < values.Length; i++)
        {
            var control = head.Metadata.Controls[i];
            float value = control.Name switch
            {
                "CTRL_C_jaw.ty" when teeth => jaw,
                "CTRL_L_mouth_cornerPull.ty" or "CTRL_R_mouth_cornerPull.ty" when teeth => .45f,
                "CTRL_L_mouth_upperLipRaise.ty" or "CTRL_R_mouth_upperLipRaise.ty" when teeth => .25f,
                "CTRL_L_mouth_lowerLipDepress.ty" or "CTRL_R_mouth_lowerLipDepress.ty" when teeth => .25f,
                "CTRL_L_eye_blink.ty" or "CTRL_R_eye_blink.ty" when !teeth && blink => 1,
                _ => 0
            };
            values[i] = Math.Clamp(value, control.Minimum, control.Maximum);
        }
        return values;
    }
}
