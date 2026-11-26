namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripButton openCharacterPresets = new("预设")
    {
        Name = "openCharacterPresets", ToolTipText = "选择本地整人预设", Enabled = false
    };
    private readonly CharacterPresetPanel characterPresetPanel = new();
    private readonly HashSet<LibraryCharacter> unavailablePresetImages = [];
    private bool characterPresetsOpen;
    private int characterPresetListingRevision;
    private CancellationTokenSource? characterPresetsCancellation;
    private Task? characterPresetImageTask;

    private void WireCharacterPresets()
    {
        openCharacterPresets.Click += (_, _) => _ = SelectCharacterToolAsync(CharacterTool.Presets);
        characterPresetPanel.ApplyRequested += entry =>
        {
            if (characterPresetsOpen && CanImport && markingAnchor is null)
                operationTask = ApplyCharacterPresetAsync(entry);
        };
        characterPresetPanel.ReloadRequested += () =>
        {
            if (characterPresetsOpen && CanImport)
                operationTask = ReadCharacterPresetEntriesAsync();
        };
        characterPresetPanel.SaveRequested += async () => await ChooseLibraryNameAsync(asNew: true);
        characterPresetPanel.HistoryRequested += redo => _ = redo ? RedoPresetApplyAsync() : UndoPresetApplyAsync();
        characterPresetPanel.BrowseImportRequested += BrowseCharacterPresetImport;
        characterPresetPanel.FileImportRequested += path => _ = ImportCharacterPresetAsync(path);
        characterPresetPanel.Gallery.VisiblePresetsChanged += ScheduleCharacterPresetImages;
        WirePresetOrganization(characterPresetPanel.Gallery, characterPresetPanel.SetHint);
    }

    private Task OpenCharacterPresetsAsync()
    {
        characterPresetsOpen = true;
        characterPresetsCancellation = new();
        UpdateCharacterWorkspace();
        return operationTask = ReadCharacterPresetEntriesAsync();
    }

    private async Task ReadCharacterPresetEntriesAsync()
    {
        if (characterPresetsCancellation is not { } lifetime)
            return;
        var token = lifetime.Token;
        int revision = ++characterPresetListingRevision;
        characterPresetPanel.SetHint("正在读取本机人物库…");
        try
        {
            var (entries, unreadable) = await Task.Run(() => characterLibrary.List(token), token);
            if (token.IsCancellationRequested || closing || revision != characterPresetListingRevision)
                return;
            characterPresetPanel.SetEntries(entries.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
            if (unreadable > 0)
                characterPresetPanel.SetHint($"已读取 {entries.Length} 个预设。另有 {unreadable} 个人物包无法读取。");
            else if (entries.Length == 0)
                characterPresetPanel.SetHint("人物库为空。可以导入人物包，或把已绑定整人保存为新预设。");
            LoadPresetOrganization(characterPresetPanel.SetHint);
            ScheduleCharacterPresetImages();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !closing && revision == characterPresetListingRevision)
                characterPresetPanel.SetHint($"无法读取本机预设。{error.Message}");
        }
    }

    private async Task ApplyCharacterPresetAsync(LibraryCharacter entry)
    {
        characterPresetPanel.SetHint($"正在应用 {entry.Name}…");
        bool applied = await ReadLibraryCharacterAsync(entry.Id, entry);
        if (characterPresetsOpen && !closing)
            characterPresetPanel.SetHint(applied ? $"已应用 {entry.Name} · 可以继续编辑或进入混合。" :
                status.Text ?? "预设应用未完成。");
    }

    private void BrowseCharacterPresetImport()
    {
        using var picker = new OpenFileDialog { Filter = "Human鸭 人物包 (*.hduckchar)|*.hduckchar",
            CheckFileExists = true, Multiselect = false, Title = "加入本地人物包" };
        if (picker.ShowDialog(this) == DialogResult.OK)
            _ = ImportCharacterPresetAsync(picker.FileName);
    }

    internal Task ImportCharacterPresetAsync(string path) => characterPresetsOpen && CanImport && markingAnchor is null
        ? operationTask = ImportCharacterPresetCoreAsync(path) : Task.CompletedTask;

    private async Task ImportCharacterPresetCoreAsync(string path)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "验证本地人物包的头身和绑定", keepLiveUnreal: true);
        try
        {
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var entry = await Task.Run(() => characterLibrary.ImportPreset(path, CreateFitScratch, current.Token, progressSink),
                current.Token);
            status.Text = $"预设已在本机库 · {entry.Name}";
            await ReadCharacterPresetEntriesAsync();
            if (characterPresetsOpen && !closing)
                characterPresetPanel.ShowImported(entry);
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消加入预设";
            if (!closing)
                characterPresetPanel.SetHint(status.Text);
        }
        catch (Exception error)
        {
            status.Text = $"加入预设失败 · {error.Message}";
            if (!closing)
                characterPresetPanel.SetHint(status.Text);
        }
        finally { EndOperation(); }
    }

    private void CloseCharacterPresets()
    {
        if (!characterPresetsOpen)
            return;
        characterPresetsOpen = false;
        ClearPresetHistory();
        characterPresetsCancellation?.Cancel();
        characterPresetsCancellation?.Dispose();
        characterPresetsCancellation = null;
    }

    private void ResetCharacterPresets()
    {
        unavailablePresetImages.Clear();
        characterPresetPanel.ResetPage();
    }

    private void ScheduleCharacterPresetImages()
    {
        if (characterPresetsCancellation is not { IsCancellationRequested: false } lifetime || closing ||
            characterPresetImageTask is { IsCompleted: false })
            return;
        var gallery = characterPresetPanel.Gallery;
        if (gallery.WantedImages().Any(entry => !gallery.HasImage(entry) && !unavailablePresetImages.Contains(entry)))
            characterPresetImageTask = LoadCharacterPresetImagesAsync(lifetime.Token);
    }

    private async Task LoadCharacterPresetImagesAsync(CancellationToken token)
    {
        var gallery = characterPresetPanel.Gallery;
        fusionThumbnails ??= new(characterLibrary, CreateFitScratch);
        while (!token.IsCancellationRequested && !closing && gallery.WantedImages().FirstOrDefault(
                   entry => !gallery.HasImage(entry) && !unavailablePresetImages.Contains(entry)) is { } entry)
        {
            try
            {
                var images = await fusionThumbnails.LoadAsync(entry, token);
                if (!token.IsCancellationRequested && !closing)
                    gallery.SetImage(entry, images);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine(error);
                if (!token.IsCancellationRequested && !closing)
                    unavailablePresetImages.Add(entry);
            }
        }
        if (!closing && token.IsCancellationRequested && characterPresetsOpen && IsHandleCreated)
            BeginInvoke(ScheduleCharacterPresetImages);
    }
}
