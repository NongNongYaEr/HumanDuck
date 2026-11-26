namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem openWholeGlb = new("打开整身 GLB…");
    private readonly ToolStripMenuItem fitWholeGlb = new("拟合整身 GLB…");
    private readonly ToolStripMenuItem attachBody = new("装配身体 DNA…");
    private readonly ToolStripMenuItem toggleCharacter = new("显示整人");
    private readonly ToolStripMenuItem exportBody = new("另存身体 DNA…");
    private readonly ToolStripMenuItem exportUnreal = new("导出 UE 角色包…");
    private readonly ToolStripMenuItem sendUnreal = new("发送到 UE");
    private readonly ToolStripMenuItem configureUnreal = new("设置 UE 项目…");
    private readonly ToolStripMenuItem originalCharacter = new("对照原始整身");
    private readonly TabPage wholeFitTab = new("拟合对照");
    private readonly TabPage bodyPoseTab = new("身体动作");
    private readonly BodyPosePanel bodyPosePanel = new() { Name = "bodyPose" };
    private readonly ListView wholeMeasures = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    private WholeCharacter? wholeCharacter;
    private bool showWholeCharacter, showOriginalCharacter;

    internal WholeCharacter? CurrentWholeCharacter => wholeCharacter;
    internal bool WholeCharacterVisible => showWholeCharacter;
    private bool ImportedHeadWithBody => wholeCharacter is { MatchedToImportedHead: true } ||
        wholeCharacter is { Review: null, Fusion: null } && fitComparison?.FaceTracking?.CreatorCustomHead == true;

    private void WireWholeCharacterMenu()
    {
        bodyPoseTab.Controls.Add(bodyPosePanel);
        bodyPosePanel.PoseChanged += RequestPose;
        wholeFitTab.Controls.Add(wholeMeasures);
        StudioStyle.List(wholeMeasures);
        wholeFitTab.Controls.Add(new Label { Dock = DockStyle.Top, Height = 40, Padding = new Padding(5),
            Text = "A 姿势轮廓估算 · 臂长为正面投影，腿长为跨下到地面。" });
        wholeMeasures.Columns.Add("尺寸（mm）", 115);
        wholeMeasures.Columns.Add("原模型", 76);
        wholeMeasures.Columns.Add("拟合后", 76);
        wholeMeasures.Columns.Add("差值", 72);
        StudioStyle.FitFirstColumn(wholeMeasures, 74);
        openWholeGlb.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "预览原始整身 GLB", Filter = "glTF 二进制模型 (*.glb)|*.glb",
                CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = LoadModelAsync(dialog.FileName);
        };
        fitWholeGlb.Click += (_, _) =>
        {
            using var source = new OpenFileDialog { Title = "选择中性 A 姿势的静态整身 GLB",
                Filter = "glTF 二进制模型 (*.glb)|*.glb", CheckFileExists = true };
            if (source.ShowDialog(this) != DialogResult.OK ||
                ((fitTemplate is null || !File.Exists(fitTemplate)) && !SelectFitTemplate()))
                return;
            using var body = new OpenFileDialog { Title = "选择相容的独立 MetaHuman 身体 DNA",
                Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true };
            if (body.ShowDialog(this) == DialogResult.OK)
                _ = FitWholeGlbAsync(source.FileName, fitTemplate!, body.FileName);
        };
        attachBody.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "选择相容的独立 MetaHuman 身体 DNA",
                Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = AttachBodyAsync(dialog.FileName);
        };
        toggleCharacter.Click += (_, _) => _ = SetWholeCharacterVisibleAsync(!showWholeCharacter);
        originalCharacter.Click += (_, _) => _ = ShowOriginalCharacterAsync(!showOriginalCharacter);
        exportBody.Click += (_, _) =>
        {
            using var dialog = new SaveFileDialog { Filter = "MetaHuman DNA (*.dna)|*.dna", DefaultExt = "dna",
                FileName = $"{displayedName ?? "角色"}-body.dna", AddExtension = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = SaveBodyDnaAsync(dialog.FileName);
        };
        exportUnreal.Click += (_, _) =>
        {
            using var dialog = new SaveFileDialog { Filter = "Human鸭 UE 角色包 (*.hdue)|*.hdue", DefaultExt = "hdue",
                FileName = displayedName ?? "HumanDuckCharacter", AddExtension = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = SaveUnrealCharacterAsync(dialog.FileName);
        };
        configureUnreal.Click += (_, _) => SelectUnrealTarget();
        sendUnreal.Click += (_, _) =>
        {
            unrealTarget ??= UnrealCharacterTransfer.ReadTarget();
            if (unrealTarget is not { IsAvailable: true } && !SelectUnrealTarget())
                return;
            _ = SendUnrealCharacterAsync(unrealTarget!, characterAssemblyPanel.Profile);
        };
    }

    internal Task AttachBodyAsync(string path) => CanImport && markingAnchor is null && dna is { } head
        ? operationTask = ChangeCharacterAsync(head, path, show: true) : Task.CompletedTask;

    internal Task SetWholeCharacterVisibleAsync(bool show, Camera? cameraOverride = null) => CanImport && markingAnchor is null &&
        showWholeCharacter != show && wholeCharacter is not null && dna is { } head
        ? operationTask = ChangeCharacterAsync(head, template: null, show, cameraOverride: cameraOverride) : Task.CompletedTask;

    internal Task SaveBodyDnaAsync(string path) => CanImport && markingAnchor is null && wholeCharacter is { } character
        ? operationTask = ExportAsync(character.Body, path) : Task.CompletedTask;

    internal Task SaveUnrealCharacterAsync(string path) => CanImport && markingAnchor is null &&
        wholeCharacter is { } character && dna is { } head
        ? operationTask = WriteUnrealCharacterAsync(path, head, character.Body, useNativeFacialGrooms) : Task.CompletedTask;

    private async Task WriteUnrealCharacterAsync(string path, DnaDocument head, DnaDocument body, bool nativeFacialGrooms)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备导出 UE 角色包", keepLiveUnreal: true);
        try
        {
            var name = displayedName ?? "HumanDuckCharacter";
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            await Task.Run(() => UnrealCharacterPackage.Write(path, name, head, body,
                CreateFitScratch, current.Token, progressSink, head.Appearance, head.SurfaceAppearance, nativeFacialGrooms), current.Token);
            status.Text = $"已导出 UE 角色包 {Path.GetFileName(path)}";
        }
        catch (OperationCanceledException) { status.Text = "已取消导出 UE 角色包"; }
        catch (Exception error)
        {
            status.Text = "UE 角色包导出失败";
            if (!closing)
                ShowError(error.Message, "导出 UE 角色包", error);
        }
        finally { EndOperation(); }
    }

    internal Task FitWholeGlbAsync(string path, string headTemplate, string bodyTemplate, string? bodySource = null, bool bodyOnly = false) =>
        CanImport && markingAnchor is null
            ? operationTask = FitWholeAsync(path, headTemplate, bodyTemplate, bodySource, bodyOnly) : Task.CompletedTask;

    internal Task ShowOriginalCharacterAsync(bool original) => CanImport && markingAnchor is null &&
        wholeCharacter?.Review is not null && dna is { } head && showOriginalCharacter != original
        ? operationTask = ChangeCharacterAsync(head, null, show: true, original: original) : Task.CompletedTask;

    private async Task FitWholeAsync(string path, string headTemplate, string bodyTemplate, string? bodySource, bool bodyOnly)
    {
        if (!CanReplaceDocument())
            return;
        using var current = new CancellationTokenSource();
        BeginOperation(current, bodyOnly ? "准备离线身体拟合" :
            bodySource is null ? "准备离线整身拟合" : "准备离线头身分件拟合");
        DnaDocument? head = null;
        WholeCharacter? character = null;
        FitComparison? pendingFit = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            Scene face;
            (head, face, character, pendingFit) = await Task.Run<(DnaDocument, Scene, WholeCharacter, FitComparison?)>(() =>
            {
                if (!bodyOnly)
                    return bodySource is null
                        ? WholeCharacterFit.Run(path, headTemplate, bodyTemplate, CreateFitScratch, current.Token, progressSink)
                        : WholeCharacterFit.RunSplit(path, bodySource, headTemplate, bodyTemplate, CreateFitScratch, current.Token, progressSink);
                using var donor = DnaDocument.Open(headTemplate);
                var fitted = WholeCharacterFit.RunBodyOnly(path, donor, bodyTemplate, CreateFitScratch, current.Token, progressSink,
                    WholeCharacterFit.LocalBodyBlendMask());
                return (fitted.Head, fitted.Neutral, fitted.Character, null);
            }, current.Token);
            var visible = await Task.Run(() => character.Assemble(face), current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备整人预览";
            var size = ViewSize;
            var nextCamera = Camera.Fit(visible, size, viewportLens, mirrorX: pendingFit is null);
            await worker!.ShowAsync(visible, size, nextCamera);
            if (closing)
                return;

            ResetWholeCharacter();
            fitComparison?.DeleteSource();
            ResetAnchorSession();
            tabs.TabPages.Remove(fitReviewTab);
            fitComparison = pendingFit;
            pendingFit = null;
            if (fitComparison is { } comparison)
                fitReviewPanel.Bind(comparison);
            BindFace(head);
            head = null;
            wholeCharacter = character;
            character = null;
            scene = face;
            camera = nextCamera;
            RestoreViewportLook(ViewportLight.CreatorDefault);
            RestoreViewportBookmarks();
            showWholeCharacter = true;
            poseDirty = false;
            reviewViewRequested = reviewViewDisplayed = FitReviewView.Baseline;
            fitReviewPanel.ShowView(reviewViewDisplayed);
            UpdateAnchorPanel();
            savedDocument = null;
            displayedName = Path.GetFileNameWithoutExtension(path) + "-整人";
            Text = bodySource is null ? $"Human鸭 — {Path.GetFileName(path)}"
                : $"Human鸭 — {Path.GetFileName(path)} + {Path.GetFileName(bodySource)}";
            ShowParts(visible);
            BindWholeMeasures(wholeCharacter.Review!);
            string fitLabel = bodyOnly ? "已用头部模板拟合身体" : wholeCharacter.Review!.Reference.HeadRecognition;
            status.Text = $"{fitLabel} · 领口最大间隙 {wholeCharacter.AfterMm:0.000} mm" +
                (fitComparison?.OcclusionSummary is { } occlusion ? $" · {occlusion}" : "");
            info.Text = Hint;
            RequestAutomaticLumenPreview();
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "整身拟合已取消，原角色预览保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                string failure = bodyOnly ? "仅身体拟合失败" : "整身拟合失败";
                status.Text = characterImportOpen ? $"{failure} · {error.Message}" : $"{failure}，原角色预览保留";
                if (!characterImportOpen)
                    ShowError(error.Message, "整身拟合", error);
            }
        }
        finally
        {
            character?.Dispose();
            head?.Dispose();
            pendingFit?.DeleteSource();
            uploading = false;
            EndOperation();
        }
    }

    private async Task ChangeCharacterAsync(DnaDocument head, string? template, bool show, bool original = false,
        Camera? cameraOverride = null, bool startAutomaticLumen = true)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, template is null ? "切换角色预览" : "准备离线装配头身");
        WholeCharacter? candidate = null;
        string? scratch = null;
        try
        {
            if (poseTask is { } posing)
                await posing;
            var controls = dnaControls.Snapshot();
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            if (template is not null)
            {
                scratch = CreateFitScratch();
                candidate = await Task.Run(() => WholeCharacter.Fit(head, template, scratch, current.Token, progressSink), current.Token);
                scratch = null;
            }
            var character = candidate ?? wholeCharacter!;
            var bodyPose = candidate is null ? bodyPosePanel.Pose : default;
            var (face, preview) = await Task.Run(() =>
            {
                if (show && !original)
                    return character.Evaluate(head, controls, bodyPose);
                var posed = head.Evaluate(controls);
                return (posed, original ? character.Review!.Original : posed);
            }, current.Token);
            current.Token.ThrowIfCancellationRequested();
            uploading = true;
            cancel.Enabled = focus.Enabled = false;
            progress.Value = 96;
            status.Text = "准备角色预览";
            var size = ViewSize;
            var nextCamera = cameraOverride ?? (template is null && show && showWholeCharacter ? camera : Camera.Fit(preview, size, viewportLens, mirrorX: camera.MirrorX));
            await worker!.ShowAsync(preview, size, nextCamera);
            if (closing)
                return;

            if (candidate is not null)
            {
                wholeCharacter?.Dispose();
                wholeCharacter = candidate;
                candidate = null;
                bodyPosePanel.SetPose(default, notify: false);
                tabs.TabPages.Remove(wholeFitTab);
            }
            showWholeCharacter = show;
            showOriginalCharacter = original;
            scene = face;
            camera = nextCamera;
            poseDirty = false;
            reviewViewRequested = reviewViewDisplayed = LatestFitView;
            fitReviewPanel.ShowView(reviewViewDisplayed);
            ShowParts(preview);
            if (show && tabs.SelectedTab == fitReviewTab)
                tabs.SelectedIndex = 0;
            if (!show && fitComparison is not null)
            {
                if (!tabs.TabPages.Contains(fitReviewTab))
                    tabs.TabPages.Insert(1, fitReviewTab);
                tabs.SelectedTab = fitReviewTab;
                UpdateAnchorPanel();
            }
            status.Text = original ? character.Review!.Reference switch
            {
                { BodyOnly: not null } => "原始身体 GLB · 同机位对照",
                { Split: not null } => "原始头身 GLB · 同机位对照",
                _ => "原始整身 GLB · 同机位对照"
            } : show ? $"整人预览 · 最大领口间隙 {character.BeforeMm:0.00} → {character.AfterMm:0.00} mm"
                : "头部预览 · 可切回整人";
            info.Text = Hint;
            if (startAutomaticLumen && show && !original)
                RequestAutomaticLumenPreview();
        }
        catch (OperationCanceledException)
        {
            if (!viewportFailed)
                status.Text = "已取消，原角色预览保留";
        }
        catch (Exception error)
        {
            if (!closing && !viewportFailed)
            {
                status.Text = "头身装配失败，原角色预览保留";
                ShowError(error.Message, "整人装配", error);
            }
        }
        finally
        {
            candidate?.Dispose();
            if (scratch is not null)
                DnaDocument.DeleteScratch(scratch);
            uploading = false;
            EndOperation();
        }
    }

    private void ResetWholeCharacter()
    {
        activeFitProject = null;
        projectSculpt = null;
        wholeCharacter?.Dispose();
        wholeCharacter = null;
        currentLibraryCharacter = null;
        savedLibrarySculpt = null;
        libraryLumenSource = null;
        showWholeCharacter = showOriginalCharacter = false;
        bodyPosePanel.SetPose(default, notify: false);
        tabs.TabPages.Remove(wholeFitTab);
    }

    private void UpdateBodyPoseTab()
    {
        if (wholeCharacter is not null && showWholeCharacter)
        {
            if (!tabs.TabPages.Contains(bodyPoseTab))
                tabs.TabPages.Add(bodyPoseTab);
            bodyPosePanel.Enabled = CanImport;
        }
        else
            tabs.TabPages.Remove(bodyPoseTab);
    }

    private void UpdateCharacterProgress(CancellationTokenSource operation, ImportProgress value)
    {
        if (cancellation == operation && !closing && !uploading)
        {
            progress.Value = value.Percent;
            status.Text = value.Stage;
        }
    }

    private void BindWholeMeasures(WholeFitReview review, bool select = true)
    {
        wholeMeasures.Items.Clear();
        var a = review.Reference.Source;
        var b = review.Reference.Fitted;
        foreach (var (label, source, fitted) in new[] { ("肩宽", a.ShoulderMm, b.ShoulderMm),
            ("躯干长度", a.TorsoMm, b.TorsoMm), ("画面左臂", a.LeftArmMm, b.LeftArmMm),
            ("画面右臂", a.RightArmMm, b.RightArmMm), ("腿长", a.LegMm, b.LegMm) })
            wholeMeasures.Items.Add(new ListViewItem([label, $"{source:0.0}", $"{fitted:0.0}", $"{fitted-source:+0.0;-0.0;0.0}"]));
        if (!tabs.TabPages.Contains(wholeFitTab))
            tabs.TabPages.Insert(1, wholeFitTab);
        if (select)
            tabs.SelectedTab = wholeFitTab;
    }
}
