using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private SculptAttachmentPopup? sculptAttachmentPopup;
    private Scene? sculptAttachmentPreview;
    private bool SculptReviewActive => sculptBindingPopup is not null || sculptAttachmentPopup is not null;

    private sealed record SculptAttachmentFit(SculptDentalFit.Result? Teeth, SculptEyeFit.GlobeResult? Globes,
        SculptEyeFit.LidResult? Lids, SculptEyeFit.LidResult? SeatedLids = null);

    private bool CanFitSculptAttachments(SculptSession editor) => !busy && !closing && !characterWorkspaceSwitching &&
        !viewportFailed && !SculptStrokeActive && !editor.StrokeFinishing && !editor.Compare && editor.DentalDrag is null &&
        editor.Revision == editor.Presented && (editor.EyeFit is not null || editor.Dentition is not null && editor.Face.Tool.SupportsLipSculpt);

    private Task OpenSculptAttachmentFitAsync() => sculptSession is { } editor && CanFitSculptAttachments(editor)
        ? operationTask = ReviewSculptAttachmentsAsync(editor) : Task.CompletedTask;

    private static Scene BuildSculptAttachments(SculptSession editor, Scene preview, SculptPlacements placements,
        Vector3[] offsets, bool posed)
    {
        if (editor.Dentition is { } teeth)
            preview = teeth.Preview(preview, placements.Dental, posed);
        return editor.EyeFit is { } eyes ? eyes.Preview(preview, placements.Eyes, offsets, posed) : preview;
    }

    private async Task ReviewSculptAttachmentsAsync(SculptSession editor)
    {
        using var current = new CancellationTokenSource();
        var token = current.Token;
        var initialCamera = camera;
        var face = editor.Face.Tool.CopyOffsets();
        var body = editor.Body?.Tool.CopyOffsets();
        var original = editor.Placements;
        var sources = new Dictionary<SculptPreviewPose, (Scene Head, Scene? Body)>();
        SculptAttachmentPopup? popup = null;
        Task previewTask = Task.CompletedTask;
        bool applied = false;
        BeginOperation(current, "检查牙列、眼球和眼睑", keepLiveUnreal: true);
        editor.Cursor = null;
        try
        {
            var fit = await Task.Run(Analyze, token);
            token.ThrowIfCancellationRequested();
            var options = DescribeAttachmentFit(fit, original);
            var pose = options.FirstOrDefault(option => option.Recommended)?.Pose ??
                ((SculptPreviewPose)editor.Pose == SculptPreviewPose.BodyGesture ? SculptPreviewPose.Neutral : (SculptPreviewPose)editor.Pose);
            popup = new SculptAttachmentPopup(options, pose);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requested = 0, presented = 0;
            popup.FormClosed += (_, _) => closed.TrySetResult();
            popup.PreviewChanged += RequestPreview;
            popup.LocateRequested += Frame;
            sculptAttachmentPopup = popup;
            progress.Visible = cancel.Enabled = false;
            status.Text = "自由雕刻 · 眼口重新适配";
            popup.Open(this);
            Frame(options.FirstOrDefault(option => option.Recommended)?.Section ?? SculptAttachmentSection.Globes);
            RequestPreview();
            await closed.Task.WaitAsync(token);
            if (popup.Accepted)
            {
                var (placements, offsets) = Choose(popup.Selection);
                var tool = editor.Face.Tool;
                bool shape = !ReferenceEquals(face, offsets) && tool.ReplaceOffsets(offsets);
                if (shape || placements != original)
                {
                    editor.Dental = placements.Dental;
                    editor.Eyes = placements.Eyes;
                    editor.StrokeHadNoEffect = editor.StrokeWasLimited = false;
                    RecordSculptAction(editor, new SculptAction(shape ? tool : null, original, placements));
                    sculptPanel.DisplayDentalPlacement(editor.Dental);
                    applied = true;
                }
            }

            void RequestPreview()
            {
                popup.SetDetail(SculptAttachmentSection.Lids, DescribeLids(ChooseLids(popup.Selection), original.Eyes));
                requested++;
                if (previewTask.IsCompleted)
                    previewTask = PresentLatestAsync();
            }

            async Task PresentLatestAsync()
            {
                try
                {
                    while (!popup.IsDisposed && !closing && requested != presented)
                    {
                        int revision = requested;
                        var mode = popup.Pose;
                        var (placements, offsets) = Choose(popup.Original ? SculptAttachmentSection.None : popup.Selection);
                        var preview = await Task.Run(() => BuildSculptAttachments(editor, Shape(mode, offsets), placements,
                            offsets, posed: mode != SculptPreviewPose.Neutral), token);
                        if (popup.IsDisposed || closing)
                            return;
                        if (revision != requested)
                            continue;
                        sculptAttachmentPreview = preview;
                        if (!EmbeddedLumenVisible)
                            await worker!.ShowAsync(preview, ViewSize, camera);
                        Draw();
                        if (EmbeddedLumenVisible)
                            TickEmbeddedWorkspace();
                        presented = revision;
                        if (!popup.IsDisposed && presented == requested)
                            popup.SetPreviewReady(true);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (!closing)
                {
                    System.Diagnostics.Trace.WriteLine(error);
                    if (!popup.IsDisposed)
                        popup.SetPreviewReady(false, "视口预览失败，可切换姿态重试。");
                }
            }

            (SculptPlacements Placements, Vector3[] Offsets) Choose(SculptAttachmentSection selection)
            {
                var dental = selection.HasFlag(SculptAttachmentSection.Teeth) ? fit.Teeth!.Placement : original.Dental;
                var eyes = selection.HasFlag(SculptAttachmentSection.Globes) ? fit.Globes!.Placement : original.Eyes;
                var offsets = face;
                if (selection.HasFlag(SculptAttachmentSection.Lids))
                {
                    var lids = ChooseLids(selection)!;
                    eyes = eyes with { FollowLids = lids.Follow ? 1u | lids.OrbitBits : eyes.FollowLids };
                    offsets = lids.Offsets;
                }
                return (new(dental, eyes), offsets);
            }

            SculptEyeFit.LidResult? ChooseLids(SculptAttachmentSection selection) =>
                selection.HasFlag(SculptAttachmentSection.Globes) ? fit.SeatedLids ?? fit.Lids : fit.Lids;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (!closing)
        {
            System.Diagnostics.Trace.WriteLine(error);
            sculptPanel.SetMessage($"眼口适配检查失败 · {error.Message}", error: true);
            status.Text = "雕刻稿可继续编辑";
        }
        finally
        {
            try
            {
                if (popup is { IsDisposed: false })
                    popup.Close();
                await previewTask;
                sculptAttachmentPopup = null;
                sculptAttachmentPreview = null;
                if (!closing)
                {
                    if (popup is not null)
                        SetSculptCamera(initialCamera);
                    if (applied)
                    {
                        RefreshSculptMask(editor);
                        RequestSculptPreview(editor);
                        status.Text = "眼口适配已应用到雕刻稿 · 可撤销或生成绑定 DNA";
                    }
                    else if (popup is not null)
                    {
                        if (!EmbeddedLumenVisible)
                            await worker!.ShowAsync(editor.Preview, ViewSize, camera);
                        status.Text = "自由雕刻 · 已回到原雕刻稿";
                    }
                }
            }
            finally
            {
                popup?.Dispose();
                EndOperation();
            }
        }

        SculptAttachmentFit Analyze()
        {
            var basis = editor.Face.Basis;
            SculptDentalFit.Result? teeth = null;
            if (editor.Dentition is { } dental && SculptMouthSurface.Build(basis) is { } mouth)
                teeth = SculptDentalFit.Fit(dental, mouth, basis, SculptDentalFit.Poses.Select(mode => Shape(mode, face)).ToArray(), original.Dental, token);
            if (editor.EyeFit is not { } eyes)
                return new(teeth, null, null);
            var poses = SculptEyeFit.Poses;
            var source = poses.Select(mode => Source(mode).Head).ToArray();
            var currentSkin = poses.Select(mode => Shape(mode, face)).ToArray();
            var globes = eyes.FitGlobes(original.Eyes, face, source, currentSkin, token);
            var lids = eyes.FitLids(editor.Head, face, source[1], token, original.Eyes);
            var seated = eyes.FitLidsToPlacedEyes(editor.Head, face, source[1], globes.Placement, lids, token);
            return new(teeth, globes, lids, seated);
        }

        (Scene Head, Scene? Body) Source(SculptPreviewPose pose)
        {
            token.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(pose, out var source))
                sources[pose] = source = EvaluateSculptPose(editor, (int)pose);
            return source;
        }

        Scene Shape(SculptPreviewPose pose, Vector3[] offsets) => pose == SculptPreviewPose.Neutral
            ? BuildSculptScene(editor, offsets, body) : BuildSculptPose(editor, (int)pose, offsets, body, Source(pose));

        void Frame(SculptAttachmentSection section)
        {
            var rim = section == SculptAttachmentSection.Teeth ? SculptFaceProtection.LipRim : SculptFaceProtection.EyelidRim;
            var focus = Vector3.Zero;
            if (SculptFaceProtection.Supports(editor.Face.Basis))
            {
                foreach (int raw in rim)
                    focus += editor.Face.Basis.Positions[raw] + face[raw];
                focus /= rim.Length;
            }
            else if (CharacterViewFraming.TryCreate(CharacterViewportFrame.Face, editor.Preview, editor.Body?.Document,
                ViewSize, out var next, viewportLens, camera.MirrorX))
            {
                SetSculptCamera(next);
                return;
            }
            else
                return;
            var margin = new Vector3(section == SculptAttachmentSection.Teeth ? .033f : .047f);
            SetSculptCamera(camera.FrameBounds(focus - margin, focus + margin, ViewSize) with { Target = focus });
        }
    }

    private static SculptAttachmentPopup.Option[] DescribeAttachmentFit(SculptAttachmentFit fit, SculptPlacements original)
    {
        var teeth = fit.Teeth;
        var eyes = fit.Globes;
        var lids = fit.SeatedLids ?? fit.Lids;
        bool fitTeeth = teeth is not null && teeth.Placement != original.Dental;
        bool fitEyes = eyes is not null && eyes.Placement != original.Eyes;
        bool fitLids = HasLidChanges(lids, original.Eyes);
        return
        [
            new(SculptAttachmentSection.Teeth, "牙列", teeth is null ? "此头部缺少适配所需的牙列和唇部网格。" :
                $"中性／张嘴／微笑的唇齿穿插 {string.Join("／", teeth.Before)} → {string.Join("／", teeth.After)} 对。" +
                (fitTeeth ? $"\n上牙 {Offset(teeth.Placement.Upper - original.Dental.Upper)} mm · 下牙 {Offset(teeth.Placement.Lower - original.Dental.Lower)} mm" :
                    teeth.Before.Any(count => count > 0) ? "\n当前摆位范围内没有更好的结果。" : ""),
                teeth is not null, fitTeeth, SculptPreviewPose.Jaw),
            new(SculptAttachmentSection.Globes, "左右眼球", eyes is null ? "此头部缺少可用的眼球绑定。" :
                $"眼周额外穿插 {eyes.PenetrationBeforeMm:F2} → {eyes.PenetrationAfterMm:F2} mm" +
                (fitEyes ? $"\n眼球移动 左 {Vector3.Distance(eyes.Placement.Left, original.Eyes.Left) * 1000:F2} mm · 右 {Vector3.Distance(eyes.Placement.Right, original.Eyes.Right) * 1000:F2} mm" : ""),
                eyes is not null, fitEyes, SculptPreviewPose.Neutral),
            new(SculptAttachmentSection.Lids, "眼睑与睫毛", DescribeLids(lids, original.Eyes),
                lids is not null, fitLids, SculptPreviewPose.Blink)
        ];

        static string Offset(float metres) => (metres * 1000).ToString("+0.00;-0.00;0.00");
    }

    private static bool HasLidChanges(SculptEyeFit.LidResult? result, SculptEyePlacement existing) =>
        result is { LocalFitSafe: true } && (result.PeakMm > 0 || result.Follow && existing.FollowLids == 0);

    private static string DescribeLids(SculptEyeFit.LidResult? lids, SculptEyePlacement existing) => lids is null
        ? "此头部缺少可对应的睑缘。"
        : $"闭眼问题三角面 {lids.Issues[2]} → {lids.Issues[3]} 个 · 闭眼间隙增量 {lids.BlinkGapBeforeMm:F2} → {lids.BlinkGapAfterMm:F2} mm" +
            (HasLidChanges(lids, existing) ? $"\n局部最大修正 {lids.PeakMm:F3} mm · 同步眼缘与附属网格" : "");
}
