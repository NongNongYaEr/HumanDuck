namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem openCharacterExportPage = new("打开导出工作区…") { Name = "openCharacterExportPage" };
    private readonly ToolStripMenuItem openCharacterAssemblyPage = new("打开 UE 装配工作区…") { Name = "openCharacterAssemblyPage" };
    private readonly ToolStripMenuItem exportDnaPair = new("导出头身 DNA 对…") { Name = "exportDnaPair" };
    private readonly ToolStripMenuItem exportDccSource = new("导出 DCC 源数据…") { Name = "exportDccSource" };
    private readonly CharacterOutputPanel characterExportPanel = new("characterExportPage");
    private readonly UnrealAssemblyPanel characterAssemblyPanel = new();
    private CharacterTool? outputWorkspaceTool;
    private bool useNativeFacialGrooms;

    private void WireCharacterExport()
    {
        openCharacterExportPage.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Export);
        openCharacterAssemblyPage.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Assembly);
        exportDnaPair.Click += (_, _) => ChooseDnaPairDestination();
        exportDccSource.Click += (_, _) => ChooseDccSourceDestination();
        characterExportPanel.AddDccSource(exportDccSource);
        characterExportPanel.AddGroup("DNA", "分别保存头部和身体的几何与绑定。",
            ("characterExportDnaPair", "导出头身 DNA 对…", exportDnaPair),
            ("characterExportHeadDna", "另存头部 DNA…", exportDna),
            ("characterExportBodyDna", "另存身体 DNA…", exportBody));
        characterExportPanel.AddGeometry(exportGeometry, ChooseGeometryDestination);
        characterExportPanel.AddUnrealPackage(exportUnreal);
        characterExportPanel.NativeFacialGroomsChanged += SetNativeFacialGrooms;
        characterAssemblyPanel.NativeFacialGroomsChanged += SetNativeFacialGrooms;
        characterAssemblyPanel.RememberRequested += RememberUnrealTarget;
        characterAssemblyPanel.SendRequested += (target, profile) => _ = SendUnrealCharacterAsync(target, profile);
    }

    private void SetNativeFacialGrooms(bool enabled)
    {
        if (useNativeFacialGrooms == enabled)
            return;
        useNativeFacialGrooms = enabled;
        UpdateCharacterWorkspace();
    }

    private void ChooseDnaPairDestination()
    {
        string name = displayedName is { } label && CharacterLibrary.ValidName(label) ? label : "HumanDuck";
        string folder = name.Trim() + "-DNA";
        using var dialog = new FolderBrowserDialog { Description = $"选择「{folder}」文件夹的保存位置",
            UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _ = SaveDnaPairAsync(Path.Combine(dialog.SelectedPath, folder));
    }

    private void ChooseDccSourceDestination()
    {
        string name = displayedName is { } label && CharacterLibrary.ValidName(label) ? label.Trim() : "HumanDuck";
        if (characterExportPanel.ZipDcc)
        {
            using var dialog = new SaveFileDialog { Title = "导出 DCC 源数据", FileName = name + "-DCC.zip",
                Filter = "ZIP 压缩包 (*.zip)|*.zip", DefaultExt = "zip", OverwritePrompt = false };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = SaveDccSourceAsync(dialog.FileName, zip: true, characterExportPanel.RiggedDcc);
        }
        else
        {
            using var dialog = new FolderBrowserDialog { Description = "选择 DCC 源数据文件夹的保存位置", UseDescriptionForTitle = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ = SaveDccSourceAsync(Path.Combine(dialog.SelectedPath, name + "-DCC"), zip: false, characterExportPanel.RiggedDcc);
        }
    }

    internal Task SaveDccSourceAsync(string path, bool zip, bool includeRiggedGeometry = false) => CanImport && markingAnchor is null &&
        dna is { } head && wholeCharacter is { } character
        ? operationTask = ExportDccSourceAsync(path, zip, head, character.Body, includeRiggedGeometry) : Task.CompletedTask;

    private async Task ExportDccSourceAsync(string path, bool zip, DnaDocument head, DnaDocument body, bool includeRiggedGeometry)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备导出 DCC 源数据", keepLiveUnreal: true);
        var sink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
        try
        {
            if (poseTask is { } posing)
                await posing;
            string name = displayedName ?? "HumanDuck";
            await Task.Run(() => DccSourceExport.Write(path, zip, name, head, body, current.Token, sink, includeRiggedGeometry), current.Token);
            status.Text = $"已导出 DCC 源数据 · {path}";
        }
        catch (OperationCanceledException) { status.Text = "已取消导出 DCC 源数据"; }
        catch (Exception error)
        {
            status.Text = "导出 DCC 源数据失败";
            if (!closing)
                ShowError(error.Message, "导出 DCC 源数据");
        }
        finally { EndOperation(); }
    }

    internal Task SaveDnaPairAsync(string directory) => CanImport && markingAnchor is null &&
        dna is { } head && wholeCharacter is { } character
        ? operationTask = ExportDnaPairAsync(directory, head, character.Body) : Task.CompletedTask;

    private async Task ExportDnaPairAsync(string directory, DnaDocument head, DnaDocument body)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "正在导出头身 DNA 对", keepLiveUnreal: true);
        progress.Style = ProgressBarStyle.Marquee;
        try
        {
            if (poseTask is { } posing)
                await posing;
            await Task.Run(() => WriteDnaPair(directory, head, body, current.Token), current.Token);
            status.Text = $"已导出头身 DNA 对 · {directory}";
        }
        catch (OperationCanceledException) { status.Text = "已取消导出头身 DNA 对"; }
        catch (Exception error)
        {
            status.Text = "导出头身 DNA 对失败";
            if (!closing)
                ShowError(error.Message, "导出头身 DNA 对");
        }
        finally
        {
            progress.Style = ProgressBarStyle.Blocks;
            EndOperation();
        }
    }

    private static void WriteDnaPair(string directory, DnaDocument head, DnaDocument body, CancellationToken token)
    {
        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("请选择现有父目录。");
        if (!Directory.Exists(parent) || Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("请选择现有的保存位置，其中需要有新的 DNA 对文件夹名称。");

        string staging = Path.Combine(parent, $".humanduck-dna-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        string headPath = Path.Combine(staging, "head.dna"), bodyPath = Path.Combine(staging, "body.dna");
        try
        {
            head.Export(headPath, token);
            body.Export(bodyPath, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally
        {
            DnaDocument.DeleteScratch(headPath);
            DnaDocument.DeleteScratch(bodyPath);
            try { Directory.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private Task OpenCharacterOutputAsync(CharacterTool tool)
    {
        if (tool == CharacterTool.Assembly)
            characterAssemblyPanel.LoadTarget(unrealTarget ??= UnrealCharacterTransfer.ReadTarget());
        outputWorkspaceTool = tool;
        UpdateCharacterWorkspace();
        return Task.CompletedTask;
    }
}
