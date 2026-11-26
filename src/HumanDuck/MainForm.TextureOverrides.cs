namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly TextureOverridePanel textureOverridePanel = new();
    private TextureEditor? textureEditor;
    private const int TextureHistoryLimit = 16;
    private const long TextureHistoryBudget = MaterialOverrides.DecodedLimit;
    private enum TextureHistoryChange { Preview, Edit, Undo, Redo }

    private sealed class TextureEditor(DnaDocument head, WholeCharacter? character, Scene previous, Camera camera)
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter? Character { get; } = character;
        internal Scene Previous { get; } = previous;
        internal Camera Camera { get; } = camera;
        internal MaterialOverrides Original { get; } = head.MaterialMaps ?? MaterialOverrides.Empty;
        internal MaterialOverrides State { get; set; } = head.MaterialMaps ?? MaterialOverrides.Empty;
        internal List<MaterialOverrides> Undo { get; } = [];
        internal List<MaterialOverrides> Redo { get; } = [];
        internal string? PreviewDiagnostic { get; set; }
    }

    private void WireTextureOverrides()
    {
        var menuItem = new ToolStripMenuItem("本地贴图覆盖…");
        menuItem.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Texture);
        materialMenu.DropDownItems.Add(new ToolStripSeparator());
        materialMenu.DropDownItems.Add(menuItem);
        textureOverridePanel.BrowseRequested += BrowseTextureOverride;
        textureOverridePanel.RemoveRequested += (region, kind) =>
        {
            if (textureEditor is { } editor)
                SetTextureOverrides(editor.State.With(region, kind, null));
        };
        textureOverridePanel.EnabledChangedByUser += (region, enabled) =>
        {
            if (textureEditor is { } editor)
                SetTextureOverrides(region == MaterialTextureRegion.FaceExpression
                    ? editor.State with { ExpressionEnabled = enabled } : editor.State with { Enabled = enabled });
        };
        textureOverridePanel.TextureRegionChanged += () => UpdateTexturePreview(reframe: true);
        textureOverridePanel.ExpressionChanged += () => UpdateTexturePreview(reframe: false);
        textureOverridePanel.HistoryRequested += StepTextureHistory;
        textureOverridePanel.ApplyRequested += () => _ = ApplyTextureOverridesAsync();
        textureOverridePanel.CancelRequested += () => _ = CancelTextureOverridesAsync();
    }

    internal Task BeginTextureOverridesAsync(MaterialTextureRegion region = MaterialTextureRegion.Face) =>
        CanImport && markingAnchor is null && dna is { } head
            ? operationTask = OpenTextureOverridesAsync(head, region) : Task.CompletedTask;

    private bool HasTextureDraft => textureEditor is { } editor && editor.State != editor.Original;
    private bool CanApplyTextureDraft => CanEditTextures && HasTextureDraft;

    private async Task OpenTextureOverridesAsync(DnaDocument head, MaterialTextureRegion region)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备本地贴图预览", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            var editor = new TextureEditor(head, wholeCharacter, worker!.VisibleScene, camera);
            textureOverridePanel.Begin(region, editor.Character is not null);
            OpenAppearanceWorkspace(CharacterTool.Texture);
            await RenderTexturePreviewAsync(editor, editor.State, true, current.Token);
            if (closing)
                return;
            textureEditor = editor;
            DisplayTextureState(editor);
            SetTexturePreviewStatus(editor, "切换覆盖开关可与当前材质对照。");
            status.Text = "本地贴图覆盖";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开贴图编辑"; }
        catch (Exception error)
        {
            status.Text = "无法打开贴图编辑";
            if (!closing)
                ShowError(error.Message, "本地贴图覆盖", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private void BrowseTextureOverride(MaterialTextureRegion region, MaterialTextureKind kind, MaterialCavityEncoding cavityEncoding)
    {
        using var dialog = new OpenFileDialog { Title = "选择本地贴图",
            Filter = "PNG 或 JPEG (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg", CheckFileExists = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _ = ImportTextureOverrideAsync(dialog.FileName, region, kind, cavityEncoding);
    }

    private bool CanEditTextures => textureEditor is not null && !busy && !closing && !viewportFailed;

    internal Task ImportTextureOverrideAsync(string path, MaterialTextureRegion region, MaterialTextureKind kind,
        MaterialCavityEncoding cavityEncoding = MaterialCavityEncoding.Visibility) =>
        CanEditTextures && textureEditor is { } editor &&
        (region != MaterialTextureRegion.Body || editor.Character is not null)
            ? operationTask = ChangeTexturePreviewAsync(editor, async (token, report) =>
            {
                var map = await Task.Run(() => MaterialTexture.Load(path, token, report, cavityEncoding), token);
                return editor.State.Get(region, kind) is { } current && current.Sha256 == map.Sha256 &&
                    current.FileName == map.FileName && current.CavityEncoding == map.CavityEncoding
                    ? editor.State : editor.State.With(region, kind, map);
            }, reframe: false, TextureHistoryChange.Edit) : Task.CompletedTask;

    internal void SetTextureOverrides(MaterialOverrides maps)
    {
        if (CanEditTextures && textureEditor is { } editor && editor.State != maps)
            operationTask = ChangeTexturePreviewAsync(editor, (_, _) => Task.FromResult(maps), reframe: false, TextureHistoryChange.Edit);
    }

    private void StepTextureHistory(bool redo)
    {
        if (!CanEditTextures || textureEditor is not { } editor)
            return;
        var history = redo ? editor.Redo : editor.Undo;
        if (history.Count == 0)
            return;
        var next = history[^1];
        operationTask = ChangeTexturePreviewAsync(editor, (_, _) => Task.FromResult(next), reframe: false,
            redo ? TextureHistoryChange.Redo : TextureHistoryChange.Undo);
    }

    private void UpdateTexturePreview(bool reframe)
    {
        if (CanEditTextures && textureEditor is { } editor)
            operationTask = ChangeTexturePreviewAsync(editor, (_, _) => Task.FromResult(editor.State), reframe, TextureHistoryChange.Preview);
    }

    private async Task ChangeTexturePreviewAsync(TextureEditor editor,
        Func<CancellationToken, IProgress<ImportProgress>, Task<MaterialOverrides>> change, bool reframe,
        TextureHistoryChange history)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备本地贴图", keepLiveUnreal: true);
        try
        {
            var report = new Progress<ImportProgress>(value =>
            {
                if (cancellation != current || closing)
                    return;
                if (value.Percent <= progress.Value)
                    return;
                progress.Value = value.Percent;
                status.Text = value.Stage;
            });
            var next = await change(current.Token, report);
            if (history == TextureHistoryChange.Edit && next == editor.State)
            {
                status.Text = "当前贴图已经是该文件";
                return;
            }
            next.ValidateBudget();
            progress.Value = 92;
            status.Text = "更新视口贴图";
            await RenderTexturePreviewAsync(editor, next, reframe, current.Token);
            if (closing)
                return;
            AcceptTextureState(editor, next, history);
            SetTexturePreviewStatus(editor, next.Enabled || next.ExpressionEnabled ?
                EmbeddedLumenVisible ? "已更新 UE 贴图预览。" : "已更新贴图预览。" : "覆盖已关闭，文件仍保留。");
            status.Text = "本地贴图预览已更新";
        }
        catch (OperationCanceledException) { status.Text = "已取消更新贴图"; }
        catch (Exception error)
        {
            if (!closing)
                textureOverridePanel.SetStatus(error.Message, error: true);
            status.Text = "贴图更新失败 · 本地贴图面板有详情";
        }
        finally
        {
            uploading = false;
            DisplayTextureState(editor);
            EndOperation();
        }
    }

    private static void AcceptTextureState(TextureEditor editor, MaterialOverrides next, TextureHistoryChange history)
    {
        if (history == TextureHistoryChange.Preview)
            return;
        if (history == TextureHistoryChange.Edit)
        {
            editor.Undo.Add(editor.State);
            editor.Redo.Clear();
        }
        else
        {
            bool redo = history == TextureHistoryChange.Redo;
            var from = redo ? editor.Redo : editor.Undo;
            var to = redo ? editor.Undo : editor.Redo;
            from.RemoveAt(from.Count - 1);
            to.Add(editor.State);
        }
        editor.State = next;
        TrimTextureHistory(editor);
    }

    private static void TrimTextureHistory(TextureEditor editor)
    {
        while (editor.Undo.Count + editor.Redo.Count > TextureHistoryLimit || RetainedTextureBytes() > TextureHistoryBudget)
        {
            var oldest = editor.Undo.Count >= editor.Redo.Count ? editor.Undo : editor.Redo;
            oldest.RemoveAt(0);
        }

        long RetainedTextureBytes()
        {
            // Source and current maps already belong to the editor. Charge each extra image only once.
            var seen = new HashSet<MaterialTexture>(editor.Original.Textures().Concat(editor.State.Textures()),
                ReferenceEqualityComparer.Instance);
            long total = 0;
            foreach (var state in editor.Undo.Concat(editor.Redo))
                foreach (var map in state.Textures())
                    if (seen.Add(map))
                        total += (long)map.Encoded.Length + map.Rgba.Length;
            return total;
        }
    }

    private async Task RenderTexturePreviewAsync(TextureEditor editor, MaterialOverrides maps,
        bool reframe, CancellationToken token)
    {
        bool full = textureOverridePanel.SelectedRegion == MaterialTextureRegion.Body;
        var pose = new FusionPreviewPose(textureOverridePanel.Expression, 0);
        var controls = pose.Controls(editor.Head);
        var (face, view) = await Task.Run(() => EvaluateTextures(editor.Head,
            full || KeepEmbeddedAppearanceCommit ? editor.Character : null, controls, pose.Body, maps), token);
        token.ThrowIfCancellationRequested();
        var framed = reframe ? FrameTextureOverrides(full ? view : face) : camera;
        uploading = true;
        cancel.Enabled = false;
        await worker!.ShowAsync(view, ViewSize, framed, displayScene: full || ReferenceEquals(face, view) ? null : face);
        camera = framed;
        editor.PreviewDiagnostic = !EmbeddedLumenVisible && maps is { ExpressionEnabled: true, HasExpression: true } && !full
            ? FaceExpressionPreview.Diagnostic(face.AnimatedFaceMaps) : null;
    }

    private Camera FrameTextureOverrides(Scene view) =>
        textureOverridePanel.SelectedRegion == MaterialTextureRegion.Body ? Camera.Fit(view, ViewSize, viewportLens, mirrorX: camera.MirrorX) : FrameHeadEditor(view);

    private static (Scene Face, Scene View) EvaluateTextures(DnaDocument head, WholeCharacter? character,
        float[] controls, BodyPose pose, MaterialOverrides maps)
    {
        if (character is null)
        {
            var face = head.WithMaterialMaps(head.Evaluate(controls), maps);
            return (face, face);
        }
        var (posedFace, posedBody) = character.EvaluatePose(head, controls, pose);
        var styled = head.WithMaterialMaps(posedFace, maps);
        var body = character.WithBodyAppearance(posedBody, styled.Surface, styled.MaterialMaps);
        return (styled, WholeCharacter.Assemble(styled, body));
    }

    internal Task ApplyTextureOverridesAsync() => FinishTextureOverrides(apply: true);
    internal Task CancelTextureOverridesAsync() => FinishTextureOverrides(apply: false);

    private Task FinishTextureOverrides(bool apply) => CanEditTextures && textureEditor is { } editor &&
        (!apply || editor.State != editor.Original)
        ? operationTask = FinishTextureOverridesAsync(editor, apply) : Task.CompletedTask;

    private async Task FinishTextureOverridesAsync(TextureEditor editor, bool apply)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, apply ? "应用贴图并恢复原有表情与动作" : "恢复编辑前的画面", keepLiveUnreal: true);
        try
        {
            Scene view = editor.Previous;
            Scene? face = null;
            if (apply)
            {
                var controls = dnaControls.Snapshot();
                var pose = bodyPosePanel.Pose;
                (face, view) = await Task.Run(() => EvaluateTextures(editor.Head,
                    showWholeCharacter ? editor.Character : null, controls, pose, editor.State), current.Token);
            }
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(view, ViewSize, editor.Camera);
            if (closing)
                return;
            if (apply)
            {
                editor.Head.MaterialMaps = editor.State.IsEmpty ? null : editor.State;
                if (baselineDna is not null)
                    baselineDna.MaterialMaps = editor.Head.MaterialMaps;
                scene = face;
                bool keepEmbedded = KeepEmbeddedAppearanceCommit;
                resumeLumenAfterEmbeddedEdit |= EmbeddedCharacterMatches && !keepEmbedded;
                embeddedWardrobeDetached = keepEmbedded;
                currentLibraryCharacter = null;
                showOriginalCharacter = poseDirty = false;
                ShowParts(view);
            }
            camera = editor.Camera;
            textureEditor = null;
            info.Text = Hint;
            status.Text = apply ? "已应用贴图 · 可另存人物或导出 UE 角色包" : "已取消贴图编辑";
        }
        catch (OperationCanceledException) { status.Text = "已取消更新，可继续编辑贴图"; }
        catch (Exception error)
        {
            status.Text = "无法完成贴图编辑";
            if (!closing)
                textureOverridePanel.SetStatus(error.Message, error: true);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private void DisplayTextureState(TextureEditor editor)
    {
        textureOverridePanel.Display(editor.State, editor.Undo.Count != 0, editor.Redo.Count != 0, editor.State != editor.Original);
        UpdateCharacterWorkspace();
    }

    private void SetTexturePreviewStatus(TextureEditor editor, string normal)
    {
        string? detail = editor.PreviewDiagnostic ?? (EmbeddedLumenVisible ? EmbeddedTextureDiagnostic() : null);
        textureOverridePanel.SetStatus(detail ?? normal, error: detail is not null);
    }
}
