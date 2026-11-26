using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    internal Task LoadDnaMeshFitAsync(string source, string template, string? body) => CanImport && markingAnchor is null
        ? operationTask = LoadDnaMeshFitCoreAsync(source, template, body) : Task.CompletedTask;

    private async Task LoadDnaMeshFitCoreAsync(string source, string template, string? body)
    {
        if (!CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取 DNA 中性头部网格");
        PresetDocumentState? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progress = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var prepared = await Task.Run(() => PrepareDnaMeshFit(source, template, body, current.Token, progress), current.Token);
            candidate = prepared.Document;
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            this.progress.Value = 96;
            status.Text = "准备拟合结果";
            string name = Path.GetFileNameWithoutExtension(source) + " · 网格拟合";
            candidate = candidate with { Name = name, Title = $"Human鸭 — {name}",
                Camera = Camera.Fit(candidate.Visible, ViewSize, viewportLens) };
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(candidate, previous))
                return;
            bool whole = candidate.Character is not null;
            candidate = null;
            savedDocument = null;
            ClearPresetHistory();
            previous.Dispose();
            status.Text = $"已拟合 DNA {(whole ? "并装配整人" : "头部")} · 表面 RMS {prepared.Stats.BeforeRmsMm:0.00} → {prepared.Stats.AfterRmsMm:0.00} mm";
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = "已取消 DNA 网格拟合，当前人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"DNA 网格拟合失败 · {error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            uploading = false;
            EndOperation();
        }
    }

    private static (PresetDocumentState Document, GlbFitStats Stats) PrepareDnaMeshFit(string source, string template,
        string? body, CancellationToken token, IProgress<ImportProgress> progress)
    {
        string[] protectedInputs = [Path.GetFullPath(source), Path.GetFullPath(template)];
        using var input = DnaDocument.Open(protectedInputs[0]);
        using var donor = DnaDocument.Open(protectedInputs[1]);
        var geometry = input.Evaluate(input.NeutralControls());
        string? output = CreateFitScratch();
        try
        {
            var stats = donor.FitHeadSurface(geometry, output, token, out _,
                body is null ? progress : new MappedImportProgress(progress, 0, 62));
            var document = body is null ? PrepareOwnedHead(output, protectedInputs, token) :
                PrepareDnaPair(output, body, token, new MappedImportProgress(progress, 62, 93),
                    ownsHeadSource: true, protectedSources: protectedInputs);
            output = null;
            return (document, stats);
        }
        finally
        {
            if (output is not null)
                DnaDocument.DeleteScratch(output);
        }
    }

    internal Task LoadDnaBodyFitAsync(string source, string template, string? headPath) =>
        CanImport && markingAnchor is null && (headPath is not null || dna is not null)
            ? operationTask = LoadDnaBodyFitCoreAsync(source, template, headPath) : Task.CompletedTask;

    private async Task LoadDnaBodyFitCoreAsync(string source, string template, string? headPath)
    {
        var currentHead = headPath is null ? dna : null;
        if (currentHead is null && !CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "读取源身体和模板 DNA");
        PresetDocumentState? candidate = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var controls = currentHead is null ? null : dnaControls.Snapshot();
            var pose = currentHead is null ? default : bodyPosePanel.Pose;
            bool editedPose = currentHead is not null && poseDirty;
            var progress = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var prepared = await Task.Run(() => PrepareDnaBodyFit(source, template, headPath, currentHead, controls, pose,
                current.Token, progress), current.Token);
            candidate = prepared.Document;
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            this.progress.Value = 96;
            status.Text = "提交拟合后的整人预览";
            string name = Path.GetFileNameWithoutExtension(source) + " · 身体比例拟合";
            candidate = candidate with { Name = name, Title = $"Human鸭 — {name}", PoseDirty = editedPose,
                Camera = Camera.Fit(candidate.Visible, ViewSize, viewportLens),
                ViewportLook = currentHead is null ? ViewportLight.CreatorDefault : ViewportLightForDocument,
                ViewportDisplay = currentHead is null ? default : viewportDisplaySettings,
                CameraBookmarks = currentHead is null ? null : viewportBookmarks.ToArray() };
            var previous = CapturePresetDocument();
            if (!await ShowAndAdoptPresetDocumentAsync(candidate, previous))
                return;
            float gap = candidate.Character!.AfterMm;
            candidate = null;
            if (currentHead is null)
                savedDocument = null;
            ClearPresetHistory();
            previous.Dispose();
            status.Text = $"已拟合身体比例 · 肩宽 {prepared.Before.ShoulderMm:0.0} → {prepared.After.ShoulderMm:0.0} mm · 领口 {gap:0.000} mm";
        }
        catch (OperationCanceledException)
        {
            if (!closing && !viewportFailed)
                status.Text = "已取消身体 DNA 拟合，当前人物保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
                status.Text = $"身体 DNA 拟合失败 · {error.Message}";
        }
        finally
        {
            candidate?.Dispose();
            uploading = false;
            EndOperation();
        }
    }

    private static (PresetDocumentState Document, BodyDimensions Before, BodyDimensions After) PrepareDnaBodyFit(string source,
        string template, string? headPath, DnaDocument? currentHead, float[]? controls, BodyPose pose,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        source = Path.GetFullPath(source);
        template = Path.GetFullPath(template);
        if (string.Equals(source, template, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择独立的源身体 DNA 和身体模板 DNA。");
        string assemblyHead = headPath is not null ? Path.GetFullPath(headPath) : currentHead!.Source;
        string[] protectedInputs = [source, template, assemblyHead];
        using var input = DnaDocument.OpenBody(source);
        using var donor = DnaDocument.OpenBody(template);
        var sourceBody = input.Evaluate(input.NeutralControls());
        var referenceBody = donor.Evaluate(donor.NeutralControls());
        if (input.Metadata.VertexCount != donor.Metadata.VertexCount || input.Metadata.JointCount != donor.Metadata.JointCount ||
            input.Metadata.LodCount != donor.Metadata.LodCount || !sourceBody.Indices.AsSpan().SequenceEqual(referenceBody.Indices))
            throw new InvalidDataException("源身体与绑定模板的拓扑或绑定规格不相容。");

        DnaDocument? head = null;
        WholeCharacter? character = null;
        string? copiedHead = null, scaled = null, matched = null;
        try
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new(16, "读取装配头部并测量中性身体"));
            head = currentHead is null ? DnaDocument.Open(assemblyHead, protectedInputs: protectedInputs) :
                currentHead.CopyHead(copiedHead = CreateFitScratch(), token);
            var neutralHead = head.EvaluateWardrobe(head.NeutralControls(), null, token);
            var reference = BodyProfile.Measure(WholeCharacter.Assemble(neutralHead, referenceBody), token);
            var sourceHead = WholeCharacterFit.Translate(neutralHead, new Vector3(0, sourceBody.Maximum.Y - referenceBody.Maximum.Y, 0), token);
            var target = BodyProfile.Measure(WholeCharacter.Assemble(sourceHead, sourceBody), token);
            target = target.Translate(new Vector3(reference.CenterX - target.CenterX, reference.Neck - target.Neck,
                reference.CenterZ - target.CenterZ));
            progress.Report(new(30, "拟合肩宽、躯干和四肢长度"));
            scaled = CreateFitScratch();
            donor.FitBodyProportions(scaled, reference, target, token, new MappedImportProgress(progress, 30, 70));
            using var shaped = DnaDocument.OpenBody(scaled);
            matched = CreateFitScratch();
            character = WholeCharacter.FitSeam(head, shaped, template, matched, token,
                new MappedImportProgress(progress, 70, 93), protectedInputs);
            var final = BodyProfile.Measure(WholeCharacter.Assemble(neutralHead, character.NeutralBody), token);
            controls ??= head.NeutralControls();
            var (face, preview) = character.Evaluate(head, controls, pose);
            token.ThrowIfCancellationRequested();
            var result = new PresetDocumentState(head, character, face, preview, Camera.Empty)
            {
                FacePose = controls, BodyPose = pose, ShowWhole = true, Info = Hint
            };
            head = null;
            character = null;
            copiedHead = matched = null;
            return (result, reference.Dimensions, final.Dimensions);
        }
        finally
        {
            character?.Dispose();
            head?.Dispose();
            foreach (string? file in new[] { copiedHead, scaled, matched })
                if (file is not null)
                    DnaDocument.DeleteScratch(file);
        }
    }

}
