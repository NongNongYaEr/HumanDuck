namespace HumanDuck;

internal sealed partial class MainForm
{
    internal Task LoadUnrealIdentityAsync(string asset, string editor, string? body, string? donor,
        IdentityFitOptions options = default) => CanImport && markingAnchor is null
        ? operationTask = LoadUnrealIdentityCoreAsync(asset, editor, body, donor, options) : Task.CompletedTask;

    private async Task LoadUnrealIdentityCoreAsync(string asset, string editor, string? body, string? donor, IdentityFitOptions options)
    {
        if (!CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "在隔离的 UE 命令行工作区读取 Identity");
        string? scratch = null;
        PresetDocumentState? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            scratch = CreateFitScratch();
            progress.Style = ProgressBarStyle.Marquee;
            var exported = await UnrealIdentityImport.ExportHeadAsync(asset, editor, donor, body, scratch, current.Token, options);
            progress.Style = ProgressBarStyle.Continuous;
            current.Token.ThrowIfCancellationRequested();
            string headPath = scratch;
            string[] protectedSources = donor is null ? [asset] : [asset, donor];
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            candidate = await Task.Run(() => body is null ? PrepareOwnedHead(headPath, protectedSources, current.Token) :
                PrepareDnaPair(headPath, body, current.Token, progressSink, ownsHeadSource: true, protectedSources: protectedSources), current.Token);
            candidate.Head!.GlobalFitResidual = exported.Residual;
            scratch = null;
            current.Token.ThrowIfCancellationRequested();

            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备 Identity 预览";
            string name = Path.GetFileNameWithoutExtension(asset);
            candidate = candidate with { Name = name, Title = $"Human鸭 — {name}",
                Camera = Camera.Fit(candidate.Visible, ViewSize, viewportLens) };
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(candidate, previous))
                return;
            var character = candidate.Character;
            candidate = null;
            RememberDocument();
            ClearPresetHistory();
            previous.Dispose();
            string result = exported.Kind == IdentityHeadImportKind.ConformedDonor ? "已用模板拟合 UE Identity" : "已导入 UE Identity";
            status.Text = character is null ? $"{result} 头部 · {name}" :
                $"{result} 并装配整人 · 领口 {character.AfterMm:0.000} mm";
            if (exported.Kind == IdentityHeadImportKind.ConformedDonor)
            {
                string scale = options.UseMetricScale ? "原始厘米尺度" : "标准头部尺度";
                status.Text += $" · {scale}";
            }
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = "已取消导入 Identity，当前人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"导入 Identity 失败 · {error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
            progress.Style = ProgressBarStyle.Continuous;
            uploading = false;
            EndOperation();
        }
    }

    private static PresetDocumentState PrepareOwnedHead(string headPath, string[] protectedSources, CancellationToken token)
    {
        var head = DnaDocument.Open(headPath, ownsSource: true, protectedInputs: protectedSources);
        try
        {
            var pose = head.NeutralControls();
            var face = head.Evaluate(pose);
            token.ThrowIfCancellationRequested();
            return new(head, null, face, face, Camera.Empty) { FacePose = pose, Info = Hint };
        }
        catch
        {
            head.Dispose();
            throw;
        }
    }
}
