using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private SculptBindingPopup? sculptBindingPopup;
    private Scene? sculptBindingPreview;
    private sealed record SculptBindingComparison(Scene? AuthoredPose, Scene Corrected, Vector3? PosedAnchor);

    private async Task<SculptBindingChoice> ReviewSculptBindingAsync(SculptSession editor, (bool Body, SculptTriangleIssue Issue)? error,
        string? explanation, float? fitMm, SculptBindingComparison? comparison, bool retry, CancellationToken token)
    {
        Vector3? anchor = comparison?.PosedAnchor ?? error?.Issue.Anchor;
        if (anchor is { } point && !float.IsFinite(point.LengthSquared()))
            anchor = null;
        string detail = error is { } located ? SculptBindingDetails(located.Body, located.Issue) : explanation ?? "雕刻网格需要局部矫正。";
        using var popup = new SculptBindingPopup(detail, fitMm, anchor.HasValue,
            retry, editor.Body is not null && editor.HasDraft, fitMm is null && editor.Undo.Count > 0);
        var decision = new TaskCompletionSource<SculptBindingChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previewing = Task.CompletedTask;
        popup.FormClosed += (_, _) => decision.TrySetResult(popup.Choice);
        popup.PreviewChanged += show => previewing = PresentAsync(previewing, show);
        popup.LocateRequested += () =>
        {
            if (anchor is not { } centre)
                return;
            editor.BindingMarker = centre;
            var margin = new Vector3(error is { Body: true } ? .075f : .044f);
            SetSculptCamera(camera.FrameBounds(centre - margin, centre + margin, ViewSize) with { Target = centre });
        };

        sculptBindingPopup = popup;
        progress.Visible = cancel.Enabled = false;
        status.Text = "自由雕刻 · DNA 绑定矫正";
        try
        {
            previewing = PresentAsync(previewing, show: comparison is not null);
            popup.Open(this);
            return await decision.Task.WaitAsync(token);
        }
        finally
        {
            sculptBindingPopup = null;
            if (!popup.IsDisposed)
                popup.Close();
            try { await previewing; }
            finally
            {
                sculptBindingPreview = null;
                if (!closing)
                {
                    if (comparison is not null && !EmbeddedLumenVisible)
                        await worker!.ShowAsync(editor.Preview, ViewSize, camera);
                    Draw();
                }
            }
        }

        async Task PresentAsync(Task previous, bool show)
        {
            await previous;
            if (closing || popup.IsDisposed)
                return;
            sculptBindingPreview = show ? comparison?.Corrected : comparison?.AuthoredPose;
            if (!EmbeddedLumenVisible && comparison is not null)
                await worker!.ShowAsync(sculptBindingPreview ?? editor.Preview, ViewSize, camera);
            Draw();
        }
    }

    private static SculptPreviewPose SculptBindingPreviewPose(SculptBindingPose pose) => pose switch
    {
        SculptBindingPose.Blink => SculptPreviewPose.Blink,
        SculptBindingPose.Jaw => SculptPreviewPose.Jaw,
        SculptBindingPose.Smile => SculptPreviewPose.Smile,
        SculptBindingPose.HalfBlink => SculptPreviewPose.HalfBlink,
        SculptBindingPose.LookUp => SculptPreviewPose.LookUp,
        SculptBindingPose.LookDown => SculptPreviewPose.LookDown,
        _ => SculptPreviewPose.Neutral
    };

    private static Vector3? PosedBindingAnchor(SculptTriangleIssue issue, DnaSculptBasis basis, Scene posed)
    {
        if (issue.Lod != 0 || issue.Triangle >= basis.Triangles.Length / 3)
            return null;
        int first = (int)issue.Triangle * 3;
        var sum = Vector3.Zero;
        foreach (int raw in basis.Triangles.AsSpan(first, 3))
        {
            int render = Array.IndexOf(basis.RenderToRaw, raw);
            if (render < 0 || render >= posed.Vertices.Length)
                return null;
            sum += posed.Vertices[render].Position;
        }
        return sum / 3;
    }

    private static string SculptBindingDetails(bool body, SculptTriangleIssue issue)
    {
        var (part, pose) = issue.Pose switch
        {
            SculptBindingPose.DentitionNeutral => ("牙列", "中性姿态"),
            SculptBindingPose.DentitionJaw => ("牙列", "张嘴"),
            SculptBindingPose.SalivaNeutral => ("口腔附属网格", "中性姿态"),
            _ => (body ? "身体皮肤" : "头部皮肤", issue.Pose switch
            {
                SculptBindingPose.Blink => "闭眼", SculptBindingPose.Jaw => "张嘴", SculptBindingPose.Smile => "微笑",
                SculptBindingPose.HalfBlink => "半眨", SculptBindingPose.LookUp => "向上看", SculptBindingPose.LookDown => "向下看",
                _ => "中性姿态"
            })
        };
        string problem = issue.Flipped != 0 ? "发生翻面" : "面积过小";
        if (float.IsFinite(issue.AreaRatio) && issue.Flipped == 0)
            problem += $"，剩原来的 {issue.AreaRatio:P2}";
        return $"{part} · {pose} · LOD {issue.Lod}\n三角面 {issue.Triangle} {problem}。";
    }

    private ViewportGuideSegment[] SculptBindingGuides()
    {
        if (sculptSession?.BindingMarker is not { } centre)
            return [];
        float radius = camera.WorldUnitsPerPixel(centre, ViewSize) * 14;
        var up = camera.Up * radius;
        var right = Vector3.Normalize(Vector3.Cross(camera.Up, camera.Eye - camera.Target)) * radius;
        return [new(centre + up, centre + right), new(centre + right, centre - up),
            new(centre - up, centre - right), new(centre - right, centre + up)];
    }
}
