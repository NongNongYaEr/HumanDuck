namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly CharacterWorkspace characterWorkspace = new();
    private readonly Panel workspaceDivider = new() { Dock = DockStyle.Left, Cursor = Cursors.VSplit,
        Visible = false, BackColor = StudioStyle.Border, Name = "characterWorkspaceDivider",
        AccessibleName = "拖动调整编辑面板宽度，双击恢复默认" };
    private int preferredWorkspaceWidth;
    private bool characterWorkspaceOpen, characterWorkspaceSwitching;
    private bool materialWorkspaceOpen, wardrobeWorkspaceOpen;
    private CharacterToolSwitch? characterToolSwitch;
    private readonly List<WorkspacePage> workspaceHistory = [];
    private bool changingWorkspaceSubpage;

    private readonly record struct WorkspacePage(CharacterTool? Tool, SurfacePage Surface = SurfacePage.Skin,
        WardrobeSlot Slot = WardrobeSlot.Hair, MouthPage Mouth = MouthPage.TeethShape)
    {
        internal string Caption => Tool switch
        {
            null => "主视图",
            CharacterTool.Surface => Surface switch { SurfacePage.Eyes => "眼睛", SurfacePage.Makeup => "妆容", _ => "皮肤" },
            CharacterTool.Wardrobe => Slot.Label(),
            CharacterTool.Mouth or CharacterTool.MaterialMouth => Mouth switch
            {
                MouthPage.LashStyle => "睫毛款式", MouthPage.TeethMaterial => "牙齿材质",
                MouthPage.LashMaterial => "睫毛材质", _ => "牙齿与睫毛"
            },
            { } tool => CharacterWorkspace.ToolName(tool)
        };
    }

    private sealed record CharacterToolSwitch(WorkspacePage Page, int? BackIndex, Func<Task>? Open);

    private CharacterTool? ActiveCharacterTool => headEditor is { } head
        ? (head.Sculpt ? CharacterTool.Sculpt : CharacterTool.Transform)
        : bodyEditor is not null ? CharacterTool.Body
        : sculptSession is not null ? CharacterTool.FreeSculpt
        : fusionEditor is not null || fusionSelectionOpen ? CharacterTool.Blend
        : mouthEditor is not null ? materialWorkspaceOpen ? CharacterTool.MaterialMouth : CharacterTool.Mouth
        : surfaceEditor is not null ? CharacterTool.Surface
        : textureEditor is not null ? CharacterTool.Texture
        : wardrobeEditor is not null ? CharacterTool.Wardrobe
        : characterPresetsOpen ? CharacterTool.Presets
        : characterImportOpen ? CharacterTool.Import : outputWorkspaceTool;

    private WorkspacePage CurrentWorkspacePage => characterWorkspaceOpen ? VisibleWorkspacePage : default;

    private void UpdateWorkflowStep(CharacterTool? tool) => workflowBar.SetActiveStep(tool switch
    {
        _ when animationSession is not null => 3,
        CharacterTool.Presets or CharacterTool.Import => 0,
        CharacterTool.HeadBody or CharacterTool.Blend or CharacterTool.Transform or CharacterTool.Sculpt or
            CharacterTool.FreeSculpt or CharacterTool.Body or CharacterTool.Mouth => 1,
        CharacterTool.Material or CharacterTool.Surface or CharacterTool.Texture or CharacterTool.MaterialMouth or
            CharacterTool.WardrobeHome or CharacterTool.Wardrobe => 2,
        CharacterTool.Export or CharacterTool.Assembly => 3,
        _ when !HasViewportScene || markingAnchor is not null || tabs.SelectedTab == fitReviewTab || tabs.SelectedTab == wholeFitTab => 0,
        _ => -1
    });

    private WorkspacePage VisibleWorkspacePage => ActiveCharacterTool switch
    {
        CharacterTool.Surface => new(CharacterTool.Surface, Surface: surfaceEditPanel.Page),
        CharacterTool.Wardrobe => new(CharacterTool.Wardrobe, Slot: wardrobeEditPanel.Slot),
        CharacterTool.Mouth or CharacterTool.MaterialMouth => new(ActiveCharacterTool, Mouth: mouthEditPanel.Page),
        { } tool => new(tool),
        _ => new(materialWorkspaceOpen ? CharacterTool.Material : wardrobeWorkspaceOpen ? CharacterTool.WardrobeHome : CharacterTool.HeadBody)
    };

    private bool CanUseCharacterWorkspace =>
        !busy && !closing && !viewportFailed && !characterWorkspaceSwitching && animationSession is null && markingAnchor is null &&
        headEditor?.PendingStatistics is null && headEditor?.ProportionPreview is null &&
        (CanImport || ActiveCharacterTool.HasValue);

    private bool CanNavigateCharacterTools => CanUseCharacterWorkspace && headDrag is null && headLandmarkPress is null &&
        !SculptStrokeActive && sculptSession is not { StrokeFinishing: true } &&
        surfaceEditor?.GestureStart is null && bodyEditor?.ExactGestureStart is null && mouthEditor?.Gesture is null &&
        fusionDrag is null && (fusionEditor is null || !fusionPanel.BodyWeightEditing);

    private static bool IsShapeTool(CharacterTool? tool) => tool is CharacterTool.Blend or CharacterTool.Body or
        CharacterTool.Transform or CharacterTool.Sculpt or CharacterTool.FreeSculpt or CharacterTool.Mouth;

    private bool CanEnterCharacterTool(CharacterTool tool) => tool switch
    {
        CharacterTool.Blend or CharacterTool.Presets or CharacterTool.Import => DnaDocument.IsAvailable,
        CharacterTool.Body => dna is not null && wholeCharacter is not null,
        CharacterTool.Mouth or CharacterTool.MaterialMouth => dna is { } head && HasMouthMeshes(head),
        CharacterTool.HeadBody or CharacterTool.Export or CharacterTool.Assembly => true,
        _ => dna is not null
    };

    private bool CanRequestCharacterTool(CharacterTool tool) => fusionEditor is { } fusion && IsShapeTool(tool)
        ? tool != CharacterTool.Mouth || HasMouthMeshes(fusion.Data.HeadRig)
        : CanEnterCharacterTool(tool);

    private bool CanOpenWorkspacePage(WorkspacePage page, bool committedOnly = false) =>
        (page.Tool is not { } tool || (committedOnly ? CanEnterCharacterTool(tool) : CanRequestCharacterTool(tool))) &&
        (page.Tool != CharacterTool.Wardrobe || !page.Slot.UsesBody() || wholeCharacter is not null);

    private void WireCharacterWorkspace()
    {
        characterWorkspace.Width = preferredWorkspaceWidth = LogicalToDeviceUnits(439);
        characterWorkspace.Mount(fusionPanel, bodyParameters, headEditPanel, mouthEditPanel, characterPresetPanel,
            characterImportPanel, surfaceEditPanel, textureOverridePanel, wardrobeEditPanel, characterExportPanel,
            characterAssemblyPanel, sculptPanel);
        split.Panel1.Controls.Add(characterWorkspace);
        WireWorkspaceDivider();
        headEditMenu.ButtonClick += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.HeadBody);
        characterWorkspace.ToolRequested += target => _ = SelectCharacterToolAsync(target);
        characterWorkspace.BackRequested += () => _ = ReturnToPreviousWorkspacePageAsync();
        characterWorkspace.MaterialRequested += tool => _ = RequestMaterialToolAsync(tool);
        characterWorkspace.WardrobeRequested += slot => _ = RequestWardrobeSlotAsync(slot);
        characterWorkspace.SwitchConfirmed += apply => _ = ResolveCharacterSwitchAsync(apply);
        characterWorkspace.SwitchDismissed += () =>
        {
            characterToolSwitch = null;
            UpdateCharacterWorkspace();
        };
    }

    private void WireWorkspaceDivider()
    {
        workspaceDivider.Width = LogicalToDeviceUnits(5);
        split.Panel1.Controls.Add(workspaceDivider);
        split.Panel1.Controls.SetChildIndex(workspaceDivider, split.Panel1.Controls.GetChildIndex(characterWorkspace));
        int startingX = 0, startingWidth = 0;
        workspaceDivider.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left)
                return;
            startingX = workspaceDivider.PointToScreen(e.Location).X;
            startingWidth = characterWorkspace.Width;
            workspaceDivider.Capture = true;
        };
        workspaceDivider.MouseMove += (_, e) =>
        {
            if (!workspaceDivider.Capture)
                return;
            int delta = workspaceDivider.PointToScreen(e.Location).X - startingX;
            preferredWorkspaceWidth = ConstrainWorkspaceWidth(startingWidth + delta);
            FitWorkspaceWidth();
        };
        workspaceDivider.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                workspaceDivider.Capture = false;
        };
        workspaceDivider.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left)
                return;
            workspaceDivider.Capture = false;
            preferredWorkspaceWidth = LogicalToDeviceUnits(439);
            FitWorkspaceWidth();
        };
        workspaceDivider.MouseEnter += (_, _) => workspaceDivider.BackColor = StudioStyle.First;
        workspaceDivider.MouseLeave += (_, _) => workspaceDivider.BackColor = StudioStyle.Border;
        split.Panel1.SizeChanged += (_, _) => FitWorkspaceWidth();
    }

    private void FitWorkspaceWidth()
    {
        if (characterWorkspaceOpen)
            characterWorkspace.Width = ConstrainWorkspaceWidth(preferredWorkspaceWidth);
    }

    private int ConstrainWorkspaceWidth(int width)
    {
        int minimum = LogicalToDeviceUnits(350);
        int available = split.Panel1.ClientSize.Width - LogicalToDeviceUnits(360) - workspaceDivider.Width;
        int maximum = Math.Max(minimum, Math.Min(available, LogicalToDeviceUnits(640)));
        return Math.Clamp(width, minimum, maximum);
    }

    private void OpenAppearanceWorkspace(CharacterTool tool)
    {
        SetAppearanceCategory(tool);
        OpenCharacterWorkspace();
    }

    private void SetAppearanceCategory(CharacterTool? tool)
    {
        materialWorkspaceOpen = tool is CharacterTool.Material or CharacterTool.Surface or CharacterTool.Texture or CharacterTool.MaterialMouth;
        wardrobeWorkspaceOpen = tool is CharacterTool.Wardrobe or CharacterTool.WardrobeHome;
    }

    private void OpenCharacterWorkspace() => ShowCharacterWorkspace(true);

    private void ShowCharacterWorkspace(bool visible)
    {
        if (characterWorkspaceOpen == visible)
            return;
        characterWorkspaceOpen = visible;
        split.SuspendLayout();
        characterWorkspace.Visible = visible;
        workspaceDivider.Visible = visible;
        split.Panel2Collapsed = visible;
        FitWorkspaceWidth();
        split.ResumeLayout(performLayout: true);
        if (!visible)
        {
            if (animationSession is null)
                SetAppearanceCategory(null);
            FitInspectorForSelection();
        }
        UpdateCharacterWorkspace();
    }

    private void UpdateCharacterWorkspace()
    {
        UpdateLibraryButtons();
        UpdateSculptControlState();
        UpdateAnimationEntry();
        if (animationSession is not null && characterWorkspaceOpen)
        {
            ShowCharacterWorkspace(false);
            return;
        }
        if ((characterPresetsOpen || characterImportOpen || outputWorkspaceTool is not null) && (headEditor is not null || bodyEditor is not null || mouthEditor is not null ||
            fusionEditor is not null || fusionSelectionOpen || surfaceEditor is not null || textureEditor is not null ||
            wardrobeEditor is not null || sculptSession is not null || (markingAnchor is not null && !importFitInspection)))
        {
            CloseCharacterPresets();
            EndImportFitInspection();
            characterImportOpen = false;
            outputWorkspaceTool = null;
        }
        InvalidatePresetHistoryIfDocumentChanged();
        var active = ActiveCharacterTool;
        if (characterToolSwitch is not null && !HasCharacterDraft())
            characterToolSwitch = null;
        if (active is null)
        {
            if (characterWorkspaceOpen && (animationSession is not null || markingAnchor is not null))
            {
                ShowCharacterWorkspace(false);
                return;
            }
        }

        bool interactive = CanUseCharacterWorkspace;
        characterPresetPanel.SetInteractive(characterPresetsOpen && CanImport && markingAnchor is null,
            dna is not null && wholeCharacter is not null);
        characterPresetPanel.SetHistory(CanUndoPresetApply, CanRedoPresetApply);
        characterImportPanel.Enabled = characterImportOpen && (CanImport || restoreReviewScene is not null) && (markingAnchor is null || importFitInspection);
        if (importOverlay is { } overlay && (!characterImportOpen || importFitInspection || !ReferenceEquals(overlay.Source, ImportOverlaySource)))
            _ = SetImportOverlayAsync(null);
        RefreshImportComparisonControls();
        characterImportPanel.SetFitInspectionAvailable(fitComparison is not null, markingAnchor is not null);
        UpdateBodyStageControls();
        UpdateFaceTrackingControls();
        bool canUseGrooms = wholeCharacter is not null && dna?.WardrobeAppearance?.HasFacialFibers == true;
        characterExportPanel.SetInteractive(outputWorkspaceTool == CharacterTool.Export && interactive && CanImport,
            dna is not null, wholeCharacter is not null, canUseGrooms, useNativeFacialGrooms);
        characterAssemblyPanel.SetInteractive(outputWorkspaceTool == CharacterTool.Assembly && interactive && CanImport,
            wholeCharacter is not null && dna is not null, canUseGrooms, useNativeFacialGrooms, MaximumAssemblyMinimumLod);
        characterImportMenu.Enabled = interactive && CanEnterCharacterTool(CharacterTool.Import);
        openCharacterPresets.Enabled = interactive && CanEnterCharacterTool(CharacterTool.Presets);
        openCharacterPresets.Checked = characterPresetsOpen;
        materialMenu.Enabled = wardrobeMenu.Enabled = interactive && dna is not null;
        fitTools.Enabled = outputTools.Enabled = interactive;
        if (active is not null && !BlenderSculptNavigation)
            info.Text = faceTrackingView is null ? Hint : "拖动控制点 · 中键平移 · 滚轮缩放 · F 复位";
        headEditMenu.Enabled = interactive;
        headEditMenu.ToolTipText = "打开人物编辑工作区";
        blendCharacter.Enabled = interactive && CanRequestCharacterTool(CharacterTool.Blend);
        shapeBody.Enabled = interactive && CanRequestCharacterTool(CharacterTool.Body);
        transformHead.Enabled = sculptHead.Enabled = interactive && CanRequestCharacterTool(CharacterTool.Transform);
        sculptShortcut.Enabled = surfaceSculptMenu.Enabled = interactive && CanRequestCharacterTool(CharacterTool.FreeSculpt);
        sculptShortcut.Checked = active == CharacterTool.FreeSculpt;
        editMouth.Enabled = interactive && CanRequestCharacterTool(CharacterTool.Mouth);
        var page = CurrentWorkspacePage;
        UpdateWorkflowStep(page.Tool);
        string? prompt = null;
        bool returning = false;
        if (characterToolSwitch is { } request && active is not null)
        {
            returning = request.BackIndex.HasValue || request.Page.Tool is null;
            string target = request.Page.Tool is null ? "返回主视图" :
                returning ? $"返回「{request.Page.Caption}」" : $"切换到「{request.Page.Caption}」";
            prompt = $"「{page.Caption}」有未应用的修改。{target}？";
        }
        bool switchReady = CanNavigateCharacterTools;
        bool nestedBack = importFitInspection && !busy && !closing && !viewportFailed && !characterWorkspaceSwitching;
        characterWorkspace.Display(page.Tool, interactive, CanRequestCharacterTool, prompt, returning, switchReady && CanApplyCharacterDraft(),
            switchReady && (characterToolSwitch is not { } pending || CanOpenWorkspacePage(pending.Page, committedOnly: true)),
            dna is not null, wholeCharacter is not null, active == CharacterTool.Surface ? surfaceEditPanel.Page : null,
            importFitInspection ? "拟合检查" : page.Caption,
            nestedBack ? (markingAnchor is not null ? "拟合检查" : "导入") :
                switchReady && characterWorkspaceOpen ? PreviousWorkspacePage().Page.Caption : null,
            switchReady && characterWorkspaceOpen);
        UpdateSculptPanel();
    }

    internal Task SelectCharacterToolAsync(CharacterTool? target) => RequestWorkspacePageAsync(new(target));

    private Task RequestMaterialToolAsync(CharacterMaterialTool tool) => tool switch
    {
        CharacterMaterialTool.Skin or CharacterMaterialTool.Eyes or CharacterMaterialTool.Makeup =>
            RequestSurfacePageAsync((SurfacePage)tool),
        CharacterMaterialTool.Texture => SelectCharacterToolAsync(CharacterTool.Texture),
        CharacterMaterialTool.Mouth => RequestWorkspacePageAsync(new(CharacterTool.MaterialMouth, Mouth: MouthPage.TeethMaterial)),
        CharacterMaterialTool.UeInstances => RequestWorkspacePageAsync(new(CharacterTool.Material), open: OpenUnrealMaterialWorkspaceAsync),
        _ => Task.CompletedTask
    };

    private Task OpenUnrealMaterialWorkspaceAsync()
    {
        ChooseUnrealMaterialInstances();
        return Task.CompletedTask;
    }

    private Task RequestSurfacePageAsync(SurfacePage page) =>
        RequestWorkspacePageAsync(new(CharacterTool.Surface, Surface: page));

    private Task RequestWardrobeSlotAsync(WardrobeSlot slot) =>
        RequestWorkspacePageAsync(new(CharacterTool.Wardrobe, Slot: slot));

    private (WorkspacePage Page, int Index) PreviousWorkspacePage()
    {
        var current = CurrentWorkspacePage;
        for (int index = workspaceHistory.Count - 1; index >= 0; index--)
        {
            var page = workspaceHistory[index];
            if (page != current && CanOpenWorkspacePage(page))
                return (page, index);
        }
        return (default, 0);
    }

    private Task ReturnToPreviousWorkspacePageAsync()
    {
        if (animationSession is not null)
            return CanCloseAnimationPreview ? CloseAnimationPreviewAsync() : Task.CompletedTask;
        if (!characterWorkspaceOpen || busy || closing || viewportFailed || characterWorkspaceSwitching)
            return Task.CompletedTask;
        if (importFitInspection)
        {
            if (markingAnchor is null)
                return CloseImportFitInspectionAsync();
            CancelAnchor();
            return Task.CompletedTask;
        }
        var (page, index) = PreviousWorkspacePage();
        return RequestWorkspacePageAsync(page, index);
    }

    private Task RestoreWorkspacePageAsync(WorkspacePage page)
    {
        if (page.Tool.HasValue && !characterWorkspaceOpen && VisibleWorkspacePage == page)
        {
            ShowCharacterWorkspace(true);
            Draw();
        }
        return Task.CompletedTask;
    }

    private void CompleteWorkspaceNavigation(WorkspacePage from, CharacterToolSwitch request)
    {
        if (closing || from == request.Page || CurrentWorkspacePage != request.Page)
            return;
        if (request.Page.Tool is null)
        {
            workspaceHistory.Clear();
            ResetCharacterPresets();
        }
        else if (request.BackIndex is int index)
            workspaceHistory.RemoveRange(index, workspaceHistory.Count - index);
        else
            PushWorkspacePage(from);
    }

    private void PushWorkspacePage(WorkspacePage page)
    {
        if (workspaceHistory.Count == 0 || workspaceHistory[^1] != page)
            workspaceHistory.Add(page);
    }

    private void RecordWorkspaceSubpage(WorkspacePage previous)
    {
        if (changingWorkspaceSubpage || !characterWorkspaceOpen || characterWorkspaceSwitching)
            return;
        characterToolSwitch = null;
        CompleteWorkspaceNavigation(previous, new(CurrentWorkspacePage, null, null));
        UpdateCharacterWorkspace();
    }

    private Task RequestWorkspacePageAsync(WorkspacePage page, int? backIndex = null, Func<Task>? open = null)
    {
        if (!CanNavigateCharacterTools || !CanOpenWorkspacePage(page))
            return Task.CompletedTask;
        var from = CurrentWorkspacePage;
        var request = new CharacterToolSwitch(page, backIndex, open);
        if (from == page)
        {
            characterToolSwitch = null;
            UpdateCharacterWorkspace();
            return open?.Invoke() ?? Task.CompletedTask;
        }
        if (from.Tool == page.Tool)
        {
            characterToolSwitch = null;
            changingWorkspaceSubpage = true;
            try
            {
                switch (page.Tool)
                {
                    case CharacterTool.Surface: surfaceEditPanel.SetPage(page.Surface); break;
                    case CharacterTool.Wardrobe: wardrobeEditPanel.SelectSlot(page.Slot); break;
                    case CharacterTool.Mouth or CharacterTool.MaterialMouth: mouthEditPanel.SetPage(page.Mouth); break;
                }
            }
            finally { changingWorkspaceSubpage = false; }
            CompleteWorkspaceNavigation(from, request);
            UpdateCharacterWorkspace();
            return Task.CompletedTask;
        }
        if (headEditor is { } head && page.Tool is CharacterTool.Transform or CharacterTool.Sculpt &&
            !(page.Tool == CharacterTool.Transform && head.State.Statistics is { Length: > 0 }))
            return SwitchSharedHeadToolAsync(from, request);
        if (HasCharacterDraft())
        {
            if (ActiveCharacterTool is { } current && IsShapeTool(current) && IsShapeTool(page.Tool))
                return RequestShapeToolSwitchAsync(current, request);
            characterToolSwitch = request;
            UpdateCharacterWorkspace();
            return Task.CompletedTask;
        }
        return SwitchCharacterToolAsync(request, apply: false);
    }

    private async Task SwitchSharedHeadToolAsync(WorkspacePage from, CharacterToolSwitch request)
    {
        characterToolSwitch = null;
        await BeginHeadEditAsync(sculpt: request.Page.Tool == CharacterTool.Sculpt);
        CompleteWorkspaceNavigation(from, request);
        UpdateCharacterWorkspace();
    }

    private async Task RequestShapeToolSwitchAsync(CharacterTool current, CharacterToolSwitch request)
    {
        characterToolSwitch = null;
        if (!CanHandoffShapeDraft() && ShapePreviewTask(current) is { IsCompleted: false } preview)
        {
            characterWorkspaceSwitching = true;
            UpdateCharacterWorkspace();
            try { await preview; }
            finally
            {
                characterWorkspaceSwitching = false;
                if (!closing)
                    UpdateCharacterWorkspace();
            }
        }

        if (!CanNavigateCharacterTools || ActiveCharacterTool != current)
            return;
        if (CanHandoffShapeDraft())
            await SwitchCharacterToolAsync(request, apply: true);
        else if (HasCharacterDraft())
        {
            characterToolSwitch = request;
            UpdateCharacterWorkspace();
        }
    }

    private Task? ShapePreviewTask(CharacterTool tool) => tool switch
    {
        CharacterTool.Blend => fusionPreviewTask,
        CharacterTool.Body => bodyPreviewTask,
        CharacterTool.Transform or CharacterTool.Sculpt => headPreviewTask,
        CharacterTool.FreeSculpt => sculptPreviewTask,
        CharacterTool.Mouth => mouthPreviewTask,
        _ => null
    };

    private bool CanHandoffShapeDraft() => ActiveCharacterTool switch
    {
        CharacterTool.Blend => fusionEditor is { } fusion && fusion.Revision == fusion.DisplayedRevision &&
            pendingFusionPresetChange is null,
        CharacterTool.Body => bodyEditor is { UnmetBodyRequest: null } body && CanApplyBodyDraft(body),
        CharacterTool.Transform or CharacterTool.Sculpt => headEditor is { } head &&
            head.PreviewRevision == head.PresentedRevision && CanApplyHeadDraft(head),
        CharacterTool.Mouth => mouthEditor is { CanApply: true },
        _ => false
    };

    private bool HasCharacterDraft() => (fusionEditor is { } fusion &&
        (!fusion.KeepLiveBaseAtZero || !fusion.Data.IsUnchangedBase(fusionPanel.Ratios))) ||
        headEditor?.HasChanges == true ||
        HasUnsavedSculptDraft ||
        bodyEditor is { HasShapeChange: true } or { UnmetBodyRequest: not null } ||
        (mouthEditor is { } mouth && mouth.State != mouth.Original) || HasSurfaceDraft || HasTextureDraft || HasWardrobeDraft;

    private bool CanApplyCharacterDraft() => fusionEditor is not null ||
        (headEditor is { } head && CanApplyHeadDraft(head)) ||
        CanApplySculptDraft ||
        (bodyEditor is { } body && CanApplyBodyDraft(body)) ||
        mouthEditor is { CanApply: true } ||
        CanApplySurfaceDraft || CanApplyTextureDraft || CanApplyWardrobeDraft;

    private Task ResolveCharacterSwitchAsync(bool apply)
    {
        if (characterToolSwitch is not { } request || !CanNavigateCharacterTools || (apply && !CanApplyCharacterDraft()))
            return Task.CompletedTask;
        if (!apply && !CanOpenWorkspacePage(request.Page, committedOnly: true))
            return Task.CompletedTask;
        characterToolSwitch = null;
        return SwitchCharacterToolAsync(request, apply);
    }

    private async Task SwitchCharacterToolAsync(CharacterToolSwitch request, bool apply)
    {
        var from = CurrentWorkspacePage;
        var leavingTool = ActiveCharacterTool;
        characterToolSwitch = null;
        characterWorkspaceSwitching = true;
        UpdateCharacterWorkspace();
        try
        {
            if (ActiveCharacterTool == CharacterTool.Presets)
                CloseCharacterPresets();
            if (ActiveCharacterTool == CharacterTool.Import)
            {
                if (!await CloseImportFitInspectionAsync())
                    return;
                if (importOverlay is not null)
                    await SetImportOverlayAsync(null);
                characterImportOpen = false;
            }
            if (ActiveCharacterTool is CharacterTool.Export or CharacterTool.Assembly)
                outputWorkspaceTool = null;
            await FinishCharacterEditorAsync(apply);
            if (ActiveCharacterTool is not null || !CanImport || markingAnchor is not null)
                return;
            if (!CanOpenWorkspacePage(request.Page, committedOnly: true))
                return;
            await OpenWorkspacePageAsync(request.Page, leavingTool);
            CompleteWorkspaceNavigation(from, request);
            if (request.Open is { } open && CurrentWorkspacePage == request.Page)
                await open();
        }
        finally
        {
            characterWorkspaceSwitching = false;
            if (!closing)
                UpdateCharacterWorkspace();
        }
    }

    private Task FinishCharacterEditorAsync(bool apply) => ActiveCharacterTool switch
    {
        CharacterTool.Blend => apply ? ApplyFusionAsync(fusionPanel.Ratios) : CancelFusionWorkflowAsync(),
        CharacterTool.Body => apply ? ApplyBodyEditAsync() : CancelBodyEditAsync(),
        CharacterTool.Transform or CharacterTool.Sculpt => apply ? ApplyHeadEditAsync() : CancelHeadEditAsync(),
        CharacterTool.FreeSculpt => apply ? ApplySculptAsync() : CancelSculptAsync(),
        CharacterTool.Mouth or CharacterTool.MaterialMouth => apply ? ApplyMouthEditAsync() : CancelMouthEditAsync(),
        CharacterTool.Surface => apply ? ApplySurfaceEditAsync() : CancelSurfaceEditAsync(),
        CharacterTool.Texture => apply ? ApplyTextureOverridesAsync() : CancelTextureOverridesAsync(),
        CharacterTool.Wardrobe => apply ? ApplyWardrobeEditAsync() : CancelWardrobeEditAsync(),
        _ => Task.CompletedTask
    };

    private Task OpenWorkspacePageAsync(WorkspacePage page, CharacterTool? leavingTool)
    {
        if (page.Tool is not { } tool)
        {
            ShowCharacterWorkspace(false);
            Draw();
            return Task.CompletedTask;
        }
        SetAppearanceCategory(tool);
        OpenCharacterWorkspace();
        return tool switch
        {
            CharacterTool.Blend => OpenFusionSelectionAsync(useCurrentBase: leavingTool is CharacterTool.Body or
                CharacterTool.Transform or CharacterTool.Sculpt or CharacterTool.FreeSculpt or CharacterTool.Mouth),
            CharacterTool.Body => BeginBodyEditAsync(),
            CharacterTool.Transform => BeginHeadEditAsync(sculpt: false),
            CharacterTool.Sculpt => BeginHeadEditAsync(sculpt: true),
            CharacterTool.FreeSculpt => OpenSculptAsync(),
            CharacterTool.Mouth or CharacterTool.MaterialMouth => BeginMouthEditAsync(page.Mouth),
            CharacterTool.Presets => OpenCharacterPresetsAsync(),
            CharacterTool.Import => OpenCharacterImportAsync(),
            CharacterTool.Export or CharacterTool.Assembly => OpenCharacterOutputAsync(tool),
            CharacterTool.Surface => BeginSurfaceEditAsync(page.Surface),
            CharacterTool.Texture => BeginTextureOverridesAsync(),
            CharacterTool.Wardrobe => BeginWardrobeEditAsync(page.Slot),
            _ => Task.CompletedTask
        };
    }
}
