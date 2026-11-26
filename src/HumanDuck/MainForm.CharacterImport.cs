namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly CharacterImportPanel characterImportPanel = new();
    private readonly ToolStripMenuItem characterImportMenu = new("打开导入工作区") { Name = "openCharacterImport" };
    private bool characterImportOpen, importFitInspection;
    private (Camera Camera, bool Original)? wholeViewBeforeInspection;
    private ImportComparisonPreview? importOverlay;
    private int importOverlayVersion;

    private bool ImportShowsWholeReview => wholeCharacter?.Review is not null && (showWholeCharacter || fitComparison is null);
    private Scene? ImportOverlaySource => ImportShowsWholeReview ? wholeCharacter?.Review?.Original :
        !showWholeCharacter || ImportedHeadWithBody ? fitComparison?.Source : null;

    private void WireCharacterImport()
    {
        WireBodyStage();
        WireFaceTracking();
        characterImportMenu.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Import);
        characterImportPanel.ApplyRequested += request => _ = RunCharacterImportAsync(request);
        characterImportPanel.CompareRequested += original => _ = CompareImportedCharacterAsync(original);
        characterImportPanel.OverlayRequested += () => _ = OpenImportOverlayAsync();
        characterImportPanel.OverlayStyleChanged += style =>
        {
            if (importOverlay is { } active)
                _ = SetImportOverlayAsync(active with { Style = style });
        };
        characterImportPanel.InspectFitRequested += () => _ = OpenImportFitInspectionAsync();
        characterImportPanel.CloseInspectionRequested += () => _ = CloseImportFitInspectionAsync();
    }

    private Task OpenCharacterImportAsync()
    {
        characterImportOpen = true;
        characterImportPanel.SetBoundHeadAvailable(dna is not null);
        fitTemplate = ResolveFitTemplate(fitTemplate);
        characterImportPanel.SuggestTemplate(fitTemplate);
        characterImportPanel.SuggestIdentityEditor(UnrealIdentityImport.FindLocalEditor(
            unrealTarget?.Editor ?? UnrealCharacterTransfer.ReadTarget()?.Editor));
        UpdateCharacterWorkspace();
        return Task.CompletedTask;
    }

    internal async Task CompareImportedCharacterAsync(bool original)
    {
        if (!characterImportOpen || !CanImport || importFitInspection)
            return;
        if (importOverlay is not null)
            await SetImportOverlayAsync(null);
        if (ImportShowsWholeReview)
        {
            if (!original && !showWholeCharacter)
                await SetWholeCharacterVisibleAsync(true);
            else
                await ShowOriginalCharacterAsync(original);
        }
        else
        {
            if (ImportedHeadWithBody)
                await SetWholeCharacterVisibleAsync(!original, cameraOverride: camera);
            ShowFitSource(original);
            if (poseTask is { } preview)
                await preview;
        }
        if (characterImportOpen && !closing)
        {
            RefreshImportComparisonControls();
            characterImportPanel.SetStatus(status.Text ?? "");
        }
    }

    private async Task OpenImportOverlayAsync()
    {
        if (RequireUnrealViewport)
            return;
        if (!characterImportOpen || !CanImport || importFitInspection || ImportOverlaySource is null)
            return;
        if (ImportShowsWholeReview && !showWholeCharacter)
            await SetWholeCharacterVisibleAsync(true);
        else if (showOriginalCharacter)
            await ShowOriginalCharacterAsync(false);
        else if (!showWholeCharacter && reviewViewRequested == FitReviewView.Source)
        {
            ShowFitSource(false);
            if (poseTask is { } preview)
                await preview;
        }
        if (characterImportOpen && CanImport && !importFitInspection && !showOriginalCharacter &&
            (showWholeCharacter || reviewViewDisplayed == LatestFitView) && ImportOverlaySource is { } source)
            await SetImportOverlayAsync(new(source, characterImportPanel.OverlayStyle));
        else
            RefreshImportComparisonControls();
    }

    private async Task SetImportOverlayAsync(ImportComparisonPreview? comparison)
    {
        if (worker is not { } view || importOverlay == comparison)
            return;
        int version = ++importOverlayVersion;
        importOverlay = comparison;
        RefreshImportComparisonControls();
        try
        {
            await view.SetImportComparisonAsync(comparison);
            if (!closing && version == importOverlayVersion && comparison is not null)
                characterImportPanel.SetStatus("原始网格与拟合结果 · 同机位叠加");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is InvalidOperationException or EntryPointNotFoundException)
        {
            if (!closing && version == importOverlayVersion)
            {
                importOverlay = null;
                RefreshImportComparisonControls();
                characterImportPanel.SetStatus($"无法叠加预览，已显示拟合结果。{error.Message}");
            }
        }
    }

    private void RefreshImportComparisonControls()
    {
        characterImportPanel.SetWholeComparison(ImportShowsWholeReview ? wholeCharacter?.Review?.Reference : null,
            showOriginalCharacter || !showWholeCharacter && reviewViewRequested == FitReviewView.Source,
            (!showWholeCharacter || ImportedHeadWithBody) && fitComparison is not null, importOverlay is not null,
            allowOverlay: !RequireUnrealViewport);
    }

    internal async Task OpenImportFitInspectionAsync()
    {
        if (!characterImportOpen || importFitInspection || !CanImport || fitComparison is null || markingAnchor is not null)
            return;

        if (importOverlay is not null)
            await SetImportOverlayAsync(null);

        if (showWholeCharacter)
        {
            var previous = (camera, showOriginalCharacter);
            await SetWholeCharacterVisibleAsync(false);
            if (closing || showWholeCharacter || !characterImportOpen)
                return;
            wholeViewBeforeInspection = previous;
        }

        importFitInspection = true;
        characterImportPanel.ShowFitInspection(fitReviewPanel);
        UpdateAnchorPanel();
        UpdateButtons();
    }

    internal async Task<bool> CloseImportFitInspectionAsync()
    {
        if (!importFitInspection)
            return true;
        if (!CanImport || markingAnchor is not null)
            return false;

        if (wholeViewBeforeInspection is { } previous && !showWholeCharacter && wholeCharacter is not null && dna is { } head)
        {
            operationTask = ChangeCharacterAsync(head, null, show: true, original: previous.Original,
                cameraOverride: previous.Camera with { Lens = viewportLens });
            await operationTask;
            if (closing || !showWholeCharacter)
                return false;
        }
        EndImportFitInspection();
        if (!closing)
            UpdateButtons();
        return true;
    }

    private void EndImportFitInspection()
    {
        if (!importFitInspection)
            return;
        importFitInspection = false;
        EndBodyStageInspection();
        EndFaceTrackingView();
        wholeViewBeforeInspection = null;
        fitReviewTab.Controls.Add(fitReviewPanel);
        characterImportPanel.ShowFitInspection(null);
    }

    private async Task RunCharacterImportAsync(CharacterImportRequest request)
    {
        if (!characterImportOpen || importFitInspection || !CanImport || markingAnchor is not null)
            return;
        HeadRestoreTools? restoreTools = null;
        if (request.Kind == CharacterImportKind.RestoreHead)
        {
            restoreTools = characterImportPanel.CheckRestoreTools();
            if (restoreTools is null)
            {
                status.Text = "自动还原尚未开始 · 请检查导入页中的本机组件提示";
                characterImportPanel.SetStatus(status.Text);
                return;
            }
        }
        string? destination = null;
        if (request.Kind == CharacterImportKind.FitProject && request.RematchBody)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(request.Source))!;
            string stem = Path.GetFileNameWithoutExtension(request.Source) + "-重新配身";
            string name = stem + FitProject.Extension;
            for (int copy = 2; File.Exists(Path.Combine(directory, name)); copy++)
                name = $"{stem}-{copy}{FitProject.Extension}";
            using var dialog = new SaveFileDialog
            {
                Title = "另存配身副本", Filter = FitProject.Filter, DefaultExt = "hduck",
                InitialDirectory = directory, FileName = name,
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            destination = dialog.FileName;
        }
        characterImportPanel.SetStatus("正在读取和验证本地文件…");
        await (request.Kind switch
        {
            CharacterImportKind.RestoreHead => operationTask = ImportAsync(request.Source, request.HeadTemplate!, restoreTools: restoreTools,
                restoreBaseColor: request.RestoreBaseColor, preserveHeadSize: request.PreserveHeadSize),
            CharacterImportKind.FittedHead => operationTask = ImportAsync(request.Source, request.HeadTemplate!, preserveHeadSize: request.PreserveHeadSize),
            CharacterImportKind.FittedWhole => FitWholeGlbAsync(request.Source, request.HeadTemplate!, request.Body!),
            CharacterImportKind.FittedParts => FitWholeGlbAsync(request.Source, request.HeadTemplate!, request.Body!, request.BodyMesh!),
            CharacterImportKind.FittedBodyOnly => FitWholeGlbAsync(request.Source, request.HeadTemplate!, request.Body!, bodyOnly: true),
            CharacterImportKind.HeadDna => operationTask = ImportAsync(request.Source, preserveHeadSize: request.PreserveHeadSize),
            CharacterImportKind.DnaPair => LoadDnaPairAsync(request.Source, request.Body!),
            CharacterImportKind.DnaMeshFit => LoadDnaMeshFitAsync(request.Source, request.HeadTemplate!, request.Body),
            CharacterImportKind.DnaBodyFit => LoadDnaBodyFitAsync(request.Source, request.BodyTemplate!, request.AttachmentHead),
            CharacterImportKind.TemplateMesh => LoadTemplateMeshAsync(request.Source, request.Binding!, request.HeadTemplate!),
            CharacterImportKind.FitProject => operationTask = ImportAsync(request.Source, preserveHeadSize: request.RematchBody && request.PreserveHeadSize, rematchCopy: destination),
            CharacterImportKind.UnrealIdentity => LoadUnrealIdentityAsync(request.Source, request.Editor!, request.Body,
                request.HeadTemplate, request.IdentityOptions),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        });
        if (characterImportOpen && !closing)
        {
            characterImportPanel.SetBoundHeadAvailable(dna is not null);
            characterImportPanel.SetStatus(status.Text ?? "导入已结束。");
        }
    }
}
