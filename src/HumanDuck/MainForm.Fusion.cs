namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record FusionEditor(CharacterFusion Data, Scene PreviousScene, Camera PreviousCamera)
    {
        internal int Revision;
        internal int DisplayedRevision;
        internal FusionFraming Framing = FusionFraming.Face;
        internal FusionHeadView HeadView;
        internal FusionBodyView BodyView;
        internal FusionRatios InitialRatios { get; init; } = new(50, 50);
        internal bool KeepLiveBaseAtZero { get; init; }
        internal FusionRatios RequestedRatios = new(50, 50);
        internal FusionPreviewPose DisplayedPose;
    }

    private readonly FusionPanel fusionPanel = new();
    private readonly FusionDataPanel fusionData = new();
    private readonly FusionSourcePicker fusionSourcePicker = new();
    private readonly FusionPortraits fusionPortraits = new();
    private FusionEditor? fusionEditor;
    private LibraryCharacter? failedFusionSculptDonor;
    private readonly HashSet<(Guid Id, Guid Revision)> acceptedFusionBindings = [];

    private bool ConfirmFusionBindings(FusionEditor editor)
    {
        var pending = editor.Data.SculptCorrections.Where(c => !acceptedFusionBindings.Contains((c.Entry.Id, c.Entry.Revision))).ToArray();
        if (pending.Length == 0) return true;
        string details = string.Join("\r\n\r\n", pending.Select(c =>
            $"「{c.Entry.Name}」矫正前的检查结果\r\n{SculptBindingDetails(c.Body, c.Issue)}\r\n中性皮肤最大调整 {c.FitMm:F3} mm。"));
        using var dialog = new StudioNoticeDialog("采用雕刻绑定矫正",
            $"融合预览已使用校验后的临时绑定。原雕刻稿保留在人物库中。\r\n\r\n{details}", accept: "采用并继续");
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        foreach (var c in pending) acceptedFusionBindings.Add((c.Entry.Id, c.Entry.Revision));
        return true;
    }
    private Task? fusionPreviewTask;
    private CancellationTokenSource? fusionPreviewCancellation;
    private ViewportWorker? fusionReferenceA, fusionReferenceB;

    private void WireFusionPanel()
    {
        fusionData.PortraitFor = fusionPanel.PresetBoard.Portrait;
        fusionData.ShareDragStarted += () => inspectorDragStart = fusionPanel.Ratios;
        fusionData.ShareDragFinished += commit =>
        {
            if (inspectorDragStart is not { } before) return;
            inspectorDragStart = null;
            if (commit) RecordFusionChange(before);
            else SetFusionRatios(before);
            RequestSettledFusionLook();
        };
        viewportLayout.MountFusionWorkbench(fusionSourcePicker, fusionData);
        fusionSourcePicker.AddRequested += AddFusionSource;
        fusionSourcePicker.BrowseRequested += () => fusionPanel.PresetBoard.FocusPresetSearch();
        fusionData.DirectionsChanged += RefreshFusionDirectionRing;
        fusionData.SourceInspected += fusionPanel.PresetBoard.ShowInspectedSource;
        fusionData.ScopeChanged += () =>
        {
            SelectFusionPoint();
            RedrawFusionPoints();
        };
        fusionData.RegionPicker.AvailablePoints = () =>
        {
            if (!CanChooseFusionPreset || uploading || fusionEditor is not { } editor) return [];
            var data = editor.Data;
            var face = data.FaceControls.PaletteVolumes().Select(item => item.Handle);
            return data.CanBlendSources(body: true).Count(available => available) < 2 ? face :
                face.Concat(data.BodyControls.PaletteVolumes().Select(item => item.Handle));
        };
        fusionData.RegionPicker.PointRequested += point =>
        {
            if (!CanChooseFusionPreset || uploading || fusionEditor is not { } editor) return;
            var framing = point.Body.HasValue ? FusionFraming.Whole : FusionFraming.Face;
            if (editor.Framing != framing) SetFusionFraming(framing);
            viewportLayout.Feedback.Reset();
            hoveredFusionPoint = null;
            selectedFusionPoint = point;
            fusionPanel.HintPoint(null);
            fusionData.ShowScope(point, FusionDragScope.Point, dragActive: false);
            SelectFusionPoint();
            RedrawFusionPoints();
        };
        fusionData.DirectionPlaced += (body, direction, source) =>
        {
            string scope = body ? "身体" : "头部";
            viewportLayout.Feedback.ShowOutcome(new($"{scope}{direction}已更新", source.Name, $"{direction}已更新", StudioStyle.Accent));
        };
        fusionData.EditRequested += EditFusionData;
        fusionData.ReplaceRequested += entry =>
        {
            if (CanChooseFusionPreset)
                fusionPanel.PresetBoard.PickReplacement(entry.Id);
        };
        fusionData.ModeRequested += fusionPanel.SetBlendMode;
        fusionPanel.RatiosChanged += () =>
        {
            SelectFusionPoint();
            fusionData.ShowRatios(fusionPanel.Ratios);
            RefreshFusionDirectionRing();
            RequestFusionPreview();
        };
        viewportLayout.PoseChanged += RequestFusionPreview;
        viewportLayout.FrameRequested += framing => SetFusionFraming(framing);
        fusionPanel.ApplyRequested += () => _ = ApplyFusionAsync(fusionPanel.Ratios);
        fusionPanel.CancelRequested += () => _ = CancelFusionWorkflowAsync();
        fusionPanel.ComparisonChanged += visible =>
        {
            viewportLayout.SetReferencesVisible(visible);
            if (fusionEditor is { } editor)
                SetFusionFraming(editor.Framing);
        };
        fusionPanel.HeadViewRequested += view =>
        {
            if (fusionEditor is { } editor && fusionDrag is null)
            {
                editor.HeadView = view;
                SetFusionFraming(FusionFraming.Face);
            }
        };
        fusionPanel.BodyViewRequested += SetFusionBodyView;
        WireFusionPoints();
        WireFusionSettledPreview(viewport);
    }

    private void WireFusionSettledPreview(Panel surface)
    {
        surface.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                RequestSettledFusionLook();
        };
        surface.MouseCaptureChanged += (_, _) =>
        {
            if (!surface.Capture && !transferringEmbeddedToolCapture && ReferenceEquals(surface, CharacterToolInputSurface))
                RequestSettledFusionLook();
        };
    }

    private void SetFusionFraming(FusionFraming framing, Camera? frameOverride = null)
    {
        if (fusionEditor is not { } editor || uploading || closing || viewportFailed)
            return;
        if (fusionDrag is not null)
        {
            viewportLayout.ShowFraming(editor.Framing);
            return;
        }
        if (editor.Framing != framing)
        {
            selectedFusionPoint = hoveredFusionPoint = null;
            viewportLayout.Feedback.Reset();
            fusionData.ShowFrameScope(framing == FusionFraming.Whole);
            viewport.Cursor = Cursors.Default;
        }
        editor.Framing = framing;
        viewportLayout.ShowFraming(framing);
        fusionPanel.ShowFraming(framing);
        SelectFusionPoint();
        RefreshFusionDirectionRing();
        camera = frameOverride ?? (framing == FusionFraming.Face ? editor.Data.FrameHead(editor.HeadView, ViewSize, viewportLens) :
            editor.Data.Frame(framing, ViewSize, viewportLens)) with { MirrorX = camera.MirrorX };
        if (framing == FusionFraming.Whole && frameOverride is null)
            camera = camera with { Yaw = editor.BodyView switch
            {
                FusionBodyView.Left => -MathF.PI / 2,
                FusionBodyView.Right => MathF.PI / 2,
                FusionBodyView.Rear => MathF.PI,
                _ => 0
            } };
        Draw();
    }

    private void SetFusionBodyView(FusionBodyView view)
    {
        if (fusionEditor is { } editor && fusionDrag is null)
        {
            editor.BodyView = view;
            fusionPanel.ShowBodyView(view);
            SetFusionFraming(FusionFraming.Whole);
        }
    }

    private void UpdateFusionControls()
    {
        bool active = fusionEditor is not null;
        fusionPanel.Enabled = (active || fusionSelectionOpen) && !busy && !closing && !viewportFailed;
        viewportLayout.EnableTools(active && fusionPanel.Enabled);
        if (fusionPanel.Enabled)
            cancel.Enabled = true;
    }

    private void CancelCurrentOperation()
    {
        if (cancellation is { } active)
            active.Cancel();
        else if (fusionEditor is not null || fusionSelectionOpen)
            _ = CancelFusionWorkflowAsync();
    }

    internal Task BeginFusionAsync(Guid first, Guid second, Guid? third = null, FusionRatios? restored = null,
        FusionDonorRevisions? expectedDonors = null, FusionBaseSnapshot? embeddedBase = null,
        FusionDonor[]? additional = null) => CanImport && markingAnchor is null
        ? operationTask = OpenFusionEditorAsync(first, second, third, restored, expectedDonors, embeddedBase, additional: additional)
        : Task.CompletedTask;

    private async Task<bool> PreviewFusionPresetSlotsAsync(FusionPresetSlots slots, bool preserveRatios = false, FusionHistory? restore = null)
    {
        if (fusionEditor is null && (slots.First is null || slots.Second is null))
            return true;
        if (worker is null || busy || closing || viewportFailed || markingAnchor is not null ||
            fusionDrag is not null || fusionPanel.BodyWeightEditing || (fusionEditor is null && !fusionSelectionOpen))
            return false;
        if (slots.First is not { } first || slots.Second is not { } second)
            return await RestoreBeforeFusionAsync(fusionEditor!, keepSelection: true);
        var third = slots.Third;
        var revisions = new FusionDonorRevisions(first.Revision, second.Revision, third?.Revision);
        return fusionEditor is { } editor
            ? await ReplaceFusionEditorAsync(editor, slots, revisions, preserveRatios, restore)
            : await OpenFusionEditorAsync(first.Id, second.Id, third?.Id, restore?.Ratios, revisions, fusionBaseSnapshot,
                fusionUsesCurrentBase && fusionBaseSnapshot is null ? first : null, fusionBaseIsLive, slots.ExtraDonors,
                restore?.SourceState?.Initial);
    }

    private async Task<bool> OpenFusionEditorAsync(Guid first, Guid second, Guid? third, FusionRatios? restored,
        FusionDonorRevisions? expectedDonors, FusionBaseSnapshot? embeddedBase = null,
        LibraryCharacter? captureBase = null, bool keepLiveBaseAtZero = false, FusionDonor[]? additional = null,
        FusionRatios? historyBaseline = null)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, captureBase is null ? "读取融合来源并验证绑定" : "固定当前头身和绑定作为融合底稿", keepLiveUnreal: true);
        CharacterFusion? data = null;
        bool opened = false;
        bool inline = fusionSelectionOpen;
        try
        {
            if (poseTask is { } posing)
                await posing;
            if (captureBase is { } source)
            {
                if (dna is not { } head || wholeCharacter is not { } character)
                    throw new InvalidDataException("当前人物需要已装配的头部和身体绑定。");
                var captureProgress = new Progress<ImportProgress>(value =>
                    UpdateCharacterProgress(current, new(value.Percent / 4, value.Stage)));
                embeddedBase = await Task.Run(() => CharacterLibrary.CaptureFusionBase(source.Id, source.Name, head, character,
                    CreateFitScratch, current.Token, captureProgress), current.Token);
                if (expectedDonors is { } revisions)
                    expectedDonors = revisions with { First = embeddedBase.Entry.Revision };
            }
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, captureBase is null
                ? value : new(25 + value.Percent * 3 / 4, value.Stage)));
            var appearance = ResumedFusionAppearance(first, expectedDonors?.First);
            data = await Task.Run(() => CharacterFusion.Read(characterLibrary, first, second, CreateFitScratch,
                current.Token, progressSink, third, expectedDonors, embeddedBase, additional, appearance), current.Token);
            FusionRatios initial = data.StartingRatios(restored);
            var preview = await Task.Run(() => data.Preview(initial, current.Token), current.Token);
            current.Token.ThrowIfCancellationRequested();
            var editor = new FusionEditor(data, worker!.VisibleScene, camera)
            {
                InitialRatios = historyBaseline ?? initial, RequestedRatios = initial,
                KeepLiveBaseAtZero = keepLiveBaseAtZero,
                Framing = inline && fusionPanel.PresetBoard.ShowsBody ? FusionFraming.Whole : FusionFraming.Face
            };
            uploading = true;
            cancel.Enabled = false;
            OpenCharacterWorkspace();
            viewportLayout.SetComparison(data.FirstName, data.SecondName);
            fusionPanel.SetComparisonAvailable(!RequireUnrealViewport);
            viewportLayout.ShowFraming(editor.Framing);
            var size = ViewSize;
            var nextCamera = data.Frame(editor.Framing, size, viewportLens) with { MirrorX = camera.MirrorX };
            status.Text = "上传本地人物与融合预览";
            if (!RequireUnrealViewport)
            {
                fusionReferenceA = CreateFusionReference(viewportLayout.First, "人物 A");
                await fusionReferenceA.ShowAsync(data.SourceA, ReferenceViewSize, nextCamera);
                fusionReferenceB = CreateFusionReference(viewportLayout.Second, "人物 B");
                await fusionReferenceB.ShowAsync(data.SourceB, ReferenceViewSize, nextCamera);
            }
            await worker.ShowAsync(preview, size, nextCamera, FusionMarkers(editor, preview, nextCamera, size));
            if (closing)
                return false;
            camera = nextCamera;
            fusionEditor = editor;
            data = null;
            fusionPanel.Start(editor.Data.ThirdName, editor.Data.CanUseThirdBody, initial, editor.Framing);
            ShowFusionData(editor.Data, initial, newSession: true);
            fusionPanel.SetPreviewReady(true);
            ShowParts(preview);
            status.Text = "按住融合点向圆周预设拖动 · 整身取景可编辑头部和身体";
            info.Text = Hint;
            opened = true;
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消准备融合";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = inline ? $"无法开始融合 · {error.Message}" : "无法开始融合";
                if (error is FusionSculptException binding) failedFusionSculptDonor = binding.Entry;
                if (!inline)
                    ShowError(error.Message, "人物融合", error);
            }
        }
        finally
        {
            data?.Dispose();
            if (fusionEditor is null)
            {
                fusionPanel.SetPreviewReady(false);
                await CloseFusionViewsAsync();
            }
            uploading = false;
            EndOperation();
            RequestSettledFusionLook();
        }
        if (opened && !fusionSelectionOpen && !closing && fusionEditor is { } active)
            await SyncFusionPresetSourcesAsync(active.Data);
        return opened;
    }

    private async Task<bool> ReplaceFusionEditorAsync(FusionEditor previous, FusionPresetSlots slots,
        FusionDonorRevisions expectedDonors, bool preserveRatios, FusionHistory? restore)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取新的融合来源并验证绑定", keepLiveUnreal: true);
        CharacterFusion? data = null;
        Scene? originalA = null, originalB = null, originalResult = null;
        bool uploadStarted = false, replaced = false;
        var view = camera;
        try
        {
            fusionPreviewCancellation?.Cancel();
            if (fusionPreviewTask is { } previewing)
                await previewing;
            current.Token.ThrowIfCancellationRequested();

            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var appearance = ResumedFusionAppearance(slots.First!.Id, expectedDonors.First);
            data = await Task.Run(() => CharacterFusion.Read(characterLibrary, slots.First.Id, slots.Second!.Id, CreateFitScratch,
                current.Token, progressSink, slots.Third?.Id, expectedDonors, previous.Data.EmbeddedBase, slots.ExtraDonors,
                appearance), current.Token);
            var priorSources = previous.Data.AllSources;
            var priorIndices = data.AllSources.Select(source => Array.FindIndex(priorSources,
                prior => prior.Id == source.Id && prior.Revision == source.Revision)).ToArray();
            FusionRatios initial = restore?.Ratios ?? (preserveRatios ? Remap(fusionPanel.Ratios) : data.StartingRatios());
            var pose = viewportLayout.Pose;
            var frames = await Task.Run(() =>
            {
                var result = data.PreviewResult(initial, pose, CreateFitScratch, current.Token, progressSink);
                return (Result: result, Sources: RequireUnrealViewport ? default : data.PreviewSources(pose, current.Token));
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed || !ReferenceEquals(fusionEditor, previous))
                return false;

            var replacement = new FusionEditor(data, previous.PreviousScene, previous.PreviousCamera)
            {
                InitialRatios = restore?.SourceState?.Initial ?? (preserveRatios ? Remap(previous.InitialRatios) : initial),
                RequestedRatios = initial, DisplayedPose = pose,
                KeepLiveBaseAtZero = previous.KeepLiveBaseAtZero,
                Framing = previous.Framing, HeadView = previous.HeadView, BodyView = previous.BodyView
            };
            originalA = fusionReferenceA?.VisibleScene;
            originalB = fusionReferenceB?.VisibleScene;
            originalResult = worker!.VisibleScene;
            uploading = uploadStarted = true;
            cancel.Enabled = false;
            status.Text = "上传新的融合来源和预览";
            await Task.WhenAll(fusionReferenceA?.ShowAsync(frames.Sources.First, ReferenceViewSize, view) ?? Task.CompletedTask,
                fusionReferenceB?.ShowAsync(frames.Sources.Second, ReferenceViewSize, view) ?? Task.CompletedTask,
                worker.ShowAsync(frames.Result, ViewSize, view));
            if (closing || viewportFailed)
                return false;

            viewportLayout.UpdateSourceNames(data.FirstName, data.SecondName);
            fusionPanel.ReplaceSources(data.ThirdName, data.CanUseThirdBody, initial);
            fusionPanel.SetPreviewReady(true);
            hoveredFusionPoint = null;
            if (!preserveRatios)
                selectedFusionPoint = null;
            viewport.Cursor = Cursors.Default;
            fusionEditor = replacement;
            ShowFusionData(data, initial, newSession: !preserveRatios);
            data = null;
            replaced = true;
            previous.Data.Dispose();
            ShowParts(frames.Result);
            status.Text = "已更新融合来源 · 按住融合点调整配比";
            return true;

            FusionRatios Remap(FusionRatios value) =>
                FusionPalette.Read(value, priorSources.Length).Remap(priorIndices).ToRatios();

        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消更换融合来源";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = $"无法更换融合来源 · {error.Message}";
                if (error is FusionSculptException binding) failedFusionSculptDonor = binding.Entry;
            }
        }
        finally
        {
            if (!replaced && uploadStarted && !closing && !viewportFailed)
            {
                try
                {
                    await Task.WhenAll(fusionReferenceA?.ShowAsync(originalA!, ReferenceViewSize, view) ?? Task.CompletedTask,
                        fusionReferenceB?.ShowAsync(originalB!, ReferenceViewSize, view) ?? Task.CompletedTask,
                        worker!.ShowAsync(originalResult!, ViewSize, view,
                            FusionMarkers(previous, originalResult!, view, ViewSize)));
                }
                catch (Exception error)
                {
                    if (!closing && !viewportFailed)
                        status.Text = $"恢复原融合预览失败 · {error.Message}";
                }
            }
            data?.Dispose();
            uploading = false;
            EndOperation();
            if (replaced)
                RequestSettledFusionLook();
            else if (previous.Revision != previous.DisplayedRevision && !closing && !viewportFailed)
                RequestFusionPreview();
        }
        return false;
    }

    private void RequestFusionPreview()
    {
        if (fusionEditor is not { } editor || busy || closing || viewportFailed)
            return;
        var ratios = fusionPanel.Ratios;
        if (ratios != editor.RequestedRatios || viewportLayout.Pose == default)
            fusionPreviewCancellation?.Cancel();
        editor.RequestedRatios = ratios;
        editor.Revision++;
        if (fusionPreviewTask is not { IsCompleted: false })
            fusionPreviewTask = PreviewFusionAsync(editor);
    }

    private FusionRatios? inspectorDragStart;
    private bool FusionGestureActive => fusionDrag is not null || ringMix is not null || fusionPanel.BodyWeightEditing || inspectorDragStart.HasValue;

    private void RequestSettledFusionLook()
    {
        if (!FusionGestureActive && viewportLayout.Pose == default && fusionEditor is { } editor &&
            (editor.Data.NeedsSettledLook || NeedsFusionBoneBinding(worker?.RenderedScene)))
            RequestFusionPreview();
    }

    private async Task PreviewFusionAsync(FusionEditor editor)
    {
        try
        {
            while (editor.Revision != editor.DisplayedRevision && !busy && !closing && !viewportFailed)
            {
                int revision = editor.Revision;
                var ratios = fusionPanel.Ratios;
                var pose = viewportLayout.Pose;
                bool updateSources = !RequireUnrealViewport && pose != editor.DisplayedPose;
                using var current = new CancellationTokenSource();
                fusionPreviewCancellation = current;
                try
                {
                    if (pose != default && !editor.Data.HasPreviewBinding(ratios) && !editor.Data.IsUnchangedBase(ratios))
                    {
                        status.Text = "正在为当前比例生成同步姿势所需的离线绑定";
                        // Wait briefly for ratio changes before rebuilding the bound mesh.
                        await Task.Delay(100, current.Token);
                    }
                    var frames = await Task.Run(() =>
                    {
                        var result = editor.Data.PreviewResult(ratios, pose, CreateFitScratch, current.Token,
                            new Progress<ImportProgress>());
                        var sources = updateSources ? editor.Data.PreviewSources(pose, current.Token) : default;
                        return (Result: result, Sources: sources);
                    }, current.Token);
                    if (busy || closing || viewportFailed)
                        return;
                    if (revision != editor.Revision)
                        continue;
                    var size = ViewSize;
                    var view = camera;
                    var markers = FusionMarkers(editor, frames.Result, view, size);
                    if (updateSources)
                        await Task.WhenAll(fusionReferenceA!.ShowAsync(frames.Sources.First, ReferenceViewSize, view),
                            fusionReferenceB!.ShowAsync(frames.Sources.Second, ReferenceViewSize, view),
                            worker!.ShowAsync(frames.Result, size, view, markers));
                    else
                        await worker!.ShowAsync(frames.Result, size, view, markers);
                    RefreshViewportBoneControls();
                    editor.DisplayedPose = pose;
                    editor.DisplayedRevision = revision;
                    var shapeMix = ratios.ForMode(FusionBlendMode.Shape).BodyMix;
                    var skeletonMix = ratios.ForMode(FusionBlendMode.Skeleton).BodyMix;
                    string bodyStatus = ratios.Palette is { } palette
                        ? $"头部 {Enumerable.Range(0, palette.Count).Count(index => palette.Uses(index, false))} 个来源 · " +
                            $"身体 {Enumerable.Range(0, palette.Count).Count(index => palette.Uses(index, true))} 个来源"
                        : shapeMix == skeletonMix ? $"身体 {BodyWeights(shapeMix)}" :
                            $"身形 {BodyWeights(shapeMix)} · 身体骨架 {BodyWeights(skeletonMix)}";
                    string previewStatus = $"融合预览 · {bodyStatus} · " +
                        $"{FusionPreviewPose.Name(pose.Expression)} · 转头 {pose.HeadTurn}°";
                    if (!busy && !closing && !viewportFailed)
                        status.Text = previewStatus;

                    // Evaluate the final wardrobe and debug rig after the shape drag settles.
                    bool bindBones = NeedsFusionBoneBinding(frames.Result);
                    if (pose == default && !FusionGestureActive && (editor.Data.NeedsSettledLook || bindBones) &&
                        !editor.Data.HasPreviewBinding(ratios))
                    {
                        await Task.Delay(180, current.Token);
                        if (busy || closing || viewportFailed || revision != editor.Revision || FusionGestureActive)
                            continue;
                        status.Text = bindBones ? "计算融合骨骼" : "重新适配融合外观";
                        var fitted = await Task.Run(() => editor.Data.PreviewResult(ratios, pose, CreateFitScratch,
                            current.Token, new Progress<ImportProgress>(), fitLook: true, bindBones: bindBones), current.Token);
                        if (busy || closing || viewportFailed || revision != editor.Revision || FusionGestureActive)
                            continue;
                        size = ViewSize;
                        view = camera;
                        await worker!.ShowAsync(fitted, size, view, FusionMarkers(editor, fitted, view, size));
                        RefreshViewportBoneControls();
                        if (!busy && !closing && !viewportFailed)
                            status.Text = previewStatus;
                    }
                }
                catch (OperationCanceledException) when (current.IsCancellationRequested) { }
                finally { fusionPreviewCancellation = null; }
            }
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"融合预览失败 · {error.Message}";
        }
    }

    private static string BodyWeights(FusionMix mix) => mix.Third == 0 ? $"B {mix.Second}%" : $"B {mix.Second}% / C {mix.Third}%";

    internal Task ApplyFusionAsync(FusionRatios ratios) =>
        fusionEditor is { } editor && fusionDrag is null && !fusionPanel.BodyWeightEditing && !busy && !closing && !viewportFailed
            ? operationTask = CommitFusionAsync(editor, ratios) : Task.CompletedTask;

    private async Task CommitFusionAsync(FusionEditor editor, FusionRatios ratios)
    {
        if (!ConfirmFusionBindings(editor)) return;
        if (editor.KeepLiveBaseAtZero && editor.Data.IsUnchangedBase(ratios))
        {
            if (await RestoreBeforeFusionAsync(editor))
                status.Text = "已保留当前人物 · 混合配比为零";
            return;
        }
        var pose = viewportLayout.Pose;
        var directions = fusionData.CaptureDirections();
        using var current = new CancellationTokenSource();
        BeginOperation(current, "生成带绑定的融合人物", keepLiveUnreal: true);
        FusedCharacter? result = null;
        try
        {
            fusionPreviewCancellation?.Cancel();
            if (fusionPreviewTask is { } previewing)
                await previewing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            result = await Task.Run(() => editor.Data.TakeResult(ratios, CreateFitScratch, current.Token, progressSink),
                current.Token);
            if (result.Character.Fusion is { } origin)
                result.Character.Fusion = origin with { Directions = directions };
            var values = pose.Controls(result.Head);
            var (face, visible) = pose == default ? (result.Face, result.Preview) :
                await Task.Run(() => result.Character.Evaluate(result.Head, values, pose.Body), current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = false;
            progress.Value = 96;
            status.Text = "提交已绑定的融合预览";
            await worker!.ShowAsync(visible, ViewSize, camera);
            if (closing)
                return;
            var stagedRole = editor.KeepLiveBaseAtZero ? EmbeddedGeometryRole(visible) : null;
            StopLiveUnrealPreview(refresh: false);
            ResetWholeCharacter();
            fitComparison?.DeleteSource();
            fitComparison = null;
            ResetAnchorSession();
            tabs.TabPages.Remove(fitReviewTab);
            BindFace(result.Head, values);
            wholeCharacter = result.Character;
            RetainEmbeddedGeometryRole(stagedRole, result.Head, result.Character);
            bodyPosePanel.SetPose(pose.Body, notify: false);
            scene = face;
            showWholeCharacter = true;
            poseDirty = false;
            reviewViewRequested = reviewViewDisplayed = FitReviewView.Baseline;
            displayedName = editor.Data.ResultName;
            Text = $"Human鸭 — {displayedName}";
            ShowParts(visible);
            result = null;
            await CloseFusionEditorAsync();
            tabs.SelectedIndex = 0;
            status.Text = CanPreviewFusionMaterials
                ? "已生成融合人物 · 可保存人物，或在视口上方查看完整材质"
                : "已生成融合人物 · 可保存为新人物或发送到 UE";
            info.Text = Hint;
            if (stagedRole is null)
                RequestAutomaticLumenPreview();
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消生成，可继续调整融合比例";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = "融合人物生成失败";
                ShowError(error.Message, "应用融合", error);
            }
        }
        finally
        {
            result?.Dispose();
            uploading = false;
            EndOperation();
            if (fusionEditor is not null)
                RequestFusionPreview();
        }
    }

    internal Task CancelFusionAsync() => fusionEditor is { } editor && !busy && !closing && !viewportFailed
        ? operationTask = RestoreBeforeFusionAsync(editor) : Task.CompletedTask;

    private async Task<bool> RestoreBeforeFusionAsync(FusionEditor editor, bool keepSelection = false)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "退出融合预览", keepLiveUnreal: true);
        try
        {
            fusionPreviewCancellation?.Cancel();
            if (fusionPreviewTask is { } previewing)
                await previewing;
            if (closing)
                return false;
            uploading = true;
            cancel.Enabled = false;
            var size = ViewSize;
            await worker!.ShowAsync(editor.PreviousScene, size, editor.PreviousCamera, scene is null ? null :
                AnchorMarkers(scene, reviewViewDisplayed, size, editor.PreviousCamera));
            camera = editor.PreviousCamera;
            await CloseFusionEditorAsync(keepSelection);
            ShowParts(editor.PreviousScene);
            status.Text = !keepSelection ? "已退出融合预览" : fusionUsesCurrentBase ? "将人物从库中拖入融合环，添加来源" :
                "从人物库选择底模和至少一个来源，即可预览融合";
            return true;
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                if (keepSelection)
                    status.Text = $"无法恢复原人物 · {error.Message}";
                else
                    ShowError(error.Message, "退出融合预览", error);
            }
            return false;
        }
        finally
        {
            uploading = false;
            EndOperation();
        }
    }

    private ViewportWorker CreateFusionReference(Panel surface, string role)
    {
        var context = SynchronizationContext.Current!;
        var reference = new ViewportWorker(surface.Handle, message => context.Post(_ =>
        {
            if (!closing && fusionEditor is not null)
                status.Text = $"{role}的对照预览失败 · {message}";
        }, null)) { Lighting = viewportLighting, WardrobeVisibility = PreviewWardrobeVisibility };
        reference.SetDisplay(viewportAppearance, viewportDisplaySettings.Rendering, viewportDisplaySettings.AlwaysUseHairCards);
        return reference;
    }

    private void ResizeSidebar(int width)
    {
        int available = split.ClientSize.Width - split.SplitterWidth;
        int rightLimit = Math.Max(split.Panel1MinSize, available - split.Panel2MinSize);
        split.SplitterDistance = Math.Clamp(available - width, split.Panel1MinSize, rightLimit);
    }

    private async Task CloseFusionViewsAsync()
    {
        selectedFusionPoint = hoveredFusionPoint = null;
        if (fusionDrag is not null)
            EndFusionPointDrag(record: false);
        fusionPortraits.Dispose();
        viewport.Cursor = Cursors.Default;
        var first = fusionReferenceA;
        var second = fusionReferenceB;
        fusionReferenceA = fusionReferenceB = null;
        await Task.WhenAll(first?.StopAsync() ?? Task.CompletedTask, second?.StopAsync() ?? Task.CompletedTask);
        viewportLayout.SetComparison(null, null);
    }

    private void ShowFusionData(CharacterFusion source, FusionRatios ratios, bool newSession)
    {
        var entries = source.AllSources;
        fusionData.ShowSources(entries, source.CanBlendSources(body: true), newSession);
        fusionData.SetDragModes(fusionPanel.HeadBlendMode, fusionPanel.BodyBlendMode);
        fusionData.ShowRatios(ratios);
        RefreshFusionDirectionRing();
        UpdateFusionHistory();
    }

    private void EditFusionData(FusionDataEdit edit)
    {
        if (fusionEditor is not { } editor || busy || closing || viewportFailed || FusionGestureActive && !inspectorDragStart.HasValue)
            return;
        var before = inspectorDragStart ?? fusionPanel.Ratios;
        var available = editor.Data.CanBlendSources(edit.Body);
        var palette = FusionPalette.Read(before, editor.Data.SourceCount);
        var layer = palette.ForMode(edit.Mode);
        var initial = edit.Point is { } point ? layer.At(point) : layer.Default(edit.Body);
        if (inspectorDragStart.HasValue && edit.Percent == initial[edit.Source])
        {
            SetFusionRatios(before);
            return;
        }
        var next = palette.Edit(edit.Mode, track => track.Edit(edit.Point, edit.Body, fusionPanel.Symmetric,
            row => row.Set(edit.Source, edit.Percent, available, edit.Locked))).ToRatios();
        SetFusionRatios(next);
        if (!inspectorDragStart.HasValue) RecordFusionChange(before);
    }

    private async Task CloseFusionEditorAsync(bool keepSelection = false)
    {
        fusionEditor?.Data.Dispose();
        fusionEditor = null;
        fusionPanel.SetPreviewReady(false);
        await CloseFusionViewsAsync();
        if (!keepSelection)
            CloseFusionPresetSelection();
    }
}
