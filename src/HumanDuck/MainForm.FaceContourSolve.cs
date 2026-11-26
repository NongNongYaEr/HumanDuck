namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record FaceContourUndo(DnaDocument Previous, DnaDocument Applied, DnaDocument? Baseline,
        FaceTrackingCurve[] Curves, ContourDraft.Snapshot? AppliedBefore, bool AutomaticBefore);

    private FaceContourUndo? faceContourUndo;
    private string faceContourMessage = "";

    private FaceContourUndo? CurrentFaceContourUndo => faceContourUndo is { } undo &&
        ReferenceEquals(undo.Applied, dna) && ReferenceEquals(undo.Baseline ?? undo.Previous, baselineDna) &&
        ReferenceEquals(undo.Curves, fitComparison?.FaceTracking?.Curves) ? undo : null;

    private void UpdateFaceContourActions()
    {
        if (faceContourUndo is not null && CurrentFaceContourUndo is null)
            ClearFaceContourUndo();
        if (faceTrackingInspector is not { } inspector || faceTrackingCanvas is not { } canvas ||
            fitComparison?.FaceTracking is not { } tracking)
            return;

        bool ready = CanImport && dna is not null;
        bool pending = tracking.HasPendingChanges(canvas.Draft);
        string hint = tracking.AutomaticHeadSolved ? "已完成自动求解，可继续应用手动草稿。" :
            tracking.AppliedEdits is null ? "自动求解参考原始口周、眼睑曲线及源网格鼻部形状，保留当前手动草稿。"
            : "当前头部已应用保存的曲线修正。";
        if (dna?.GlobalFitSculptRecipe is not null)
            hint = "当前头部保留可重放的雕刻配方，曲线草稿可继续编辑。";
        inspector.ShowSolveState(ready && pending && dna?.GlobalFitSculptRecipe is null,
            ready && tracking.AppliedEdits is null && dna?.GlobalFitSculptRecipe is null,
            ready && CurrentFaceContourUndo is not null,
            string.IsNullOrEmpty(faceContourMessage) ? hint : faceContourMessage);
    }

    private void StartFaceContourOperation(bool undo, bool automatic = false)
    {
        if (faceTrackingCanvas is not { } canvas || !CanImport ||
            fitComparison is not { FaceTracking: { } tracking } fit || dna is not { } head)
            return;
        canvas.CancelPointer();
        var previous = CurrentFaceContourUndo;
        if (undo)
        {
            if (previous is not null)
                operationTask = ChangeFaceContoursAsync(fit, tracking, head, null, previous);
            return;
        }
        if ((automatic ? tracking.AppliedEdits is not null : !tracking.HasPendingChanges(canvas.Draft)) || head.GlobalFitSculptRecipe is not null)
            return;
        string? config = FaceContourSolver.FindInstalledConfig(unrealTarget?.Editor ??
            UnrealCharacterTransfer.ReadTarget()?.Editor ?? characterImportPanel.LocalEditorSelection);
        if (config is null)
        {
            faceContourMessage = "找不到本机 UE 5.8 的头部曲线定义。";
            UpdateFaceContourActions();
            return;
        }
        operationTask = ChangeFaceContoursAsync(fit, tracking, head, config, null, automatic);
    }

    private async Task ChangeFaceContoursAsync(FitComparison fit, FaceTrackingArchive tracking,
        DnaDocument currentHead, string? config, FaceContourUndo? undo, bool automatic = false)
    {
        using var current = new CancellationTokenSource();
        string action = undo is not null ? "撤销头部修正" : automatic ? "自动曲线求解" : "应用曲线修正";
        int lod = RequestedViewportLod;
        BeginOperation(current, $"正在{action}");
        DnaDocument? pending = null;
        string? scratch = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            current.Token.ThrowIfCancellationRequested();
            var character = wholeCharacter;
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            bool assembled = showWholeCharacter && character is not null;
            var activeBaseline = baselineDna;
            var anchors = fitAnchors.Values.ToArray();
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));

            FaceContourSolveResult? result = null;
            var nextTracking = undo is not null
                ? tracking with { Version = undo.AppliedBefore is null ? 1 : 2, AppliedEdits = undo.AppliedBefore,
                    AutomaticHeadSolved = undo.AutomaticBefore, CreatorCustomHead = tracking.CreatorCustomHead && undo.AutomaticBefore }
                : automatic ? tracking.MarkAutomaticHeadSolved() : tracking.MarkApplied();
            var nextHead = undo?.Previous;
            if (nextHead is null)
            {
                scratch = CreateFitScratch();
                result = await Task.Run(() => automatic
                    ? FaceContourSolver.SolveAutomatic(currentHead, character, fit, config!, scratch, current.Token, progressSink, anchors)
                    : FaceContourSolver.Solve(currentHead, character, fit, config!, scratch, current.Token, progressSink, anchors), current.Token);
                pending = nextHead = result.Head;
            }
            else
                nextHead.CopyAppearanceFrom(currentHead);
            var frame = await Task.Run(() =>
            {
                character?.InvalidateCollar();
                if (assembled)
                {
                    var (face, preview) = character!.Evaluate(nextHead, controls, pose);
                    var display = lod > 0 ? character.EvaluatePreviewLod(nextHead, controls, pose, lod, current.Token) : null;
                    return (face, preview, display);
                }
                var head = nextHead.Evaluate(controls);
                return (head, head, lod > 0 ? nextHead.EvaluatePreviewLod(controls, lod, current.Token) : null);
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备头部预览";
            await worker!.ShowAsync(frame.Item2, ViewSize, camera, displayScene: frame.Item3);
            if (closing)
                return;

            if (undo is null)
            {
                ClearFaceContourUndo();
                faceContourUndo = new(currentHead, nextHead, activeBaseline, tracking.Curves, tracking.AppliedEdits, tracking.AutomaticHeadSolved);
                baselineDna = activeBaseline ?? currentHead;
            }
            else
            {
                faceContourUndo = null;
                baselineDna = undo.Baseline;
                currentHead.Dispose();
            }
            dna = nextHead;
            pending = null;
            scratch = null;
            fitComparison = fit with { FaceTracking = nextTracking };
            scene = frame.Item1;
            showOriginalCharacter = false;
            poseDirty = false;
            renderedViewportLod = lod;
            reviewViewRequested = reviewViewDisplayed = LatestFitView;
            fitReviewPanel.ShowView(LatestFitView);
            ShowParts(frame.Item3 ?? frame.Item2);
            if (result is not null)
            {
                string error = result.Curves.Length == 0 ? "" : $" · 平均偏差 {result.Curves.Average(curve => curve.BeforePixels):0.00} → " +
                    $"{result.Curves.Average(curve => curve.AfterPixels):0.00} 像素";
                string limit = result.AcceptedScale < .995f ? $" · 位移限幅 {result.AcceptedScale:P0}" : "";
                string summary = result.Curves.Length == 0 ? "已自动求解鼻部" :
                    automatic ? $"已自动求解 {result.Curves.Length} 条口周曲线" : $"已修正 {result.Curves.Length} 条曲线";
                string eyelids = result.Eyelids is { Length: > 0 } eyes ?
                    $" · 上眼睑 {eyes.Average(eye => eye.BeforePixels):0.00} → {eyes.Average(eye => eye.AfterPixels):0.00} 像素" : "";
                string lowerEyelids = result.LowerEyelids is { Length: > 0 } lower ?
                    $" · 下眼睑 {lower.Average(eye => eye.BeforePixels):0.00} → {lower.Average(eye => eye.AfterPixels):0.00} 像素" : "";
                string nose = result.NoseOccluded ? $" · {FaceContourSolver.NoseOcclusionMessage}" :
                    result.Nose is { } fitted ? $" · 鼻部深度 {fitted.BeforeMm:0.00} → {fitted.AfterMm:0.00} mm" :
                    automatic && result.Nostrils is null ? " · 鼻部保留当前形状" : "";
                string nostrils = result.Nostrils is { } aperture
                    ? $" · 鼻孔{(aperture.Placement ? "位置" : "宽度")}误差 {aperture.BeforeMm:0.00} → {aperture.AfterMm:0.00} mm" : "";
                faceContourMessage = status.Text = $"{summary}{error}{limit}{eyelids}{lowerEyelids}{nose}{nostrils}";
            }
            else
            {
                faceContourMessage = status.Text = "已撤销最近一次头部修正，保留当前曲线草稿";
            }
            UpdateAnchorPanel();
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                faceContourMessage = status.Text = $"已取消{action}，现有人物和曲线草稿保留";
        }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or
            InvalidOperationException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            if (!closing && !viewportFailed)
                faceContourMessage = status.Text = $"{action}失败。{error.Message}";
        }
        finally
        {
            pending?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
            uploading = false;
            EndOperation();
        }
    }

    private void ClearFaceContourUndo()
    {
        var previous = faceContourUndo?.Previous;
        faceContourUndo = null;
        if (previous is not null && !ReferenceEquals(previous, dna) && !ReferenceEquals(previous, baselineDna))
            previous.Dispose();
    }

    private void ForgetAppliedFaceContours()
    {
        ClearFaceContourUndo();
        if (fitComparison is { FaceTracking: { AppliedEdits: not null } tracking } fit)
            fitComparison = fit with { FaceTracking = tracking with { Version = 1, AppliedEdits = null, AutomaticHeadSolved = false, CreatorCustomHead = false } };
        faceContourMessage = "";
    }
}
