using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly Dictionary<int, FitAnchor> fitAnchors = new();
    private DnaDocument? baselineDna;
    private int? markingAnchor;
    private SurfacePoint? pendingFittedPoint;
    private FitReviewView viewBeforeMarking;
    private int markingVersion;
    private bool pickingAnchor;
    private string anchorResult = "";

    private FitReviewView LatestFitView => baselineDna is null ? FitReviewView.Baseline : FitReviewView.Corrected;
    internal IReadOnlyDictionary<int, FitAnchor> FitAnchors => fitAnchors;
    internal Size PreviewSize => ViewSize;

    internal void BeginMarkingAnchor(int corner)
    {
        if (!CanImport || fitComparison is null || dna?.GlobalFitSculptRecipe is not null || markingAnchor is not null || showWholeCharacter ||
            (uint)corner >= (uint)FitReviewPanel.AnchorNames.Length)
            return;
        viewBeforeMarking = reviewViewRequested;
        markingAnchor = corner;
        pendingFittedPoint = null;
        ++markingVersion;
        reviewViewRequested = FitReviewView.Baseline;
        viewport.Cursor = Cursors.Cross;
        UpdateButtons();
        UpdateAnchorPanel();
        SchedulePreview();
    }

    internal async Task PickAnchorAsync(Point pixel)
    {
        if (markingAnchor is not { } corner || fitComparison is not { } fit || !CanImport ||
            pickingAnchor || poseTask is { IsCompleted: false } || reviewViewRequested != reviewViewDisplayed)
            return;
        bool onSource = pendingFittedPoint is not null;
        var mesh = onSource ? fit.Source : fit.Neutral;
        var viewCamera = camera;
        var size = ViewSize;
        int version = markingVersion;
        pickingAnchor = true;
        try
        {
            var picked = await Task.Run(() => SurfacePoint.Pick(mesh, viewCamera, size, pixel));
            if (!CanImport || version != markingVersion)
                return;
            if (picked is not { } point || (!onSource && !mesh.Parts.Any(part => part.Node == "head_lod0_mesh" &&
                point.Triangle >= part.FirstIndex && point.Triangle < part.FirstIndex + part.IndexCount)))
            {
                status.Text = "未点到可见的人头皮肤，请放大后重新点选角点";
                return;
            }

            if (!onSource)
            {
                var location = point.Position(mesh);
                if (fitAnchors.Any(pair => pair.Key != corner &&
                    Vector3.Distance(pair.Value.Fitted.Position(mesh), location) < 0.0015f))
                {
                    status.Text = "该位置离另一个锚点太近，请点选不同的角点";
                    return;
                }
                pendingFittedPoint = point;
                reviewViewRequested = FitReviewView.Source;
                UpdateAnchorPanel();
                SchedulePreview();
                return;
            }

            var fitted = pendingFittedPoint!.Value;
            if (Vector3.Distance(fitted.Position(fit.Neutral), point.Position(fit.Source)) > 0.015f)
            {
                status.Text = "两点相距超过 15 mm，请确认原头上的对应角点";
                return;
            }
            fitAnchors[corner] = new(fitted, point);
            RefreshProjectTitle(compareCommitted: true);
            anchorResult = "";
            status.Text = $"已配对 {FitReviewPanel.AnchorNames[corner]}";
            CancelAnchor();
        }
        catch (Exception error)
        {
            if (!closing)
                ShowError(error.Message, "选取锚点", error);
        }
        finally
        {
            pickingAnchor = false;
        }
    }

    private void CancelAnchor()
    {
        if (markingAnchor is null)
            return;
        EndAnchorMarking();
        reviewViewRequested = viewBeforeMarking;
        UpdateButtons();
        UpdateAnchorPanel();
        SchedulePreview();
    }

    private void EndAnchorMarking()
    {
        ++markingVersion;
        markingAnchor = null;
        pendingFittedPoint = null;
        viewport.Cursor = Cursors.Default;
    }

    private void RemoveAnchor(int corner)
    {
        if (!CanImport || markingAnchor is not null || !fitAnchors.Remove(corner))
            return;
        RefreshProjectTitle(compareCommitted: true);
        anchorResult = "";
        UpdateAnchorPanel();
        Draw();
    }

    private void ResetAnchorSession()
    {
        EndImportFitInspection();
        ClearFaceContourUndo();
        EndAnchorMarking();
        baselineDna?.Dispose();
        baselineDna = null;
        fitAnchors.Clear();
        anchorResult = "";
    }

    private bool PrepareFitForContinuedHeadEdit()
    {
        if (fitComparison is not null && (activeFitProject is not null || fitComparison.FaceTracking is not null))
        {
            ClearFaceContourUndo();
            baselineDna ??= dna;
            anchorResult = "";
            reviewViewRequested = reviewViewDisplayed = LatestFitView;
            fitReviewPanel.ShowView(LatestFitView);
            return ReferenceEquals(baselineDna, dna);
        }

        fitComparison?.DeleteSource();
        fitComparison = null;
        ResetAnchorSession();
        tabs.TabPages.Remove(fitReviewTab);
        reviewViewRequested = reviewViewDisplayed = FitReviewView.Baseline;
        return false;
    }

    private void UpdateAnchorPanel()
    {
        bool canRefit = dna?.GlobalFitSculptRecipe is null;
        string instruction = !canRefit ? "当前保留局部雕刻。恢复初始拟合后可重新配对锚点。" : markingAnchor is { } corner
            ? $"{FitReviewPanel.AnchorNames[corner]} · 请在{(pendingFittedPoint is null ? "初始拟合头" : "原始 GLB")}上左键点选。Esc 取消。"
            : "选择一个点位，分别在初始拟合头和原始 GLB 上点选。";
        string results = anchorResult;
        if (results.Length == 0)
        {
            results = fitAnchors.Count == 0 ? "已配对 0 个锚点" : "已配对\n" +
                string.Join("、", fitAnchors.Keys.Order().Select(index => FitReviewPanel.AnchorNames[index]));
            if (baselineDna is not null)
                results += dna?.GlobalFitResidual is { IsGlb: true } residual
                    ? $"\n当前导出使用拟合残差 {residual.Value:0.00}。{(canRefit ? "可恢复完整拟合。" : "局部雕刻也随当前 DNA 导出。")}"
                    : "\n当前导出使用上一次修正结果，可重新拟合或恢复初始拟合。";
        }
        fitReviewPanel.ShowAnchors(fitAnchors, markingAnchor is not null, baselineDna is not null, instruction, results, canRefit);
    }

    internal ViewportMarker[]? AnchorMarkers(Scene visible, FitReviewView view, Size size, Camera viewCamera)
    {
        if (showWholeCharacter || (fitAnchors.Count == 0 && pendingFittedPoint is null))
            return null;
        var markers = new List<ViewportMarker>(7);
        foreach (var (corner, anchor) in fitAnchors)
        {
            if (corner == markingAnchor)
                continue;
            var point = view == FitReviewView.Source ? anchor.Source : anchor.Fitted;
            if (viewCamera.Project(point.Position(visible), size) is { } pixel)
                markers.Add(new(pixel.X, pixel.Y, view == FitReviewView.Source ? 1 : view == FitReviewView.Corrected ? 2 : 0));
        }
        if (pendingFittedPoint is { } pending && fitComparison is { } fit &&
            viewCamera.Project(pending.Position(fit.Neutral), size) is { } first)
            markers.Add(new(first.X, first.Y, 3));
        return markers.ToArray();
    }

    internal Task RefitAnchorsAsync() => CanImport && markingAnchor is null && !showWholeCharacter && fitComparison is { } fit &&
        dna is { GlobalFitSculptRecipe: null } document && fitAnchors.Count > 0
        ? operationTask = ChangeFitAsync(fit, baselineDna ?? document, restore: false) : Task.CompletedTask;

    internal Task RestoreInitialFitAsync() => CanImport && markingAnchor is null && !showWholeCharacter && fitComparison is { } fit &&
        baselineDna is { } baseline
        ? operationTask = ChangeFitAsync(fit, baseline, restore: true) : Task.CompletedTask;

    internal Task SaveFitProjectAsync(string path) => CanWriteFitProject && fitComparison is { } fit && dna is { } active
        ? operationTask = WriteFitProjectAsync(path, fit, baselineDna ?? active, active) : Task.CompletedTask;

    private async Task WriteFitProjectAsync(string path, FitComparison fit, DnaDocument initial, DnaDocument active)
    {
        using var current = new CancellationTokenSource();
        var sculpt = CanSaveSculptDraft && IncludeProjectBody ? sculptSession : null;
        BeginOperation(current, "准备保存拟合工程", keepLiveUnreal: true, requiresViewport: false);
        try
        {
            var anchors = fitAnchors.OrderBy(pair => pair.Key)
                .Select(pair => new ProjectAnchor(pair.Key, pair.Value)).ToArray();
            var progressSink = new Progress<ImportProgress>(value =>
            {
                if (cancellation == current && !closing)
                {
                    progress.Value = value.Percent;
                    status.Text = value.Stage;
                }
            });
            var matchedBody = IncludeProjectBody ? wholeCharacter!.Body : null;
            var surfaceDraft = matchedBody is null ? null : sculpt is null ? CurrentSavedSculptDraft :
                sculpt.HasDraft ? CaptureCurrentSculpt() : null;
            string target = Path.GetFullPath(path);
            var expected = activeFitProject is { } project && string.Equals(target, project.Path, StringComparison.OrdinalIgnoreCase)
                ? project.Version : null;
            bool partial = wholeCharacter is { } character && (matchedBody is null || character.Review is not null || character.Fusion is not null);
            if (expected is not null && partial)
                throw new IOException("当前人物含有工程格式无法保留的头身装配信息。请存入人物库，或把拟合数据另存为新工程。");
            ProjectFileVersion? committed = null;
            var written = CaptureDocumentSavePoint();
            await Task.Run(() => FitProject.Save(path, fit, initial, active, anchors, current.Token, progressSink,
                matchedBody: matchedBody, surfaceDraft: surfaceDraft, expectedVersion: expected,
                committed: version => committed = version), current.Token);
            if (partial)
            {
                status.Text = $"已另存拟合数据 · {target} · 完整人物可存入人物库";
                return;
            }
            activeFitProject = new(target, committed!);
            projectSculpt = surfaceDraft is not null ? new(active.Source, matchedBody!.Source, surfaceDraft) : null;
            if (sculpt is not null)
            {
                sculpt.DraftSaved = true;
                sculpt.ProjectSavedVersion = sculpt.EditVersion;
            }
            savedDocument = written with
            {
                BodyFile = matchedBody is null ? savedDocument?.BodyFile : written.BodyFile,
                Assembly = savedDocument?.Assembly ?? written.Assembly
            };
            status.Text = $"已保存{(surfaceDraft is null ? "工程" : "工程及雕刻稿")} · {target}";
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消保存拟合工程";
        }
        catch (Exception error)
        {
            status.Text = "拟合工程保存失败";
            if (!closing)
                ShowError(error.Message, "保存拟合工程", error);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ChangeFitAsync(FitComparison fit, DnaDocument baseline, bool restore)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, restore ? "恢复初始拟合" : "准备局部重拟合");
        DnaDocument? candidate = null;
        WholeCharacter? reseamed = null;
        string? scratch = null, bodyScratch = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            current.Token.ThrowIfCancellationRequested();
            var controls = dnaControls.Snapshot();
            var pairs = fitAnchors.OrderBy(pair => pair.Key).ToArray();
            var constraints = pairs.Select(pair => new AnchorConstraint(pair.Value.Fitted.Position(fit.Neutral),
                pair.Value.Source.Position(fit.Source))).ToArray();
            var progressSink = new Progress<ImportProgress>(value =>
            {
                if (cancellation == current && !closing && !uploading)
                {
                    progress.Value = value.Percent;
                    status.Text = value.Stage;
                }
            });
            var resultView = restore ? FitReviewView.Baseline : FitReviewView.Corrected;
            Scene neutral = fit.Neutral;
            float factor = 1;
            if (!restore)
            {
                scratch = CreateFitScratch();
                (candidate, neutral, factor) = await Task.Run(() => baseline.CorrectAnchors(scratch, constraints,
                    current.Token, progressSink), current.Token);
            }

            var measurements = new List<string>();
            double beforeTotal = 0, afterTotal = 0;
            for (int i = 0; i < pairs.Length && !restore; i++)
            {
                var pair = constraints[i];
                float before = Vector3.Distance(pair.Before, pair.Target) * 1000;
                float after = Vector3.Distance(pairs[i].Value.Fitted.Position(neutral), pair.Target) * 1000;
                beforeTotal += before;
                afterTotal += after;
                measurements.Add($"{FitReviewPanel.AnchorNames[pairs[i].Key]}　{before:0.0} → {after:0.0} mm");
            }
            if (!restore && !(afterTotal < beforeTotal * 0.99))
                throw new InvalidDataException("本次重拟合未明显缩短锚点距离，请核对对应点。");
            var chosen = candidate ?? baseline;
            if (wholeCharacter is { } linked)
            {
                float gap = await Task.Run(() => WholeCharacter.SeamGapMm(linked.NeutralBody, neutral, current.Token),
                    current.Token);
                if (gap > WholeCharacter.SeamToleranceMm)
                {
                    status.Text = "更新头颈接缝与身体绑定";
                    bodyScratch = CreateFitScratch();
                    var protectedInputs = linked.Template is { } template
                        ? new[] { template, linked.Body.Source, chosen.Source }
                        : new[] { linked.Body.Source, chosen.Source };
                    reseamed = await Task.Run(() => WholeCharacter.FitSeam(chosen, linked.Body, linked.Template,
                        bodyScratch, current.Token, progressSink, protectedInputs), current.Token);
                    bodyScratch = null;
                }
            }
            var preview = controls.All(value => value == 0) ? neutral :
                await Task.Run(() => chosen.Evaluate(controls), current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备对照画面";
            var size = ViewSize;
            await worker!.ShowAsync(preview, size, camera, AnchorMarkers(preview, resultView, size, camera));
            if (closing)
                return;

            if (dna != baseline)
                dna?.Dispose();
            if (reseamed is not null)
            {
                reseamed.Review = wholeCharacter!.Review;
                wholeCharacter.Review = null;
                wholeCharacter.Dispose();
                wholeCharacter = reseamed;
                reseamed = null;
            }
            else
                wholeCharacter?.InvalidateCollar();
            baselineDna = restore ? null : baseline;
            dna = chosen;
            ForgetAppliedFaceContours();
            candidate = null;
            scratch = null;
            scene = preview;
            poseDirty = false;
            reviewViewRequested = reviewViewDisplayed = resultView;
            fitReviewPanel.ShowView(resultView);
            ShowParts(preview);
            info.Text = Hint;
            anchorResult = restore ? "" : string.Join("\n", measurements) +
                (factor < 0.995f ? $"\n网格保护限制了位移幅度（{factor:P0}）。" : "") +
                "\n另存 DNA 使用本次修正结果。";
            UpdateAnchorPanel();
            status.Text = restore ? "已恢复初始拟合" : "局部重拟合完成 · 可同机位切换初始和修正结果";
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消，当前拟合结果保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = "局部拟合结果未更改";
                ShowError(error.Message, "手动锚点", error);
            }
        }
        finally
        {
            candidate?.Dispose();
            reseamed?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
            if (bodyScratch is not null)
                DnaDocument.DeleteScratch(bodyScratch);
            uploading = false;
            EndOperation();
        }
    }
}
