namespace HumanDuck;

internal sealed partial class MainForm
{
    internal Task LoadDnaPairAsync(string headPath, string bodyPath) => CanImport && markingAnchor is null
        ? operationTask = LoadDnaPairCoreAsync(headPath, bodyPath) : Task.CompletedTask;

    private async Task LoadDnaPairCoreAsync(string headPath, string bodyPath)
    {
        if (!CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备导入头身 DNA");
        PresetDocumentState? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            candidate = await Task.Run(() => PrepareDnaPair(headPath, bodyPath, current.Token, progressSink), current.Token);
            current.Token.ThrowIfCancellationRequested();

            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备整人预览";
            candidate = candidate with { Camera = Camera.Fit(candidate.Visible, ViewSize, viewportLens) };
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(candidate, previous))
                return;

            var character = candidate.Character!;
            candidate = null;
            RememberDocument();
            ClearPresetHistory();
            previous.Dispose();
            status.Text = $"已导入头身 DNA · 领口最大间隙 {character.BeforeMm:0.000} → {character.AfterMm:0.000} mm";
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = "已取消导入头身 DNA，当前人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"导入头身 DNA 失败 · {error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            uploading = false;
            EndOperation();
        }
    }

    private static PresetDocumentState PrepareDnaPair(string headPath, string bodyPath, CancellationToken token,
        IProgress<ImportProgress> progress, bool ownsHeadSource = false, string[]? protectedSources = null)
    {
        headPath = Path.GetFullPath(headPath);
        bodyPath = Path.GetFullPath(bodyPath);
        if (string.Equals(headPath, bodyPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择独立的头部 DNA 和身体 DNA。");
        string[] sources = protectedSources ?? [];

        DnaDocument? head = null, body = null;
        WholeCharacter? character = null;
        string? seamFile = null;
        try
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new(12, "读取头部 DNA 与绑定"));
            head = DnaDocument.Open(headPath, ownsSource: ownsHeadSource, protectedInputs: [bodyPath, .. sources]);
            var pose = head.NeutralControls();
            var face = head.Evaluate(pose);
            token.ThrowIfCancellationRequested();

            progress.Report(new(24, "读取身体 DNA 并检查领口"));
            body = DnaDocument.OpenBody(bodyPath, protectedInputs: [headPath, .. sources]);
            var neutralBody = body.Evaluate(body.NeutralControls());
            float gap = WholeCharacter.SeamGapMm(neutralBody, face, token);
            if (!float.IsFinite(gap))
                throw new InvalidDataException("头身领口间隙无效。");
            if (gap <= WholeCharacter.SeamToleranceMm)
            {
                character = new(body, neutralBody, bodyPath, gap, gap);
                body = null;
            }
            else
            {
                seamFile = CreateFitScratch();
                character = WholeCharacter.FitSeam(head, body, bodyPath, seamFile, token, progress, [headPath, bodyPath, .. sources]);
                seamFile = null;
            }

            var preview = character.Assemble(face);
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(headPath);
            var result = new PresetDocumentState(head, character, face, preview, Camera.Empty)
            {
                FacePose = pose,
                ShowWhole = true,
                Name = name,
                Title = $"Human鸭 — {name}",
                Info = Hint
            };
            head = null;
            character = null;
            return result;
        }
        finally
        {
            character?.Dispose();
            head?.Dispose();
            body?.Dispose();
            if (seamFile is not null)
                DnaDocument.DeleteScratch(seamFile);
        }
    }
}
