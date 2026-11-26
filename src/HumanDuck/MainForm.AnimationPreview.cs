using System.Diagnostics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripButton openAnimation = new("动画预览") { ToolTipText = "播放本地表情和身体动作" };
    private readonly TabPage animationTab = new("动画预览");
    private readonly PreviewAnimationPanel animationPanel = new();
    private readonly System.Windows.Forms.Timer animationTimer = new() { Interval = 33 };
    private AnimationSession? animationSession;
    private Task? animationFrameTask;
    private bool CanOpenAnimationPreview => CanImport && !characterWorkspaceSwitching && !importFitInspection &&
        markingAnchor is null && dna is not null;
    private bool CanCloseAnimationPreview => animationSession is { Resetting: false } && !busy && !closing;

    private sealed record AnimationEditView(Scene Scene, Scene Display, int Lod, bool Whole, float[] Controls, BodyPose Pose);

    private sealed class AnimationSession(DnaDocument head, WholeCharacter? character, AnimationEditView previous,
        Camera camera, TabPage? tab, WorkspacePage workspace, PreviewAnimationClip[] clips, PreviewAnimationTracks tracks)
    {
        internal DnaDocument Head { get; } = head;
        internal WholeCharacter? Character { get; } = character;
        internal AnimationEditView Previous { get; } = previous;
        internal Camera Camera { get; } = camera;
        internal TabPage? Tab { get; } = tab;
        internal WorkspacePage Workspace { get; } = workspace;
        internal List<PreviewAnimationClip> Clips { get; } = [.. clips];
        internal PreviewAnimationTracks Tracks = tracks;
        internal PreviewAnimationTrackSampler Sampler = new(head, tracks);
        internal LiveFaceAnimation? LiveFace;
        internal readonly Stopwatch Clock = new();
        internal double ClockStart, Requested, Presented, Speed = 1;
        internal int Revision, Epoch;
        internal bool Playing, Reverse, Loop, Resetting, Reframe = true, Restored = true;
        internal bool Whole => Character is not null && (LiveFace?.Whole ?? (Tracks.Body is not null || Tracks.Face is null));
        internal double DurationSeconds => Tracks.DurationSeconds;
        internal int ImportedCount => Clips.Count(clip => clip.Unreal is not null || clip.UnrealBody is not null);
    }

    internal double AnimationSeconds => animationSession?.Presented ?? 0;
    internal bool AnimationPlaying => animationSession?.Playing == true;

    private void WireAnimationPreview()
    {
        animationTab.BackColor = StudioStyle.Surface;
        animationTab.ForeColor = StudioStyle.Text;
        animationTab.Controls.Add(animationPanel);
        split.Panel1.Controls.Add(animationPanel.PlaybackStrip);
        openAnimation.Click += (_, _) => _ = animationSession is null ? BeginAnimationPreviewAsync() : CloseAnimationPreviewAsync();
        animationTimer.Tick += (_, _) => AdvanceAnimationClock();
        animationPanel.ClipChanged += () => _ = SelectAnimationClipAsync(animationPanel.SelectedClipId);
        animationPanel.TracksChanged += () => _ = SelectAnimationTracksAsync(animationPanel.Tracks);
        animationPanel.ImportFaceRequested += () => ChooseUnrealAnimation(body: false);
        animationPanel.ImportBodyRequested += () => ChooseUnrealAnimation(body: true);
        animationPanel.RetargetBodyRequested += () => ChooseUnrealAnimation(body: true, retarget: true);
        animationPanel.WardrobeVisibilityChanged += ApplyWardrobeVisibility;
        WireLiveFacePreview();
        animationPanel.TogglePlaybackRequested += reverse =>
        {
            if (animationSession is { Playing: true } session && session.Reverse == reverse)
                _ = PauseAnimationPreviewAsync();
            else
                PlayAnimationDirection(reverse);
        };
        animationPanel.StopRequested += () => _ = StopAnimationPreviewAsync();
        animationPanel.CloseRequested += () => _ = CloseAnimationPreviewAsync();
        animationPanel.SeekRequested += seconds => _ = SeekAnimationPreviewAsync(seconds);
        animationPanel.ScrubCompleted += () =>
        {
            if (animationSession is { Playing: true, Resetting: false } session)
                StartAnimationClock(session, session.Requested);
        };
        animationPanel.SpeedChanged += speed =>
        {
            if (animationSession is { } session)
            {
                RebaseAnimationClock(session);
                session.Speed = speed;
            }
        };
        animationPanel.LoopChanged += loop =>
        {
            if (animationSession is { } session)
            {
                RebaseAnimationClock(session);
                session.Loop = loop;
            }
        };
        tabs.Selecting += (_, e) =>
        {
            if (animationSession is not null && e.TabPage is not null && e.TabPage != animationTab &&
                tabs.TabPages.Contains(animationTab))
                e.Cancel = true;
        };
    }

    private void UpdateAnimationEntry()
    {
        bool active = animationSession is not null;
        openAnimation.Text = active ? "返回上一页" : "动画预览";
        openAnimation.ToolTipText = active ? "退出动画预览，返回进入前的页面（Alt+←）" : "播放本地表情和身体动作";
        openAnimation.Enabled = active ? CanCloseAnimationPreview : CanOpenAnimationPreview;
    }

    internal Task BeginAnimationPreviewAsync() => CanOpenAnimationPreview && dna is { } head
        ? operationTask = OpenAnimationPreviewAsync(head, CurrentWorkspacePage) : Task.CompletedTask;

    private async Task OpenAnimationPreviewAsync(DnaDocument head, WorkspacePage workspace)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取本地动画与绑定", keepLiveUnreal: true);
        try
        {
            if (poseTask is { } posing)
                await posing;
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed)
                return;
            var view = worker!;
            var previous = new AnimationEditView(view.VisibleScene, view.RenderedScene, PresentedViewportLod,
                showWholeCharacter, dnaControls.Snapshot(), bodyPosePanel.Pose);
            var character = wholeCharacter;
            var clips = PreviewAnimation.Clips.Where(clip => character is not null || clip.Scope == PreviewAnimationScope.Face).ToArray();
            var first = clips.FirstOrDefault(clip => clip.Id == PreviewAnimation.Default.Id) ?? clips[0];
            var session = new AnimationSession(head, character, previous, camera, tabs.SelectedTab, workspace, clips,
                PreviewAnimationTracks.FromClip(first));
            animationPanel.SetClips(clips, first);
            animationPanel.EnableUnrealImport(head.Metadata.RawAnimationCurves is { Length: > 0 }, character is not null);
            animationPanel.ResetController(head.Metadata.RawAnimationCurves is { Length: > 0 });
            animationPanel.LiveFace.ResetHeadRotation(character is not null && showWholeCharacter);
            animationPanel.SetWardrobeVisibility(PreviewWardrobeVisibility);
            session.Speed = animationPanel.Speed;
            session.Loop = animationPanel.Loop;
            animationSession = session;
            animationPanel.RefreshPlaybackStrip(previewOpen: true);
            tabs.TabPages.Insert(1, animationTab);
            tabs.SelectedTab = animationTab;
            UpdateAnimationPanel(session);
            SetAnimationClipStatus(session);
            status.Text = "本地动画预览";
        }
        catch (OperationCanceledException) { status.Text = "已取消打开动画预览"; }
        catch (Exception error)
        {
            status.Text = "无法打开动画预览";
            if (!closing)
                ShowError(error.Message, "动画预览", error);
        }
        finally { EndOperation(); }
    }

    internal Task SelectAnimationClipAsync(string? id)
    {
        if (animationSession is not { Resetting: false } session || animationPanel.UsesLiveFace || closing || viewportFailed)
            return Task.CompletedTask;
        var clip = session.Clips.FirstOrDefault(candidate => candidate.Id == id);
        if (clip is null)
            return Task.CompletedTask;
        animationPanel.SelectPreset(clip);
        return SelectAnimationTracksAsync(PreviewAnimationTracks.FromClip(clip));
    }

    private void ChooseUnrealAnimation(bool body, bool retarget = false)
    {
        string? editor = UnrealIdentityImport.FindLocalEditor(unrealTarget?.Editor);
        if (editor is null)
        {
            using var editorDialog = new OpenFileDialog { Title = "选择本机 UE 的 UnrealEditor-Cmd.exe",
                Filter = "UE 命令行编辑器 (UnrealEditor-Cmd.exe)|UnrealEditor-Cmd.exe", CheckFileExists = true };
            if (editorDialog.ShowDialog(this) != DialogResult.OK)
                return;
            editor = editorDialog.FileName;
        }
        using var assetDialog = new OpenFileDialog { Title = "选择本机 UE 的 AnimSequence",
            Filter = "UE 动画资产 (*.uasset)|*.uasset", CheckFileExists = true };
        if (assetDialog.ShowDialog(this) != DialogResult.OK)
            return;
        string? retargeter = null;
        if (retarget)
        {
            using var mapping = new OpenFileDialog { Title = "选择同项目中的 IK Retargeter",
                Filter = "UE IK Retargeter (*.uasset)|*.uasset", CheckFileExists = true,
                InitialDirectory = Path.GetDirectoryName(assetDialog.FileName) };
            if (mapping.ShowDialog(this) != DialogResult.OK)
                return;
            retargeter = mapping.FileName;
        }
        if (body)
            _ = ImportUnrealBodyAnimationAsync(assetDialog.FileName, editor, retargeter);
        else
            _ = ImportUnrealFaceAnimationAsync(assetDialog.FileName, editor);
    }

    internal Task ImportUnrealFaceAnimationAsync(string asset, string editor) =>
        animationSession is { Resetting: false } session && !animationPanel.UsesLiveFace && !busy && !closing && !viewportFailed
            ? operationTask = ReadUnrealFaceAnimationAsync(session, asset, editor) : Task.CompletedTask;

    private async Task ReadUnrealFaceAnimationAsync(AnimationSession session, string asset, string editor)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "从本机 UE 读取面部曲线", keepLiveUnreal: true);
        try
        {
            if (session.ImportedCount >= 8)
                throw new InvalidDataException("一次预览最多可载入 8 个 UE 片段。重新打开动画预览后可载入其他片段。");
            var animation = await UnrealFaceAnimation.ReadAsync(asset, editor, session.Head, current.Token);
            await Task.Run(() => session.Head.EvaluateRawAnimation(animation.Sample(0), wardrobe: null, current.Token), current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed || animationSession != session)
                return;
            var clip = new PreviewAnimationClip(animation);
            session.Clips.Add(clip);
            animationPanel.AddUnrealClip(clip);
            string? loadingStatus = status.Text;
            await SelectAnimationTracksAsync(session.Tracks with { Face = clip });
            if (status.Text == loadingStatus)
                status.Text = "已载入 UE 面部曲线";
        }
        catch (OperationCanceledException) { status.Text = "已取消读取 UE 面部曲线"; }
        catch (Exception error)
        {
            if (!closing)
                animationPanel.SetStatus(error.Message, error: true);
            status.Text = "读取 UE 面部曲线失败";
        }
        finally { EndOperation(); }
    }

    internal Task ImportUnrealBodyAnimationAsync(string asset, string editor, string? retargeter = null) =>
        animationSession is { Resetting: false, Character: { } character } session &&
        !animationPanel.UsesLiveFace && !busy && !closing && !viewportFailed
            ? operationTask = ReadUnrealBodyAnimationAsync(session, character, asset, editor, retargeter) : Task.CompletedTask;

    private async Task ReadUnrealBodyAnimationAsync(AnimationSession session, WholeCharacter character, string asset,
        string editor, string? retargeter)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, retargeter is null ? "从本机 UE 读取身体骨骼轨道" : "用本机 UE 重定向身体动画", keepLiveUnreal: true);
        try
        {
            if (session.ImportedCount >= 8)
                throw new InvalidDataException("一次预览最多可载入 8 个 UE 片段。重新打开动画预览后可载入其他片段。");
            var skeleton = await Task.Run(character.Body.ReadWardrobeSkeleton, current.Token);
            var animation = retargeter is null
                ? await UnrealAnimationAsset.ExportAsync(asset, editor, "BodyAnimation", "ExportHumanDuckBodyAnimation.py",
                    (content, package) => new { content, package, bones = UnrealBodyAnimationClip.DescribeBones(skeleton) },
                    (host, package, token) => UnrealBodyAnimationClip.ReadFilesAsync(host, package, skeleton, token), current.Token)
                : await UnrealBodyAnimationClip.ReadRetargetedAsync(asset, retargeter, editor, skeleton, current.Token);
            await Task.Run(() => character.EvaluateWardrobePose(session.Head, session.Head.NeutralControls(), default,
                null, current.Token, bodyAnimation: animation.Sample(0)), current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed || animationSession != session)
                return;
            var clip = new PreviewAnimationClip(animation);
            session.Clips.Add(clip);
            animationPanel.AddUnrealClip(clip);
            string? loadingStatus = status.Text;
            await SelectAnimationTracksAsync(session.Tracks with { Body = clip });
            if (status.Text == loadingStatus)
                status.Text = retargeter is null ? "已载入 UE 身体动画" : "已载入重定向的 UE 身体动画";
        }
        catch (OperationCanceledException) { status.Text = "已取消读取 UE 身体动画"; }
        catch (Exception error)
        {
            if (!closing)
                animationPanel.SetStatus(error.Message, error: true);
            status.Text = "读取 UE 身体动画失败";
        }
        finally { EndOperation(); }
    }

    private Task SelectAnimationTracksAsync(PreviewAnimationTracks tracks)
    {
        if (animationSession is not { Resetting: false } session || animationPanel.UsesLiveFace ||
            closing || viewportFailed || tracks == session.Tracks)
            return Task.CompletedTask;
        var sampler = new PreviewAnimationTrackSampler(session.Head, tracks);
        bool previousWhole = session.Whole;
        StopAnimationClock(session);
        session.Epoch++;
        session.Tracks = tracks;
        session.Sampler = sampler;
        session.Reframe = session.Reframe || previousWhole != session.Whole;
        session.Presented = 0;
        SetAnimationClipStatus(session);
        return RequestAnimationFrame(session, 0);
    }

    private void SetAnimationClipStatus(AnimationSession session)
    {
        List<string> sources = [];
        if (session.Tracks.Face?.Unreal is { } imported)
        {
            string mode = imported.IsAdditive ? "UE 面部叠加动画 · 已合成基准姿势" : "UE 面部曲线";
            string sourceStatus = $"{mode} · 已匹配 {imported.CurveCount} / {imported.CurveCount + imported.IgnoredCurveCount} 条";
            if (imported.BoneTrackCount > 0)
                sourceStatus += $" · 资产另含 {imported.BoneTrackCount} 条骨骼轨道";
            sources.Add(sourceStatus);
        }
        if (session.Tracks.Body?.UnrealBody is { } body)
        {
            sources.Add(body.RetargeterName is { } mapping ?
                $"UE 身体动画 · 已重定向，匹配 {body.BoneTrackCount} 条骨骼轨道\n源动画  {body.Name}\nIK Retargeter  {mapping}" :
                body.IsAdditive ? $"UE 身体叠加动画 · 已合成基准姿势，驱动 {body.BoneTrackCount} 根骨骼" :
                    $"UE 身体动画 · 已匹配 {body.BoneTrackCount} 条骨骼轨道");
        }
        if (sources.Count != 0)
        {
            animationPanel.SetStatus(string.Join("\n", sources));
            return;
        }
        string message = session.Sampler.MissingFaceControls == 0
            ? "停止可恢复进入前的视口姿态。"
            : $"当前绑定缺少 {session.Sampler.MissingFaceControls} 个片段所需的表情通道。";
        animationPanel.SetStatus(message);
    }

    internal Task SeekAnimationPreviewAsync(double seconds)
    {
        if (animationSession is not { Resetting: false } session || animationPanel.UsesLiveFace ||
            closing || viewportFailed || !double.IsFinite(seconds))
            return Task.CompletedTask;
        seconds = Math.Clamp(seconds, 0, session.DurationSeconds);
        if (session.Playing && !animationPanel.IsScrubbing)
            StartAnimationClock(session, seconds);
        session.Epoch++;
        return RequestAnimationFrame(session, seconds);
    }

    internal void PlayAnimationPreview()
    {
        if (!AnimationPlaying)
            PlayAnimationDirection(reverse: false);
    }

    private void PlayAnimationDirection(bool reverse)
    {
        if (animationSession is not { Resetting: false } session || animationPanel.UsesLiveFace ||
            closing || viewportFailed || !session.Sampler.HasMotion)
            return;
        double start = session.Playing ? session.Presented : session.Requested;
        if (reverse && start == 0)
            start = session.DurationSeconds;
        else if (!reverse && start >= session.DurationSeconds)
            start = 0;
        session.Reverse = reverse;
        session.Epoch++;
        StartAnimationClock(session, start);
        _ = RequestAnimationFrame(session, start);
    }

    internal Task PauseAnimationPreviewAsync()
    {
        if (animationSession is not { Playing: true, Resetting: false } session || closing)
            return Task.CompletedTask;
        StopAnimationClock(session);
        session.Epoch++;
        return RequestAnimationFrame(session, session.Presented);
    }

    private void RebaseAnimationClock(AnimationSession session)
    {
        if (!session.Playing)
            return;
        session.ClockStart = AnimationClockTime(session);
        session.Clock.Restart();
    }

    private static double AnimationClockTime(AnimationSession session)
    {
        double rate = session.Reverse ? -session.Speed : session.Speed;
        double elapsed = session.ClockStart + session.Clock.Elapsed.TotalSeconds * rate;
        double length = session.DurationSeconds;
        if (!session.Loop)
            return Math.Clamp(elapsed, 0, length);
        double wrapped = elapsed % length;
        return wrapped < 0 ? wrapped + length : wrapped;
    }

    private void AdvanceAnimationClock()
    {
        if (animationSession is { Resetting: false, LiveFace: { } live } preview && !closing && !viewportFailed)
        {
            AdvanceLiveFace(preview, live);
            return;
        }
        if (animationSession is not { Playing: true, Resetting: false } session || closing || viewportFailed)
        {
            animationTimer.Stop();
            return;
        }
        if (WindowState == FormWindowState.Minimized || animationPanel.IsScrubbing)
            return;
        double now = AnimationClockTime(session);
        if (!session.Loop && (session.Reverse ? now <= 0 : now >= session.DurationSeconds))
            StopAnimationClock(session);
        _ = RequestAnimationFrame(session, now);
    }

    private void StopAnimationClock(AnimationSession session)
    {
        animationTimer.Stop();
        session.Clock.Stop();
        session.Playing = false;
    }

    private void StartAnimationClock(AnimationSession session, double seconds)
    {
        session.ClockStart = seconds;
        session.Clock.Restart();
        session.Playing = true;
        animationTimer.Start();
    }

    private void ChangeAnimationLod(AnimationSession session)
    {
        double seconds = session.Playing && !animationPanel.IsScrubbing ? AnimationClockTime(session) : session.Requested;
        session.Epoch++;
        _ = RequestAnimationFrame(session, seconds, keepRestored: true);
    }

    private Task RequestAnimationFrame(AnimationSession session, double seconds, bool keepRestored = false)
    {
        session.Requested = seconds;
        session.Restored &= keepRestored;
        session.Revision++;
        UpdateAnimationPanel(session);
        if (animationFrameTask is not { IsCompleted: false })
            animationFrameTask = RenderAnimationFramesAsync(session);
        return animationFrameTask;
    }

    private async Task RenderAnimationFramesAsync(AnimationSession session)
    {
        try
        {
            while (animationSession == session && !session.Resetting && !closing && !viewportFailed)
            {
                int revision = session.Revision, epoch = session.Epoch;
                var sampler = session.Sampler;
                var character = session.Whole ? session.Character : null;
                var live = session.LiveFace;
                var sample = live?.Sample;
                var livePose = live?.PreviewPose(sample?.Frame, animationPanel.LiveFace.FollowsHeadRotation) ?? default;
                double seconds = session.Requested;
                int lod = AnimationViewportLod(session);
                bool showPrevious = session.Restored || live is not null && sample is null;
                var view = await Task.Run(() =>
                {
                    if (showPrevious)
                        return EvaluateAnimationEditView(session, lod);
                    if (live is not null && sample is not null)
                    {
                        float[] controls = live.Mapping.Map(sample.Frame);
                        return EvaluateAnimationLod(lod, level => character is not null
                            ? character.EvaluatePreviewLod(session.Head, controls, livePose.Body, level,
                                rawAnimation: true, headTilt: livePose.Tilt)
                            : session.Head.EvaluatePreviewLod(controls, level, rawAnimation: true));
                    }
                    var frame = sampler.Sample(seconds);
                    return EvaluateAnimationLod(lod, level => character is not null
                        ? character.EvaluatePreviewLod(session.Head, frame.Controls, frame.Body, level,
                            rawAnimation: frame.RawFace, bodyAnimation: frame.BodyPalette)
                        : session.Head.EvaluatePreviewLod(frame.Controls, level, rawAnimation: frame.RawFace));
                });
                if (closing || viewportFailed || session.Resetting || animationSession != session)
                    return;
                if (epoch != session.Epoch)
                    continue;
                bool reframe = session.Reframe && !showPrevious;
                var frameCamera = reframe ? FrameAnimation(view.Scene, session.Whole) : camera;
                await worker!.ShowAsync(view.Scene, ViewSize, frameCamera, displayScene: view.Display);
                if (closing || viewportFailed || session.Resetting || animationSession != session)
                    return;
                if (epoch != session.Epoch)
                    continue;
                if (reframe)
                {
                    camera = frameCamera;
                    SyncLiveUnrealCamera();
                    session.Reframe = false;
                }
                UpdateAnimationLod(view);
                session.Presented = seconds;
                if (live is not null)
                    live.Presented = sample;
                UpdateAnimationPanel(session);
                if (revision == session.Revision)
                    return;
            }
        }
        catch (Exception error)
        {
            if (animationSession != session || closing || session.Resetting)
                return;
            StopAnimationClock(session);
            UpdateAnimationPanel(session);
            animationPanel.SetStatus(error.Message, error: true);
            if (session.LiveFace is not null)
                animationPanel.LiveFace.SetStatus(error.Message, error: true);
            status.Text = "动画预览失败 · 可停止或返回编辑";
        }
    }

    private readonly record struct AnimationLodView(Scene Scene, Scene? Display, int Lod, string? Error = null);

    private static AnimationLodView EvaluateAnimationLod(int lod, Func<int, Scene> evaluate)
    {
        try { return new(evaluate(lod), null, lod); }
        catch (Exception error) when (lod > 0 && (error is InvalidDataException or InvalidOperationException or
            NotSupportedException or EntryPointNotFoundException))
        {
            return new(evaluate(0), null, 0, error.Message);
        }
    }

    private static AnimationLodView EvaluateAnimationEditView(AnimationSession session, int lod)
    {
        var previous = session.Previous;
        if (lod == 0)
            return new(previous.Scene, null, 0);
        if (lod == previous.Lod)
            return new(previous.Scene, previous.Display, lod);
        var view = EvaluateAnimationLod(lod, level => level == 0 ? previous.Scene :
            previous.Whole && session.Character is { } character
                ? character.EvaluatePreviewLod(session.Head, previous.Controls, previous.Pose, level)
                : session.Head.EvaluatePreviewLod(previous.Controls, level));
        return view with { Scene = previous.Scene, Display = view.Lod == 0 ? null : view.Scene };
    }

    private void UpdateAnimationLod(AnimationLodView view)
    {
        int previousLod = renderedViewportLod;
        renderedViewportLod = view.Lod;
        if (view.Error is { } error)
        {
            preferredViewportLod = 0;
            status.Text = $"该动画的 LOD 无法预览，已恢复 LOD 0。{error}";
        }
        if (view.Lod == previousLod && view.Error is null)
            return;
        UpdateViewportLodControls();
        RefreshViewportBoneControls();
        ShowParts(view.Display ?? view.Scene);
    }

    private Camera FrameAnimation(Scene view, bool whole) => whole ?
        Camera.FrameFront(view.Minimum, view.Maximum, ViewSize, lens: viewportLens, mirrorX: camera.MirrorX) : FrameHeadEditor(view);

    private void UpdateAnimationPanel(AnimationSession session) => animationPanel.Display(session.Presented,
        session.DurationSeconds, session.Playing, session.Reverse, !session.Resetting && session.Sampler.HasMotion,
        !session.Resetting && !session.Restored);

    internal Task StopAnimationPreviewAsync() => animationSession is { Resetting: false } session && !closing
        ? operationTask = RestoreBeforeAnimationAsync(session, close: false) : Task.CompletedTask;

    internal Task CloseAnimationPreviewAsync() => CanCloseAnimationPreview && animationSession is { } session
        ? operationTask = RestoreBeforeAnimationAsync(session, close: true) : Task.CompletedTask;

    private async Task RestoreBeforeAnimationAsync(AnimationSession session, bool close)
    {
        session.Resetting = true;
        int lod = AnimationViewportLod(session);
        session.Epoch++;
        StopAnimationClock(session);
        UpdateButtons();
        try
        {
            bool restoredLod = true;
            bool wasLive = session.LiveFace is not null;
            await StopLiveFaceReceiverAsync(session);
            if (animationFrameTask is { } frame)
                await frame;
            if (closing)
                return;
            if (close)
                animationPanel.PlaybackStrip.Visible = false;
            if (!viewportFailed)
            {
                if (!session.Restored || PresentedViewportLod != lod)
                {
                    uploading = true;
                    var view = await Task.Run(() => EvaluateAnimationEditView(session, lod));
                    await worker!.ShowAsync(view.Scene, ViewSize, session.Camera, displayScene: view.Display);
                    UpdateAnimationLod(view);
                    restoredLod = view.Error is null;
                }
                camera = session.Camera;
            }
            session.Presented = session.Requested = 0;
            session.Reframe = session.Restored = true;
            SetAnimationClipStatus(session);
            if (wasLive)
                animationPanel.LiveFace.SetStatus("已停止接收，恢复编辑姿态。");
            if (restoredLod)
                status.Text = "已恢复编辑前的表情与姿态";
        }
        catch (Exception error)
        {
            status.Text = "恢复动画前的画面失败";
            if (!closing)
                animationPanel.SetStatus(error.Message, error: true);
        }
        finally
        {
            uploading = false;
            session.Resetting = false;
            if (!closing)
            {
                if (close)
                {
                    animationSession = null;
                    tabs.TabPages.Remove(animationTab);
                    if (session.Tab is { } tab && tabs.TabPages.Contains(tab))
                        tabs.SelectedTab = tab;
                    info.Text = Hint;
                }
                else
                    UpdateAnimationPanel(session);
                UpdateButtons();
                Draw();
            }
        }
        if (close && !closing && !viewportFailed)
            await RestoreWorkspacePageAsync(session.Workspace);
    }
}
