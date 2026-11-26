namespace HumanDuck;

internal sealed partial class MainForm
{
    private Panel? faceTrackingView;
    private ContourCanvas? faceTrackingCanvas;
    private FaceTrackingInspector? faceTrackingInspector;
    private bool openingFaceTracking;
    private byte[]? faceTrackingThumbnailPicture;
    private Bitmap? faceTrackingThumbnail2D, faceTrackingThumbnail3D;
    private readonly ToolStripButton faceTracking3D = new("3D 视图")
    {
        Name = "fitViewport3D", ToolTipText = "切换到 3D 视图"
    };
    private readonly ToolStripButton faceTracking2D = new("2D 视图")
    {
        Name = "fitViewport2D", ToolTipText = "切换到 2D 视图编辑面部曲线"
    };

    private readonly ToolStripButton faceTrackingOtherView = new("小窗")
    {
        Name = "fitViewportToggleOtherView", ToolTipText = "显示另一个视图的可点击缩略图",
        CheckOnClick = true, Checked = true
    };

    private void WireFaceTrackingViewport(ToolStrip toolbar)
    {
        foreach (var button in new[] { faceTracking3D, faceTracking2D, faceTrackingOtherView })
        {
            button.Available = false;
            button.Overflow = ToolStripItemOverflow.Never;
            button.Padding = new Padding(6, 0, 6, 0);
            button.Margin = new Padding(2, 0, 2, 0);
            toolbar.Items.Add(button);
        }
        faceTracking3D.Click += (_, _) =>
        {
            if (faceTrackingView is not null)
                _ = CloseImportFitInspectionAsync();
        };
        faceTracking2D.Click += (_, _) => _ = OpenFaceTrackingAsync();
        faceTrackingOtherView.CheckedChanged += (_, _) => UpdateFaceTrackingViewport();
        viewportLayout.FaceTrackingThumbnailClicked += () =>
        {
            if (faceTrackingView is not null)
                _ = CloseImportFitInspectionAsync();
            else
                _ = OpenFaceTrackingAsync();
        };
        Disposed += (_, _) =>
        {
            faceTrackingThumbnail2D?.Dispose();
            faceTrackingThumbnail3D?.Dispose();
        };
    }

    private bool CanOpenFaceTracking => characterImportOpen && !importFitInspection && CanImport &&
        markingAnchor is null && fitComparison is not null;

    private void WireFaceTracking()
    {
        characterImportPanel.TraceFaceRequested += () =>
        {
            if (CanOpenFaceTracking && fitComparison is { } fit)
                operationTask = TraceFaceTrackingAsync(fit);
        };
        characterImportPanel.OpenFaceTrackingRequested += () => _ = OpenFaceTrackingAsync();
    }

    private async Task TraceFaceTrackingAsync(FitComparison fit)
    {
        var engine = FaceTrackingEngine.Find(unrealTarget?.Editor ?? UnrealCharacterTransfer.ReadTarget()?.Editor ??
            characterImportPanel.LocalEditorSelection);
        if (engine is null)
        {
            characterImportPanel.SetStatus("面部追踪需要带本机追踪助手的构建和 UE 5.8 安装。可在导入页指定编辑器。");
            return;
        }

        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备本机面部追踪");
        bool traced = false;
        try
        {
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var tracking = await CaptureHeadTrackingAsync(engine, fit, current.Token, progressSink);
            current.Token.ThrowIfCancellationRequested();
            if (closing || !ReferenceEquals(fitComparison, fit))
                return;
            bool retainedDraft = false;
            if (fit.FaceTracking is { } previous && previous.SourceSha256.Equals(tracking.SourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                if (previous.Frame == tracking.Frame && previous.Curves.Length == tracking.Curves.Length &&
                    previous.Curves.Zip(tracking.Curves).All(pair => pair.First.Name == pair.Second.Name &&
                        pair.First.Points.AsSpan().SequenceEqual(pair.Second.Points)))
                {
                    tracking = previous with { Picture = tracking.Picture };
                    retainedDraft = previous.Edits is not null;
                }
                else if (previous.AutomaticHeadSolved)
                    tracking = tracking.MarkAutomaticHeadSolved() with { CreatorCustomHead = previous.CreatorCustomHead };
            }
            fitComparison = fit with { FaceTracking = tracking };
            faceContourMessage = "";
            status.Text = retainedDraft ? "已追踪 16 条面部曲线 · 保留原草稿" : "已追踪 16 条面部曲线";
            traced = true;
        }
        catch (OperationCanceledException)
        {
            if (!closing)
                status.Text = "已取消追踪，现有人物和草稿保留";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or KeyNotFoundException)
        {
            if (!closing)
                status.Text = $"面部追踪失败。{error.Message}";
        }
        finally
        {
            EndOperation();
            if (characterImportOpen && !closing)
                characterImportPanel.SetStatus(status.Text ?? "");
        }
        if (traced && !closing)
            await OpenFaceTrackingAsync();
    }

    private static async Task<FaceTrackingArchive> CaptureHeadTrackingAsync(FaceTrackingEngine engine,
        FitComparison fit, CancellationToken token, IProgress<ImportProgress> progress)
    {
        using var host = new Form { ClientSize = FaceTrackingFrame.ImageSize, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new(-28000, -28000) };
        var capture = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(capture);
        string image = CreateFitScratch();
        string? report = null;
        try
        {
            report = CreateFitScratch();
            return await engine.TraceAsync(fit, capture.Handle, image, report, token, progress);
        }
        finally
        {
            DnaDocument.DeleteScratch(image);
            if (report is not null) DnaDocument.DeleteScratch(report);
        }
    }

    private async Task OpenFaceTrackingAsync()
    {
        if (openingFaceTracking || !CanOpenFaceTracking || fitComparison?.FaceTracking is not { } archive)
            return;
        openingFaceTracking = true;
        UpdateFaceTrackingViewport();
        try
        {
            await OpenFaceTrackingViewAsync(archive);
        }
        finally
        {
            openingFaceTracking = false;
            if (!closing)
                UpdateFaceTrackingViewport();
        }
    }

    private async Task OpenFaceTrackingViewAsync(FaceTrackingArchive archive)
    {
        if (importOverlay is not null)
        {
            await SetImportOverlayAsync(null);
            if (!CanOpenFaceTracking || importOverlay is not null || !ReferenceEquals(fitComparison?.FaceTracking, archive))
                return;
        }

        var preview = worker is { } renderer ? await renderer.CaptureThumbnailAsync() : null;
        if (!CanOpenFaceTracking || !ReferenceEquals(fitComparison?.FaceTracking, archive))
        {
            preview?.Dispose();
            return;
        }

        ContourCanvas canvas;
        try { canvas = new(archive) { Dock = DockStyle.Fill }; }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            preview?.Dispose();
            characterImportPanel.SetStatus($"无法打开二维追踪画面。{error.Message}");
            return;
        }
        var inspector = new FaceTrackingInspector(canvas);
        inspector.ApplyRequested += () => StartFaceContourOperation(undo: false);
        inspector.AutomaticRequested += () => StartFaceContourOperation(undo: false, automatic: true);
        inspector.UndoSolveRequested += () => StartFaceContourOperation(undo: true);
        var view = new Panel
        {
            Name = "faceTracking2DView", BackColor = StudioStyle.Surface
        };
        view.Controls.Add(canvas);

        importFitInspection = true;
        wholeViewBeforeInspection = null;
        faceTrackingView = view;
        faceTrackingThumbnail3D = preview;
        faceTrackingCanvas = canvas;
        faceTrackingInspector = inspector;
        faceContourMessage = "";
        canvas.Edited += () =>
        {
            if (faceTrackingCanvas == canvas && fitComparison is { FaceTracking: { } tracking } fit &&
                ReferenceEquals(tracking.Curves, archive.Curves))
            {
                fitComparison = fit with { FaceTracking = tracking with { Edits = canvas.Draft.Capture(), Style = canvas.Style } };
                projectCommittedChanges = activeFitProject is not null;
                RefreshProjectTitle();
                faceContourMessage = "";
                UpdateFaceContourActions();
            }
        };
        characterImportPanel.ShowFitInspection(inspector);
        viewportLayout.SetFaceTrackingView(view);
        canvas.Focus();
        UpdateButtons();
    }

    private void UpdateFaceTrackingControls()
    {
        characterImportPanel.SetFaceTrackingAvailable(fitComparison?.FaceTracking is not null);
        UpdateFaceTrackingViewport();
        if (faceTrackingView is not null)
            faceTrackingView.Enabled = CanImport;
        UpdateFaceContourActions();
    }

    private void UpdateFaceTrackingViewport()
    {
        bool tracing = faceTrackingView is not null;
        bool show = characterImportOpen && (!importFitInspection || tracing);
        faceTracking3D.Available = faceTracking2D.Available = show;
        faceTracking3D.Checked = !tracing;
        faceTracking2D.Checked = tracing;
        faceTracking3D.Enabled = CanImport && markingAnchor is null && !openingFaceTracking;
        faceTracking2D.Enabled = faceTracking3D.Enabled && (tracing || CanOpenFaceTracking && fitComparison?.FaceTracking is not null);
        faceTracking3D.ForeColor = tracing ? StudioStyle.Text : StudioStyle.Accent;
        faceTracking2D.ForeColor = tracing ? StudioStyle.Accent : StudioStyle.Text;

        var archive = show ? fitComparison?.FaceTracking : null;
        faceTrackingOtherView.Available = archive is not null;
        faceTrackingOtherView.Enabled = faceTracking3D.Enabled;
        if (!ReferenceEquals(faceTrackingThumbnailPicture, archive?.Picture))
        {
            viewportLayout.SetFaceTrackingThumbnail(null, tracing, false);
            faceTrackingThumbnail2D?.Dispose();
            faceTrackingThumbnail2D = null;
            faceTrackingThumbnailPicture = archive?.Picture;
            if (archive is not null)
            {
                try
                {
                    using var picture = archive.OpenPicture();
                    faceTrackingThumbnail2D = new Bitmap(picture, new Size(200, 200));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
                    System.Runtime.InteropServices.ExternalException) { }
            }
        }
        viewportLayout.SetFaceTrackingThumbnail(
            faceTrackingOtherView.Checked && archive is not null ? tracing ? faceTrackingThumbnail3D : faceTrackingThumbnail2D : null,
            tracing, faceTrackingOtherView.Enabled);
    }

    private void EndFaceTrackingView()
    {
        if (faceTrackingView is not { } view)
            return;
        faceTrackingCanvas?.CancelPointer();
        faceTrackingView = null;
        faceTrackingCanvas = null;
        viewportLayout.SetFaceTrackingThumbnail(null, false, false);
        faceTrackingThumbnail3D?.Dispose();
        faceTrackingThumbnail3D = null;
        viewportLayout.SetFaceTrackingView(null);
        view.Dispose();
        faceTrackingInspector?.Dispose();
        faceTrackingInspector = null;
        Draw();
    }
}
