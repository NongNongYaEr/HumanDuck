namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem viewportLiveUnreal = new("UE 实时预览")
        { Name = "viewportLiveUnreal", Enabled = false };
    private readonly ToolStripButton viewportLiveUnrealAction = new("UE 实时预览")
        { Name = "viewportLiveUnrealAction", Available = false };
    private CancellationTokenSource? liveUnrealCancellation;
    private UnrealLivePreview? liveUnrealSession;
    private LiveUnrealPreviewOverlay? liveUnrealOverlay;
    private (DnaDocument Head, WholeCharacter Character, LumenLibraryRole Role, Scene? Neutral)? libraryLumenSource;
    private Scene? liveUnrealEditBaseline;
    private bool liveUnrealReadingEdits;
    private bool liveLinkedMaterials;
    private bool liveFusionMaterials;
    internal Task? LiveUnrealPreviewTask { get; private set; }
    internal UnrealLiveFrame? LastLiveUnrealFrame { get; private set; }
    internal string? LiveUnrealSessionDirectory { get; private set; }
    internal bool LiveUnrealSnapshotInProgress { get; private set; }
    internal Guid? LiveUnrealPreloadedCharacterId => liveUnrealSession?.PreloadedCharacterId;
    private bool LiveUnrealSwitchingCharacter => liveUnrealSession?.IsSwitchingCharacter == true;

    private bool CanStartLiveUnreal => liveUnrealCancellation is null && LiveUnrealUnavailableReason is null;
    private bool CanContinueLiveUnreal => !closing && !viewportFailed && wholeCharacter is not null && dna is not null &&
        showWholeCharacter && !showOriginalCharacter && faceTrackingCanvas is null && markingAnchor is null;

    private string? LiveUnrealUnavailableReason
    {
        get
        {
            if (closing || viewportFailed || worker is null)
                return "视口不可用";
            if (busy || uploading)
                return "等待当前操作";
            if (wholeCharacter is null || dna is null)
                return "需要已装配的头身";
            if (showOriginalCharacter || faceTrackingCanvas is not null || markingAnchor is not null)
                return "返回人物编辑视图";
            if (!showWholeCharacter && !CanImport)
                return "先退出当前编辑";
            return null;
        }
    }

    private bool LiveUnrealDirectTools => headEditor is not null || bodyEditor is not null || fusionEditor is not null || sculptSession is not null;
    private bool LiveUnrealEditing => LiveUnrealDirectTools || surfaceEditor is not null || mouthEditor is not null ||
        wardrobeEditor is not null || textureEditor is not null || animationSession is not null;

    private void WireLiveUnrealPreview()
    {
        viewportLiveUnreal.Click += (_, _) => ToggleLiveUnrealPreview();
        viewportLiveUnrealAction.Click += (_, _) => ToggleLiveUnrealPreview();
        viewportEnvironment.DropDownItems.Add(viewportLiveUnreal);
    }

    private void ToggleLiveUnrealPreview()
    {
        if (liveLinkedMaterials || liveFusionMaterials)
        {
            StopLiveUnrealPreview(refresh: false);
            return;
        }
        if (!CanPreviewFusionMaterials && (CanPresentEmbeddedWorkspace || embeddedShown))
            return;
        if (liveUnrealCancellation is not null && !RequireUnrealViewport)
            StopLiveUnrealPreview(refresh: true);
        else if (CanStartLiveUnreal && SelectLumenPreviewEditor() is { } editor)
            _ = PreviewLiveUnrealAsync(editor);
    }

    private void UpdateLiveUnrealCommand()
    {
        if (liveLinkedMaterials)
        {
            bool closingPreview = liveUnrealCancellation?.IsCancellationRequested == true;
            viewportLiveUnreal.Available = viewportLiveUnrealAction.Available = true;
            viewportLiveUnreal.Enabled = viewportLiveUnrealAction.Enabled = !closingPreview;
            viewportLiveUnreal.Checked = liveUnrealOverlay is not null;
            string action = closingPreview ? "正在返回内嵌 Lumen" : liveUnrealOverlay is null
                ? "UE 材质装配中 · 取消" : "UE 关联材质 · 返回";
            viewportLiveUnreal.Text = viewportLiveUnrealAction.Text = action;
            viewportLiveUnreal.ToolTipText = viewportLiveUnrealAction.ToolTipText = "保留已保存的材质关联，返回内嵌 Lumen。";
            return;
        }
        if (UpdateEmbeddedLumenCommand())
            return;
        viewportLiveUnreal.Available = true;
        viewportLiveUnrealAction.Available = !closing && wholeCharacter is not null && dna is not null;
        bool enabled = !RequireUnrealViewport && liveUnrealCancellation is { IsCancellationRequested: false } || CanStartLiveUnreal;
        viewportLiveUnreal.Enabled = viewportLiveUnrealAction.Enabled = enabled;
        viewportLiveUnreal.Checked = liveUnrealOverlay is not null;
        var reason = liveUnrealCancellation is null ? LiveUnrealUnavailableReason : null;
        string hint = reason ?? "在本机 UE 中持续渲染当前人物，可环绕、平移和缩放。";
        viewportLiveUnreal.ToolTipText = viewportLiveUnrealAction.ToolTipText = hint;
        string running = RequireUnrealViewport ? "UE Lumen 实时" : "UE 实时预览 · 切回 DX12";
        string preparing = RequireUnrealViewport ? "Lumen 启动中" : "UE 预览准备中 · 取消";
        viewportLiveUnreal.Text = liveUnrealCancellation switch
        {
            { IsCancellationRequested: true } => "UE 实时预览 · 正在关闭",
            not null when liveUnrealOverlay is null => "UE 实时预览 · 正在准备",
            not null => running,
            _ when reason is not null => $"UE 实时预览 · {reason}",
            _ => "UE 实时预览"
        };
        viewportLiveUnrealAction.Text = liveUnrealCancellation switch
        {
            { IsCancellationRequested: true } => "UE 预览关闭中",
            not null when liveUnrealOverlay is null => preparing,
            not null => running,
            _ => "UE 实时预览"
        };
    }

    internal Task PreviewLiveUnrealAsync(string? editor = null, bool automatic = false)
    {
        if (!CanStartLiveUnreal || dna is not { } head || wholeCharacter is not { } character)
            return Task.CompletedTask;
        editor ??= FindLumenPreviewEditor();
        if (editor is null)
        {
            status.Text = "未找到匹配的本机 UE · 可从灯光菜单选择安装位置";
            return Task.CompletedTask;
        }
        return LiveUnrealPreviewTask = showWholeCharacter
            ? BeginLiveUnrealSession(editor, head, character, automatic)
            : StartLiveFromHeadViewAsync(editor, head, character);
    }

    private Task BeginLiveUnrealSession(string editor, DnaDocument head, WholeCharacter character, bool automatic = false,
        string? materialProject = null)
    {
        var current = new CancellationTokenSource();
        CloseLumenPreview();
        liveUnrealCancellation = current;
        liveLinkedMaterials = materialProject is not null;
        liveFusionMaterials = !liveLinkedMaterials && CanPreviewFusionMaterials;
        LiveUnrealSnapshotInProgress = true;
        LastLiveUnrealFrame = null;
        status.Text = liveLinkedMaterials ? "正在装配所关联的 UE 材质…" : "正在后台准备 UE Lumen · 可以继续编辑";
        SetUnrealViewportNotice("正在装配当前人物的 UE Lumen 预览…");
        UpdateLumenPreviewCommand();
        return RunLiveUnrealAsync(editor, head, character, current, automatic, materialProject);
    }

    private async Task StartLiveFromHeadViewAsync(string editor, DnaDocument head, WholeCharacter character, string? materialProject = null)
    {
        await (operationTask = ChangeCharacterAsync(head, template: null, show: true, cameraOverride: camera, startAutomaticLumen: false));
        if (showWholeCharacter && CanStartLiveUnreal && ReferenceEquals(dna, head) && ReferenceEquals(wholeCharacter, character))
            await BeginLiveUnrealSession(editor, head, character, materialProject: materialProject);
    }

    private async Task RunLiveUnrealAsync(string editor, DnaDocument head, WholeCharacter character,
        CancellationTokenSource current, bool automatic, string? materialProject)
    {
        using (current)
        {
            DirectoryInfo? host = null;
            bool recoverLibrarySwitch = false;
            try
            {
                current.Token.ThrowIfCancellationRequested();
                var size = ViewSize with { Height = Math.Max(16, ViewSize.Height - LogicalToDeviceUnits(39)) };
                liveUnrealEditBaseline = worker?.VisibleScene;
                liveUnrealReadingEdits = LiveUnrealEditing || bodyPosePanel.Pose != default || dnaControls.Snapshot().Any(value => value != 0);
                var source = libraryLumenSource is { } saved && ReferenceEquals(head, saved.Head) && ReferenceEquals(character, saved.Character) &&
                    currentLibraryCharacter is { } entry && entry.Id == saved.Role.Id && entry.Revision == saved.Role.Revision
                    ? libraryLumenSource : null;
                var role = materialProject is null && source is { } eligible && head.WardrobeAppearance?.AuthoredGrooms is not { IsEmpty: false }
                    ? eligible.Role with { NativeFacialGrooms = useNativeFacialGrooms } : null;
                var session = new UnrealLivePreview(camera, viewportLighting, size)
                {
                    SculptDisplay = CurrentLiveSculptDisplay,
                    IsSculptStrokeActive = () => SculptStrokeActive,
                    ReportPreloading = active =>
                    {
                        if (!LiveUnrealSwitchingCharacter)
                            liveUnrealOverlay?.SetStatus(active ? "后台预热下一位人物…" : "");
                    }
                };
                liveUnrealSession = session;
                host = UnrealLumenPreview.CreateHost();
                LiveUnrealSessionDirectory = host.FullName;
                var progress = new Progress<ImportProgress>(value =>
                {
                    if (!ReferenceEquals(liveUnrealCancellation, current) || current.IsCancellationRequested || closing)
                        return;
                    if (value.Percent >= 25)
                        LiveUnrealSnapshotInProgress = false;
                    if (!busy && !uploading && (LiveUnrealSnapshotInProgress || value.Percent >= 25))
                        status.Text = $"UE Lumen 启动中 · {value.Stage}";
                });
                var snapshot = new UnrealLivePreviewSnapshot(head, character);
                await session.RunAsync(host, editor, snapshot, displayedName ?? "HumanDuckCharacter",
                    useNativeFacialGrooms, role, source?.Neutral, CreateFitScratch, progress, ReadEdit, CanPresentFirst,
                    CanPreload, characterLibrary.MatchesLumenRole, PresentFrame, current.Token, materialProject);

                bool CanPresentFirst() => CanContinueLiveUnreal && !busy && !uploading && !dragging && headDrag is null &&
                    headPreviewTask is not { IsCompleted: false } && bodyPreviewTask is not { IsCompleted: false } && !SculptStrokeActive;

                bool CanPreload() => CanContinueLiveUnreal && !busy && !uploading && !dragging && !LiveUnrealEditing &&
                    liveUnrealOverlay?.Picture.Capture != true;

                LiveCharacterInput? ReadEdit()
                {
                    var visible = sculptSession?.Preview ?? worker?.VisibleScene;
                    if (!CanContinueLiveUnreal || busy || uploading || visible is not { Vertices.Length: > 0 })
                        return null;
                    if (!liveUnrealReadingEdits && ReferenceEquals(visible, liveUnrealEditBaseline))
                        return null;
                    liveUnrealReadingEdits = true;
                    session.Camera = camera;
                    var wardrobe = wardrobeEditor?.Rendered ?? (fusionEditor is not null ? visible.Wardrobe : dna?.WardrobeAppearance);
                    var maps = textureEditor is not null || fusionEditor is not null || surfaceEditor is not null
                        ? visible.MaterialMaps : dna?.MaterialMaps;
                    return new(visible, headEditor is not null || bodyEditor is not null || visible.IsUnboundFusionPreview,
                        wardrobe ?? WardrobeAppearance.Empty, maps);
                }
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!closing && !current.IsCancellationRequested)
                {
                    recoverLibrarySwitch = error is UnrealLiveRoleSwitchException;
                    string message = recoverLibrarySwitch ? $"UE 实时换人失败 · {error.Message}"
                        : $"UE Lumen 启动失败 · {error.Message.Split('\n')[0]}";
                    if (!busy && !uploading)
                        status.Text = message;
                    SetUnrealViewportNotice(message);
                    if (!automatic && !recoverLibrarySwitch)
                        ShowError(error.Message, "UE 实时预览", error);
                }
            }
            finally
            {
                bool cleaned = host is null || await UnrealLumenPreview.DeleteHostAsync(host);
                LiveUnrealSessionDirectory = null;
                liveUnrealSession = null;
                liveUnrealCancellation = null;
                liveLinkedMaterials = false;
                bool returningToFusion = liveFusionMaterials && current.IsCancellationRequested;
                liveFusionMaterials = false;
                liveUnrealEditBaseline = null;
                liveUnrealReadingEdits = false;
                LiveUnrealSnapshotInProgress = false;
                DetachLiveUnrealOverlay();
                if (returningToFusion && CanPreviewFusionMaterials && !busy && !closing)
                    status.Text = "已返回融合人物预览";
                if (!cleaned && !closing)
                    status.Text = "UE 实时预览已关闭 · 临时文件仍被占用";
                UpdateLumenPreviewCommand();
                if (recoverLibrarySwitch)
                    RequestAutomaticLumenPreview();
                else
                    StartRequestedLumenPreview();
            }
        }
    }

    private void PresentFrame(Bitmap image, UnrealLiveFrame frame)
    {
        if (liveUnrealCancellation is not { IsCancellationRequested: false } || !CanContinueLiveUnreal)
        {
            image.Dispose();
            StopLiveUnrealPreview(refresh: false);
            return;
        }
        bool first = liveUnrealOverlay is null;
        bool switched = frame.CharacterSequence > 0 && LastLiveUnrealFrame?.CharacterSequence != frame.CharacterSequence;
        if ((liveLinkedMaterials || liveFusionMaterials) && first)
            ShowEmbeddedSurface(false);
        liveUnrealOverlay ??= CreateLiveUnrealPreviewOverlay(
            liveLinkedMaterials || liveFusionMaterials ? () => StopLiveUnrealPreview(refresh: false) :
            RequireUnrealViewport ? null : () => StopLiveUnrealPreview(refresh: true), SyncLiveUnrealCamera);
        liveUnrealOverlay.SetFrame(image);
        LastLiveUnrealFrame = frame;
        UpdateLiveUnrealLayout();
        if (liveUnrealSession?.RefreshSequence is { } refresh && frame.Sequence >= refresh)
        {
            liveUnrealSession.RefreshSequence = null;
            if (!busy)
                status.Text = frame.EditError ?? frame.StageError ?? "已刷新 UE 人物预览";
        }
        if (first || switched)
        {
            liveUnrealOverlay.Picture.Focus();
            status.Text = "UE Lumen 实时 · 当前人物和材质已载入";
            UpdateLumenPreviewCommand();
        }
        liveUnrealOverlay.SetStatus(frame.StageError is { } stageError ? $"灯光更新失败 · {stageError}" :
            frame.EditError is { } editError ? $"UE 编辑预览更新失败 · {editError}" :
            frame.RequestedCamera != camera ? "正在更新视角…" :
            frame.RequestedLighting != viewportLighting ? "正在更新灯光…" : "");
    }

    private bool QueueLiveLibraryCharacter(UnrealLivePreview session, UnrealLiveRoleSelection selection, Scene nativeView, bool posed)
    {
        if (!ReferenceEquals(liveUnrealSession, session) || !session.QueueLibraryCharacter(selection))
            return false;
        liveUnrealEditBaseline = nativeView;
        liveUnrealReadingEdits = posed;
        LastLiveUnrealFrame = null;
        session.Camera = camera;
        session.Lighting = viewportLighting;
        if (liveUnrealOverlay is { } overlay)
        {
            overlay.Picture.Capture = false;
            viewport.Capture = false;
            overlay.SetFrame(null);
            overlay.SetStatus("正在切换人物…");
        }
        UpdateLiveUnrealLayout();
        return true;
    }

    private void SyncLiveUnrealCamera()
    {
        if (liveUnrealSession is { } session)
            session.Camera = camera;
    }

    private void UpdateLiveUnrealLayout()
    {
        if (liveUnrealOverlay is { } overlay)
        {
            bool direct = LiveUnrealDirectTools && !LiveUnrealSwitchingCharacter;
            viewportLayout.SetLumenPreviewView(overlay.View, keepInput: direct);
            overlay.SetDirectInput(direct);
            RefreshLiveUnrealTools();
        }
    }

    private void StopLiveUnrealPreview(bool refresh)
    {
        if (liveUnrealCancellation is not { IsCancellationRequested: false } current)
            return;
        if (refresh)
            InterruptAutomaticLumenPreview();
        current.Cancel();
        DetachLiveUnrealOverlay();
        if (refresh && !closing)
        {
            status.Text = "已返回 DX12 编辑";
            Draw();
        }
        UpdateLumenPreviewCommand();
    }

    private void DetachLiveUnrealOverlay()
    {
        if (liveUnrealOverlay is not { } overlay)
            return;
        liveUnrealOverlay = null;
        viewportLayout.SetLumenPreviewView(null);
        overlay.Dispose();
        RefreshEmbeddedWorkspace();
    }
}
