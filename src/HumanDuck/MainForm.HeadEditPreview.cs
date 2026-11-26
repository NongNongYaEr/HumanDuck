namespace HumanDuck;

internal enum HeadEditPreviewMode { Neutral, Blink, Jaw, Smile, Current }

internal sealed partial class MainForm
{
    private HeadEditPreviewSession? headEditPreview;

    private readonly record struct HeadEditPreviewRequest(HeadEditPreviewMode Mode, bool Before)
    {
        internal bool CanEdit => Mode == HeadEditPreviewMode.Neutral && !Before;
    }

    private sealed class HeadEditPreviewSession(HeadEditor editor)
    {
        internal HeadEditor Editor { get; } = editor;
        internal HeadEditPreviewRequest Requested;
        internal HeadEditPreviewRequest Presented;
        internal DnaDocument? Draft;
        internal DnaDocument? DraftSource;
        internal HeadEditOperation[]? DraftOperations;
        internal float DraftProportion;
        internal DnaDocument? DeltaDraft;
        internal HeadStatisticalDraft? Statistics, DraftStatistics, TransientStatistics;
        internal CancellationTokenSource? Work;
    }

    internal void SetHeadEditPreview(HeadEditPreviewMode mode, bool before)
    {
        if (headEditor is not { PendingStatistics: null, ProportionPreview: null } editor || headDrag is not null || busy || closing || viewportFailed)
            return;
        var preview = HeadEditPreviewSessionFor(editor);
        var requested = new HeadEditPreviewRequest(mode, before);
        if (preview.Requested == requested)
            return;
        preview.Requested = requested;
        editor.PickPreview = null;
        headEditPanel.SetPreviewStatus("正在准备预览…");
        CancelHeadEditPreviewWork();
        RequestHeadPreview(editor);
    }

    private HeadEditPreviewSession HeadEditPreviewSessionFor(HeadEditor editor)
    {
        var preview = headEditPreview ??= new(editor);
        if (preview.Editor != editor)
            throw new InvalidOperationException("上次头部编辑预览尚未释放。");
        return preview;
    }

    private HeadEditPreviewRequest GetHeadEditPreviewRequest(HeadEditor editor) =>
        headEditPreview is { } preview && preview.Editor == editor ? preview.Requested : default;

    private bool CanManipulateHeadPreview(HeadEditor editor) =>
        !editor.State.GlobalDelta.HasValue && (headEditPreview is not { } preview || preview.Editor != editor ||
            (preview.Requested.CanEdit && preview.Presented.CanEdit));

    private void HeadEditPreviewPresented(HeadEditor editor, HeadEditPreviewRequest request)
    {
        if (headEditPreview is { } preview && preview.Editor == editor)
            preview.Presented = request;
    }

    private async Task<Scene> BuildHeadEditPreviewAsync(HeadEditor editor, HeadEditOperation[] operations,
        HeadEditState state, HeadEditPreviewRequest request, bool transientStatistics)
    {
        var preview = HeadEditPreviewSessionFor(editor);
        using var work = new CancellationTokenSource();
        var token = work.Token;
        preview.Work = work;
        try
        {
            if (!request.Before && state.GlobalDelta is { } delta)
                return await BuildGlobalDeltaPreviewAsync(editor, preview, request.Mode, delta, token);
            var input = editor.BaseFor(state.NeckAligned);
            var statistics = !request.Before && state.HasStatisticalShape
                ? await GetStatisticalDraftAsync(preview, state, transientStatistics, token) : null;
            if (request.Mode == HeadEditPreviewMode.Neutral)
            {
                if (statistics is not null && operations.Length == 0)
                    return HeadEditScene(editor, statistics.Neutral);
                return await Task.Run(() => HeadEditScene(editor, request.Before ? editor.Baseline :
                    HeadEditing.Preview(statistics?.Neutral ?? input.Neutral, operations, input.LockBelow, token,
                        state.Proportion, input.ProportionFrame)), token);
            }

            var original = editor.Original.Document;
            var character = wholeCharacter;
            var pose = request.Mode == HeadEditPreviewMode.Current && character is not null ? bodyPosePanel.Pose : default;
            var controls = request.Mode == HeadEditPreviewMode.Current ? dnaControls.Snapshot() :
                new FusionPreviewPose(request.Mode switch
                {
                    HeadEditPreviewMode.Blink => FitCheckPose.Blink,
                    HeadEditPreviewMode.Jaw => FitCheckPose.Jaw,
                    HeadEditPreviewMode.Smile => FitCheckPose.Smile,
                    _ => FitCheckPose.Neutral
                }, 0).Controls(original);

            var head = request.Before ? original : input.Document;
            if (!request.Before && (operations.Length != 0 || state.Proportion != 1 || statistics is not null))
            {
                if (preview.Draft is null || preview.DraftSource != input.Document ||
                    !operations.AsSpan().SequenceEqual(preview.DraftOperations) ||
                    state.Proportion != preview.DraftProportion || statistics != preview.DraftStatistics)
                {
                    var candidate = await Task.Run(() => CreateHeadEditPreviewDraft(input, character,
                        operations, state.Proportion, statistics, token), token);
                    if (token.IsCancellationRequested)
                    {
                        candidate.Dispose();
                        token.ThrowIfCancellationRequested();
                    }
                    preview.Draft?.Dispose();
                    preview.Draft = candidate;
                    preview.DraftSource = input.Document;
                    preview.DraftOperations = operations;
                    preview.DraftProportion = state.Proportion;
                    preview.DraftStatistics = statistics;
                }
                head = preview.Draft!;
            }

            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (pose != default && character is not null)
                {
                    var (face, body) = character.EvaluateWardrobePose(head, controls, pose, head.WardrobeAppearance, token);
                    return WholeCharacter.Assemble(face, body);
                }
                return HeadEditScene(editor, head.Evaluate(controls));
            }, token);
        }
        finally
        {
            preview.Work = null;
        }
    }

    private static Scene HeadEditScene(HeadEditor editor, Scene head) => editor.PreviewBody is { } body
        ? WholeCharacter.Assemble(head, body) : head;

    private async Task<Scene> BuildGlobalDeltaPreviewAsync(HeadEditor editor, HeadEditPreviewSession preview,
        HeadEditPreviewMode mode, float value, CancellationToken token)
    {
        var character = wholeCharacter;
        var fullFit = baselineDna;
        if (preview.DeltaDraft?.GlobalFitResidual?.Value != value)
        {
            string output = CreateFitScratch();
            DnaDocument? draft = null;
            bool adopted = false;
            try
            {
                draft = await Task.Run(() => editor.Original.Document.ApplyGlobalFitResidual(output, value, token,
                    fullFit: fullFit), token);
                await Task.Run(() => ValidateGlobalDelta(editor.Original, draft, character, token), token);
                token.ThrowIfCancellationRequested();
                preview.DeltaDraft?.Dispose();
                preview.DeltaDraft = draft;
                draft = null;
                adopted = true;
            }
            finally
            {
                if (draft is not null)
                    draft.Dispose();
                else if (!adopted)
                    DnaDocument.DeleteScratch(output);
            }
        }

        var head = preview.DeltaDraft!;
        var controls = mode == HeadEditPreviewMode.Current ? dnaControls.Snapshot() :
            new FusionPreviewPose(mode switch
            {
                HeadEditPreviewMode.Blink => FitCheckPose.Blink,
                HeadEditPreviewMode.Jaw => FitCheckPose.Jaw,
                HeadEditPreviewMode.Smile => FitCheckPose.Smile,
                _ => FitCheckPose.Neutral
            }, 0).Controls(head);
        var pose = mode == HeadEditPreviewMode.Current ? bodyPosePanel.Pose : default;
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            return character is null ? head.Evaluate(controls) : character.Evaluate(head, controls, pose).Preview;
        }, token);
    }

    private static void ValidateGlobalDelta(HeadEditBase input, DnaDocument candidate,
        WholeCharacter? character, CancellationToken token)
    {
        var neutral = candidate.Evaluate(candidate.NeutralControls());
        ValidateHeadBinding(input, candidate, neutral);
        if (character is not null && WholeCharacter.SeamGapMm(character.NeutralBody, neutral, token) > WholeCharacter.SeamToleranceMm)
            throw new InvalidDataException("该残差值超出了当前整人领口可兼容的范围。");
    }

    private static DnaDocument CreateHeadEditPreviewDraft(HeadEditBase input,
        WholeCharacter? character, HeadEditOperation[] operations, float proportion, HeadStatisticalDraft? statistics,
        CancellationToken token)
    {
        string scratch = CreateFitScratch();
        DnaDocument? candidate = null;
        try
        {
            if (statistics is not null)
            {
                candidate = WriteStatisticalSculptDraft(input, character, operations, statistics, scratch, token);
                if (operations.Length == 0)
                    ValidateStatisticalHead(input, candidate, statistics.Neutral, character, token);
            }
            else
            {
                candidate = input.Document.EditHead(scratch, operations, input.LockBelow, token, progress: null,
                    proportion, input.ProportionFrame, character?.Body);
                ValidateHeadEdit(input, candidate, character, operations, proportion, token);
            }
            return candidate;
        }
        catch
        {
            if (candidate is null)
                DnaDocument.DeleteScratch(scratch);
            else
                candidate.Dispose();
            throw;
        }
    }

    private void CancelHeadEditPreviewWork() => headEditPreview?.Work?.Cancel();

    private void ReleaseHeadEditPreview(HeadEditor editor)
    {
        editor.Alignment?.Document.Dispose();
        editor.Alignment = null;
        if (headEditPreview is not { } preview || preview.Editor != editor)
            return;
        preview.Draft?.Dispose();
        preview.DeltaDraft?.Dispose();
        preview.Statistics?.Dispose();
        preview.TransientStatistics?.Dispose();
        headEditPreview = null;
    }
}
