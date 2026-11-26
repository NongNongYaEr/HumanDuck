namespace HumanDuck;

internal sealed partial class MainForm
{
    private Task AlignHeadNeckAsync()
    {
        if (headEditor is not { } editor || wholeCharacter is not { } character || busy || closing ||
            viewportFailed || headDrag is not null || headLandmarkPress is not null || editor.State.NeckAligned ||
            editor.State.Statistics is not null || editor.State.GlobalDelta.HasValue)
            return Task.CompletedTask;
        if (editor.Alignment is not null)
        {
            ChangeHeadState(editor, editor.State with { NeckAligned = true });
            return Task.CompletedTask;
        }
        if (editor.AlignmentResult.HasValue)
        {
            DisplayHeadNeckAlignment(editor);
            return Task.CompletedTask;
        }
        return operationTask = PrepareHeadNeckAlignmentAsync(editor, character);
    }

    private async Task PrepareHeadNeckAlignmentAsync(HeadEditor editor, WholeCharacter character)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "检查八级头身领口", keepLiveUnreal: true);
        HeadEditBase? prepared = null;
        try
        {
            CancelHeadEditPreviewWork();
            if (headPreviewTask is { } previewing)
                await previewing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var (alignment, result) = await Task.Run(() =>
                ReadAlignedHead(editor.Original, character, current.Token, progressSink), current.Token);
            prepared = alignment;
            current.Token.ThrowIfCancellationRequested();
            editor.Alignment = prepared;
            editor.AlignmentResult = result;
            editor.AlignmentError = null;
            prepared = null;
            status.Text = alignment is null ? "八级领口已对齐" : "颈部对齐已预览 · 可撤销或应用";
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消颈部对齐";
        }
        catch (Exception error)
        {
            editor.AlignmentError = error.Message;
            status.Text = "颈部对齐未完成";
        }
        finally
        {
            prepared?.Document.Dispose();
            EndOperation();
            if (headEditor == editor && !closing && !viewportFailed)
            {
                if (editor.Alignment is not null)
                    ChangeHeadState(editor, editor.State with { NeckAligned = true });
                else
                {
                    RefreshHeadEditPanel();
                    RequestHeadPreview(editor);
                }
            }
        }
    }

    private static (HeadEditBase? Alignment, NeckAlignmentResult Result) ReadAlignedHead(HeadEditBase original,
        WholeCharacter character, CancellationToken token, IProgress<ImportProgress> progress)
    {
        string scratch = CreateFitScratch();
        DnaDocument? document = null;
        bool retained = false;
        try
        {
            var (aligned, result) = original.Document.AlignNeck(scratch, character.Body, token, progress);
            document = aligned;
            if (document is null)
                return (null, result);
            var neutral = document.Evaluate(document.NeutralControls());
            ValidateHeadBinding(original, document, neutral);
            if (WholeCharacter.SeamGapMm(character.NeutralBody, neutral, token) > WholeCharacter.SeamToleranceMm)
                throw new InvalidDataException("重读后的高精度领口未通过检查。");
            float lockBelow = HeadEditing.LockBelow(neutral, token);
            HeadProportionFrame? frame = original.ProportionFrame.HasValue ? document.ReadHeadProportionFrame(token) : null;
            var alignment = new HeadEditBase(document, neutral, lockBelow, frame);
            retained = true;
            document = null;
            return (alignment, result);
        }
        finally
        {
            if (document is not null)
                document.Dispose();
            else if (!retained)
                DnaDocument.DeleteScratch(scratch);
        }
    }

    private void DisplayHeadNeckAlignment(HeadEditor editor)
    {
        bool hasBody = wholeCharacter is not null;
        bool statistics = editor.State.Statistics is not null;
        string message = !hasBody ? "装配身体后可对齐领口。" :
            editor.State.Statistics is { Length: > 0 } ? "应用或重置统计形变后可对齐领口。" :
            statistics ? "切回局部形变后可对齐领口。" : editor.AlignmentError ?? "";
        if (editor.AlignmentResult is { } result)
        {
            message = result.ChangedLods == 0 ? $"八级领口已对齐 · 最大间隙 {result.AfterMm:0.000} mm" :
                editor.State.NeckAligned ? $"八级最大间隙 {result.BeforeMm:0.000} → {result.AfterMm:0.000} mm · 修正 {result.ChangedLods} 级" :
                $"对齐已撤回 · 最大间隙 {result.BeforeMm:0.000} mm";
        }
        headEditPanel.DisplayNeckAlignment(hasBody && !editor.State.NeckAligned && !statistics, message);
    }
}
