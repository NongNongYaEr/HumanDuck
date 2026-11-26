using System.Drawing;

namespace HumanDuck;

internal sealed partial class MainForm : Form
{
    private const string Hint = "左键空白环绕 · 中键平移 · 右键／滚轮缩放 · F 聚焦";
    private readonly ViewportInputSurface viewport = new() { Name = "primaryViewport", BackColor = StudioStyle.Canvas,
        AllowDrop = true, TabStop = true };
    private readonly SplitContainer split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
    private readonly FusionViewportLayout viewportLayout;
    private readonly ListView parts = new() { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true };
    private readonly StudioTabs tabs = new() { Dock = DockStyle.Fill };
    private readonly WorkspaceStart startPage = new();
    private readonly Label modelSummary = StudioStyle.Label("导入后可查看网格和材质。", StudioStyle.Muted);
    private readonly DnaControlsPanel dnaControls = new() { Name = "dnaChannels" };
    private readonly FitReviewPanel fitReviewPanel = new();
    private readonly TabPage fitReviewTab = new("拟合检查");
    private readonly TabPage faceBoardTab = new("面部控制板");
    private readonly FaceBoard faceBoard;
    private readonly ComboBox faceBoardSection = new() { Name = "faceBoardSection",
        DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = 112, Enabled = false,
        AccessibleName = "控制板分区" };
    private readonly Button fitFaceBoard = new() { Text = "适应视图", AutoSize = true, Enabled = false };
    private readonly Button resetFace = new() { Name = "faceBoardReset", Text = "重置表情",
        AutoSize = true, Enabled = false };
    private readonly StudioWorkflowBar workflowBar;
    private readonly ToolStripButton open = new("导入 GLB") { Name = "openGlb", ToolTipText = "导入或拟合 GLB（Ctrl+O）" };
    private readonly ToolStripButton workspaceSave = new("保存人物")
        { Name = "creatorWorkspaceSave", Enabled = false };
    private readonly ToolStripButton refreshPreview = new("刷新预览")
        { Name = "creatorRefreshPreview", Enabled = false, ToolTipText = "重新构建当前视口中的人物预览" };
    private readonly ToolStripSplitButton fitTools = new("导入与拟合") { Name = "fitTools", ToolTipText = "打开导入与拟合工作区" };
    private readonly ToolStripSplitButton outputTools = new("导出") { Name = "outputTools", ToolTipText = "打开导出工作区" };
    private readonly ToolStripMenuItem openDna = new("导入 DNA…") { Enabled = DnaDocument.IsAvailable };
    private readonly ToolStripMenuItem chooseFitTemplate = new("选择拟合模板…") { Enabled = DnaDocument.IsAvailable };
    private readonly ToolStripMenuItem autoFitGlb = new("GLB 自动拟合")
    {
        Enabled = DnaDocument.IsAvailable, CheckOnClick = true,
        ToolTipText = "导入或拖入中性人头 GLB 时使用本地 DNA 模板。取消勾选可只查看原 GLB。"
    };
    private readonly ToolStripMenuItem fitHead = new("离线适配人头…") { Enabled = false,
        ToolTipText = "用同拓扑 OBJ、配套绑定 DNA 和当前完整模板生成 LOD0 人头" };
    private readonly ToolStripMenuItem exportDna = new("另存 DNA") { Enabled = false };
    private readonly ToolStripMenuItem projects = new("拟合工程") { Enabled = false };
    private readonly ToolStripMenuItem saveProject = new("保存拟合工程…") { Enabled = false };
    private readonly ToolStripButton cancel = new("取消") { Enabled = false };
    private readonly ToolStripButton focus = new("聚焦") { Enabled = false, ToolTipText = "重新取景（F）" };
    private readonly ToolStripStatusLabel status = new("拖入 GLB 可直接预览。拟合人物时可选择自己的 DNA 模板。") { Spring = true,
        TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar progress = new() { Visible = false };
    private readonly ToolStripStatusLabel info = new(Hint) { ForeColor = StudioStyle.Muted };
    private ViewportWorker? worker;
    private Scene? scene;
    private FitComparison? fitComparison;
    private DnaDocument? dna;
    private string? fitTemplate = ReadFitTemplate();
    private string? displayedName;
    private readonly Action<string, string>? errorSink;
    private Camera camera = Camera.Empty;
    private CancellationTokenSource? cancellation;
    private Task? operationTask, poseTask;
    private bool dragging, uploading, closing, closed, viewportFailed, busy, poseDirty, refreshingPreview;
    private bool checkingCloseDraft;
    private FitReviewView reviewViewRequested, reviewViewDisplayed;
    private Point lastMouse;
    private MouseButtons navigationButton;
    private int? sidebarBeforeFaceBoard;

    internal MainForm(Action<string, string>? errorSink = null, CharacterLibrary? library = null, string? bodyRangePreferencesPath = null,
        string? autoLumenPreferencePath = null)
    {
        this.errorSink = errorSink;
        this.autoLumenPreferencePath = autoLumenPreferencePath ?? Path.Combine(
            WorkspacePaths.UserData, "enable-auto-lumen.txt");
        autoLumenEnabled = File.Exists(this.autoLumenPreferencePath);
        // Diagnostic forms can opt in with their own preference path, independent of the user's installation.
        AutoLumenPreviewOverride = errorSink is not null && autoLumenPreferencePath is null ? false : null;
        autoFitGlb.Checked = DnaDocument.IsAvailable && fitTemplate is not null;
        characterLibrary = library ?? new(CharacterLibrary.DefaultDirectory);
        bodyParameters = new(bodyRangePreferencesPath);
        faceBoard = new(dnaControls) { Enabled = false };
        Text = "Human鸭";
        ClientSize = new Size(1400, 840);
        MinimumSize = new Size(800, 460);
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        HandleCreated += (_, _) => StudioStyle.DarkChrome(Handle);

        var brandMark = StudioStyle.BrandMark(LogicalToDeviceUnits(23));
        var brand = new ToolStripLabel("Human鸭")
        {
            ForeColor = StudioStyle.Text, Padding = new Padding(5, 0, 13, 0), Image = brandMark,
            ImageScaling = ToolStripItemImageScaling.None, TextImageRelation = TextImageRelation.ImageBeforeText
        };
        var brandFont = new Font("Segoe UI", 13, FontStyle.Bold);
        brand.Font = brandFont;
        brand.Disposed += (_, _) => { brandFont.Dispose(); brandMark.Dispose(); };
        var iconSize = LogicalToDeviceUnits(new Size(18, 18));
        foreach (var (item, icon) in new (ToolStripItem, StudioIcon)[]
        {
            (open, StudioIcon.Import), (libraryMenu, StudioIcon.Library), (workspaceSave, StudioIcon.Save),
            (refreshPreview, StudioIcon.Refresh), (openCharacterPresets, StudioIcon.Presets), (headEditMenu, StudioIcon.Edit),
            (materialMenu, StudioIcon.Material), (wardrobeMenu, StudioIcon.Wardrobe), (outputTools, StudioIcon.Export),
            (fitTools, StudioIcon.Frame), (openAnimation, StudioIcon.Play), (sculptShortcut, StudioIcon.Brush)
        })
            StudioIcons.SetToolIcon(item, icon, StudioStyle.Muted, iconSize);
        workflowBar = new StudioWorkflowBar(brand,
            [[open, fitTools, openCharacterPresets], [headEditMenu, sculptShortcut], [materialMenu, wardrobeMenu],
                [openAnimation, refreshPreview, outputTools]], [libraryMenu, workspaceSave]);
        var offline = new ToolStripStatusLabel("●  完全离线") { ForeColor = StudioStyle.Accent, Padding = new Padding(6, 0, 0, 0) };
        var statusbar = new StatusStrip { Renderer = StudioStyle.Renderer, BackColor = StudioStyle.Canvas,
            ForeColor = StudioStyle.Text, SizingGrip = false, Padding = new Padding(10, 4, 10, 4) };
        statusbar.Items.AddRange([status, progress, cancel, info, offline]);
        status.ForeColor = StudioStyle.Text;
        cancel.ForeColor = StudioStyle.Text;
        cancel.EnabledChanged += (_, _) => cancel.Visible = cancel.Enabled;
        cancel.Visible = false;
        Resize += (_, _) => UpdateFooter();
        viewportLayout = new(viewport);
        split.Panel1.Controls.Add(viewportLayout);
        split.Panel1.Controls.Add(startPage);
        startPage.BringToFront();
        split.BackColor = StudioStyle.Edge;
        split.SplitterWidth = 5;
        var models = new TabPage("模型");
        var controls = new TabPage("通道");
        var modelHeader = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 10, 12, 8) };
        var modelTitle = StudioStyle.Heading("对象与材质", 12);
        modelTitle.Margin = new Padding(0, 0, 0, 4);
        modelHeader.Controls.Add(modelTitle);
        modelHeader.Controls.Add(modelSummary);
        models.Controls.Add(parts);
        models.Controls.Add(modelHeader);
        var boardBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            BackColor = faceBoard.BackColor, Padding = new Padding(8, 7, 0, 2) };
        StudioStyle.Input(faceBoardSection);
        foreach (var button in new[] { fitFaceBoard, resetFace })
        {
            StudioStyle.StyleButton(button);
        }
        boardBar.Controls.AddRange([faceBoardSection, fitFaceBoard, resetFace]);
        faceBoardTab.Controls.Add(faceBoard);
        faceBoardTab.Controls.Add(boardBar);
        controls.Controls.Add(dnaControls);
        fitReviewTab.Controls.Add(fitReviewPanel);
        tabs.TabPages.AddRange([models, faceBoardTab, controls]);
        foreach (var page in new[] { models, faceBoardTab, controls, fitReviewTab, wholeFitTab, bodyPoseTab })
        {
            page.BackColor = StudioStyle.Surface;
            page.ForeColor = StudioStyle.Text;
        }
        split.Panel2.Controls.Add(tabs);
        StudioStyle.List(parts);
        parts.Columns.Add("对象", 126);
        parts.Columns.Add("材质", 112);
        parts.Columns.Add("三角面", 76, HorizontalAlignment.Right);
        StudioStyle.FitFirstColumn(parts, 94);
        Controls.Add(split);
        Controls.Add(workflowBar);
        Controls.Add(statusbar);
        split.SplitterDistance = ClientSize.Width - 386;
        split.Panel1MinSize = 280;
        split.Panel2MinSize = 300;
        tabs.SelectedIndexChanged += (_, _) =>
        {
            FitInspectorForSelection();
            UpdateWorkflowStep(CurrentWorkspacePage.Tool);
        };

        open.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "glTF 二进制模型 (*.glb)|*.glb", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                OpenUserModel(dialog.FileName);
        };
        openDna.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = LoadModelAsync(dialog.FileName);
        };
        WireWholeCharacterMenu();
        WireBodyEditing();
        WireLibraryMenu();
        WireFusionPanel();
        WireFusionPresets();
        WireCharacterPresets();
        WireCharacterImport();
        WireCharacterExport();
        WireHeadEditing();
        WireSurfaceSculpt();
        WireSculptControls();
        WireMouthEditing();
        WireCharacterWorkspace();
        WireSurfaceEditing();
        WireTextureOverrides();
        WireUnrealMaterialInstances();
        WireWardrobeEditing();
        WireAnimationPreview();
        WireViewportDisplay();
        WireViewportFraming();
        WireViewportToolbar();
        exportGeometry.Click += (_, _) => SelectGeometryExport();
        fitTools.ButtonClick += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Import);
        outputTools.ButtonClick += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Export);
        fitTools.DropDownItems.AddRange([characterImportMenu, openDna, openWholeGlb, fitWholeGlb, attachBody, projects,
            new ToolStripSeparator(), autoFitGlb, chooseFitTemplate, fitHead,
            new ToolStripSeparator(), originalCharacter]);
        outputTools.DropDownItems.AddRange([openCharacterExportPage, openCharacterAssemblyPage, new ToolStripSeparator(),
            exportDccSource, exportDnaPair, exportDna, exportBody, exportGeometry, new ToolStripSeparator(),
            exportUnreal, sendUnreal, configureUnreal]);
        refreshPreview.Click += async (_, _) => await RefreshPreviewAsync();
        startPage.Open.Click += (_, _) => open.PerformClick();
        startPage.Library.Click += (_, _) => browseLibrary.PerformClick();
        projects.DropDownItems.Add("打开拟合工程…", null, (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = FitProject.Filter, CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = LoadModelAsync(dialog.FileName);
        });
        projects.DropDownItems.Add(saveProject);
        foreach (var menu in new ToolStripDropDownItem[] { fitTools, libraryMenu, outputTools })
            StyleMenu(menu);
        saveProject.Click += (_, _) => ChooseFitProjectDestination();
        fitHead.Click += (_, _) => SelectHeadFitFiles();
        chooseFitTemplate.Click += (_, _) => SelectFitTemplate();
        UpdateFitTemplateHint();
        exportDna.Click += (_, _) => ChooseHeadDnaDestination();
        dnaControls.PoseChanged += RequestPose;
        dnaControls.PoseChanged += faceBoard.Invalidate;
        faceBoardSection.SelectedIndexChanged += (_, _) =>
        {
            if (faceBoardSection.SelectedIndex >= 0)
                faceBoard.ShowSection(faceBoardSection.SelectedIndex);
        };
        fitFaceBoard.Click += (_, _) => faceBoard.FitView();
        resetFace.Click += (_, _) => dnaControls.ResetPose();
        fitReviewPanel.ViewRequested += ShowFitView;
        fitReviewPanel.PoseRequested += ApplyReviewPose;
        fitReviewPanel.MarkRequested += BeginMarkingAnchor;
        fitReviewPanel.RemoveRequested += RemoveAnchor;
        fitReviewPanel.AbortRequested += CancelAnchor;
        fitReviewPanel.RefitRequested += () => _ = RefitAnchorsAsync();
        fitReviewPanel.RestoreRequested += () => _ = RestoreInitialFitAsync();
        cancel.Click += (_, _) => CancelCurrentOperation();
        focus.Click += (_, _) =>
        {
            if (BlenderSculptNavigation) RunSculptCommand(SculptCommand.FrameStroke);
            else FocusScene();
        };
        WireModelDrop(viewport);
        WireModelDrop(startPage);
        viewport.Resize += (_, _) => Draw();
        WireViewportNavigation(viewport);
        WireViewportNavigation(viewportLayout.First);
        WireViewportNavigation(viewportLayout.Second);
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && ((Form?)sculptAttachmentPopup ?? sculptBindingPopup) is { } correction)
            {
                correction.Close();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && lumenPreviewView is not null)
            {
                CloseLumenPreview();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && (FinishSculptStroke(commit: false) || CancelFusionPointDrag() || EndHeadDrag(commit: false)))
            {
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && markingAnchor is not null)
            {
                CancelAnchor();
                e.Handled = true;
            }
            if (e.KeyCode == Keys.Escape && mouthEditor is { } mouth && !busy &&
                (mouth.Gesture is not null || !IsTextEditing()))
            {
                if (!mouthEditPanel.CancelDrag())
                    _ = CancelMouthEditAsync();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && surfaceEditor is not null && !busy && !IsTextEditing())
            {
                _ = CancelSurfaceEditAsync();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && textureEditor is not null && !busy && !IsTextEditing())
            {
                _ = CancelTextureOverridesAsync();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && wardrobeEditor is not null && !busy && !IsTextEditing())
            {
                _ = CancelWardrobeEditAsync();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && animationSession is { Resetting: false } && !busy)
            {
                _ = CloseAnimationPreviewAsync();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && cancel.Enabled && (busy || fusionEditor is not null))
            {
                CancelCurrentOperation();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape && !e.Handled && !IsTextEditing() &&
                !RequireUnrealViewport && liveUnrealCancellation is { IsCancellationRequested: false })
            {
                StopLiveUnrealPreview(refresh: true);
                e.Handled = true;
            }
            if (e.KeyCode == Keys.F && e.Modifiers == Keys.None && !IsTextEditing() && !BlenderSculptNavigation)
            {
                if (faceTrackingCanvas is { } tracking)
                    tracking.ResetView();
                else
                    FocusScene();
            }
        };
        FormClosing += CloseAsync;
    }

    private static void StyleMenu(ToolStripDropDownItem menu)
    {
        menu.DropDown.Renderer = StudioStyle.Renderer;
        menu.DropDown.ForeColor = StudioStyle.Text;
        foreach (ToolStripItem item in menu.DropDownItems)
        {
            item.ForeColor = StudioStyle.Text;
            if (item is ToolStripMenuItem)
            {
                int inset = menu.DropDown.LogicalToDeviceUnits(3);
                item.Padding = new Padding(inset, inset, inset, inset);
            }
            if (item is ToolStripDropDownItem nested && nested.HasDropDownItems)
                StyleMenu(nested);
        }
    }

    private void WireModelDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) => e.Effect = CanImport && ModelDrop(e.Data) is not null
            ? DragDropEffects.Copy : DragDropEffects.None;
        control.DragDrop += (_, e) =>
        {
            if (CanImport && ModelDrop(e.Data) is { } path)
                OpenUserModel(path);
        };
        foreach (Control child in control.Controls)
            WireModelDrop(child);
    }

    private bool IsTextEditing()
    {
        Control? current = this;
        while (current is not null)
        {
            if (current is TextBoxBase or ComboBox or NumericUpDown)
                return true;
            current = current.Controls.Cast<Control>().FirstOrDefault(child => child.ContainsFocus);
        }
        return false;
    }

    private void UpdateFooter() => info.Visible = ClientSize.Width >= LogicalToDeviceUnits(1080) && !busy;

    private void FitInspectorForSelection()
    {
        if (characterWorkspaceOpen)
            return;
        if (tabs.SelectedTab == faceBoardTab)
        {
            sidebarBeforeFaceBoard ??= split.Panel2.Width;
            ResizeSidebar(Math.Max(split.Panel2.Width, LogicalToDeviceUnits(570)));
        }
        else if (sidebarBeforeFaceBoard is { } width)
        {
            sidebarBeforeFaceBoard = null;
            ResizeSidebar(width);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (FusionGestureActive)
        {
            if (keyData == Keys.Escape && CancelFusionPointDrag()) return true;
            if ((keyData & Keys.KeyCode) is Keys.Tab or Keys.Enter or Keys.Space) return true;
        }
        if (TryHandleSculptCommand(keyData))
            return true;
        if (fusionSelectionOpen && !busy && fusionDrag is null)
        {
            if (keyData == (Keys.Control | Keys.F) && CanChooseFusionPreset && fusionPanel.PresetBoard.FocusPresetSearch())
                return true;
            if (keyData == Keys.Escape && (fusionPanel.PresetBoard.Ring.CancelMix() || CancelFusionSourceChoice() || viewportLayout.CloseFusionDrawer()))
                return true;
        }
        if (keyData == (Keys.Control | Keys.F) && !busy &&
            (characterPresetPanel.FocusSearch() || wardrobeEditPanel.FocusSearch() || dnaControls.FocusSearch()))
            return true;
        if (sculptSession is not null && !IsTextEditing() &&
            keyData is (Keys.Control | Keys.Z) or (Keys.Control | Keys.Y) or (Keys.Control | Keys.Shift | Keys.Z))
        {
            if (!SculptStrokeActive && !SculptMaskSelectionActive)
                StepSculptHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (keyData == (Keys.Alt | Keys.Left) && (characterWorkspaceOpen || animationSession is not null))
        {
            _ = ReturnToPreviousWorkspacePageAsync();
            return true;
        }
        if (faceTrackingCanvas is { Enabled: true } tracking && !IsTextEditing())
        {
            if (keyData == (Keys.Control | Keys.Z))
            {
                tracking.Undo();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z))
            {
                tracking.Redo();
                return true;
            }
        }
        if (faceTrackingCanvas is null && (HandleViewportViewModeKey(keyData) || HandleViewportBookmarkKey(keyData)))
            return true;
        if (keyData == (Keys.Control | Keys.O) && open.Enabled)
        {
            open.PerformClick();
            return true;
        }
        if (keyData == (Keys.Control | Keys.S) && workspaceSave.Enabled)
        {
            workspaceSave.PerformClick();
            return true;
        }
        if (!IsTextEditing() && characterPresetsOpen)
        {
            if (keyData == (Keys.Control | Keys.Z) && CanUndoPresetApply)
            {
                _ = UndoPresetApplyAsync();
                return true;
            }
            if ((keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z)) && CanRedoPresetApply)
            {
                _ = RedoPresetApplyAsync();
                return true;
            }
        }
        if (!IsTextEditing() && wardrobeEditor is not null && !busy &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
        {
            StepWardrobeHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (!IsTextEditing() && surfaceEditor is not null && !busy &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
        {
            StepSurfaceHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (!IsTextEditing() && CanEditTextures &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
        {
            StepTextureHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (!IsTextEditing() && mouthEditor is not null && !busy &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
        {
            StepMouthHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (!IsTextEditing() && bodyEditor is not null && !busy &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
        {
            StepBodyHistory(redo: keyData != (Keys.Control | Keys.Z));
            return true;
        }
        if (!IsTextEditing() && (fusionEditor is not null || fusionSelectionOpen) &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z)))
            return StepFusionHistory(redo: keyData != (Keys.Control | Keys.Z));
        if (headEditor is not null && keyData == Keys.Escape && CancelHeadLandmarkPress())
            return true;
        if (!IsTextEditing() && headEditor is { } edit && !busy && headDrag is null)
        {
            if (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
                keyData == (Keys.Control | Keys.Shift | Keys.Z))
            {
                StepHeadHistory(redo: keyData != (Keys.Control | Keys.Z));
                return true;
            }
            if (!edit.Sculpt && keyData is Keys.Q or Keys.W or Keys.E or Keys.R)
            {
                headEditPanel.SetMode(keyData switch
                {
                    Keys.W => HeadEditMode.AxisMove, Keys.E => HeadEditMode.Rotate,
                    Keys.R => HeadEditMode.Scale, _ => HeadEditMode.ScreenMove
                });
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void WireViewportNavigation(Panel surface)
    {
        surface.MouseDown += async (_, e) =>
        {
            if (restorePointPick is { } pick && e.Button == MouseButtons.Left && (surface == viewport || surface == embeddedViewport))
            {
                pick(e.Location);
                return;
            }
            if (ReferenceEquals(handledSculptPress, e))
            {
                handledSculptPress = null;
                return;
            }
            if (surface == viewport && e.Button == MouseButtons.Left && markingAnchor is not null)
            {
                await PickAnchorAsync(e.Location);
                return;
            }
            bool primary = surface == viewport || surface == embeddedViewport;
            if (!HasViewportScene || uploading || (busy && !SculptReviewActive && restoreReviewScene is null) || dragging || fusionDrag is not null || headDrag is not null ||
                SculptStrokeActive || SculptMaskSelectionArmed || sculptBoxReady || sculptBoxSurface is not null ||
                sculptAdjustment is not null || sculptCurve is not null || headLandmarkPress is not null)
                return;
            var gesture = ResolveNavigationGesture(surface, e, primary);
            if (gesture == NavigationGesture.None || (SculptReviewActive && gesture == NavigationGesture.Light))
                return;
            bool blender = primary && BlenderSculptNavigation;
            var mods = ModifierKeys;
            bool pivotClick = primary && (blender
                ? e.Button == MouseButtons.Middle && mods == Keys.Alt
                : e.Button == MouseButtons.Left && (mods & (Keys.Control | Keys.Alt)) == (Keys.Control | Keys.Alt));
            if (gesture == NavigationGesture.Orbit && primary && (pivotClick || blender))
            {
                if (pivotClick || sculptKeymap.OrbitCenter == SculptOrbitCenter.Surface)
                {
                    if (PickNavigationPoint(e.Location) is { } point)
                        camera = blender ? camera.WithPivot(point) : camera with { Target = point };
                }
                else if (sculptKeymap.OrbitCenter == SculptOrbitCenter.LastStroke && sculptLastStroke is { } last)
                    camera = camera.WithPivot((last.Min + last.Max) * .5f);
                if (pivotClick)
                    Draw();
            }
            surface.Focus();
            navigationSurface = surface;
            navigationGesture = gesture;
            navigationButton = e.Button;
            surface.Capture = true;
            dragging = true;
            rotatingLight = gesture == NavigationGesture.Light;
            lastMouse = e.Location;
        };
        surface.MouseUp += (_, e) =>
        {
            if (navigationSurface == surface && dragging && e.Button == navigationButton)
                surface.Capture = false;
        };
        surface.MouseCaptureChanged += (_, _) =>
        {
            if (navigationSurface != surface || surface.Capture)
                return;
            navigationSurface = null;
            navigationGesture = NavigationGesture.None;
            dragging = rotatingLight = false;
        };
        surface.MouseMove += (_, e) =>
        {
            if (navigationSurface != surface || !dragging || !surface.Capture || uploading)
                return;
            var previous = lastMouse;
            var delta = new Point(e.X - previous.X, e.Y - previous.Y);
            lastMouse = e.Location;
            if (rotatingLight)
            {
                RotateViewportLight(delta.X, surface.ClientSize.Width);
                return;
            }
            var size = ViewSize;
            camera = navigationGesture switch
            {
                NavigationGesture.Pan => camera.Pan(delta, size, ViewportTranslationSpeed),
                NavigationGesture.Zoom => camera.Zoom(-delta.Y * 4, new(size.Width / 2, size.Height / 2), size, ViewportTranslationSpeed),
                _ when BlenderSculptNavigation && sculptKeymap.Trackball && CanUseAdvancedViewportCamera =>
                    camera.TrackballOrbit(previous, e.Location, size),
                _ => camera.Orbit(delta, viewportNavigationSpeed)
            };
            if (sculptSession is { } sculpt)
                sculpt.Cursor = null;
            UpdateViewportFraming();
            Draw();
        };
        surface.MouseWheel += (_, e) =>
        {
            if (!HasViewportScene || uploading || (busy && !SculptReviewActive && restoreReviewScene is null) || fusionDrag is not null || headDrag is not null || SculptStrokeActive ||
                SculptMaskSelectionActive || sculptBoxReady || sculptAdjustment is not null || sculptCurve is not null)
                return;
            var size = ViewSize;
            var cursor = surface == viewport || surface == embeddedViewport ? e.Location : new Point(size.Width / 2, size.Height / 2);
            var anchor = BlenderSculptNavigation && sculptKeymap.ZoomAtSurface ? PickNavigationPoint(cursor) : null;
            camera = camera.Zoom(e.Delta, cursor, size, ViewportTranslationSpeed, anchor);
            if (sculptSession is { } sculpt)
                sculpt.Cursor = null;
            UpdateViewportFraming();
            Draw();
        };
    }

    private NavigationGesture ResolveNavigationGesture(Panel surface, MouseEventArgs mouse, bool primary)
    {
        var modifiers = ModifierKeys;
        var button = mouse.Button;
        if (button == MouseButtons.Left && lightModifier)
            return NavigationGesture.Light;
        if (primary && BlenderSculptNavigation)
        {
            if (button != MouseButtons.Middle &&
                !(button == MouseButtons.Left && sculptKeymap.EmulateMiddle && modifiers.HasFlag(Keys.Alt)))
                return NavigationGesture.None;
            return (modifiers & (Keys.Shift | Keys.Control)) switch
            {
                Keys.Shift => NavigationGesture.Pan, Keys.Control => NavigationGesture.Zoom,
                _ => NavigationGesture.Orbit
            };
        }
        bool pivot = (modifiers & (Keys.Control | Keys.Alt)) == (Keys.Control | Keys.Alt);
        return button switch
        {
            MouseButtons.Left when !primary || pivot ||
                (!modifiers.HasFlag(Keys.Control) && !BlocksSculptOrbit(surface, mouse.Location)) => NavigationGesture.Orbit,
            MouseButtons.Middle => NavigationGesture.Pan,
            MouseButtons.Right => NavigationGesture.Zoom,
            _ => NavigationGesture.None
        };
    }

    private System.Numerics.Vector3? PickNavigationPoint(Point location)
    {
        if (sculptSession is { } editor)
            return PickSculptTarget(editor, location)?.Hit.Position;
        if (worker is { } view &&
            SurfacePoint.Pick(view.VisibleScene, camera, ViewSize, location) is { } point)
            return point.Position(view.VisibleScene);
        return null;
    }

    private Size ViewSize => new(Math.Clamp(viewport.ClientSize.Width, 1, 8192),
        Math.Clamp(viewport.ClientSize.Height, 1, 8192));
    private Size ReferenceViewSize => new(Math.Clamp(viewportLayout.First.ClientSize.Width, 1, 8192),
        Math.Clamp(viewportLayout.First.ClientSize.Height, 1, 8192));

    private bool CanImport => worker is not null && !closing && !viewportFailed && !busy &&
        fusionEditor is null && !fusionSelectionOpen && headEditor is null && bodyEditor is null && mouthEditor is null &&
        surfaceEditor is null && textureEditor is null && wardrobeEditor is null && animationSession is null && sculptSession is null;
    private bool HasViewportScene => scene is not null || fusionEditor is not null || restoreReviewScene is not null;
    private bool CanSaveCommittedDocument => CanImport || viewportFailed && dna is not null &&
        !closing && !busy && !uploading && !characterWorkspaceSwitching && markingAnchor is null &&
        headDrag is null && headLandmarkPress is null && fusionDrag is null && !fusionPanel.BodyWeightEditing &&
        bodyEditor?.ExactGestureStart is null && surfaceEditor?.GestureStart is null && mouthEditor?.Gesture is null &&
        !SculptStrokeActive && sculptSession is not { StrokeFinishing: true } && sculptSession?.DentalDrag is null;
    private bool CanRefreshPreview => (HasViewportScene || viewportFailed) && worker is not null &&
        !busy && !uploading && !closing && !refreshingPreview && !SculptStrokeActive;
    private (Scene Visible, Scene Rendered)? failedViewportFrame;

    private async Task RefreshPreviewAsync()
    {
        if (!CanRefreshPreview || worker is not { } activeWorker)
            return;

        const string refreshing = "正在刷新预览…";
        refreshingPreview = true;
        refreshPreview.Enabled = false;
        status.Text = refreshing;
        try
        {
            if (viewportFailed)
            {
                var saved = failedViewportFrame ?? (activeWorker.VisibleScene, activeWorker.RenderedScene);
                await activeWorker.StopAsync();
                if (closing) return;
                worker = CreateViewportWorker();
                await worker.ShowAsync(saved.Item1, ViewSize, camera, displayScene: saved.Item2);
                if (closing) return;
                viewportFailed = false;
                failedViewportFrame = null;
                UpdateButtons();
                Draw();
            }
            if (RequireUnrealViewport || liveUnrealCancellation is not null)
                RefreshUnrealViewport();
            else
            {
                await worker!.RefreshAsync();
                if (!closing) status.Text = "已刷新人物预览";
            }
        }
        catch (Exception error)
        {
            if (!closing)
                status.Text = $"刷新预览失败：{error.Message}";
        }
        finally
        {
            refreshingPreview = false;
            refreshPreview.Enabled = CanRefreshPreview;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        AttachViewport();
    }

    internal void AttachViewport()
    {
        if (worker is not null)
            return;
        worker = CreateViewportWorker();
        UpdateButtons();
        Draw();
    }

    private ViewportWorker CreateViewportWorker()
    {
        var context = SynchronizationContext.Current!;
        ViewportWorker? created = null;
        created = new(viewport.Handle, message => context.Post(_ =>
        {
            if (!closing && ReferenceEquals(worker, created)) ViewportWorkerFailed(message);
        }, null), () => context.Post(_ =>
        {
            if (!closing && !viewportFailed && viewportStatusInfo.Checked)
                UpdateViewportOverlays();
        }, null)) { Lighting = viewportLighting, WardrobeVisibility = PreviewWardrobeVisibility };
        created.SetDisplay(viewportAppearance, viewportDisplaySettings.Rendering, viewportDisplaySettings.AlwaysUseHairCards);
        return created;
    }

    private void ViewportWorkerFailed(string message)
    {
        viewportFailed = true;
        if (worker is { } view)
            failedViewportFrame ??= (view.VisibleScene, view.RenderedScene);
        if (operationRequiresViewport) cancellation?.Cancel();
        ShowEmbeddedSurface(false);
        UpdateButtons();
        status.Text = $"视口中断 · {message}";
        const string help = "可用「刷新预览」重试。已应用的人物修改和完成的整人雕刻稿仍可保存。";
        SetUnrealViewportNotice(status.Text + Environment.NewLine + help);
        if (!refreshingPreview) ShowError(message + Environment.NewLine + help, "视口错误");
    }

    private static bool IsDna(string path) =>
        string.Equals(Path.GetExtension(path), ".dna", StringComparison.OrdinalIgnoreCase);

    private static string? ModelDrop(IDataObject? data)
    {
        if (data?.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files)
            return null;
        return string.Equals(Path.GetExtension(files[0]), ".glb", StringComparison.OrdinalIgnoreCase) ||
            (DnaDocument.IsAvailable && (IsDna(files[0]) || FitProject.IsProject(files[0]))) ? files[0] : null;
    }

    internal Task LoadModelAsync(string path) =>
        CanImport ? operationTask = ImportAsync(path) : Task.CompletedTask;

    internal Task LoadFittedGlbAsync(string path, string template) =>
        CanImport ? operationTask = ImportAsync(path, template) : Task.CompletedTask;

    private void ChooseHeadDnaDestination()
    {
        if (dna is not { } document || !CanSaveCommittedDocument) return;
        using var dialog = new SaveFileDialog { Filter = "MetaHuman DNA (*.dna)|*.dna", DefaultExt = "dna",
            FileName = $"{displayedName ?? Path.GetFileNameWithoutExtension(document.Source)}-copy.dna", AddExtension = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) _ = SaveDnaAsync(dialog.FileName);
    }

    internal Task SaveDnaAsync(string path) =>
        CanSaveCommittedDocument && dna is { } document ? operationTask = ExportAsync(document, path, wholeCharacter?.Template) : Task.CompletedTask;

    internal Task FitHeadAsync(string obj, string binding, string output) =>
        CanImport && dna is { } document
            ? operationTask = FitHeadAsync(document, obj, binding, output) : Task.CompletedTask;

    internal Task PendingPose => poseTask ?? Task.CompletedTask;
    internal Scene? PreviewScene => scene;
    internal Camera PreviewCamera => camera;
    internal FitComparison? CurrentFitComparison => fitComparison;

    internal void OpenUserModel(string path)
    {
        if (!CanImport)
            return;
        if (IsDna(path) || FitProject.IsProject(path) || !autoFitGlb.Checked)
        {
            _ = LoadModelAsync(path);
            return;
        }
        fitTemplate = ResolveFitTemplate(fitTemplate);
        if (fitTemplate is null && !SelectFitTemplate())
        {
            status.Text = "请选择本地拟合模板，或取消勾选 GLB 自动拟合";
            return;
        }
        _ = LoadFittedGlbAsync(path, fitTemplate!);
    }

    private static string FitTemplateSetting => Path.Combine(
        WorkspacePaths.UserData, "face-template.txt");

    private static string? ReadFitTemplate()
    {
        try
        {
            string setting = FitTemplateSetting;
            if (File.Exists(setting) && new FileInfo(setting).Length <= 8192)
            {
                string path = File.ReadAllText(setting).Trim();
                return ResolveFitTemplate(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ResolveFitTemplate(null);
    }

    private static string? ResolveFitTemplate(string? preferred)
    {
        if (preferred is not null && Path.IsPathFullyQualified(preferred) && IsDna(preferred) && File.Exists(preferred))
            return preferred;
        string bundled = Path.Combine(AppContext.BaseDirectory, "本地模板", "头部-当前自动拟合.dna");
        return File.Exists(bundled) ? bundled : null;
    }

    private bool SelectFitTemplate()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择可重复使用的完整 MetaHuman 头部 DNA 模板",
            Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return false;
        fitTemplate = dialog.FileName;
        characterImportPanel.SuggestTemplate(fitTemplate);
        UpdateFitTemplateHint();
        try
        {
            string setting = FitTemplateSetting;
            Directory.CreateDirectory(Path.GetDirectoryName(setting)!);
            File.WriteAllText(setting, fitTemplate);
            status.Text = $"已选择拟合模板 {Path.GetFileName(fitTemplate)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = "模板在本次运行中可用，模板设置未保存";
        }
        return true;
    }

    private void UpdateFitTemplateHint() =>
        chooseFitTemplate.ToolTipText = fitTemplate is null
            ? "选择一份本机完整头部 DNA，用于后续 GLB 拟合"
            : $"当前模板：{fitTemplate}";

    private async Task ImportAsync(string path, string? template = null, HeadRestoreTools? restoreTools = null, bool restoreBaseColor = true,
        bool preserveHeadSize = false, string? rematchCopy = null)
    {
        if (!CanReplaceDocument())
            return;
        bool restoreHead = restoreTools is not null;
        using var current = new CancellationTokenSource();
        BeginOperation(current, restoreHead ? "正在还原参考头模" : "准备导入");
        DnaDocument? candidate = null;
        DnaDocument? initial = null;
        FitComparison? pendingFit = null;
        WholeCharacter? pendingCharacter = null;
        string? bodyIssue = null;
        SculptDraft? pendingDraft = null, restoreDraft = null;
        ProjectFileVersion? projectVersion = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            bool isProject = FitProject.IsProject(path);
            bool startProjectViewport = isProject && rematchCopy is null && embeddedWorkspace is not null &&
                scene is null && !embeddedInitialized && !embeddedFailed;
            var progressSink = new Progress<ImportProgress>(value =>
            {
                if (cancellation == current && !closing && !uploading)
                {
                    progress.Value = value.Percent;
                    status.Text = value.Stage;
                    // FitProject has validated the archive structure before it begins reading the neutral meshes.
                    if (startProjectViewport && value.Percent == FitProject.ReadingMeshesPercent && !current.IsCancellationRequested && !viewportFailed)
                    {
                        startProjectViewport = false;
                        StartEmbeddedWorkspace(preparingProject: true);
                    }
                }
            });
            Scene next;
            Camera? reviewedCamera = null;
            ProjectAnchor[] savedAnchors = [];
            if (isProject && rematchCopy is not null)
            {
                var templates = Path.Combine(AppContext.BaseDirectory, "本地模板");
                (candidate, next, pendingFit, initial, savedAnchors) = await Task.Run(
                    () => FitProject.ReadRematchedCopy(path, rematchCopy, templates, CreateFitScratch, preserveHeadSize,
                        current.Token, progressSink, character => pendingCharacter = character), current.Token);
                path = rematchCopy;
                projectVersion = ProjectFileVersion.Read(path);
            }
            else if (isProject)
                (candidate, next, pendingFit, initial, savedAnchors) = await Task.Run(
                    () => FitProject.Read(path, CreateFitScratch, current.Token, progressSink,
                        receiveBody: character => pendingCharacter = character, receiveDraft: draft => pendingDraft = draft,
                        opened: version => projectVersion = version), current.Token);
            else if (IsDna(path))
                (candidate, next) = await Task.Run(() => ReadDna(path, current.Token, progressSink), current.Token);
            else if (template is not null)
            {
                (candidate, next, pendingFit) = await Task.Run(
                    () => ReadFittedGlb(path, template, current.Token, restoreHead ? new MappedImportProgress(progressSink, 0, 48) : progressSink), current.Token);
                if (restoreTools is not null)
                {
                    var reviewed = await RestoreAndReviewHeadAsync(restoreTools, template, candidate, pendingFit, restoreBaseColor, current.Token, progressSink);
                    if (reviewed is null)
                    {
                        status.Text = "已放弃头模还原，当前人物保留";
                        return;
                    }
                    initial = candidate;
                    candidate = reviewed.Head;
                    (next, pendingFit, reviewedCamera) = (reviewed.Scene, reviewed.Fit, reviewed.Camera);
                }
            }
            else
            {
                bool importColors = embeddedWorkspace?.SceneOnly == true;
                next = await Task.Run(() =>
                {
                    var imported = GlbReader.Read(path, current.Token, progressSink, readBaseColor: importColors);
                    return importColors ? GlbBaseColors.Preview(imported, current.Token) : imported;
                }, current.Token);
            }
            var bodyTemplates = Path.Combine(AppContext.BaseDirectory, "本地模板");
            if (candidate is not null && pendingCharacter is null && !File.Exists(Path.Combine(bodyTemplates, "整身-身体.dna")))
            {
                bodyIssue = "已打开头部 · 可在「导入与拟合」中选择自己的身体 DNA。";
            }
            else if (candidate is not null && pendingCharacter is null)
            {
                try
                {
                    status.Text = "正在为头部匹配默认身体";
                    var matched = await Task.Run(() => ImportedHeadAssembly.Match(candidate, initial, pendingFit,
                        bodyTemplates, CreateFitScratch, current.Token, new MappedImportProgress(progressSink, 90, 96), preserveHeadSize), current.Token);
                    pendingCharacter = matched.Character;
                    if (!ReferenceEquals(matched.Head, candidate))
                    {
                        candidate.Dispose();
                        initial?.Dispose();
                        (candidate, initial, next, pendingFit) = (matched.Head, matched.Initial, matched.Face, matched.Fit);
                    }
                }
                catch (Exception error) when (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
                {
                    bodyIssue = $"已打开头部 · 默认身体未能匹配：{error.Message}";
                }
            }
            var visible = pendingCharacter?.Assemble(next) ?? next;
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            status.Text = "准备模型预览";
            progress.Value = pendingFit is null ? 90 : 96;
            var size = ViewSize;
            var nextCamera = (pendingCharacter is null ? reviewedCamera : null) ??
                Camera.Fit(visible, size, viewportLens, mirrorX: candidate is not null && pendingFit is null);
            await worker!.ShowAsync(visible, size, nextCamera);
            if (closing)
                return;
            scene = next;
            camera = nextCamera;
            ResetWholeCharacter();
            RestoreViewportLook(ViewportLight.CreatorDefault);
            RestoreViewportBookmarks();
            fitComparison?.DeleteSource();
            var fit = fitComparison = pendingFit;
            pendingFit = null;
            ResetAnchorSession();
            baselineDna = initial;
            initial = null;
            foreach (var anchor in savedAnchors)
                fitAnchors.Add(anchor.Corner, anchor.Point);
            reviewViewRequested = reviewViewDisplayed = LatestFitView;
            BindFace(candidate);
            candidate = null;
            wholeCharacter = pendingCharacter;
            showWholeCharacter = wholeCharacter is not null;
            pendingCharacter = null;
            poseDirty = false;
            if (fit is not null)
            {
                fitReviewPanel.Bind(fit);
                fitReviewPanel.ShowView(reviewViewDisplayed);
                UpdateAnchorPanel();
                if (!tabs.TabPages.Contains(fitReviewTab))
                    tabs.TabPages.Insert(1, fitReviewTab);
                if (showWholeCharacter) tabs.SelectedIndex = 0;
                else tabs.SelectedTab = fitReviewTab;
            }
            else
            {
                tabs.TabPages.Remove(fitReviewTab);
                tabs.SelectedIndex = dna is null ? 0 : 1;
            }
            displayedName = Path.GetFileNameWithoutExtension(path) + (fit is not null && !isProject ? "-拟合" : "");
            if (isProject && projectVersion is not null)
            {
                activeFitProject = new(Path.GetFullPath(path), projectVersion);
                if (pendingDraft is not null && wholeCharacter is not null)
                {
                    projectSculpt = new(dna!.Source, wholeCharacter.Body.Source, pendingDraft);
                    restoreDraft = pendingDraft;
                }
            }
            if (template is not null && !isProject)
                savedDocument = null;
            else
                RememberDocument();
            if (restoreHead) displayedName = Path.GetFileNameWithoutExtension(path) + "-还原";
            Text = $"Human鸭 — {Path.GetFileName(path)}";
            ShowParts(visible);
            status.Text = bodyIssue ?? (wholeCharacter is { } figure
                ? (rematchCopy is null ? "已加载整人" : $"已打开配身副本 {Path.GetFileName(path)}") + $" · 最大领口间隙 {figure.AfterMm:0.####} mm"
                : restoreHead ? "已应用头模还原，可继续编辑或另存头部 DNA" : isProject && fit is not null
                ? $"已打开 {fit.SourceName} 的拟合工程 · 恢复 {savedAnchors.Length} 个锚点" : fit is { } result
                ? $"离线拟合完成 · 表面距离 {result.Stats.BeforeRmsMm:0.0} → {result.Stats.AfterRmsMm:0.0} mm" +
                    (result.OcclusionSummary is { } occlusion ? $" · {occlusion}" : "")
                : $"已导入 {next.Parts.Length:N0} 个网格部件 · {next.Indices.Length / 3:N0} 个三角面");
            if (showWholeCharacter) RequestAutomaticLumenPreview();
            info.Text = next.Warnings.Length == 0 ? Hint : string.Join(" ", next.Warnings);
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "导入已取消";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = characterImportOpen ? $"导入失败 · {error.Message}" : "导入失败";
                if (!characterImportOpen)
                    ShowError(error.Message, "导入模型", error);
            }
        }
        finally
        {
            candidate?.Dispose();
            initial?.Dispose();
            pendingFit?.DeleteSource();
            pendingCharacter?.Dispose();
            uploading = false;
            EndOperation();
            if (restoreDraft is not null && !closing && dna is { } draftHead)
                await OpenSculptEditorAsync(draftHead, wholeCharacter, restoreDraft);
        }
    }

    private static (DnaDocument, Scene) ReadDna(string path, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(15, "读取 DNA 数据层"));
        var document = DnaDocument.Open(path);
        try
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new(65, "计算中性姿势"));
            return (document, document.Evaluate(document.NeutralControls()));
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static (DnaDocument, Scene, FitComparison) ReadFittedGlb(string path, string template,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(3, "读取本地拟合模板"));
        using var donor = DnaDocument.Open(template);
        var files = new List<string>();
        DnaDocument? document = null;
        try
        {
            progress.Report(new(5, "保留原始 GLB 工程副本"));
            string snapshot = Scratch();
            FitProject.SnapshotSource(path, snapshot, token);
            progress.Report(new(8, "读取中性人头 GLB"));
            var source = GlbReader.Read(snapshot, token, headReference: true);
            var fit = HeadSurfaceFit.Run(donor, source, Scratch, token, progress);
            token.ThrowIfCancellationRequested();
            document = DnaDocument.Open(fit.DnaPath, ownsSource: true, protectedInputs: [template, path]);
            document.GlobalFitResidual = HeadFitResidual.ReadGlb(fit.ResidualPath);
            var neutral = document.Evaluate(document.NeutralControls());
            var aligned = fit.Review.AlignSource(source, fit.Stats.YawDegrees, token);
            files.Remove(fit.DnaPath);
            files.Remove(snapshot);
            return (document, neutral, new(aligned, neutral, fit.Stats, fit.Review, snapshot, Path.GetFileName(path),
                NoseOcclusion: fit.Occlusion));
        }
        catch
        {
            document?.Dispose();
            throw;
        }
        finally
        {
            foreach (var file in files)
                DnaDocument.DeleteScratch(file);
        }

        string Scratch()
        {
            string file = CreateFitScratch();
            files.Add(file);
            return file;
        }
    }

    private static string CreateFitScratch()
    {
        try
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "work");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"HumanDuck-face-{Guid.NewGuid():N}.tmp");
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Path.GetTempFileName();
        }
    }

    private void SelectHeadFitFiles()
    {
        if (!CanImport || dna is null)
            return;
        using var head = new OpenFileDialog
        {
            Title = "选择保留 MetaHuman 顶点编号的中性人头 OBJ",
            Filter = "人头 OBJ (*.obj)|*.obj", CheckFileExists = true
        };
        if (head.ShowDialog(this) != DialogResult.OK)
            return;
        using var binding = new OpenFileDialog
        {
            Title = "选择与该 OBJ 配套的绑定 DNA",
            Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true,
            InitialDirectory = Path.GetDirectoryName(head.FileName) ?? ""
        };
        if (binding.ShowDialog(this) != DialogResult.OK)
            return;
        using var output = new SaveFileDialog
        {
            Title = "保存离线适配结果（LOD0）", Filter = "MetaHuman DNA (*.dna)|*.dna",
            DefaultExt = "dna", AddExtension = true,
            FileName = $"{Path.GetFileNameWithoutExtension(head.FileName)}-LOD0.dna"
        };
        if (output.ShowDialog(this) == DialogResult.OK)
            _ = FitHeadAsync(head.FileName, binding.FileName, output.FileName);
    }

    private async Task FitHeadAsync(DnaDocument template, string obj, string binding, string output)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备离线适配 LOD0 人头");
        bool saved = false;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progressSink = new Progress<ImportProgress>(value =>
            {
                if (cancellation == current && !closing)
                {
                    progress.Value = value.Percent;
                    status.Text = value.Stage;
                }
            });
            await Task.Run(() => template.FitHead(obj, binding, output, current.Token, progressSink), current.Token);
            saved = true;
            status.Text = $"已写出 {Path.GetFileName(output)}";
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消离线适配";
        }
        catch (Exception error)
        {
            status.Text = "离线适配失败";
            if (!closing)
                ShowError(error.Message, "离线适配人头");
        }
        finally
        {
            EndOperation();
        }
        if (saved && CanImport)
            await ImportAsync(output);
    }

    private async Task ExportAsync(DnaDocument document, string path, string? additionalProtected = null)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "正在另存 DNA 数据层", keepLiveUnreal: true, requiresViewport: false);
        progress.Style = ProgressBarStyle.Marquee;
        try
        {
            if (additionalProtected is not null && string.Equals(Path.GetFullPath(path), additionalProtected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择新的头部 DNA 文件名，身体模板会保留。");
            if (!viewportFailed && poseTask is { } posing)
                await posing;
            await Task.Run(() => document.Export(path, current.Token), current.Token);
            status.Text = $"已另存 {Path.GetFileName(path)}";
        }
        catch (OperationCanceledException)
        {
            status.Text = "另存已取消";
        }
        catch (Exception error)
        {
            status.Text = "另存 DNA 失败";
            if (!closing)
                ShowError(error.Message, "另存 DNA");
        }
        finally
        {
            progress.Style = ProgressBarStyle.Blocks;
            EndOperation();
        }
    }

    private bool operationRequiresViewport;
    private void BeginOperation(CancellationTokenSource source, string message, bool keepLiveUnreal = false, bool requiresViewport = true)
    {
        CloseLumenPreview();
        if (!keepLiveUnreal)
        {
            InterruptAutomaticLumenPreview();
            StopLiveUnrealPreview(refresh: false);
        }
        if (importOverlay is not null)
            _ = SetImportOverlayAsync(null);
        busy = true;
        operationRequiresViewport = requiresViewport;
        cancellation = source;
        UpdateButtons();
        cancel.Enabled = true;
        progress.Value = 0;
        progress.Visible = true;
        status.Text = message;
    }

    private void ShowError(string message, string title, Exception? diagnostic = null)
    {
        if (errorSink is not null)
            errorSink(diagnostic?.ToString() ?? message, title);
        else
        {
            using var dialog = new StudioNoticeDialog(title, message, diagnostic?.ToString() ?? message);
            dialog.ShowDialog(this);
        }
    }

    private void EndOperation()
    {
        cancellation = null;
        busy = false;
        progress.Visible = cancel.Enabled = false;
        if (!closing) RefreshProjectTitle(compareCommitted: true);
        UpdateButtons();
        Draw();
        if (poseDirty)
            SchedulePreview();
        ResumeLumenAfterEmbeddedEdit();
        StartRequestedLumenPreview();
    }

    private void UpdateButtons()
    {
        open.Enabled = CanImport;
        openDna.Enabled = CanImport && DnaDocument.IsAvailable;
        fitTools.Enabled = outputTools.Enabled = CanImport && markingAnchor is null;
        openWholeGlb.Enabled = fitTools.Enabled;
        fitWholeGlb.Enabled = fitTools.Enabled && DnaDocument.IsAvailable;
        attachBody.Enabled = fitTools.Enabled && dna is not null;
        exportBody.Enabled = fitTools.Enabled && wholeCharacter is not null;
        sendUnreal.Enabled = exportUnreal.Enabled = exportDnaPair.Enabled = exportDccSource.Enabled = exportBody.Enabled && dna is not null;
        configureUnreal.Enabled = outputTools.Enabled;
        originalCharacter.Enabled = fitTools.Enabled && wholeCharacter?.Review is not null;
        originalCharacter.Text = showOriginalCharacter ? "返回拟合整人" : "对照原始整身";
        exportDna.Text = wholeCharacter is null ? "另存 DNA…" : "另存头部 DNA…";
        projects.Enabled = CanImport && DnaDocument.IsAvailable && markingAnchor is null;
        startPage.Open.Enabled = open.Enabled;
        startPage.Visible = !HasViewportScene;
        viewportLayout.Visible = HasViewportScene || busy;
        refreshPreview.Enabled = CanRefreshPreview;
        UpdateFooter();
        bool splitFit = wholeCharacter?.Review?.Reference.Split is not null;
        saveProject.Enabled = CanWriteFitProject;
        saveProject.Text = activeFitProject is not null ? "另存工程为…" : splitFit ? "分件拟合请另存人物包" : ImportedHeadWithBody ? "保存整人拟合工程…" :
            wholeCharacter is null ? "保存拟合工程…" : "保存头部拟合工程…";
        chooseFitTemplate.Enabled = autoFitGlb.Enabled = CanImport && DnaDocument.IsAvailable;
        fitHead.Enabled = CanImport && dna is not null;
        exportDna.Enabled = CanImport && dna is not null && markingAnchor is null;
        exportGeometry.Enabled = exportDna.Enabled;
        dnaControls.Enabled = faceBoard.Enabled = resetFace.Enabled = exportDna.Enabled;
        faceBoardSection.Enabled = fitFaceBoard.Enabled = faceBoard.Enabled;
        fitReviewPanel.Enabled = CanImport && fitComparison is not null && !showWholeCharacter;
        UpdateBodyPoseTab();
        focus.Enabled = HasViewportScene && !closing && !viewportFailed && !uploading;
        UpdateViewportFraming();
        UpdateLumenPreviewCommand();
        UpdateViewportLodControls();
        RefreshViewportBoneControls();
        UpdateFusionControls();
        UpdateHeadEditControls();
        bodyParameters.Enabled = bodyEditor is not null && !busy;
        editMouth.Enabled = CanImport && markingAnchor is null && dna is { } mouth && HasMouthMeshes(mouth);
        mouthEditPanel.Enabled = mouthEditor is not null && !busy;
        materialMenu.Enabled = CanImport && markingAnchor is null && dna is not null;
        surfaceEditPanel.Enabled = surfaceEditor is not null && !busy;
        textureOverridePanel.Enabled = CanEditTextures;
        wardrobeMenu.Enabled = CanImport && markingAnchor is null && dna is not null;
        wardrobeMenu.DropDownItems[1].Enabled = wardrobeMenu.DropDownItems[2].Enabled = wholeCharacter is not null;
        wardrobeEditPanel.Enabled = wardrobeEditor is not null && !busy;
        if (wardrobeEditor is { } wardrobe)
            DisplayNativeOutfitPreviewState(wardrobe);
        animationPanel.Enabled = animationSession is { Resetting: false } && !busy;
        UpdateCharacterWorkspace();
        if (animationSession is null && RequestedViewportLod != PresentedViewportLod && CanChooseViewportLod)
            SchedulePreview();
    }

    private void RequestPose()
    {
        if (showOriginalCharacter)
        {
            showOriginalCharacter = false;
            UpdateButtons();
        }
        if (reviewViewRequested == FitReviewView.Source)
            reviewViewRequested = LatestFitView;
        if (fitComparison is not null)
            fitReviewPanel.ShowGuidance(FitCheckPose.Neutral);
        SchedulePreview();
    }

    internal void ShowFitSource(bool original) => ShowFitView(original ? FitReviewView.Source : LatestFitView);

    internal void ShowFitView(FitReviewView view)
    {
        if (!CanImport || fitComparison is null || markingAnchor is not null || showWholeCharacter ||
            (view == FitReviewView.Corrected && baselineDna is null))
            return;
        reviewViewRequested = view;
        if (importOverlay is not null)
            _ = SetImportOverlayAsync(null);
        if (characterImportOpen)
            RefreshImportComparisonControls();
        UpdateViewportLodControls();
        SchedulePreview();
    }

    internal void ApplyReviewPose(FitCheckPose pose)
    {
        if (!CanImport || fitComparison is null || markingAnchor is not null)
            return;
        string[] names = pose switch
        {
            FitCheckPose.Blink => ["CTRL_L_eye_blink.ty", "CTRL_R_eye_blink.ty"],
            FitCheckPose.Jaw => ["CTRL_C_jaw.ty"],
            FitCheckPose.Smile => ["CTRL_L_mouth_cornerPull.ty"],
            _ => []
        };
        var controls = dnaControls.Channels;
        if (names.Any(name => !controls.Any(control => control.Name == name && control.Maximum > 0)))
        {
            status.Text = "当前 DNA 模板缺少该检查姿势所需的控制通道";
            return;
        }
        float strength = pose == FitCheckPose.Blink ? 1f : 0.8f;
        var changes = controls.Select((control, index) =>
            (index, names.Contains(control.Name) ? control.Maximum * strength : 0f)).ToArray();
        dnaControls.ApplyPose(changes);
        if (reviewViewRequested == FitReviewView.Source)
            ShowFitSource(false);
        fitReviewPanel.ShowGuidance(pose);
    }

    private void SchedulePreview()
    {
        CloseLumenPreview();
        poseDirty = true;
        if (dna is { } document && CanImport && poseTask is not { IsCompleted: false })
            poseTask = UpdatePoseAsync(document);
    }

    private async Task UpdatePoseAsync(DnaDocument document)
    {
        try
        {
            while (poseDirty && CanImport && dna == document)
            {
                poseDirty = false;
                var view = reviewViewRequested;
                int lod = RequestedViewportLod;
                Scene? display = null;
                string? lodError = null;
                Scene next, preview;
                if (view == FitReviewView.Source)
                    next = preview = fitComparison!.Source;
                else if (markingAnchor is not null)
                    next = preview = fitComparison!.Neutral;
                else
                {
                    var values = dnaControls.Snapshot();
                    var previewDocument = view == FitReviewView.Baseline ? baselineDna ?? document : document;
                    var character = showWholeCharacter ? wholeCharacter : null;
                    var bodyPose = bodyPosePanel.Pose;
                    (next, preview) = await Task.Run(() =>
                    {
                        if (character is not null)
                            return character.Evaluate(previewDocument, values, bodyPose);
                        var head = previewDocument.Evaluate(values);
                        return (head, head);
                    });
                    if (lod > 0 && CanImport && dna == document)
                    {
                        try
                        {
                            display = await Task.Run(() => character is not null
                                ? character.EvaluatePreviewLod(previewDocument, values, bodyPose, lod)
                                : previewDocument.EvaluatePreviewLod(values, lod));
                        }
                        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or
                            NotSupportedException or EntryPointNotFoundException)
                        {
                            lodError = error.Message;
                        }
                    }
                }
                if (!CanImport || dna != document)
                {
                    poseDirty |= !closing && dna == document;
                    return;
                }
                if (poseDirty && (view != reviewViewRequested || lod != RequestedViewportLod))
                    continue;
                var size = ViewSize;
                int previousLod = PresentedViewportLod;
                await worker!.ShowAsync(preview, size, camera, AnchorMarkers(next, view, size, camera), displayScene: display);
                renderedViewportLod = display is not null ? lod : 0;
                if (lodError is not null)
                {
                    preferredViewportLod = 0;
                    status.Text = $"该 DNA 的 LOD {lod} 无法预览。已恢复 LOD 0。{lodError}";
                }
                UpdateViewportLodControls();
                RefreshViewportBoneControls();
                scene = next;
                if (fitComparison is not null && reviewViewDisplayed != view)
                {
                    reviewViewDisplayed = view;
                    fitReviewPanel.ShowView(view);
                    ShowParts(display ?? preview);
                    info.Text = view == FitReviewView.Source ? "原始 GLB（已对齐） · " + Hint : Hint;
                }
                else if (previousLod != PresentedViewportLod || showWholeCharacter && wholeCharacter?.Review is not null)
                    ShowParts(display ?? preview);
                Draw();
            }
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = error.Message;
        }
    }

    private void ShowParts(Scene loaded)
    {
        var layers = loaded.WardrobeLayers;
        int count = loaded.Parts.Length + layers.Length;
        int triangles = (loaded.Indices.Length + layers.Sum(layer => layer.Piece.Indices.Length)) / 3;
        modelSummary.Text = count == 0 ? "导入后可查看网格和材质。" :
            $"{count:N0} 个对象 / 材质组  ·  {triangles:N0} 个三角面";
        parts.BeginUpdate();
        try
        {
            parts.Items.Clear();
            parts.Items.AddRange(loaded.Parts.Select(part => new ListViewItem(
                [part.Node, part.Material, (part.IndexCount / 3).ToString("N0")])).ToArray());
            parts.Items.AddRange(layers.Select(layer => new ListViewItem(
                [layer.Piece.Name, "衣橱", (layer.Piece.Indices.Length / 3).ToString("N0")])).ToArray());
        }
        finally
        {
            parts.EndUpdate();
        }
    }

    private void FocusScene()
    {
        if (fusionDrag is not null || headDrag is not null)
            return;
        if (animationSession is { } animation && !uploading && worker is { } animationView)
        {
            camera = FrameAnimation(animationView.VisibleScene, animation.Whole);
            Draw();
            return;
        }
        if (wardrobeEditor is not null && !uploading && worker is { } wardrobeView)
        {
            camera = FrameWardrobe(wardrobeView.VisibleScene, wardrobeEditPanel.Slot.UsesBody());
            Draw();
            return;
        }
        if (surfaceEditor is not null && !uploading && worker is { } surfaceView)
        {
            camera = FrameSurface(surfaceView.VisibleScene, surfaceEditPanel.Page, surfaceEditPanel.FullBody);
            Draw();
            return;
        }
        if (textureEditor is not null && !uploading && worker is { } textureView)
        {
            camera = FrameTextureOverrides(textureView.VisibleScene);
            Draw();
            return;
        }
        if (mouthEditor is not null && !uploading && worker is { } mouthView)
        {
            camera = FrameMouth(mouthView.VisibleScene, mouthEditPanel.Page);
            Draw();
            return;
        }
        if (bodyEditor is { } body && !uploading)
        {
            camera = Camera.FrameFront(body.Neutral.Minimum, body.Neutral.Maximum, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX);
            Draw();
            return;
        }
        if (headEditor is { } head && !uploading)
        {
            camera = FrameHeadEditor(head.Baseline);
            Draw();
            return;
        }
        if (fusionEditor is { } comparison && !uploading)
        {
            SetFusionFraming(comparison.Framing);
            return;
        }
        if (scene is null || uploading)
            return;
        var framed = fitComparison?.Neutral ?? scene;
        camera = Camera.Fit(showOriginalCharacter ? wholeCharacter!.Review!.Original :
            showWholeCharacter ? wholeCharacter!.Assemble(framed) : framed, ViewSize, viewportLens, mirrorX: camera.MirrorX);
        Draw();
    }

    private void Draw()
    {
        embeddedToolsDirty = true;
        if (!uploading && !closing && !viewportFailed && WindowState != FormWindowState.Minimized)
        {
            if (camera.Lens != viewportLens)
                camera = camera with { Lens = viewportLens };
            CheckLumenFraming();
            RefreshEmbeddedWorkspace();
            if (liveUnrealSession is not null && !busy)
            {
                if (!CanContinueLiveUnreal)
                    StopLiveUnrealPreview(refresh: false);
                else
                {
                    SyncLiveUnrealCamera();
                    UpdateLiveUnrealLayout();
                }
            }
            if (viewportStatusInfo.Checked || viewportShortcutInfo.Checked || viewportAxisInfo.Checked || sculptSession is not null)
                UpdateViewportOverlays();
            if (bodyEditor is { Presenting: true } body)
            {
                body.RedrawAfterPresent = true;
                return;
            }
            var size = ViewSize;
            if (liveUnrealOverlay is null && !EmbeddedLumenVisible && worker is { } view)
            {
                var markers = bodyEditor is not null ? null :
                    headEditor is { } head ? (CanManipulateHeadPreview(head) ? HeadEditMarkers(head, view.VisibleScene) : null) :
                    fusionEditor is { } editor ? FusionMarkers(editor, view.VisibleScene, camera, size) :
                    scene is null || animationSession is not null || restoreReviewScene is not null ? null : AnchorMarkers(scene, reviewViewDisplayed, size, camera);
                if (sculptSession is not null)
                    markers = SculptMaskMarkers(camera, size);
                view.Redraw(size, camera, markers, SculptBrushGuides() ?? BodyMeasurementGuides());
            }
            if (fusionEditor is not null && viewportLayout.ShowReferences)
            {
                fusionReferenceA?.Redraw(ReferenceViewSize, camera);
                fusionReferenceB?.Redraw(ReferenceViewSize, camera);
            }
        }
    }

    private async void CloseAsync(object? sender, FormClosingEventArgs e)
    {
        if (closed || worker is null)
            return;
        e.Cancel = true;
        if (closing || checkingCloseDraft)
            return;
        bool protectChanges = e.CloseReason is CloseReason.UserClosing or CloseReason.ApplicationExitCall;
        bool hasDraft = protectChanges && HasCharacterDraft();
        bool hasUnsaved = protectChanges && HasUnsavedDocument;
        bool unsavedProjectSculpt = protectChanges && PendingProjectSculpt;
        if (hasDraft || hasUnsaved || unsavedProjectSculpt)
        {
            checkingCloseDraft = true;
            try
            {
                string message = hasDraft ? $"退出后，「{CurrentWorkspacePage.Caption}」中的本次编辑将丢失。" : "";
                if (hasUnsaved)
                    message += "当前人物还有已应用但未保存的修改。";
                if (unsavedProjectSculpt)
                    message += "雕刻修改尚未写入当前工程。返回后可按 Ctrl+S 保存。";
                else if (HasUnsavedSculptDraft && sculptSession is { Body: not null })
                    message += "如需保留，可返回后选择「保存雕刻稿」。";
                using var notice = new StudioNoticeDialog("有未保存的编辑", message, accept: "放弃并退出", preferCancel: true);
                if (notice.ShowDialog(this) != DialogResult.OK)
                    return;
            }
            finally { checkingCloseDraft = false; }
        }
        closing = true;
        Enabled = false;
        embeddedTimer?.Stop();
        InterruptAutomaticLumenPreview();
        CloseLumenPreview();
        StopLiveUnrealPreview(refresh: false);
        cancellation?.Cancel();
        characterPresetsCancellation?.Cancel();
        fusionPresetCancellation?.Cancel();
        fusionPreviewCancellation?.Cancel();
        bodyPreviewCancellation?.Cancel();
        mouthPreviewCancellation?.Cancel();
        surfacePreviewCancellation?.Cancel();
        wardrobePreviewCancellation?.Cancel();
        CancelHeadEditPreviewWork();
        animationTimer.Stop();
        if (operationTask is { } operating)
            await operating;
        if (LumenPreviewTask is { } renderingLumen)
            await renderingLumen;
        if (LiveUnrealPreviewTask is { } livePreview)
            await livePreview;
        if (animationSession is { } animation)
            await StopLiveFaceReceiverAsync(animation);
        if (poseTask is { } posing)
            await posing;
        if (fusionPreviewTask is { } previewing)
            await previewing;
        if (headPreviewTask is { } sculpting)
            await sculpting;
        if (sculptPreviewTask is { } brushing)
            await brushing;
        if (headEditor is { } head)
            ReleaseHeadEditPreview(head);
        if (bodyPreviewTask is { } reshaping)
            await reshaping;
        if (bodyEditor is { } body)
        {
            await StopBodyApexWarmupAsync(body);
            body.Dispose();
        }
        await StopMouthPreviewAsync();
        mouthEditor?.Dispose();
        await StopSurfacePreviewAsync();
        await StopWardrobePreviewAsync();
        if (animationFrameTask is { } animating)
            await animating;
        await CloseFusionEditorAsync();
        CloseCharacterPresets();
        ResetCharacterPresets();
        if (characterPresetImageTask is { } renderingCharacterPresets)
            await renderingCharacterPresets;
        if (fusionThumbnailTask is { } renderingPresets)
            await renderingPresets;
        await worker.StopAsync();
        StopEmbeddedWorkspace();
        ResetWholeCharacter();
        ClearFaceContourUndo();
        baselineDna?.Dispose();
        dna?.Dispose();
        fitComparison?.DeleteSource();
        closed = true;
        BeginInvoke(Close);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && fitReviewTab.Parent is null)
            fitReviewTab.Dispose();
        if (disposing && wholeFitTab.Parent is null)
            wholeFitTab.Dispose();
        if (disposing && bodyPoseTab.Parent is null)
            bodyPoseTab.Dispose();
        if (disposing)
        {
            animationTimer.Dispose();
            if (animationTab.Parent is null)
                animationTab.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BindFace(DnaDocument? document, float[]? pose = null, bool keepPrevious = false)
    {
        if (!keepPrevious)
            dna?.Dispose();
        dna = document;
        dnaControls.SetDocument(document, pose);
        faceBoard.Bind();
        faceBoardSection.Items.Clear();
        if (document is not null)
        {
            faceBoardSection.Items.AddRange(faceBoard.Sections.Cast<object>().ToArray());
            faceBoardSection.SelectedIndex = 0;
        }
    }
}
