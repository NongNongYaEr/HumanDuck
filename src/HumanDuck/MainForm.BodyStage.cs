namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record BodyStageUndo(DnaDocument Head, WholeCharacter Current, WholeCharacter Previous);
    private BodyStageUndo? bodyStageUndo;
    private bool bodyStageInspection;
    private string bodyStageMessage = "";
    private WholeCharacter? bodyStageMessageOwner;

    private bool HasBodyStageSource => dna is not null && wholeCharacter?.Review is not null;

    private bool CanRunBodyStage => bodyStageInspection && HasBodyStageSource && CanImport && markingAnchor is null;

    private void WireBodyStage()
    {
        characterImportPanel.BodyStageRequested += () => _ = OpenBodyStageInspectionAsync();
        fitReviewPanel.BodyStageRequested += reset => _ = StartBodyStageAsync(reset, undo: false);
        fitReviewPanel.BodyStageUndoRequested += () => _ = StartBodyStageAsync(reset: false, undo: true);
        fitReviewPanel.BodyStageCompareRequested += original => _ = CompareBodyStageAsync(original);
        fitReviewPanel.BodyStageTemplateChanged += UpdateBodyStageControls;
        Disposed += (_, _) => ClearBodyStageUndo();
    }

    private async Task OpenBodyStageInspectionAsync()
    {
        if (!characterImportOpen || importFitInspection || !CanImport || !HasBodyStageSource || markingAnchor is not null)
            return;
        if (importOverlay is not null)
        {
            await SetImportOverlayAsync(null);
            if (closing || !characterImportOpen || importFitInspection || !CanImport || !HasBodyStageSource ||
                markingAnchor is not null || importOverlay is not null)
                return;
        }
        importFitInspection = bodyStageInspection = true;
        wholeViewBeforeInspection = null;
        if (!File.Exists(fitReviewPanel.BodyStageTemplate))
            fitReviewPanel.BodyStageTemplate = wholeCharacter?.Template ?? characterImportPanel.BodyTemplateSelection;
        characterImportPanel.ShowFitInspection(fitReviewPanel);
        fitReviewPanel.ShowBodyStage(true);
        UpdateButtons();
    }

    private void EndBodyStageInspection()
    {
        if (!bodyStageInspection)
            return;
        bodyStageInspection = false;
        fitReviewPanel.ShowBodyStage(false);
    }

    private void UpdateBodyStageControls()
    {
        if (bodyStageUndo is { } undo && (!ReferenceEquals(undo.Head, dna) || !ReferenceEquals(undo.Current, wholeCharacter)))
            ClearBodyStageUndo();
        if (!ReferenceEquals(bodyStageMessageOwner, wholeCharacter))
        {
            bodyStageMessage = "";
            bodyStageMessageOwner = null;
        }
        characterImportPanel.SetBodyStageAvailable(HasBodyStageSource);
        if (!bodyStageInspection)
            return;
        fitReviewPanel.Enabled = CanRunBodyStage;
        bool templateAvailable = File.Exists(fitReviewPanel.BodyStageTemplate);
        string hint = !templateAvailable ? "请选择本机身体模板 DNA。" :
            !showWholeCharacter ? "切换到拟合结果可以查看整人。" : "身体操作可单步撤销。";
        string sourceLabel = wholeCharacter?.Review?.Reference switch
        {
            { BodyOnly: not null } => "原始身体",
            { Split: not null } => "原始头身",
            _ => "原始整身"
        };
        fitReviewPanel.SetBodyStageState(CanRunBodyStage && templateAvailable, CanRunBodyStage && bodyStageUndo is not null,
            showWholeCharacter, showOriginalCharacter, sourceLabel,
            bodyStageMessage.Length == 0 ? hint : bodyStageMessage);
    }

    private async Task CompareBodyStageAsync(bool original)
    {
        if (!CanRunBodyStage)
            return;
        if (!showWholeCharacter)
            await SetWholeCharacterVisibleAsync(true);
        if (showWholeCharacter && CanRunBodyStage)
            await ShowOriginalCharacterAsync(original);
    }

    private Task StartBodyStageAsync(bool reset, bool undo)
    {
        if (!CanRunBodyStage || dna is not { } head || wholeCharacter is not { } previous)
            return Task.CompletedTask;
        string template = fitReviewPanel.BodyStageTemplate;
        if (undo ? bodyStageUndo is null : !File.Exists(template))
            return Task.CompletedTask;
        return operationTask = ChangeBodyStageAsync(head, previous, template, reset, undo);
    }

    private async Task ChangeBodyStageAsync(DnaDocument head, WholeCharacter previous, string template, bool reset, bool undo)
    {
        string action = undo ? "撤销身体操作" : reset ? "重置身体" : "求解身体";
        int lod = RequestedViewportLod;
        using var current = new CancellationTokenSource();
        BeginOperation(current, $"正在{action}", keepLiveUnreal: true);
        WholeCharacter? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            current.Token.ThrowIfCancellationRequested();
            var controls = dnaControls.Snapshot();
            var pose = bodyPosePanel.Pose;
            var headFitSource = fitComparison?.SourceFile;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var result = undo ? new BodyStageResult(bodyStageUndo!.Previous,
                (bodyStageUndo.Previous.NeutralBody.Minimum.Y - previous.NeutralBody.Minimum.Y) * 1000) :
                await Task.Run(() => WholeCharacterFit.RunBodyStage(head, previous, template, reset,
                    CreateFitScratch, current.Token, progressSink, headFitSource), current.Token);
            var target = result.Character;
            if (!undo)
                candidate = target;
            bool showResult = showWholeCharacter && !showOriginalCharacter;
            if (showResult)
            {
                var frame = await Task.Run(() =>
                {
                    var (face, preview) = target.Evaluate(head, controls, pose);
                    var display = lod > 0 ? target.EvaluatePreviewLod(head, controls, pose, lod, current.Token) : null;
                    return (face, preview, display);
                }, current.Token);
                current.Token.ThrowIfCancellationRequested();
                uploading = true;
                cancel.Enabled = focus.Enabled = false;
                progress.Value = 96;
                status.Text = "准备身体预览";
                await worker!.ShowAsync(frame.preview, ViewSize, camera, displayScene: frame.display);
                if (closing)
                    return;
                scene = frame.face;
                renderedViewportLod = lod;
                ShowParts(frame.display ?? frame.preview);
            }
            else
                current.Token.ThrowIfCancellationRequested();

            wholeCharacter = target;
            if (undo)
            {
                bodyStageUndo = null;
                previous.Dispose();
            }
            else
            {
                ClearBodyStageUndo();
                bodyStageUndo = new(head, target, previous);
                candidate = null;
            }
            if (target.Review is { } review)
                BindWholeMeasures(review, select: false);
            poseDirty = false;
            string floor = Math.Abs(result.FloorDeltaMm) < .05f ? "脚底高度保持" :
                $"脚底{(result.FloorDeltaMm > 0 ? "升高" : "降低")} {Math.Abs(result.FloorDeltaMm):0.0} mm";
            bodyStageMessage = status.Text = $"{action}已完成 · {floor}" +
                (undo ? "" : " · 可撤销最近一次身体操作");
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                bodyStageMessage = status.Text = $"已取消{action}，原人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                bodyStageMessage = status.Text = $"{action}失败，原人物保留。{error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            bodyStageMessageOwner = wholeCharacter;
            uploading = false;
            EndOperation();
        }
    }

    private void ClearBodyStageUndo()
    {
        bodyStageUndo?.Previous.Dispose();
        bodyStageUndo = null;
    }
}
