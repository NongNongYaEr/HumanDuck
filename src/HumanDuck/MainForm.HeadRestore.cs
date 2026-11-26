using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private Scene? restoreReviewScene;
    private Action<Point>? restorePointPick;
    private Action<Exception>? restorePreviewFailed;
    private sealed record ReviewedHead(DnaDocument Head, Scene Scene, FitComparison Fit, Camera Camera);

    private async Task<ReviewedHead?> RestoreAndReviewHeadAsync(HeadRestoreTools tools, string template, DnaDocument baseline, FitComparison fit,
        bool restoreBaseColor, CancellationToken token, IProgress<ImportProgress> updates)
    {
        CreatorHeadRestore? official = null;
        DnaDocument? localHead = null;
        try
        {
            var tracking = await CaptureHeadTrackingAsync(tools.Tracker, fit, token, new MappedImportProgress(updates, 48, 65));
            official = await CreatorHeadRestore.RunAsync(tools.Editor, template, baseline, fit, tracking, tools.CurveConfig, CreateFitScratch, restoreBaseColor, token, updates);
            fit = fit with { Source = official.SourcePreview, FaceTracking = tracking.MarkAutomaticHeadSolved() with { CreatorCustomHead = true } };
            token.ThrowIfCancellationRequested();
            string detail = official.Detail;
            var shape = official.Neutral;
            var displayed = shape;
            var previousCamera = camera;
            var renderer = worker!;
            var priorScene = renderer.VisibleScene;
            var priorDisplay = renderer.RenderedScene;
            using var panel = new HeadRestoreReviewPanel(Path.GetFileNameWithoutExtension(fit.SourceName), detail);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task correction = Task.CompletedTask, presenting = Task.CompletedTask;
            SurfacePoint? fittedPoint = null;
            bool ending = false, accepted = false;
            Camera reviewedCamera = camera;
            try
            {
                if (RequireUnrealViewport && embeddedFailed)
                    throw new InvalidOperationException("UE 视口未就绪，无法对照头模。");
                restorePreviewFailed = error => decision.TrySetException(error);
                camera = Camera.Fit(shape, ViewSize, viewportLens, mirrorX: false);
                panel.Compare += Present;
                panel.Angle += direction =>
                {
                    camera = camera.Align(direction);
                    Draw();
                };
                panel.Finish += apply => decision.TrySetResult(apply);
                panel.Adjust += () =>
                {
                    bool start = restorePointPick is null;
                    fittedPoint = null;
                    restorePointPick = start ? Pick : null;
                    panel.SetPicking(start);
                    Present(false);
                };
                panel.Reset += () =>
                {
                    localHead?.Dispose();
                    localHead = null;
                    displayed = shape;
                    panel.ShowReset(false);
                    panel.SetPicking(false);
                    Present(false);
                };
                Present(false);
                characterImportPanel.ShowRestoreReview(panel);
                UpdateButtons();
                progress.Visible = false;
                status.Text = "头模还原 · 检查并应用";
                accepted = await decision.Task.WaitAsync(token);
                reviewedCamera = camera;
            }
            finally
            {
                ending = true;
                restorePreviewFailed = null;
                restorePointPick = null;
                try
                {
                    await correction;
                    await presenting;
                }
                finally
                {
                    restoreReviewScene = null;
                    camera = previousCamera;
                    characterImportPanel.ShowRestoreReview(null);
                    if (!closing && !RequireUnrealViewport && priorScene.Vertices.Length > 0)
                        await renderer.ShowAsync(priorScene, ViewSize, camera, displayScene: priorDisplay);
                    if (!closing) Draw();
                }
            }
            if (!accepted) return null;
            token.ThrowIfCancellationRequested();
            var result = new ReviewedHead(localHead ?? official.Head, displayed, fit, reviewedCamera);
            if (localHead is not null) localHead = null;
            else official = null;
            return result;

            void Present(bool source)
            {
                if (ending) return;
                restoreReviewScene = source ? fit.Source : displayed;
                panel.ShowSource(source);
                if (!RequireUnrealViewport)
                    presenting = PresentNativeAsync(presenting, restoreReviewScene);
                Draw();
            }

            async Task PresentNativeAsync(Task previous, Scene target)
            {
                try
                {
                    await previous;
                    if (!ending && ReferenceEquals(target, restoreReviewScene) && !ReferenceEquals(target, renderer.RenderedScene))
                        await renderer.ShowAsync(target, ViewSize, camera);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { decision.TrySetException(error); }
            }

            void Pick(Point pixel)
            {
                var mesh = fittedPoint.HasValue ? fit.Source : displayed;
                if (RequireUnrealViewport ? !EmbeddedLumenVisible || !embeddedRawVisible || !ReferenceEquals(embeddedRawScene, mesh)
                    : !ReferenceEquals(renderer.RenderedScene, mesh))
                {
                    panel.SetInstruction("正在切换对照网格，请在画面更新后选点。");
                    return;
                }
                if (SurfacePoint.Pick(mesh, camera, ViewSize, pixel) is not { } hit ||
                    !fittedPoint.HasValue && !mesh.Parts.Any(p => p.Node == "head_lod0_mesh" &&
                        hit.Triangle >= p.FirstIndex && hit.Triangle < p.FirstIndex + p.IndexCount))
                {
                    panel.SetInstruction("请点在当前可见的头部皮肤上。");
                    return;
                }
                if (fittedPoint is not { } first)
                {
                    fittedPoint = hit;
                    Present(true);
                    panel.SetInstruction("在原始头模上点选同一个位置。可用中键平移或滚轮放大。");
                    return;
                }
                var pair = new AnchorConstraint(first.Position(displayed), hit.Position(fit.Source));
                if (Vector3.Distance(pair.Before, pair.Target) > .015f)
                {
                    panel.SetInstruction("两点相距超过 15 mm，请重新点选对应的位置。");
                    return;
                }
                restorePointPick = null;
                correction = CorrectAsync(first, pair);
            }

            async Task CorrectAsync(SurfacePoint first, AnchorConstraint pair)
            {
                panel.Enabled = false;
                panel.SetInstruction("正在校正选点附近的皮肤并检查绑定…");
                string? scratch = null;
                DnaDocument? edited = null;
                try
                {
                    scratch = CreateFitScratch();
                    var head = localHead ?? official!.Head;
                    var corrected = await Task.Run(() => head.CorrectAnchors(scratch, [pair], token, updates), token);
                    edited = corrected.Document;
                    float before = Vector3.Distance(pair.Before, pair.Target) * 1000;
                    float after = Vector3.Distance(first.Position(corrected.Neutral), pair.Target) * 1000;
                    if (!(after < before * .99f)) throw new InvalidDataException("选点偏差未缩小，保留上一次结果。");
                    localHead?.Dispose();
                    localHead = edited;
                    edited = null;
                    scratch = null;
                    displayed = corrected.Neutral;
                    panel.ShowReset(true);
                    panel.SetPicking(false);
                    panel.SetInstruction($"局部校正完成 · 选点偏差 {before:0.0} → {after:0.0} mm");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
                {
                    panel.SetPicking(false);
                    panel.SetInstruction($"局部校正未应用 · {error.Message}");
                }
                finally
                {
                    edited?.Dispose();
                    if (scratch is not null) DnaDocument.DeleteScratch(scratch);
                    fittedPoint = null;
                    panel.Enabled = true;
                    Present(false);
                }
            }
        }
        finally
        {
            official?.Head.Dispose();
            localHead?.Dispose();
        }
    }
}
