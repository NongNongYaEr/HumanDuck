using System.Drawing;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly CharacterLibrary characterLibrary;
    private readonly ToolStripDropDownButton libraryMenu = new("人物库") { Enabled = false };
    private readonly ToolStripMenuItem browseLibrary = new("浏览人物库…");
    private readonly ToolStripMenuItem resumeLibraryFusion = new("按原配比继续融合…")
    {
        Enabled = false,
        ToolTipText = "沿用当前外观，按原始底模和配比重建头身。如需保留后续雕刻或身形调整，请在人物融合中用当前人物作底。"
    };
    private readonly ToolStripMenuItem saveLibrary = new("保存当前人物…") { Enabled = false };
    private readonly ToolStripMenuItem saveNewLibrary = new("另存为新人物…") { Enabled = false };
    private readonly ToolStripMenuItem rescueProjectCopy = new("另存工程为…") { Available = false };
    private LibraryCharacter? currentLibraryCharacter;
    private (Guid Revision, SculptDraft Draft)? savedLibrarySculpt;
    private SculptDraft? LibrarySculptDraft => savedLibrarySculpt is { } saved &&
        currentLibraryCharacter?.Revision == saved.Revision ? saved.Draft : null;
    private SculptDraft? CurrentSavedSculptDraft => CurrentProjectSculpt ?? LibrarySculptDraft;

    private void WireLibraryMenu()
    {
        libraryMenu.DropDownItems.AddRange([browseLibrary, resumeLibraryFusion, saveLibrary, saveNewLibrary, rescueProjectCopy]);
        rescueProjectCopy.Click += (_, _) => ChooseFitProjectDestination();
        browseLibrary.Click += (_, _) =>
        {
            if (CanImport)
                operationTask = BrowseLibraryAsync();
        };
        resumeLibraryFusion.Click += (_, _) => _ = ResumeLibraryFusionAsync();
        saveLibrary.Click += async (_, _) => await ChooseLibraryNameAsync(asNew: false);
        workspaceSave.Click += async (_, _) => await SaveWorkspaceAsync();
        saveNewLibrary.Click += async (_, _) => await ChooseLibraryNameAsync(asNew: true);
    }

    private void UpdateLibraryButtons()
    {
        bool canSaveDraft = CanSaveSculptDraft;
        browseLibrary.Enabled = CanImport;
        libraryMenu.Enabled = markingAnchor is null && (canSaveDraft || CanSaveCommittedDocument && (dna is not null || DnaDocument.IsAvailable));
        startPage.Library.Enabled = browseLibrary.Enabled;
        saveNewLibrary.Enabled = saveLibrary.Enabled = libraryMenu.Enabled && wholeCharacter is not null && dna is not null;
        bool project = activeFitProject is not null;
        rescueProjectCopy.Available = viewportFailed && project && CanWriteFitProject;
        bool apply = CanApplyAndSaveProject;
        workspaceSave.Enabled = project || NewHeadProject ? CanWriteFitProject || apply :
            RescueHeadDna ? CanSaveCommittedDocument : saveLibrary.Enabled;
        workspaceSave.Text = project ? (apply ? "应用并保存工程" : "保存工程") : NewHeadProject ? "保存工程…" :
            RescueHeadDna ? "另存头部 DNA" : sculptSession is not null ? "保存雕刻稿" : "保存人物";
        workspaceSave.ToolTipText = project ? $"保存到 {activeFitProject!.Path}（Ctrl+S）" :
            NewHeadProject ? "保存当前头部拟合工程（Ctrl+S）" : RescueHeadDna ? "另存已应用的头部 DNA（Ctrl+S）" :
            sculptSession is not null ? "将整人雕刻稿保存到人物库（Ctrl+S）" :
            HasCharacterDraft() ? "先应用本次编辑，再保存人物" : "保存到本机人物库（Ctrl+S）";
        if (viewportFailed && !canSaveDraft && HasCharacterDraft())
        {
            workspaceSave.Text = "保存已应用版本";
            workspaceSave.ToolTipText = (project ? activeFitProject!.Path : NewHeadProject ? "另存拟合工程" :
                RescueHeadDna ? "另存头部 DNA" : "存入人物库") + " · 保存已应用的修改，当前工具草稿仍留在编辑器中";
        }
        resumeLibraryFusion.Enabled = CanImport && saveLibrary.Enabled && wholeCharacter?.Fusion is { IsValid: true };
        saveLibrary.Text = sculptSession is not null ? "存雕刻稿到人物库…" : project ? "存入人物库" :
            currentLibraryCharacter is null ? "保存当前人物…" : "保存当前人物";
        libraryMenu.ToolTipText = currentLibraryCharacter is { } entry
            ? $"当前库中人物：{entry.Name}" : "保存和打开本机离线人物";
        RefreshProjectTitle();
    }

    internal async Task ResumeLibraryFusionAsync()
    {
        if (!CanImport || !CanNavigateCharacterTools || importFitInspection || dna is null ||
            wholeCharacter is not { Fusion: { IsValid: true } origin } character)
            return;
        var previous = CurrentWorkspacePage;
        resumedFusionBase = (origin.First, origin.DonorRevisions?.First);
        try
        {
            await BeginFusionAsync(origin.First, origin.Second, origin.Third, origin.Ratios, origin.DonorRevisions,
                character.FusionBase, origin.Additional);
        }
        finally
        {
            if (fusionEditor is null)
                resumedFusionBase = null;
        }
        if (!closing && fusionEditor is not null)
        {
            if (origin.Directions is { } directions)
                fusionData.RestoreDirections(directions);
            PushWorkspacePage(previous);
            UpdateCharacterWorkspace();
        }
    }

    private async Task<bool> ChooseLibraryNameAsync(bool asNew)
    {
        bool saveSculpt = CanSaveSculptDraft;
        if ((!CanSaveCommittedDocument && !saveSculpt) || wholeCharacter is null)
            return false;
        asNew |= saveSculpt && LibrarySculptDraft is null;
        if (!asNew && currentLibraryCharacter is { } existing)
        {
            return await SaveLibraryCharacterAsync(existing.Name, asNew: false);
        }
        string title = saveSculpt ? "保存雕刻稿到人物库" : "在人物库中新建人物";
        using var dialog = new Form { Text = title, ClientSize = new Size(460, 166),
            AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false,
            MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterParent };
        StudioStyle.Dialog(dialog);
        string proposed = displayedName ?? "未命名人物";
        var name = new TextBox { Text = proposed[..Math.Min(80, proposed.Length)], MaxLength = 80,
            AccessibleName = "人物名称", Dock = DockStyle.Top, Margin = new Padding(0, 9, 0, 9) };
        StudioStyle.Input(name);
        var save = StudioStyle.Button(saveSculpt ? "保存雕刻稿" : "保存人物", primary: true);
        save.DialogResult = DialogResult.OK;
        var close = StudioStyle.Button("取消");
        close.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([save, close]);
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        rows.Controls.Add(StudioStyle.Heading(title));
        rows.Controls.Add(name);
        var note = StudioStyle.Label("人物名称最多 80 个字符。", StudioStyle.Muted);
        rows.Controls.Add(note);
        rows.Controls.Add(buttons);
        dialog.Controls.Add(rows);
        dialog.AcceptButton = save;
        dialog.CancelButton = close;
        name.TextChanged += (_, _) => ValidateName();
        ValidateName();
        dialog.Shown += (_, _) => { name.Focus(); name.SelectAll(); };
        return dialog.ShowDialog(this) == DialogResult.OK && await SaveLibraryCharacterAsync(name.Text.Trim(), asNew);

        void ValidateName()
        {
            save.Enabled = CharacterLibrary.ValidName(name.Text.Trim());
            note.Text = !save.Enabled ? "请输入有效的人物名称。" :
                saveSculpt ? "在人物库新建一位人物，保存底图、雕刻形状和遮罩。" : "以此名称新建一位人物，保存头部、身体和绑定。";
        }
    }

    private async Task BrowseLibraryAsync()
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "正在读取本机人物库", keepLiveUnreal: true);
        progress.Style = ProgressBarStyle.Marquee;
        LibraryCharacter[] entries;
        int unreadable;
        try
        {
            (entries, unreadable) = await Task.Run(() => characterLibrary.List(current.Token), current.Token);
            current.Token.ThrowIfCancellationRequested();
            status.Text = $"人物库 · {entries.Length} 个角色";
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消读取人物库";
            return;
        }
        catch (Exception error)
        {
            status.Text = "人物库读取失败";
            if (!closing)
                ShowError(error.Message, "人物库", error);
            return;
        }
        finally
        {
            progress.Style = ProgressBarStyle.Continuous;
            EndOperation();
        }
        if (!CanImport)
            return;
        using var dialog = new CharacterLibraryDialog(entries, unreadable);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Selected is { } selected)
            await OpenLibraryCharacterAsync(selected.Id);
    }

    internal Task<bool> SaveLibraryCharacterAsync(string name, bool asNew = false)
    {
        if ((!CanSaveCommittedDocument && !CanSaveSculptDraft) || markingAnchor is not null ||
            wholeCharacter is not { } character || dna is not { } head)
            return Task.FromResult(false);
        bool copy = asNew || CanSaveSculptDraft && LibrarySculptDraft is null;
        var write = WriteLibraryCharacterAsync(copy ? null : currentLibraryCharacter, name, head, character);
        operationTask = write;
        return write;
    }

    private async Task<bool> WriteLibraryCharacterAsync(LibraryCharacter? previous, string name,
        DnaDocument head, WholeCharacter character, bool adopt = true)
    {
        using var current = new CancellationTokenSource();
        bool captureSculpt = adopt && CanSaveSculptDraft;
        BeginOperation(current, "准备保存整人到人物库", keepLiveUnreal: true, requiresViewport: false);
        try
        {
            var sculpt = captureSculpt ? sculptSession : null;
            SculptDraft? sculptDraft = captureSculpt ? CaptureCurrentSculpt() : adopt ? CurrentSavedSculptDraft : null;
            if (!viewportFailed && poseTask is { } posing)
                await posing;
            float[] facePose = dnaControls.Snapshot();
            BodyPose bodyPose = bodyPosePanel.Pose;
            var viewportLook = ViewportLightForDocument;
            var viewportDisplay = viewportDisplaySettings;
            var headFit = fitComparison is { } fit
                ? new LibraryHeadFit(fit, baselineDna, fitAnchors.OrderBy(pair => pair.Key)
                    .Select(pair => new ProjectAnchor(pair.Key, pair.Value)).ToArray())
                : null;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var written = adopt ? CaptureDocumentSavePoint() : null;
            var saved = await Task.Run(() => characterLibrary.Save(previous, name, head, character, facePose,
                bodyPose, headFit, CreateFitScratch, current.Token, progressSink, head.Appearance, head.SurfaceAppearance,
                viewportLook, viewportDisplay, sculptDraft), current.Token);
            if (adopt)
            {
                if (EmbeddedCharacterMatches && libraryLumenSource is { } staged)
                {
                    if (sculptDraft is null && EmbeddedGeometryRole(worker!.VisibleScene) is not null)
                        embeddedGeometrySaves[saved.Id] = saved.Revision;
                    libraryLumenSource = (staged.Head, staged.Character,
                        staged.Role with { Id = saved.Id, Revision = saved.Revision }, staged.Neutral);
                    embeddedWardrobeDetached = false;
                }
                currentLibraryCharacter = saved;
                savedLibrarySculpt = sculptDraft is null ? null : (saved.Revision, sculptDraft);
                if (sculpt is not null && sculptDraft is not null && ReferenceEquals(sculptSession, sculpt))
                {
                    sculpt!.DraftSaved = true;
                    sculptPanel.SetMessage("整人雕刻稿已保存。可以继续编辑或生成绑定 DNA。");
                }
                if (activeFitProject is null)
                {
                    savedDocument = written;
                    displayedName = saved.Name;
                    Text = $"Human鸭 — {saved.Name}";
                }
            }
            status.Text = sculptDraft is null ? $"已保存到离线人物库 · {saved.Name}" : $"已保存整人雕刻稿 · {saved.Name}";
            if (characterPresetsOpen && !closing)
                await ReadCharacterPresetEntriesAsync();
            return true;
        }
        catch (OperationCanceledException) { status.Text = "已取消保存人物"; }
        catch (Exception error)
        {
            status.Text = "人物保存失败";
            if (!closing)
                ShowError(error.Message, "保存人物", error);
        }
        finally { EndOperation(); }
        return false;
    }

    internal Task OpenLibraryCharacterAsync(Guid id) => CanImport && markingAnchor is null
        ? operationTask = ReadLibraryCharacterAsync(id) : Task.CompletedTask;

    internal static Task<OpenedLibraryCharacter> PreloadLibraryCharacterAsync(CharacterLibrary library, Guid id,
        CancellationToken token) => Task.Run(() => library.Read(id, CreateFitScratch, token, new Progress<ImportProgress>(),
            identifyForLumen: true), token);

    internal Task? OpenPreloadedLibraryCharacterAsync(Guid id, CancellationTokenSource cancellationSource,
        Task<OpenedLibraryCharacter> prepared) => CanImport && markingAnchor is null
        ? operationTask = ReadLibraryCharacterAsync(id, preloading: cancellationSource, prepared: prepared) : null;

    private async Task<bool> ReadLibraryCharacterAsync(Guid id, LibraryCharacter? preset = null,
        CancellationTokenSource? preloading = null, Task<OpenedLibraryCharacter>? prepared = null)
    {
        bool checkedBeforeRead = preset is null && prepared is null;
        if (checkedBeforeRead && !CanReplaceDocument())
            return false;
        using var localCancellation = preloading is null ? new CancellationTokenSource() : null;
        var current = preloading ?? localCancellation!;
        var switchSession = preset is null && liveUnrealSession is { CanSwitchLibraryCharacter: true } running ? running : null;
        BeginOperation(current, preset is null ? "准备打开库中人物" : "准备应用整人预设", keepLiveUnreal: switchSession is not null);
        OpenedLibraryCharacter? pending = null;
        SculptDraft? restoreDraft = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            pending = prepared is null
                ? await Task.Run(() => characterLibrary.Read(id, CreateFitScratch, current.Token, progressSink,
                    identifyForLumen: preset is null), current.Token)
                : await prepared;
            current.Token.ThrowIfCancellationRequested();
            if (preset is not null && pending.Entry.Revision != preset.Revision)
                throw new InvalidDataException("此预设已更新，请刷新人物库后重新选择。");
            bool stagedAuthoredGrooms = embeddedWorkspace is { } staged && pending.PackageSha256 == staged.PackageSha256 &&
                staged.AuthoredGroomSlots.Length > 0;
            bool originalEmbeddedPackage = embeddedWorkspace is { PackageSha256: not null } embedded && pending.PackageSha256 == embedded.PackageSha256;
            var role = pending.LumenRole(useNativeFacialGrooms, allowAuthoredGrooms: stagedAuthoredGrooms);
            if (preset is null && embeddedWorkspace is { PackageSha256: not null, ScalpGroomVariants.Count: > 0 } scalpStage &&
                pending.Head.WardrobeAppearance is { } wardrobe &&
                wardrobe.WornUnrealOutfit is null)
            {
                if (stagedAuthoredGrooms)
                {
                    var opened = pending;
                    embeddedScalpAnchor = await Task.Run(() => ReadEmbeddedScalpAnchor(opened, current.Token), current.Token);
                    embeddedScalpBaseline = wardrobe;
                }
                else if (embeddedScalpBaseline is { } original && embeddedScalpAnchor is { } anchor &&
                    TryEmbeddedScalpWardrobe(original, wardrobe, out _))
                {
                    var opened = pending;
                    var candidate = await Task.Run(() => ReadEmbeddedScalpAnchor(opened, current.Token), current.Token);
                    // The staged body and compatible wardrobe can also present another bound face through the live shape writer.
                    bool transferableFace = candidate.Body == anchor.Body && opened.Head.MaterialInstances is null &&
                        opened.SculptDraft is null && opened.Character.Fusion is null && EmbeddedSupportsAppearanceDrafts &&
                        embeddedTextureBaseline is not null && embeddedLibrary?.ApplyShape is not null &&
                        embeddedGeometryWriter?.SupportsEmbeddedShape(opened.Preview) == true;
                    if (candidate == anchor || transferableFace)
                    {
                        stagedAuthoredGrooms = true;
                        role = new(pending.Entry.Id, pending.Entry.Revision, scalpStage.PackageSha256, useNativeFacialGrooms);
                    }
                }
            }
            if (preset is null && embeddedWorkspace is { PackageSha256: not null } geometryStage && embeddedLibrary?.ApplyShape is not null &&
                embeddedGeometrySaves.GetValueOrDefault(pending.Entry.Id) == pending.Entry.Revision &&
                embeddedGeometryWriter?.SupportsEmbeddedShape(pending.Preview) == true)
            {
                stagedAuthoredGrooms = true;
                role = new(pending.Entry.Id, pending.Entry.Revision, geometryStage.PackageSha256, useNativeFacialGrooms);
            }
            Scene? embeddedNeutral = null;
            if (preset is null && originalEmbeddedPackage && embeddedGeometryBaseline is null)
            {
                var opened = pending;
                embeddedNeutral = opened.NeutralLumenPreview ?? await Task.Run(() => opened.Character.Evaluate(opened.Head,
                    opened.Head.NeutralControls(), default).Preview, current.Token);
            }
            UnrealLiveRoleSelection? nextLive = null;
            if (role is not null && !stagedAuthoredGrooms && switchSession is not null &&
                await switchSession.FindCachedRoleAsync(role, current.Token) is { } asset)
            {
                var opened = pending;
                var neutral = opened.NeutralLumenPreview ?? await Task.Run(() => opened.Character.Evaluate(opened.Head,
                    opened.Head.NeutralControls(), default).Preview, current.Token);
                nextLive = new(asset, neutral, UnrealCharacterPackage.LiveAppearance(opened.Head.Appearance,
                    opened.Head.SurfaceAppearance, opened.Head.MaterialMaps));
            }
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备整人预览";
            var size = ViewSize;
            var nextCamera = Camera.Fit(pending.Preview, size, viewportLens, mirrorX: pending.HeadFit is null);
            var previous = preset is null ? null : CapturePresetDocument();
            var fitView = pending.HeadFit?.Initial is null ? FitReviewView.Baseline : FitReviewView.Corrected;
            string? outfitIssue = pending.NativeOutfitPreviewIssue;
            var applied = preset is null || pending.SculptDraft is not null ? null : new PresetDocumentState(pending.Head, pending.Character,
                pending.Face, pending.Preview, nextCamera)
            {
                HeadFit = pending.HeadFit,
                RequestedView = fitView,
                DisplayedView = fitView,
                FacePose = pending.FacePose,
                BodyPose = pending.BodyPose,
                ViewportLook = pending.ViewportLook,
                ViewportDisplay = pending.ViewportDisplay,
                ShowWhole = true,
                Name = pending.Entry.Name,
                Title = $"Human鸭 — {pending.Entry.Name}",
                Info = Hint,
                Inspector = pending.Character.Review is null ? null : wholeFitTab
            };
            if (applied is not null)
            {
                if (!await ShowAndAdoptPresetDocumentAsync(applied, previous!))
                    return false;
                pending = null;
                RecordAppliedPreset(previous!);
                status.Text = outfitIssue is null ? $"已应用预设 · {displayedName}" : $"已应用预设 · {outfitIssue}";
                return true;
            }

            if (!checkedBeforeRead && !CanReplaceDocument())
                return false;
            await worker!.ShowAsync(pending.Preview, size, nextCamera);
            if (closing)
                return false;

            ClearPresetHistory();
            if (pending.SculptDraft is not null && characterPresetsOpen)
                CloseCharacterPresets();
            embeddedLibraryTransfer = stagedAuthoredGrooms && EmbeddedLumenVisible;
            try { ResetWholeCharacter(); }
            finally { embeddedLibraryTransfer = false; }
            fitComparison?.DeleteSource();
            ResetAnchorSession();
            fitComparison = pending.HeadFit?.Fit;
            baselineDna = pending.HeadFit?.Initial;
            foreach (var anchor in pending.HeadFit?.Anchors ?? [])
                fitAnchors.Add(anchor.Corner, anchor.Point);
            reviewViewRequested = reviewViewDisplayed = LatestFitView;
            BindFace(pending.Head, pending.FacePose);
            wholeCharacter = pending.Character;
            currentLibraryCharacter = pending.Entry;
            restoreDraft = pending.SculptDraft;
            savedLibrarySculpt = restoreDraft is null ? null : (pending.Entry.Revision, restoreDraft);
            libraryLumenSource = role is null ? null : (pending.Head, pending.Character, role, pending.NeutralLumenPreview);
            if (embeddedNeutral is not null)
                InitializeEmbeddedGeometryBaseline(embeddedNeutral);
            embeddedWardrobeDetached = false;
            showWholeCharacter = true;
            bodyPosePanel.SetPose(pending.BodyPose, notify: false);
            poseDirty = false;
            scene = pending.Face;
            camera = nextCamera;
            RestoreViewportLook(pending.ViewportLook, pending.ViewportDisplay);
            if (EmbeddedUsesNativeGrooms && EmbeddedCharacterMatches && viewportDisplaySettings.AlwaysUseHairCards)
                ApplyViewportDisplay(viewportDisplaySettings with { AlwaysUseHairCards = false });
            RestoreViewportBookmarks();
            RememberDocument();
            displayedName = pending.Entry.Name;
            Text = $"Human鸭 — {displayedName}";
            ShowParts(pending.Preview);
            bool switched = nextLive is not null && switchSession is not null &&
                QueueLiveLibraryCharacter(switchSession, nextLive, pending.Preview, pending.NeutralLumenPreview is null);
            pending = null;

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
            if (wholeCharacter.Review is { } review)
                BindWholeMeasures(review);
            else
                tabs.SelectedIndex = 0;
            status.Text = switched ? $"UE Lumen 正在切换人物 · {displayedName}" : outfitIssue is null
                ? $"已打开库中人物 · {displayedName}" : $"已打开库中人物 · {outfitIssue}";
            info.Text = Hint;
            if (!switched)
            {
                if (switchSession is not null && ReferenceEquals(liveUnrealSession, switchSession))
                    StopLiveUnrealPreview(refresh: false);
                RequestAutomaticLumenPreview();
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = preset is null ? "已取消打开人物" : "已取消应用预设";
            return false;
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                if (preset is null)
                {
                    status.Text = "人物打开失败";
                    ShowError(error.Message, "打开人物", error);
                }
                else
                    status.Text = $"应用预设失败 · {error.Message}";
            }
            return false;
        }
        finally
        {
            pending?.Dispose();
            uploading = false;
            EndOperation();
            if (restoreDraft is not null && !closing && dna is { } draftHead)
                await OpenSculptEditorAsync(draftHead, wholeCharacter, restoreDraft);
        }
    }
}
