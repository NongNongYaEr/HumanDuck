namespace HumanDuck;

internal enum SculptPreviewPose { Neutral, Blink, Jaw, Smile, BodyGesture, HalfBlink, LookUp, LookDown }

internal sealed partial class MainForm
{
    private sealed partial class SculptSession
    {
        internal int PoseEditGeneration;
        internal bool PoseEditReady;
        internal bool EditingShape => Pose == 0 || PoseEditReady;
        internal Dictionary<int, SculptPoseSource> PoseSources { get; } = [];
    }

    private sealed record SculptPoseSource(SurfaceSculpt.PoseSculptGeometry Face, SurfaceSculpt.PoseSculptGeometry? Body);

    private static (Scene Head, Scene? Body) EvaluateSculptPose(SculptSession editor, int mode)
    {
        var preview = (SculptPreviewPose)mode;
        var controls = SculptPoseControls(editor.Head, preview);
        if (editor.Character is not { } character || editor.Body is null)
            return (editor.Head.Evaluate(controls), null);
        var pose = preview == SculptPreviewPose.BodyGesture ? new BodyPose(40, 30, 105, 105, 0, 0, 28) : default;
        var (face, body) = character.EvaluatePose(editor.Head, controls, pose);
        return (face, body);
    }

    private static float[] SculptPoseControls(DnaDocument head, SculptPreviewPose mode)
    {
        var expression = mode switch
        {
            SculptPreviewPose.Blink => FitCheckPose.Blink,
            SculptPreviewPose.Jaw => FitCheckPose.Jaw,
            SculptPreviewPose.Smile => FitCheckPose.Smile,
            _ => FitCheckPose.Neutral
        };
        var values = new FusionPreviewPose(expression, 0).Controls(head);
        if (mode == SculptPreviewPose.HalfBlink)
        {
            var closed = new FusionPreviewPose(FitCheckPose.Blink, 0).Controls(head);
            for (int i = 0; i < values.Length; i++)
                values[i] = closed[i] * .5f;
        }
        else if (mode is SculptPreviewPose.LookUp or SculptPreviewPose.LookDown)
        {
            float direction = mode == SculptPreviewPose.LookUp ? .72f : -.72f;
            foreach (string name in new[] { "CTRL_L_eye.ty", "CTRL_R_eye.ty" })
            {
                int index = Array.FindIndex(head.Metadata.Controls, control => control.Name == name);
                if (index < 0)
                    throw new InvalidDataException($"当前头部缺少眼球上下转动控制器 {name}。");
                var control = head.Metadata.Controls[index];
                values[index] = direction * (direction > 0 ? control.Maximum : -control.Minimum);
            }
        }
        return values;
    }

    private async Task RefreshSculptPoseEditingAsync(SculptSession editor)
    {
        int generation = ++editor.PoseEditGeneration;
        editor.PoseEditReady = false;
        editor.Face.Tool.SetEditingPose(null);
        editor.Body?.Tool.SetEditingPose(null);
        editor.Cursor = null;
        RefreshSculptMask(editor);
        if (!sculptPanel.PoseGrab || editor.Pose is not (2 or 3 or 4) ||
            editor.Face.Tool.SculptTriangleVisibility is not null || editor.Body?.Tool.SculptTriangleVisibility is not null)
        {
            UpdateSculptPanel();
            Draw();
            return;
        }
        int mode = editor.Pose;
        sculptPanel.SetMessage("正在准备姿态下的表面拾取与绑定转换…");
        try
        {
            if (!editor.PoseSources.TryGetValue(mode, out var source))
            {
                source = await Task.Run(() =>
                {
                    var (face, body) = EvaluateSculptPose(editor, mode);
                    var headGeometry = SurfaceSculpt.BuildPoseGeometry(face, editor.Face.Basis,
                        editor.Face.Document.ReadDccSkinWeights(CancellationToken.None));
                    var bodyGeometry = editor.Body is { } region && body is not null
                        ? SurfaceSculpt.BuildPoseGeometry(body, region.Basis,
                            region.Document.ReadDccSkinWeights(CancellationToken.None)) : null;
                    return new SculptPoseSource(headGeometry, bodyGeometry);
                });
                if (closing || !ReferenceEquals(sculptSession, editor) || editor.PoseEditGeneration != generation)
                    return;
                editor.PoseSources[mode] = source;
            }
            editor.Face.Tool.SetEditingPose(source.Face);
            editor.Body?.Tool.SetEditingPose(source.Body);
            editor.PoseEditReady = true;
            RefreshSculptMask(editor);
            sculptPanel.SelectBrush(SculptBrush.Grab);
            sculptPanel.SetMessage("可在当前姿态下抓取。切回中性应用形状。");
        }
        catch (Exception error)
        {
            if (!closing && ReferenceEquals(sculptSession, editor) && editor.PoseEditGeneration == generation)
                sculptPanel.SetMessage($"姿态准备失败 · {error.Message}", error: true);
        }
        if (!closing && ReferenceEquals(sculptSession, editor))
        {
            UpdateSculptPanel();
            Draw();
        }
    }
}
