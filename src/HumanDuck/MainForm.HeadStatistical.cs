using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private StatisticalHeadModel? statisticalHeadModel;

    private sealed record HeadStatisticalSession(StatisticalHeadModel Model, RawDnaMeasurementMesh Mesh);
    private readonly record struct StatisticalDragTarget(int RawVertex, Vector3 OriginCm, bool Mirrored);

    private sealed record HeadStatisticalDraft(StatisticalHeadConstraint[] Targets, float Strength,
        DnaDocument.StatisticalHeadEdit Edit, Scene Neutral, float MarkerErrorMm, bool Limited) : IDisposable
    {
        internal bool Matches(HeadEditState state) => ReferenceEquals(Targets, state.Statistics) && Strength == state.Strength;
        public void Dispose() => Edit.Dispose();
    }

    private Task SetHeadStatisticalModeAsync(bool active)
    {
        if (headEditor is not { Sculpt: true } editor || busy || closing || viewportFailed || headDrag is not null ||
            headLandmarkPress is not null || editor.State.GlobalDelta.HasValue)
            return Task.CompletedTask;
        if (!CanSwitchHeadStatistics(editor))
        {
            DisplayHeadStatistics(editor);
            return Task.CompletedTask;
        }
        if (!active)
        {
            var previous = editor.State;
            if (previous.HasStatisticalShape)
                ShowHeadState(editor, previous with { ContinueWithLocalSculpt = true }, previous);
            else
                ChangeHeadState(editor, previous with { Statistics = null });
            return Task.CompletedTask;
        }
        if (editor.Statistical is not null)
        {
            ChangeHeadState(editor, editor.State with { Statistics = [] });
            return Task.CompletedTask;
        }

        string? modelPath = null;
        if (statisticalHeadModel is null)
        {
            modelPath = Environment.GetEnvironmentVariable("HUMANDUCK_STATISTICAL_MODEL");
            if (string.IsNullOrWhiteSpace(modelPath))
                modelPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Epic Games", "UE_5.8", StatisticalHeadModel.ModelRelativePath);
            if (!File.Exists(modelPath) || editor.StatisticalError is not null)
            {
                using var picker = new OpenFileDialog { CheckFileExists = true, FileName = "geo_and_bindpose.pca",
                    Title = "选择本机头部统计模型", Filter = "Creator 头部模型 (*.pca)|*.pca" };
                if (picker.ShowDialog(this) != DialogResult.OK)
                {
                    DisplayHeadStatistics(editor);
                    return Task.CompletedTask;
                }
                modelPath = picker.FileName;
            }
        }
        return operationTask = PrepareHeadStatisticalModeAsync(editor, modelPath);
    }

    private async Task PrepareHeadStatisticalModeAsync(HeadEditor editor, string? modelPath)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "校验本机头部统计模型", keepLiveUnreal: true);
        try
        {
            CancelHeadEditPreviewWork();
            if (headPreviewTask is { } previewing)
                await previewing;
            var cached = statisticalHeadModel;
            var prepared = await Task.Run(() =>
            {
                var mesh = editor.Original.Document.ReadMeasurementMesh();
                if (new BodyDnaTopology(mesh.Positions.Length, checked((int)mesh.PolygonCount), mesh.TopologySignature) !=
                    BodyMeasurementAtlas.HeadTopology)
                    throw new InvalidDataException("这个头部的拓扑与本机统计模型不兼容。");
                var model = cached ?? StatisticalHeadModel.Load(modelPath!, current.Token);
                return new HeadStatisticalSession(model, mesh);
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            statisticalHeadModel = prepared.Model;
            editor.Statistical = prepared;
            status.Text = "统计塑形已启用 · 拖动预览，松手确认";
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消读取头部统计模型";
        }
        catch (Exception error)
        {
            editor.StatisticalError = error.Message;
            status.Text = "无法启用统计塑形";
        }
        finally
        {
            EndOperation();
            if (headEditor == editor && !closing)
            {
                if (editor.Statistical is not null)
                    ChangeHeadState(editor, editor.State with { Statistics = [] });
                else
                    RefreshHeadEditPanel();
            }
        }
    }

    private bool CanSwitchHeadStatistics(HeadEditor editor)
    {
        var state = editor.State;
        if (editor.Original.ProportionFrame is null || state.Operations.Length != 0 || state.Proportion != 1 ||
            state.NeckAligned || state.ContinueWithLocalSculpt || editor.PendingStatistics is not null)
            return false;
        if (state.Statistics is not { Length: > 0 })
            return true;
        return wholeCharacter is not null && editor.Original.Document.GlobalFitResidual is null &&
            editor.PreviewRevision == editor.PresentedRevision && CanManipulateHeadPreview(editor) &&
            editor.StatisticalError is null && FindStatisticalDraft(editor, state) is not null;
    }

    private void DisplayHeadStatistics(HeadEditor editor)
    {
        var state = editor.State;
        bool active = state.UsesStatisticalDrag;
        bool canSwitch = CanSwitchHeadStatistics(editor);
        string message = editor.StatisticalError ?? (state.ContinueWithLocalSculpt
            ? "已保留统计形状 · 可继续普通雕刻"
            : active
            ? FindStatisticalDraft(editor, state) is { } draft
                ? $"{draft.Targets.Length} 个目标 · 预览误差 {draft.MarkerErrorMm:0.00} mm{(draft.Limited ? " · 已限制幅度" : "")}"
                : state.HasStatisticalShape ? "正在准备统计形状…" : "拖动预览，松手确认本次形变。"
            : editor.Original.ProportionFrame is null ? "当前头部拓扑不支持统计塑形。" :
                !canSwitch ? "先应用或重置当前形变，即可切换雕刻方式。" : "");
        if (active && state.HasStatisticalShape && canSwitch)
            message += " · 取消勾选可继续普通雕刻";
        headEditPanel.DisplayStatistical(active, canSwitch, state.Statistics is not null, message);
    }

    private HeadStatisticalDraft? FindStatisticalDraft(HeadEditor editor, HeadEditState state) =>
        state.HasStatisticalShape && headEditPreview is { } preview && preview.Editor == editor &&
        preview.Statistics is { } draft && draft.Matches(state) ? draft : null;

    private bool CanApplyHeadDraft(HeadEditor editor) => editor.PendingStatistics is null && editor.State.HasShape &&
        (editor.State.GlobalDelta is not { } value || headEditPreview?.DeltaDraft?.GlobalFitResidual?.Value == value) &&
        (!editor.State.HasStatisticalShape || (editor.StatisticalError is null &&
            FindStatisticalDraft(editor, editor.State) is not null));

    private StatisticalDragTarget[]? CaptureStatisticalDrag(HeadEditor editor, Scene visible, bool symmetric)
    {
        if (editor.Pin is not { } vertex || editor.Statistical is not { } session ||
            editor.Original.Document.TryGetHeadRawVertexIndex(vertex) is not { } raw)
            return null;
        float collar = StatisticalLockBelowCm(editor);
        if (session.Mesh.Positions[raw].Y <= collar)
        {
            status.Text = "该雕刻点位于领口保护区";
            return null;
        }
        var target = new StatisticalDragTarget(raw, RawPoint(visible.Vertices[vertex].Position), false);
        int other = symmetric ? MirrorHeadVertex(editor, vertex) : vertex;
        if (other != vertex && editor.Original.Document.TryGetHeadRawVertexIndex(other) is { } paired && paired != raw &&
            session.Mesh.Positions[paired].Y > collar)
            return [target, new(paired, RawPoint(visible.Vertices[other].Position), true)];
        return [target];
    }

    private static float StatisticalLockBelowCm(HeadEditor editor) =>
        Math.Max(editor.Original.LockBelow, editor.Original.ProportionFrame?.LockBelow ?? editor.Original.LockBelow) * 100;

    private static Vector3 RawPoint(Vector3 scene) => new Vector3(-scene.X, scene.Y, scene.Z) * 100;
    private static Vector3 ScenePoint(Vector3 raw) => new Vector3(-raw.X, raw.Y, raw.Z) * .01f;

    private static Vector3 ConstrainStatisticalTarget(HeadStatisticalSession session, StatisticalDragTarget target,
        Vector3 translation)
    {
        if (target.Mirrored)
            translation.X = -translation.X;
        var basis = session.Mesh.Positions[target.RawVertex];
        var delta = target.OriginCm + RawPoint(translation) - basis;
        float maximum = StatisticalHeadModel.MaximumMarkerOffsetCm;
        float length = delta.Length();
        return basis + (length > maximum ? delta * (maximum / length) : delta);
    }

    private HeadEditState StatisticalDragState(HeadEditor editor, StatisticalDragTarget[] drag, Vector3 translation)
    {
        var session = editor.Statistical!;
        var original = editor.State.Statistics!;
        var targets = original.ToList();
        foreach (var point in drag)
        {
            var position = ConstrainStatisticalTarget(session, point, translation);
            int index = targets.FindIndex(target => target.RawVertexId == point.RawVertex);
            if (Vector3.DistanceSquared(position, session.Mesh.Positions[point.RawVertex]) < .003f * .003f)
            {
                if (index >= 0)
                    targets.RemoveAt(index);
            }
            else if (index >= 0)
                targets[index] = new(point.RawVertex, position);
            else
                targets.Add(new(point.RawVertex, position));
        }
        if (targets.Count > StatisticalHeadModel.MaximumConstraints)
        {
            status.Text = "本次统计塑形已达到目标数上限，请先应用";
            return editor.State;
        }
        return targets.SequenceEqual(original) ? editor.State : editor.State with { Statistics = targets.ToArray() };
    }

    private async Task<HeadStatisticalDraft> GetStatisticalDraftAsync(HeadEditPreviewSession preview, HeadEditState state,
        bool transient, CancellationToken token)
    {
        if (FindStatisticalDraft(preview.Editor, state) is { } existing)
            return existing;
        if (transient && preview.TransientStatistics is { } live && live.Matches(state))
            return live;
        var body = wholeCharacter?.Body;
        var result = await Task.Run(() => BuildStatisticalDraft(preview.Editor, state, body, token), token);
        if (token.IsCancellationRequested)
        {
            result.Dispose();
            token.ThrowIfCancellationRequested();
        }
        if (transient)
        {
            preview.TransientStatistics?.Dispose();
            preview.TransientStatistics = result;
        }
        else
        {
            preview.Statistics?.Dispose();
            preview.Statistics = result;
        }
        return result;
    }

    private void AcceptStatisticalDrag(HeadEditor editor, HeadEditState final)
    {
        if (headEditPreview is { } preview && preview.Editor == editor &&
            preview.TransientStatistics is { } transient && transient.Matches(final))
        {
            preview.Statistics?.Dispose();
            preview.Statistics = transient;
            preview.TransientStatistics = null;
        }
        RecordHeadState(editor, editor.State);
        editor.State = final;
        editor.PendingStatistics = null;
        editor.StatisticalError = null;
    }

    private void ClearTransientStatistics(HeadEditor editor)
    {
        if (headEditPreview is { } preview && preview.Editor == editor)
        {
            preview.TransientStatistics?.Dispose();
            preview.TransientStatistics = null;
        }
    }

    private static HeadStatisticalDraft BuildStatisticalDraft(HeadEditor editor, HeadEditState state, DnaDocument? body,
        CancellationToken token)
    {
        var session = editor.Statistical ?? throw new InvalidOperationException("统计模型未准备好。");
        var constraints = state.Statistics!;
        var scaled = Array.ConvertAll(constraints, target => target with
        {
            TargetCm = Vector3.Lerp(session.Mesh.Positions[target.RawVertexId], target.TargetCm, state.Strength)
        });
        var solution = session.Model.Solve(session.Mesh, scaled, StatisticalLockBelowCm(editor), token);
        var document = editor.Original.Document;
        var rawIds = scaled.Select(target => target.RawVertexId).ToArray();
        var edit = document.PrepareStatisticalHeadEdit(solution.PositionsCm, body, token, rawIds);
        try
        {
            var neutral = edit.Preview(editor.Baseline, token);
            var indices = document.FusionSurfaceVertices(Array.ConvertAll(rawIds, id => (uint)id)) ??
                throw new InvalidDataException("无法验证统计目标的视口位置。");
            double before = 0, after = 0;
            for (int i = 0; i < scaled.Length; i++)
            {
                before += Vector3.DistanceSquared(session.Mesh.Positions[scaled[i].RawVertexId], scaled[i].TargetCm);
                after += Vector3.DistanceSquared(RawPoint(neutral.Vertices[indices[i]].Position), scaled[i].TargetCm);
            }
            if (before > .005f * .005f && after >= before)
                throw new InvalidDataException("当前安全变形无法接近拖动目标，可撤销后减小幅度。");
            return new(constraints, state.Strength, edit, neutral, (float)Math.Sqrt(after / scaled.Length) * 10,
                solution.Limited || edit.Info.Strength < 1);
        }
        catch
        {
            edit.Dispose();
            throw;
        }
    }

    private static DnaDocument WriteStatisticalSculptDraft(HeadEditBase input, WholeCharacter? character,
        HeadEditOperation[] operations, HeadStatisticalDraft statistics, string output, CancellationToken token,
        IProgress<ImportProgress>? progress = null)
    {
        if (operations.Length == 0)
            return statistics.Edit.Write(output, token, progress);

        string intermediate = CreateFitScratch();
        try
        {
            using var statisticalHead = statistics.Edit.Write(intermediate, token);
            ValidateStatisticalHead(input, statisticalHead, statistics.Neutral, character, token);
            var baseShape = input with { Document = statisticalHead, Neutral = statistics.Neutral };
            var result = statisticalHead.EditHead(output, operations, input.LockBelow, token, progress,
                body: character?.Body);
            try
            {
                ValidateHeadEdit(baseShape, result, character, operations, 1, token);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        finally
        {
            DnaDocument.DeleteScratch(intermediate);
        }
    }

    private static void ValidateStatisticalHead(HeadEditBase input, DnaDocument candidate, Scene expected,
        WholeCharacter? character, CancellationToken token)
    {
        var neutral = candidate.Evaluate(candidate.NeutralControls());
        ValidateHeadBinding(input, candidate, neutral);
        if (neutral.Vertices.Length != expected.Vertices.Length)
            throw new InvalidDataException("统计塑形 DNA 的顶点数与预览不同。");
        for (int i = 0; i < neutral.Vertices.Length; i++)
            if (Vector3.DistanceSquared(neutral.Vertices[i].Position, expected.Vertices[i].Position) > .00002f * .00002f)
                throw new InvalidDataException("统计塑形 DNA 与预览不一致。");
        if (character is not null && WholeCharacter.SeamGapMm(character.NeutralBody, neutral, token) >
            WholeCharacter.SeamToleranceMm)
            throw new InvalidDataException("统计塑形后头身领口未对齐。");
    }
}
