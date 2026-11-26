namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripSplitButton materialMenu = new("材质") { ToolTipText = "打开材质工作区" };
    private readonly SurfaceEditPanel surfaceEditPanel = new();
    private SurfaceEditor? surfaceEditor;
    private CancellationTokenSource? surfacePreviewCancellation;
    private Task? surfacePreviewTask;

    private sealed class SurfaceEditor(DnaDocument head, WholeCharacter? character, Scene previous, Camera camera)
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter? Character { get; } = character;
        internal Scene Previous { get; } = previous;
        internal Camera Camera { get; } = camera;
        internal MaterialEditLook Initial { get; } = new(head.SurfaceAppearance ?? SurfaceAppearance.Default, head.Appearance);
        internal MaterialEditLook Current = new(head.SurfaceAppearance ?? SurfaceAppearance.Default, head.Appearance);
        internal MaterialEditLook? Displayed, GestureStart, TrialBase;
        internal bool Comparing;
        internal SurfacePage? TrialPage;
        internal CancellationTokenSource? SkinLoad;
        internal bool TrialChanged => TrialBase is not null && TrialBase != Current;
        internal MaterialEditLook Comparison => TrialBase ?? Initial;
        internal SurfaceAppearance State => Current.Surface;
        internal SurfaceAppearance Original => Initial.Surface;
        internal SurfaceAppearance? Rendered => Displayed?.Surface;
        internal bool Reframe;
        internal bool CanCalibrate;
        internal readonly Stack<MaterialEditLook> Undo = new(), Redo = new();
    }

    private void WireSurfaceEditing()
    {
        WireSkinLibrary();
        surfaceEditPanel.PresetLibrary = characterLibrary.MakeupPresets;
        surfaceEditPanel.TryPreset += preset =>
        {
            if (surfaceEditor is not { GestureStart: null } editor || busy || closing) return;
            editor.TrialBase ??= editor.Current;
            editor.TrialPage = SurfacePage.Makeup;
            editor.Comparing = false;
            editor.Current = preset.Apply(editor.TrialBase);
            _ = RequestSurfacePreview(editor, 0);
        };
        surfaceEditPanel.ComparePreset += held =>
        {
            if (surfaceEditor is not { GestureStart: null } editor || busy || closing || editor.Comparing == held) return;
            editor.Comparing = held;
            _ = RequestSurfacePreview(editor, 0);
        };
        materialMenu.ButtonClick += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Material);
        materialMenu.DropDownItems.AddRange(new[] { "皮肤…", "眼睛…", "妆容…" }.Select((name, index) =>
        {
            var item = new ToolStripMenuItem(name);
            item.Click += (_, _) => _ = RequestSurfacePageAsync((SurfacePage)index);
            return item;
        }).ToArray());
        StyleMenu(materialMenu);
        surfaceEditPanel.Changed += next =>
        {
            if (surfaceEditor is { } editor && !busy && !closing && next.Surface.IsValid && next.Mouth.IsValid)
                ChangeSurface(editor, next with { Maps = editor.Current.Maps });
        };
        surfaceEditPanel.GestureStarted += () =>
        {
            if (surfaceEditor is { GestureStart: null } editor && !busy)
            {
                FinishSurfaceTrial(editor);
                editor.GestureStart = editor.Current;
            }
        };
        surfaceEditPanel.GestureFinished += committed =>
        {
            if (surfaceEditor is not { GestureStart: { } start } editor)
                return;
            editor.GestureStart = null;
            if (start == editor.Current)
            {
                if (surfacePreviewCancellation is not null || editor.Displayed != start)
                    _ = RequestSurfacePreview(editor, 0);
                else
                    DisplaySurfaceState(editor);
                return;
            }
            if (committed)
            {
                editor.Undo.Push(start);
                editor.Redo.Clear();
                TrimSkinHistory(editor);
            }
            else
                editor.Current = start;
            _ = RequestSurfacePreview(editor, 0);
        };
        surfaceEditPanel.HistoryRequested += StepSurfaceHistory;
        surfaceEditPanel.ResetRequested += () =>
        {
            if (surfaceEditor is { GestureStart: null } editor && !busy)
                ChangeSurface(editor, editor.Initial);
        };
        surfaceEditPanel.ViewChanged += () =>
        {
            if (surfaceEditor is not { } editor || busy)
                return;
            if (editor.TrialPage is {} trialPage && surfaceEditPanel.Page != trialPage)
                FinishSurfaceTrial(editor);
            editor.Reframe = true;
            _ = RequestSurfacePreview(editor, 0);
        };
        surfaceEditPanel.ExpressionChanged += () =>
        {
            if (surfaceEditor is { } editor && !busy)
                _ = RequestSurfacePreview(editor, 30);
        };
        surfaceEditPanel.ApplyRequested += () => _ = ApplySurfaceEditAsync();
        surfaceEditPanel.CancelRequested += () => _ = CancelSurfaceEditAsync();
    }

    internal Task BeginSurfaceEditAsync(SurfacePage page = SurfacePage.Skin) =>
        CanImport && markingAnchor is null && dna is { } head
            ? operationTask = OpenSurfaceEditorAsync(head, page) : Task.CompletedTask;

    private bool HasSurfaceDraft => surfaceEditor is { } editor && editor.Current != editor.Initial;
    private bool CanApplySurfaceDraft => surfaceEditor is { GestureStart: null, SkinLoad: null, Comparing: false } editor && editor.Current != editor.Initial &&
        editor.Current == editor.Displayed;

    private async Task OpenSurfaceEditorAsync(DnaDocument head, SurfacePage page)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备头身材质预览", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            var editor = new SurfaceEditor(head, wholeCharacter, worker!.VisibleScene, camera);
            bool uePreview = KeepEmbeddedAppearanceCommit || editor.Character is not null &&
                (RequireUnrealViewport || AutomaticLumenEnabled || liveUnrealSession is not null);
            editor.CanCalibrate = uePreview && CreatorSkinTonePalette.IsAvailable;
            surfaceEditPanel.Begin(page, editor.Initial, UnrealCharacterPackage.AuthoredLashStyle(head.WardrobeAppearance?.AuthoredGrooms),
                editor.Character is not null,
                editor.CanCalibrate && MaterialSkinTone.HasReference(head.MaterialMaps));
            var controls = head.NeutralControls();
            var (face, view) = await Task.Run(() => EvaluateSurface(head,
                KeepEmbeddedAppearanceCommit ? editor.Character : null, controls, default, editor.Initial), current.Token);
            current.Token.ThrowIfCancellationRequested();
            OpenAppearanceWorkspace(CharacterTool.Surface);
            var framed = FrameSurface(face, page, false);
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            await worker.ShowAsync(view, ViewSize, framed, displayScene: ReferenceEquals(face, view) ? null : face);
            if (closing)
                return;
            camera = framed;
            editor.Displayed = editor.Initial;
            surfaceEditor = editor;
            status.Text = "皮肤、眼睛与妆容 · 本地材质";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开材质"; }
        catch (Exception error)
        {
            status.Text = "无法打开材质";
            if (!closing)
                ShowError(error.Message, "材质", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal void SetSurfaceAppearance(SurfaceAppearance appearance)
    {
        if (surfaceEditor is { } editor && !busy && !closing && appearance.IsValid)
            ChangeSurface(editor, editor.Current with { Surface = appearance });
    }

    private void ChangeSurface(SurfaceEditor editor, MaterialEditLook next)
    {
        if (editor.Current == next)
            return;
        FinishSurfaceTrial(editor);
        if (editor.GestureStart is null)
        {
            editor.Undo.Push(editor.Current);
            editor.Redo.Clear();
        }
        editor.Current = next;
        if (editor.GestureStart is null) TrimSkinHistory(editor);
        if (editor.GestureStart is not null && surfacePreviewCancellation is { IsCancellationRequested: false })
        {
            // Keep the in-flight frame during a drag; the renderer picks up the latest value afterwards.
            DisplaySurfaceState(editor);
            return;
        }
        _ = RequestSurfacePreview(editor, editor.GestureStart is null ? 70 : 55);
    }

    private void StepSurfaceHistory(bool redo)
    {
        if (surfaceEditor is not { GestureStart: null } editor || busy)
            return;
        FinishSurfaceTrial(editor);
        var source = redo ? editor.Redo : editor.Undo;
        var target = redo ? editor.Undo : editor.Redo;
        if (source.TryPop(out var next))
        {
            target.Push(editor.Current);
            editor.Current = next;
            TrimSkinHistory(editor);
            _ = RequestSurfacePreview(editor, 0);
        }
    }

    private void FinishSurfaceTrial(SurfaceEditor editor)
    {
        editor.SkinLoad?.Cancel();
        editor.SkinLoad = null;
        if (editor.TrialPage == SurfacePage.Skin) surfaceEditPanel.SkinShelf.Notice("");
        editor.TrialPage = null;
        if (editor.TrialBase is not null)
            surfaceEditPanel.ClearTrialNotice?.Invoke();
        if (editor.TrialChanged)
        {
            editor.Undo.Push(editor.TrialBase!);
            editor.Redo.Clear();
        }
        editor.TrialBase = null;
        editor.Comparing = false;
        TrimSkinHistory(editor);
    }

    private void DisplaySurfaceState(SurfaceEditor editor)
    {
        bool canEditHistory = editor.GestureStart is null;
        surfaceEditPanel.SetTonePalette(editor.CanCalibrate && MaterialSkinTone.HasReference(editor.Current.Maps ?? editor.Head.MaterialMaps));
        surfaceEditPanel.SetCompareEnabled(canEditHistory && editor.SkinLoad is null && editor.Current != editor.Comparison);
        surfaceEditPanel.Display(editor.Current, canEditHistory && (editor.TrialChanged || editor.Undo.Count != 0),
            canEditHistory && !editor.TrialChanged && editor.Redo.Count != 0,
            canEditHistory && editor.Current != editor.Initial, editor.SkinLoad is null && !editor.Comparing && editor.Current == editor.Displayed);
        UpdateCharacterWorkspace();
    }

    internal Task PreviewSurfaceEditAsync() => surfaceEditor is { } editor && !busy && !closing
        ? RequestSurfacePreview(editor, 0) : Task.CompletedTask;

    private Task RequestSurfacePreview(SurfaceEditor editor, int delay)
    {
        surfacePreviewCancellation?.Cancel();
        var previous = surfacePreviewTask;
        var current = new CancellationTokenSource();
        surfacePreviewCancellation = current;
        DisplaySurfaceState(editor);
        return surfacePreviewTask = RenderSurfacePreviewAsync(editor, previous, delay, current);
    }

    private async Task RenderSurfacePreviewAsync(SurfaceEditor editor, Task? previous, int delay, CancellationTokenSource current)
    {
        try
        {
            if (delay != 0)
                await Task.Delay(delay, current.Token);
            if (previous is not null)
                await previous;
            current.Token.ThrowIfCancellationRequested();
            if (surfaceEditor != editor || busy || closing || viewportFailed)
                return;
            var next = editor.Comparing ? editor.Comparison : editor.Current;
            var page = surfaceEditPanel.Page;
            bool whole = surfaceEditPanel.FullBody;
            var detail = surfaceEditPanel.DetailFrame;
            var previewPose = new FusionPreviewPose(surfaceEditPanel.Expression, 0);
            var controls = previewPose.Controls(editor.Head);
            var (face, view) = await Task.Run(() => EvaluateSurface(editor.Head, whole || KeepEmbeddedAppearanceCommit ? editor.Character : null,
                controls, previewPose.Body, next), current.Token);
            current.Token.ThrowIfCancellationRequested();
            bool reframe = editor.Reframe;
            var nextCamera = reframe ? FrameSurface(whole ? view : face, page, whole, detail, editor.Character?.Body) : camera;
            await worker!.ShowAsync(view, ViewSize, nextCamera, displayScene: whole || ReferenceEquals(face, view) ? null : face);
            current.Token.ThrowIfCancellationRequested();
            if (reframe)
            {
                editor.Reframe = false;
                camera = nextCamera;
            }
            editor.Displayed = next;
            DisplaySurfaceState(editor);
            bool raw = EmbeddedLumenVisible && EmbeddedCanShowRawScene;
            string? diagnostic = EmbeddedLumenVisible && !raw ? EmbeddedAppearanceDiagnostic() : null;
            string previewStatus = raw && page == SurfacePage.Makeup ? "快速妆效预览 · 完整材质可查看光泽与毛发细节。" :
                raw && CanPreviewFusionMaterials ? "当前显示基础色。材质细节可在完整材质预览中查看。" :
                EmbeddedLumenVisible ? "已更新 UE 材质预览。" : "已更新材质预览。";
            surfaceEditPanel.SetStatus(diagnostic ?? previewStatus,
                error: diagnostic is not null);
            if (editor.GestureStart is not null && editor.Current != next)
                _ = RequestSurfacePreview(editor, 0);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closing && surfacePreviewCancellation == current)
            {
                DisplaySurfaceState(editor);
                surfaceEditPanel.SetStatus(error.Message, error: true);
                status.Text = "材质预览失败 · 材质面板有详情";
            }
        }
        finally
        {
            if (surfacePreviewCancellation == current)
                surfacePreviewCancellation = null;
            current.Dispose();
        }
    }

    private static (Scene Face, Scene View) EvaluateSurface(DnaDocument head, WholeCharacter? character,
        float[] controls, BodyPose pose, MaterialEditLook look)
    {
        if (character is null)
        {
            var face = StyleFace(head.Evaluate(controls));
            return (face, face);
        }
        var (posedFace, body) = character.EvaluatePose(head, controls, pose);
        var styled = StyleFace(posedFace);
        return (styled, WholeCharacter.Assemble(styled, look.Maps is null ? character.WithBodySurface(body, look.Surface) :
            character.WithBodyAppearance(body, look.Surface, look.Maps)));

        Scene StyleFace(Scene face)
        {
            var result = head.WithSurface(face, look.Surface) with { Appearance = look.Mouth };
            return look.Maps is null ? result : head.WithMaterialMaps(result, look.Maps);
        }
    }

    private Camera FrameSurface(Scene view, SurfacePage page, bool whole,
        CharacterViewportFrame? detail = null, DnaDocument? body = null)
    {
        if (whole && detail is { } frame && CharacterViewFraming.TryCreate(frame, view, body, ViewSize, out var framed, viewportLens, camera.MirrorX))
            return framed;
        return whole ? Camera.Fit(view, ViewSize, viewportLens, mirrorX: camera.MirrorX) :
            page == SurfacePage.Eyes ? FrameMouth(view, MouthPage.LashStyle) : FrameHeadEditor(view);
    }

    internal Task ApplySurfaceEditAsync() => surfaceEditor is { } editor && !busy && !closing && !viewportFailed &&
        CanApplySurfaceDraft
            ? operationTask = CommitSurfaceAsync(editor) : Task.CompletedTask;

    private async Task CommitSurfaceAsync(SurfaceEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "应用材质并恢复原有表情与动作", keepLiveUnreal: true);
        try
        {
            await StopSurfacePreviewAsync();
            var look = editor.Current;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            var (face, view) = await Task.Run(() => EvaluateSurface(editor.Head,
                showWholeCharacter ? editor.Character : null, controls, pose, look), current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(view, ViewSize, editor.Camera);
            if (closing)
                return;
            editor.Head.SurfaceAppearance = look.Surface == SurfaceAppearance.Default ? null : look.Surface;
            editor.Head.Appearance = look.Mouth;
            if (look.Maps is not null) editor.Head.MaterialMaps = look.Maps;
            if (baselineDna is not null)
            {
                baselineDna.SurfaceAppearance = editor.Head.SurfaceAppearance;
                if (look.Maps is not null) baselineDna.MaterialMaps = look.Maps;
                if (look.Mouth != editor.Initial.Mouth)
                    baselineDna.Appearance = baselineDna.Appearance.WithLashesFrom(look.Mouth);
            }
            scene = face;
            camera = editor.Camera;
            bool keepEmbedded = KeepEmbeddedAppearanceCommit;
            resumeLumenAfterEmbeddedEdit |= EmbeddedCharacterMatches && !keepEmbedded;
            embeddedWardrobeDetached = keepEmbedded;
            currentLibraryCharacter = null;
            showOriginalCharacter = poseDirty = false;
            ShowParts(view);
            CloseSurfaceEditor();
            status.Text = "已应用材质 · 可另存人物或导出 UE 角色包";
        }
        catch (OperationCanceledException) { status.Text = "已取消应用，可继续编辑材质"; }
        catch (Exception error)
        {
            status.Text = "应用材质失败";
            if (!closing)
                ShowError(error.Message, "材质", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal Task CancelSurfaceEditAsync() => surfaceEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeSurfaceEditAsync(editor) : Task.CompletedTask;

    private async Task RestoreBeforeSurfaceEditAsync(SurfaceEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复材质编辑前的画面", keepLiveUnreal: true);
        try
        {
            await StopSurfacePreviewAsync();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(editor.Previous, ViewSize, editor.Camera);
            camera = editor.Camera;
            CloseSurfaceEditor();
            status.Text = "已取消材质编辑";
        }
        catch (Exception error)
        {
            status.Text = "恢复材质预览失败";
            if (!closing)
                ShowError(error.Message, "退出材质编辑", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private async Task StopSurfacePreviewAsync()
    {
        surfacePreviewCancellation?.Cancel();
        if (surfacePreviewTask is { } previewing)
            await previewing;
    }

    private void CloseSurfaceEditor()
    {
        surfaceEditor?.SkinLoad?.Cancel();
        surfaceEditor = null;
        surfaceEditPanel.CloseSkinTonePopup();
        info.Text = Hint;
    }
}
