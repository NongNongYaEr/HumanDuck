namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripSplitButton wardrobeMenu = new("发型与服装")
        { Name = "wardrobeMenu", ToolTipText = "打开发型与服装工作区" };
    private readonly WardrobeEditPanel wardrobeEditPanel = new();
    private WardrobeEditor? wardrobeEditor;
    private CancellationTokenSource? wardrobePreviewCancellation;
    private Task? wardrobePreviewTask;

    private sealed class WardrobeEditor(DnaDocument head, WholeCharacter? character, Scene previous, Camera camera)
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter? Character { get; } = character;
        internal Scene Previous { get; } = previous;
        internal Camera Camera { get; } = camera;
        internal WardrobeAppearance Original { get; } = head.WardrobeAppearance ?? WardrobeAppearance.Empty;
        internal WardrobeAppearance State = head.WardrobeAppearance ?? WardrobeAppearance.Empty;
        internal WardrobeAppearance? Rendered;
        internal bool Reframe;
        internal readonly Stack<WardrobeAppearance> Undo = new(), Redo = new();
        internal DnaDocument.NativeOutfitState? OriginalOutfitPreview { get; } = head.NativeOutfitPreview;
        internal DnaDocument.NativeOutfitState? PreparedOutfitPreview;
        internal bool PreparingOutfit;
        internal string? OutfitPreviewMessage;
        internal bool HasChanges => State != Original || PreparedOutfitPreview is not null &&
            ReferenceEquals(Head.NativeOutfitPreview, PreparedOutfitPreview);

        internal void SelectOutfitPreview()
        {
            var body = Character?.Body;
            var outfit = State.UnrealOutfit;
            Head.NativeOutfitPreview = PreparedOutfitPreview?.Matches(body, outfit) == true ? PreparedOutfitPreview :
                OriginalOutfitPreview?.Matches(body, outfit) == true ? OriginalOutfitPreview : null;
        }

        internal DnaDocument? Rig(WardrobeSlot slot) => slot.UsesBody() ? Character?.Body : Head;
    }

    private bool HasWardrobeDraft => wardrobeEditor is { HasChanges: true };
    private bool CanApplyWardrobeDraft => wardrobeEditor is { HasChanges: true } editor &&
        editor.State == editor.Rendered;

    private void WireWardrobeEditing()
    {
        wardrobeMenu.ButtonClick += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.WardrobeHome);
        wardrobeMenu.DropDownItems.AddRange(Enum.GetValues<WardrobeSlot>().Select(slot =>
        {
            var item = new ToolStripMenuItem(slot.Label() + "…") { Name = $"wardrobeMenu{slot}" };
            item.Click += (_, _) => _ = RequestWardrobeSlotAsync(slot);
            return item;
        }).ToArray());
        StyleMenu(wardrobeMenu);
        wardrobeEditPanel.SlotChanged += previous =>
        {
            if (wardrobeEditor is not { } editor || busy)
                return;
            RecordWorkspaceSubpage(CurrentWorkspacePage with { Slot = previous });
            editor.Reframe = true;
            _ = RequestWardrobePreview(editor, 0);
        };
        wardrobeEditPanel.PoseChanged += () =>
        {
            if (wardrobeEditor is { } editor && !busy)
                _ = RequestWardrobePreview(editor, 0);
        };
        wardrobeEditPanel.PrepareRequested += pieces =>
        {
            if (wardrobeEditor is { } editor && !busy && !closing && pieces.All(piece => editor.Rig(piece.Slot) is not null))
            {
                if (pieces is [{ Slot: WardrobeSlot.Hair } hair] && TryEmbeddedScalpChoice(editor, hair.Choice, out _))
                {
                    wardrobeEditPanel.SetPrepared(pieces, ready: true);
                    wardrobeEditPanel.SetStatus("官方 UE 长直发已拟合，可穿戴。");
                    status.Text = "UE Groom · 长直发已准备";
                }
                else
                    _ = operationTask = PrepareWardrobeAsync(editor, pieces);
            }
        };
        wardrobeEditPanel.UnprepareRequested += pieces =>
        {
            if (wardrobeEditor is not { } editor || busy || closing)
                return;
            foreach (var (slot, choice) in pieces)
                if (editor.Rig(slot) is { } rig)
                    WardrobeBuild.ReleasePrepared(rig, slot, choice);
            wardrobeEditPanel.SetPrepared(pieces, ready: false);
            wardrobeEditPanel.SetStatus("已取消准备。");
            status.Text = "已取消准备服饰";
        };
        wardrobeEditPanel.WearRequested += SetWardrobeChoice;
        wardrobeEditPanel.GroomLinkRequested += ChooseWardrobeGroom;
        wardrobeEditPanel.AuthoredGroomLinkRequested += ChooseAuthoredWardrobeGroom;
        wardrobeEditPanel.OutfitRequested += SetWardrobeOutfit;
        wardrobeEditPanel.NativeOutfitWearRequested += SetWardrobeNativeOutfitWorn;
        wardrobeEditPanel.OutfitLinkRequested += ChooseWardrobeNativeOutfit;
        wardrobeEditPanel.OutfitPreviewRequested += RequestNativeOutfitPreview;
        wardrobeEditPanel.OutfitColorRequested += (id, value) =>
        {
            if (wardrobeEditor is { } editor && editor.State.UnrealOutfit is { Palette: { } palette } outfit)
                ChangeWardrobe(editor, editor.State with { UnrealOutfit = outfit with { Palette = palette.WithColor(id, value) } });
        };
        wardrobeEditPanel.ImportRequested += () =>
        {
            if (busy || wardrobeEditor is null)
                return;
            using var dialog = new OpenFileDialog { Filter = "glTF 二进制模型 (*.glb)|*.glb", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = ImportWardrobeGlbAsync(dialog.FileName, wardrobeEditPanel.Slot);
        };
        wardrobeEditPanel.ImportPathRequested += path => _ = ImportWardrobeGlbAsync(path, wardrobeEditPanel.Slot);
        wardrobeEditPanel.HistoryRequested += StepWardrobeHistory;
        wardrobeEditPanel.ApplyRequested += () => _ = ApplyWardrobeEditAsync();
        wardrobeEditPanel.CancelRequested += () => _ = CancelWardrobeEditAsync();
    }

    internal Task BeginWardrobeEditAsync(WardrobeSlot slot = WardrobeSlot.Hair) =>
        CanImport && markingAnchor is null && dna is { } head && (!slot.UsesBody() || wholeCharacter is not null)
            ? operationTask = OpenWardrobeEditorAsync(head, slot) : Task.CompletedTask;

    private async Task OpenWardrobeEditorAsync(DnaDocument head, WardrobeSlot slot)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取人物与本地服饰", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            var editor = new WardrobeEditor(head, wholeCharacter, worker!.VisibleScene, camera);
            wardrobeEditPanel.Begin(editor.Original, slot, editor.Character is not null);
            bool whole = slot.UsesBody();
            bool wholePreview = editor.Character is not null;
            var controls = head.NeutralControls();
            var (face, view) = await Task.Run(() => EvaluateWardrobe(editor, controls, default, editor.State, wholePreview, current.Token),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            OpenAppearanceWorkspace(CharacterTool.Wardrobe);
            var framed = FrameWardrobe(whole ? view : face, whole);
            await worker.ShowAsync(view, ViewSize, framed, displayScene: whole ? null : face);
            if (closing)
                return;
            camera = framed;
            editor.Rendered = editor.Original;
            wardrobeEditor = editor;
            DisplayWardrobeState(editor);
            status.Text = "发型与服装 · 本地衣橱";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开衣橱"; }
        catch (Exception error)
        {
            status.Text = "无法打开衣橱";
            if (!closing)
                ShowError(error.Message, "发型与服装", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    internal void SetWardrobeChoice(WardrobeSlot slot, WardrobeChoice? choice)
    {
        if (wardrobeEditor is not { } editor || busy || closing || editor.Rig(slot) is null || choice?.IsValid(slot) == false)
            return;
        if (slot == WardrobeSlot.Hair && TryEmbeddedScalpChoice(editor, choice, out var authored))
        {
            ChangeWardrobe(editor, authored);
            return;
        }
        var next = editor.State.With(slot, choice);
        if (slot == WardrobeSlot.Hair && next.AuthoredGrooms is { Hair: { } mounted } links &&
            (EmbeddedCharacterMatches || mounted.Groom == UnrealGroomAsset.LocalLongStraight))
        {
            var remainder = links with { Hair = null };
            next = next with { AuthoredGrooms = remainder.IsEmpty ? null : remainder };
        }
        ChangeWardrobe(editor, next);
    }

    internal void SetWardrobeOutfit(WardrobeOutfitPreset? outfit)
    {
        if (wardrobeEditor is not { Character: not null } editor || busy || closing)
            return;
        var next = outfit is null
            ? editor.State with { Top = null, Bottom = null }
            : WearOutfitPreview(editor.State, outfit);
        ChangeWardrobe(editor, next);
    }

    private void SetWardrobeNativeOutfitWorn(bool worn)
    {
        if (wardrobeEditor is { Character: not null } editor && !busy && !closing && !viewportFailed &&
            editor.State.UnrealOutfit is not null)
            ChangeWardrobe(editor, editor.State with { UnrealOutfitRemoved = !worn });
    }

    private static WardrobeAppearance WearOutfitPreview(WardrobeAppearance wardrobe, WardrobeOutfitPreset outfit) => wardrobe with
    {
        Top = WardrobeCatalog.For(WardrobeSlot.Top).Single(preset => preset.Id == outfit.TopStyle).Choice,
        Bottom = WardrobeCatalog.For(WardrobeSlot.Bottom).Single(preset => preset.Id == outfit.BottomStyle).Choice
    };

    private void ChangeWardrobe(WardrobeEditor editor, WardrobeAppearance next)
    {
        if (next == editor.State)
            return;
        editor.Undo.Push(editor.State);
        editor.Redo.Clear();
        editor.State = next;
        editor.OutfitPreviewMessage = null;
        editor.SelectOutfitPreview();
        _ = RequestWardrobePreview(editor, 100);
    }

    private void StepWardrobeHistory(bool redo)
    {
        if (wardrobeEditor is not { } editor || busy)
            return;
        var from = redo ? editor.Redo : editor.Undo;
        var to = redo ? editor.Undo : editor.Redo;
        if (from.TryPop(out var next))
        {
            to.Push(editor.State);
            editor.State = next;
            editor.OutfitPreviewMessage = null;
            editor.SelectOutfitPreview();
            _ = RequestWardrobePreview(editor, 0);
        }
    }

    private void DisplayWardrobeState(WardrobeEditor editor)
    {
        wardrobeEditPanel.Display(editor.State, editor.Undo.Count != 0, editor.Redo.Count != 0,
            editor.HasChanges, editor.State == editor.Rendered);
        DisplayNativeOutfitPreviewState(editor);
        UpdateCharacterWorkspace();
    }

    internal Task PreviewWardrobeEditAsync() => wardrobeEditor is { } editor && !busy && !closing
        ? RequestWardrobePreview(editor, 0) : Task.CompletedTask;

    private Task RequestWardrobePreview(WardrobeEditor editor, int delay)
    {
        wardrobePreviewCancellation?.Cancel();
        var previous = wardrobePreviewTask;
        var current = new CancellationTokenSource();
        wardrobePreviewCancellation = current;
        DisplayWardrobeState(editor);
        return wardrobePreviewTask = RenderWardrobePreviewAsync(editor, previous, delay, current);
    }

    private async Task RenderWardrobePreviewAsync(WardrobeEditor editor, Task? previous, int delay,
        CancellationTokenSource current)
    {
        try
        {
            if (delay != 0)
                await Task.Delay(delay, current.Token);
            if (previous is not null)
                await previous;
            current.Token.ThrowIfCancellationRequested();
            if (wardrobeEditor != editor || busy || closing || viewportFailed)
                return;
            var requested = editor.State;
            var controls = wardrobeEditPanel.PreviewControls(editor.Head);
            bool whole = wardrobeEditPanel.Slot.UsesBody();
            bool wholePreview = editor.Character is not null;
            var pose = wardrobeEditPanel.Pose;
            wardrobeEditPanel.SetStatus("正在贴合并更新本地预览…");
            var (face, view) = await Task.Run(() => EvaluateWardrobe(editor, controls, pose, requested, wholePreview, current.Token),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            bool reframe = editor.Reframe;
            var nextCamera = reframe ? FrameWardrobe(whole ? view : face, whole) : camera;
            await worker!.ShowAsync(view, ViewSize, nextCamera, displayScene: whole ? null : face);
            current.Token.ThrowIfCancellationRequested();
            if (reframe)
            {
                editor.Reframe = false;
                camera = nextCamera;
                SyncLiveUnrealCamera();
            }
            editor.Rendered = requested;
            DisplayWardrobeState(editor);
            wardrobeEditPanel.SetStatus("已更新穿戴预览 · 可检查动作。");
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closing && wardrobePreviewCancellation == current)
            {
                wardrobeEditPanel.SetStatus(error.Message, error: true);
                status.Text = "穿戴预览失败 · 请在衣橱面板查看原因";
            }
        }
        finally
        {
            if (wardrobePreviewCancellation == current)
                wardrobePreviewCancellation = null;
            current.Dispose();
        }
    }

    private static (Scene Face, Scene View) EvaluateWardrobe(WardrobeEditor editor, float[] controls, BodyPose pose,
        WardrobeAppearance wardrobe, bool whole, CancellationToken token)
    {
        if (editor.Character is { } character && (whole || pose != default))
        {
            var (face, body) = character.EvaluateWardrobePose(editor.Head, controls, pose, wardrobe, token);
            return (face, whole ? WholeCharacter.Assemble(face, body) : face);
        }
        var head = editor.Head.EvaluateWardrobe(controls, wardrobe, token);
        return (head, head);
    }

    private Camera FrameWardrobe(Scene view, bool whole) => whole ?
        Camera.FrameFront(view.Minimum, view.Maximum, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX) : FrameHeadEditor(view);

    private async Task PrepareWardrobeAsync(WardrobeEditor editor, (WardrobeSlot Slot, WardrobeChoice Choice)[] pieces)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备服饰网格和骨骼绑定", keepLiveUnreal: true);
        try
        {
            await StopWardrobePreviewAsync();
            var prepared = await Task.Run(() => pieces.Select(piece =>
                WardrobeBuild.Piece(editor.Rig(piece.Slot)!, piece.Slot, piece.Choice, current.Token)).ToArray(), current.Token);
            current.Token.ThrowIfCancellationRequested();
            for (int index = 0; index < pieces.Length; index++)
            {
                var (slot, choice) = pieces[index];
                WardrobeBuild.KeepPrepared(editor.Rig(slot)!, slot, choice, prepared[index]);
            }
            wardrobeEditPanel.SetPrepared(pieces, ready: true);
            wardrobeEditPanel.SetStatus($"已准备 {string.Join("、", prepared.Select(piece => piece.Name))} · {prepared.Sum(piece => piece.Indices.Length / 3):N0} 个三角面");
            status.Text = "服饰已准备，可穿戴";
        }
        catch (OperationCanceledException) { status.Text = "已取消准备服饰"; }
        catch (Exception error)
        {
            wardrobeEditPanel.SetStatus(error.Message, error: true);
            status.Text = "无法准备服饰";
        }
        finally { FinishWardrobePreparation(); }
    }

    internal Task ImportWardrobeGlbAsync(string path, WardrobeSlot slot) => wardrobeEditor is { } editor &&
        !busy && !closing && !slot.IsFacialFiber() && editor.Rig(slot) is not null
            ? operationTask = ReadWardrobeGlbAsync(path, slot) : Task.CompletedTask;

    private async Task ReadWardrobeGlbAsync(string path, WardrobeSlot slot)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取本地服饰 GLB", keepLiveUnreal: true);
        try
        {
            await StopWardrobePreviewAsync();
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var asset = await Task.Run(() =>
            {
                var file = new FileInfo(path);
                if (!file.Extension.Equals(".glb", StringComparison.OrdinalIgnoreCase) || file.Length > 64 * 1024 * 1024)
                    throw new InvalidDataException("服饰需为不超过 64 MiB 的本地 GLB。");
                var source = GlbReader.Read(path, current.Token, progressSink);
                var name = Path.GetFileNameWithoutExtension(file.Name);
                if (name.Length > 100)
                    name = name[..100];
                var imported = new WardrobeLocalAsset(name, source.Vertices, source.Indices);
                imported.Validate(current.Token);
                return imported;
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            wardrobeEditPanel.AddLocal(slot, asset);
            wardrobeEditPanel.SetStatus("已添加本地服饰 · 请选择准备或穿戴。");
            status.Text = "本地服饰 GLB 已读入";
        }
        catch (OperationCanceledException) { status.Text = "已取消服饰导入"; }
        catch (Exception error)
        {
            wardrobeEditPanel.SetStatus(error.Message, error: true);
            status.Text = "服饰 GLB 导入失败";
        }
        finally { FinishWardrobePreparation(); }
    }

    private void FinishWardrobePreparation()
    {
        EndOperation();
        if (!closing && wardrobeEditor is { } editor && (editor.State != editor.Rendered || editor.Reframe))
            _ = RequestWardrobePreview(editor, 0);
    }

    internal Task ApplyWardrobeEditAsync() => wardrobeEditor is { } editor && !busy && !closing && !viewportFailed &&
        CanApplyWardrobeDraft
            ? operationTask = CommitWardrobeAsync(editor) : Task.CompletedTask;

    private async Task CommitWardrobeAsync(WardrobeEditor editor)
    {
        using var current = new CancellationTokenSource();
        bool refreshAuthoredLumen = editor.Original.AuthoredGrooms != editor.State.AuthoredGrooms;
        bool committed = false;
        BeginOperation(current, "应用穿戴并恢复原有表情与动作", keepLiveUnreal: true);
        try
        {
            await StopWardrobePreviewAsync();
            var wardrobe = editor.State;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            bool whole = showWholeCharacter;
            var (face, view) = await Task.Run(() => EvaluateWardrobe(editor, controls, pose, wardrobe, whole, current.Token),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(view, ViewSize, editor.Camera);
            if (closing)
                return;
            bool wasEmbedded = EmbeddedCharacterMatches;
            bool keepEmbedded = wasEmbedded && (EmbeddedLocalWardrobeCanPresent(wardrobe) ||
                embeddedScalpBaseline is { } staged && TryEmbeddedScalpWardrobe(staged, wardrobe, out _));
            editor.Head.WardrobeAppearance = wardrobe.IsEmpty ? null : wardrobe;
            if (baselineDna is not null)
                baselineDna.WardrobeAppearance = editor.Head.WardrobeAppearance;
            scene = face;
            camera = editor.Camera;
            embeddedWardrobeDetached = keepEmbedded;
            resumeLumenAfterEmbeddedEdit |= wasEmbedded && !keepEmbedded;
            currentLibraryCharacter = null;
            showOriginalCharacter = poseDirty = false;
            ShowParts(view);
            CloseWardrobeEditor();
            status.Text = "已应用穿戴 · 可另存人物或导出 UE 角色包";
            committed = true;
        }
        catch (OperationCanceledException) { status.Text = "已取消应用，可继续编辑穿戴"; }
        catch (Exception error)
        {
            status.Text = "应用穿戴失败";
            if (!closing)
                ShowError(error.Message, "发型与服装", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
        if (committed && refreshAuthoredLumen && !EmbeddedCharacterMatches && liveUnrealCancellation is null)
            RequestAutomaticLumenPreview();
    }

    internal Task CancelWardrobeEditAsync() => wardrobeEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeWardrobeAsync(editor) : Task.CompletedTask;

    private async Task RestoreBeforeWardrobeAsync(WardrobeEditor editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "恢复穿戴编辑前的画面", keepLiveUnreal: true);
        try
        {
            await StopWardrobePreviewAsync();
            uploading = true;
            cancel.Enabled = false;
            await worker!.ShowAsync(editor.Previous, ViewSize, editor.Camera);
            editor.Head.NativeOutfitPreview = editor.OriginalOutfitPreview;
            camera = editor.Camera;
            CloseWardrobeEditor();
            status.Text = "已取消穿戴编辑";
        }
        catch (Exception error)
        {
            status.Text = "恢复穿戴预览失败";
            if (!closing)
                ShowError(error.Message, "退出衣橱", error);
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private async Task StopWardrobePreviewAsync()
    {
        wardrobePreviewCancellation?.Cancel();
        if (wardrobePreviewTask is { } previewing)
            await previewing;
    }

    private void CloseWardrobeEditor()
    {
        if (wardrobeEditor is { } editor)
            foreach (var slot in Enum.GetValues<WardrobeSlot>())
                if (editor.Rig(slot) is { } rig)
                    WardrobeBuild.ReleasePrepared(rig, slot);
        wardrobeEditor = null;
        wardrobeEditPanel.SetNativeOutfitThumbnail(null, null);
        info.Text = Hint;
    }
}
