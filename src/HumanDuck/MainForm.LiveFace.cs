using System.Net;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed class LiveFaceAnimation(AppleArkitLiveLinkSession receiver, AppleArkitLiveLinkMapping mapping,
        bool whole, BodyPose bodyPose)
    {
        internal AppleArkitLiveLinkSession Receiver { get; } = receiver;
        internal AppleArkitLiveLinkMapping Mapping { get; } = mapping;
        internal bool Whole { get; } = whole;
        internal BodyPose BodyPose { get; } = bodyPose;
        internal AppleArkitLiveLinkSubject? Subject;
        internal AppleArkitLiveLinkSample? Sample, Presented;

        internal (BodyPose Body, LiveHeadTilt Tilt) PreviewPose(AppleArkitLiveLinkFrame? frame, bool followHeadRotation)
        {
            if (!Whole || !followHeadRotation || frame is null)
                return (BodyPose, default);
            var body = BodyPose with { HeadTurn = Math.Clamp(BodyPose.HeadTurn + frame.HeadYawDegrees, -55f, 55f) };
            return (body, LiveHeadTilt.From(frame));
        }
    }

    private void WireLiveFacePreview()
    {
        animationPanel.ControllerChanged += () =>
        {
            if (animationSession is not { Resetting: false } session)
                return;
            animationPanel.RefreshPlaybackStrip(previewOpen: true);
            if (animationPanel.UsesLiveFace)
                animationPanel.LiveFace.RefreshAddresses();
            if (!session.Restored || session.LiveFace is not null)
                operationTask = RestoreBeforeAnimationAsync(session, close: false);
        };
        animationPanel.LiveFace.StartRequested += ChooseLiveFaceSource;
        animationPanel.LiveFace.StopRequested += () => _ = StopAnimationPreviewAsync();
        animationPanel.LiveFace.SubjectChanged += SelectLiveFaceSubject;
        animationPanel.LiveFace.HeadRotationChanged += () =>
        {
            if (animationSession is { Resetting: false, LiveFace: { Whole: true } live } session &&
                !closing && !viewportFailed)
                AdvanceLiveFace(session, live, refreshPose: true);
        };
    }

    private void ChooseLiveFaceSource()
    {
        try
        {
            var endpoint = animationPanel.LiveFace.ReadEndpoint();
            string? editor = UnrealIdentityImport.FindLocalEditor(unrealTarget?.Editor);
            if (editor is null)
            {
                using var dialog = new OpenFileDialog { Title = "选择本机 UE 的 UnrealEditor-Cmd.exe",
                    Filter = "UE 命令行编辑器 (UnrealEditor-Cmd.exe)|UnrealEditor-Cmd.exe", CheckFileExists = true };
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;
                editor = dialog.FileName;
            }
            _ = StartLiveFaceAsync(editor, endpoint.Address, endpoint.Port, endpoint.Sender);
        }
        catch (InvalidDataException error)
        {
            animationPanel.LiveFace.SetStatus(error.Message, error: true);
        }
    }

    internal Task StartLiveFaceAsync(string editor, IPAddress address, int port, IPAddress? sender = null) =>
        animationSession is { Resetting: false, LiveFace: null } session && animationPanel.UsesLiveFace &&
        !busy && !closing && !viewportFailed && session.Head.Metadata.RawAnimationCurves is { Length: > 0 } curves
            ? operationTask = StartLiveFaceCoreAsync(session,
                token => LiveFaceMappingGenerator.GenerateAsync(editor, curves, token), address, port, sender)
            : Task.CompletedTask;

    private async Task StartLiveFaceCoreAsync(AnimationSession session,
        Func<CancellationToken, Task<AppleArkitLiveLinkMapping>> generateMapping, IPAddress address, int port, IPAddress? sender)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取本机 UE 的 ARKit 表情映射", keepLiveUnreal: true);
        animationPanel.LiveFace.SetStatus("正在读取本机 UE 的 ARKit 表情映射…");
        AppleArkitLiveLinkSession? receiver = null;
        try
        {
            var mapping = await generateMapping(current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed || animationSession != session)
                return;
            receiver = AppleArkitLiveLinkSession.Start(address, port, sender);
            session.LiveFace = new(receiver, mapping, session.Character is not null && showWholeCharacter, bodyPosePanel.Pose);
            receiver = null;
            session.Epoch++;
            session.Reframe = false;
            animationPanel.LiveFace.SetListening(true);
            status.Text = "Live Link · ARKit 面部预览";
            AdvanceLiveFace(session, session.LiveFace);
            animationTimer.Start();
        }
        catch (OperationCanceledException)
        {
            animationPanel.LiveFace.SetStatus("已取消启动。");
            status.Text = "已取消 Live Link";
        }
        catch (Exception error)
        {
            animationPanel.LiveFace.SetStatus(error.Message, error: true);
            status.Text = "Live Link 启动失败";
        }
        finally
        {
            if (receiver is not null)
                await receiver.DisposeAsync();
            EndOperation();
        }
    }

    private void SelectLiveFaceSubject(AppleArkitLiveLinkSubject? subject)
    {
        if (animationSession is not { Resetting: false, LiveFace: { } live } session)
            return;
        if (!live.Receiver.SelectSubject(subject))
        {
            animationPanel.LiveFace.SetStatus("主体已离线，请等设备恢复后重新选择。", error: true);
            return;
        }
        live.Subject = subject;
        session.Epoch++;
        AdvanceLiveFace(session, live);
    }

    private void AdvanceLiveFace(AnimationSession session, LiveFaceAnimation live, bool refreshPose = false)
    {
        if (live.Receiver.Failure is { } failure)
        {
            operationTask = RestoreBeforeAnimationAsync(session, close: false);
            _ = ReportLiveFaceFailureAsync(operationTask, $"接收中断（{failure}）。");
            return;
        }
        var subjects = live.Receiver.Subjects();
        animationPanel.LiveFace.ShowSubjects(subjects);
        var latest = live.Receiver.Latest;
        string connection = live.Receiver.Endpoint.ToString();
        string message = latest is not null ? $"实时接收 · {latest.Subject.Name} · {connection}" :
            live.Subject is { } selected ? $"等待 {selected.Name} 恢复数据 · {connection}" :
            subjects.Length == 0 ? $"等待 ARKit 数据 · {connection}" : $"选择接收到的主体 · {connection}";
        animationPanel.LiveFace.SetStatus(message);
        if (WindowState == FormWindowState.Minimized ||
            (ReferenceEquals(latest, live.Sample) && (!refreshPose || latest is null)))
            return;
        if (latest is null || refreshPose)
            session.Epoch++;
        live.Sample = latest;
        _ = RequestAnimationFrame(session, 0);
    }

    private async Task ReportLiveFaceFailureAsync(Task restore, string message)
    {
        await restore;
        if (!closing)
            animationPanel.LiveFace.SetStatus(message, error: true);
    }

    private async Task StopLiveFaceReceiverAsync(AnimationSession session)
    {
        if (session.LiveFace is not { } live)
            return;
        session.LiveFace = null;
        await live.Receiver.DisposeAsync();
        animationPanel.LiveFace.SetListening(false);
        animationPanel.LiveFace.ShowSubjects([]);
    }

    internal IPEndPoint? LiveFaceEndpoint => animationSession?.LiveFace?.Receiver.Endpoint;
    internal AppleArkitLiveLinkSample? PresentedLiveFaceSample => animationSession?.LiveFace?.Presented;
}
