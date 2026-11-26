namespace HumanDuck;

internal sealed partial class MainForm
{
    internal Task LoadTemplateMeshAsync(string objPath, string bindingPath, string donorPath) =>
        CanImport && markingAnchor is null
            ? operationTask = LoadTemplateMeshCoreAsync(objPath, bindingPath, donorPath)
            : Task.CompletedTask;

    private async Task LoadTemplateMeshCoreAsync(string objPath, string bindingPath, string donorPath)
    {
        if (!CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备替换同拓扑头部");
        PresetDocumentState? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            candidate = await Task.Run(() => PrepareTemplateMesh(objPath, bindingPath, donorPath,
                current.Token, progressSink), current.Token);
            current.Token.ThrowIfCancellationRequested();

            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备头部预览";
            candidate = candidate with { Camera = Camera.Fit(candidate.Visible, ViewSize, viewportLens) };
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(candidate, previous))
                return;

            candidate = null;
            savedDocument = null;
            ClearPresetHistory();
            previous.Dispose();
            status.Text = "已替换同拓扑头部 · LOD0 DNA 已回读";
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = "已取消替换同拓扑头部，当前人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"替换同拓扑头部失败 · {error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            uploading = false;
            EndOperation();
            if (characterImportOpen && !closing && !viewportFailed)
                characterImportPanel.SetStatus(status.Text ?? "模板导入已结束。");
        }
    }

    private static PresetDocumentState PrepareTemplateMesh(string objPath, string bindingPath, string donorPath,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        objPath = Path.GetFullPath(objPath);
        bindingPath = Path.GetFullPath(bindingPath);
        donorPath = Path.GetFullPath(donorPath);
        token.ThrowIfCancellationRequested();

        progress.Report(new(5, "读取完整头部模板 DNA"));
        using var donor = DnaDocument.Open(donorPath);
        string? scratch = CreateFitScratch();
        DnaDocument? head = null;
        try
        {
            donor.FitHead(objPath, bindingPath, scratch, token, progress);
            token.ThrowIfCancellationRequested();
            head = DnaDocument.Open(scratch, ownsSource: true, protectedInputs: [objPath, bindingPath, donorPath]);
            scratch = null;
            var pose = head.NeutralControls();
            var preview = head.Evaluate(pose);
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(objPath);
            var result = new PresetDocumentState(head, null, preview, preview, Camera.Empty)
            {
                FacePose = pose,
                Name = name,
                Title = $"Human鸭 — {name}",
                Info = preview.Warnings.Length == 0 ? Hint : string.Join(" ", preview.Warnings)
            };
            head = null;
            return result;
        }
        finally
        {
            head?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
        }
    }
}
