namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record PresetDocumentState(DnaDocument? Head, WholeCharacter? Character, Scene? Model,
        Scene Visible, Camera Camera) : IDisposable
    {
        internal LibraryCharacter? LibraryEntry { get; init; }
        internal OpenProject? Project { get; init; }
        internal StoredSculpt? ProjectDraft { get; init; }
        internal DocumentSavePoint? Saved { get; init; }
        internal (Guid Revision, SculptDraft Draft)? LibraryDraft { get; init; }
        internal LibraryHeadFit? HeadFit { get; init; }
        internal FitReviewView RequestedView { get; init; }
        internal FitReviewView DisplayedView { get; init; }
        internal string AnchorResult { get; init; } = "";
        internal float[] FacePose { get; init; } = [];
        internal BodyPose BodyPose { get; init; }
        internal ViewportLight ViewportLook { get; init; }
        internal ViewportDisplaySettings ViewportDisplay { get; init; }
        internal ViewportCameraBookmark?[]? CameraBookmarks { get; init; }
        internal bool PoseDirty { get; init; }
        internal bool ShowWhole { get; init; }
        internal bool ShowOriginal { get; init; }
        internal string? Name { get; init; }
        internal string Title { get; init; } = "Human鸭";
        internal string? Info { get; init; }
        internal TabPage? Inspector { get; init; }
        internal int FaceSection { get; init; }

        public void Dispose()
        {
            Character?.Dispose();
            Head?.Dispose();
            HeadFit?.Initial?.Dispose();
            HeadFit?.Fit.DeleteSource();
        }
    }

    private const int PresetHistoryLimit = 8;
    private readonly List<PresetDocumentState> presetUndo = new(PresetHistoryLimit);
    private readonly List<PresetDocumentState> presetRedo = new(PresetHistoryLimit);
    private (DnaDocument? Head, DnaDocument? Body, Scene? Raw) presetHistoryDocument;

    private bool CanUndoPresetApply => characterPresetsOpen && CanImport && markingAnchor is null && presetUndo.Count > 0;
    private bool CanRedoPresetApply => characterPresetsOpen && CanImport && markingAnchor is null && presetRedo.Count > 0;

    internal Task UndoPresetApplyAsync() => CanUndoPresetApply
        ? operationTask = MovePresetHistoryAsync(redo: false) : Task.CompletedTask;

    internal Task RedoPresetApplyAsync() => CanRedoPresetApply
        ? operationTask = MovePresetHistoryAsync(redo: true) : Task.CompletedTask;

    private void InvalidatePresetHistoryIfDocumentChanged()
    {
        if (presetUndo.Count == 0 && presetRedo.Count == 0)
            return;
        var (head, body, raw) = presetHistoryDocument;
        if (!ReferenceEquals(head, dna) || !ReferenceEquals(body, wholeCharacter?.Body) ||
            (dna is null && !ReferenceEquals(raw, scene)))
            ClearPresetHistory();
    }

    private void ClearPresetHistory()
    {
        DisposePresetStates(presetUndo);
        DisposePresetStates(presetRedo);
        presetHistoryDocument = default;
    }

    private static void DisposePresetStates(List<PresetDocumentState> states)
    {
        foreach (var state in states)
            state.Dispose();
        states.Clear();
    }

    // The active document owns these references until a replacement has been uploaded successfully.
    private PresetDocumentState CapturePresetDocument() => new(dna, wholeCharacter, scene, worker!.VisibleScene, camera)
    {
        LibraryEntry = currentLibraryCharacter,
        Project = activeFitProject,
        ProjectDraft = projectSculpt,
        Saved = savedDocument,
        LibraryDraft = savedLibrarySculpt,
        HeadFit = fitComparison is { } fit ? new(fit, baselineDna,
            fitAnchors.Select(pair => new ProjectAnchor(pair.Key, pair.Value)).ToArray()) : null,
        RequestedView = reviewViewRequested,
        DisplayedView = reviewViewDisplayed,
        AnchorResult = anchorResult,
        FacePose = dnaControls.Snapshot(),
        BodyPose = bodyPosePanel.Pose,
        ViewportLook = ViewportLightForDocument,
        ViewportDisplay = viewportDisplaySettings,
        CameraBookmarks = viewportBookmarks.ToArray(),
        PoseDirty = poseDirty,
        ShowWhole = showWholeCharacter,
        ShowOriginal = showOriginalCharacter,
        Name = displayedName,
        Title = Text,
        Info = info.Text,
        Inspector = tabs.SelectedTab,
        FaceSection = faceBoardSection.SelectedIndex
    };

    private void AdoptPresetDocument(PresetDocumentState state)
    {
        // The outgoing snapshot retains its resources. BindFace must not dispose its head.
        dna = null;
        wholeCharacter = state.Character;
        fitComparison = state.HeadFit?.Fit;
        baselineDna = state.HeadFit?.Initial;
        currentLibraryCharacter = state.LibraryEntry;
        savedLibrarySculpt = state.LibraryDraft;
        activeFitProject = state.Project;
        projectSculpt = state.ProjectDraft;
        savedDocument = state.Saved;
        scene = state.Model;
        camera = state.Camera;
        displayedName = state.Name;
        showWholeCharacter = state.ShowWhole;
        showOriginalCharacter = state.ShowOriginal;
        reviewViewRequested = state.RequestedView;
        reviewViewDisplayed = state.DisplayedView;
        presetHistoryDocument = (state.Head, state.Character?.Body, state.Head is null ? state.Model : null);

        EndAnchorMarking();
        fitAnchors.Clear();
        foreach (var anchor in state.HeadFit?.Anchors ?? [])
            fitAnchors.Add(anchor.Corner, anchor.Point);
        anchorResult = state.AnchorResult;
        BindFace(state.Head, state.FacePose);
        if (state.FaceSection >= 0 && state.FaceSection < faceBoardSection.Items.Count)
            faceBoardSection.SelectedIndex = state.FaceSection;
        bodyPosePanel.SetPose(state.BodyPose, notify: false);
        RestoreViewportLook(state.ViewportLook, state.ViewportDisplay);
        RestoreViewportBookmarks(state.CameraBookmarks);
        poseDirty = state.PoseDirty;
        Text = state.Title;
        info.Text = state.Info ?? Hint;
        ShowParts(state.Visible);

        if (fitComparison is { } fit)
        {
            fitReviewPanel.Bind(fit);
            fitReviewPanel.ShowView(reviewViewDisplayed);
            UpdateAnchorPanel();
            if (!tabs.TabPages.Contains(fitReviewTab))
                tabs.TabPages.Insert(1, fitReviewTab);
        }
        else
            tabs.TabPages.Remove(fitReviewTab);
        if (wholeCharacter?.Review is { } review)
            BindWholeMeasures(review, select: false);
        else
            tabs.TabPages.Remove(wholeFitTab);
        UpdateBodyPoseTab();
        if (state.Inspector is { } inspector && tabs.TabPages.Contains(inspector))
            tabs.SelectedTab = inspector;
        else
            tabs.SelectedIndex = 0;
    }

    private void RecordAppliedPreset(PresetDocumentState previous)
    {
        DisposePresetStates(presetRedo);
        if (presetUndo.Count == PresetHistoryLimit)
        {
            presetUndo[0].Dispose();
            presetUndo.RemoveAt(0);
        }
        presetUndo.Add(previous);
    }

    private async Task<bool> ShowAndAdoptPresetDocumentAsync(PresetDocumentState target, PresetDocumentState previous)
    {
        var view = worker!;
        await view.ShowAsync(target.Visible, ViewSize, target.Camera);
        if (closing)
            return false;
        try
        {
            AdoptPresetDocument(target);
        }
        catch
        {
            AdoptPresetDocument(previous);
            await view.ShowAsync(previous.Visible, ViewSize, previous.Camera);
            throw;
        }
        RequestAutomaticLumenPreview();
        return true;
    }

    private async Task MovePresetHistoryAsync(bool redo)
    {
        using var current = new CancellationTokenSource();
        string action = redo ? "重做预设应用" : "撤销预设应用";
        BeginOperation(current, $"正在{action}");
        try
        {
            if (poseTask is { } posing)
                await posing;
            current.Token.ThrowIfCancellationRequested();
            var from = redo ? presetRedo : presetUndo;
            var to = redo ? presetUndo : presetRedo;
            if (from.Count == 0)
                return;
            var target = from[^1];
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(target, previous))
                return;

            from.RemoveAt(from.Count - 1);
            to.Add(previous);
            status.Text = $"已{action} · {displayedName ?? "空工作区"}";
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = $"已取消{action}";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"{action}失败 · {error.Message}";
        }
        finally
        {
            uploading = false;
            EndOperation();
            if (characterPresetsOpen && !closing && !viewportFailed)
                characterPresetPanel.SetHint(status.Text ?? action);
        }
    }
}
