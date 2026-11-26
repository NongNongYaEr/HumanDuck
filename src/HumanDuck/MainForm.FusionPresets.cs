namespace HumanDuck;

internal sealed partial class MainForm
{
    private bool fusionSelectionOpen;
    private bool fusionUsesCurrentBase, fusionBaseIsLive;
    private FusionBaseSnapshot? fusionBaseSnapshot;
    private (Guid Id, Guid? Revision)? resumedFusionBase;

    private DnaDocument? ResumedFusionAppearance(Guid first, Guid? revision) =>
        resumedFusionBase is { } basis && basis.Id == first && (basis.Revision is null || basis.Revision == revision)
            ? dna : null;
    private LibraryCharacter[] fusionPresetEntries = [];
    private FusionPresetSlots fusionPresetSlots = new();
    private FusionPresetSlots? pendingFusionPresetChange;
    private CancellationTokenSource? fusionPresetCancellation;
    private readonly HashSet<LibraryCharacter> missingFusionImages = [];
    private FusionPresetThumbnails? fusionThumbnails;
    private Task? fusionThumbnailTask;

    private void WireFusionPresets()
    {
        var board = fusionPanel.PresetBoard;
        board.CurrentBaseRequested += ToggleCurrentFusionBase;
        board.Ring.PageRequested += (page, body) =>
        {
            if (CanChooseFusionPreset)
            {
                if (fusionEditor is null) board.ShowInitialPage(page);
                else fusionData.ShowPage(body, page);
            }
        };
        board.Ring.DroppedSource += (id, insertion, body) => AddFusionSource(id, insertion, body);
        board.Ring.BeginMix += BeginRingMix;
        board.Ring.MoveMix += MoveRingMix;
        board.Ring.FinishMix += FinishRingMix;
        board.DirectionRequested += (slot, id, body) =>
        {
            if (fusionEditor is not null && CanChooseFusionPreset)
                fusionData.SetDirection(slot, id, body);
        };
        board.InspectSourceRequested += id =>
        {
            if (fusionEditor is null || !CanChooseFusionPreset)
                return;
            viewportLayout.OpenFusionData();
            fusionData.InspectSource(id);
        };
        board.AssignmentRequested += (target, id) =>
        {
            if (!CanChooseFusionPreset || fusionPresetEntries.FirstOrDefault(entry => entry.Id == id) is not { } selected)
                return;
            if (IsLockedFusionSlot(target))
                return;
            if (Enumerable.Range(0, fusionPresetSlots.SlotCount).Any(index => index != target && fusionPresetSlots.At(index)?.Id == id))
            {
                board.SetHint("这个人物已在融合来源中。请选择另一张预设。");
                return;
            }
            RequestFusionPresetChange(fusionPresetSlots.With(target, selected), preserveRatios: fusionPresetSlots.At(target) is null);
        };
        board.AddSourceRequested += AddFusionSource;
        board.ClearRequested += slot =>
        {
            if (!IsLockedFusionSlot(slot))
                RequestFusionPresetChange(fusionPresetSlots.With(slot, null),
                    preserveRatios: slot > 0);
        };
        board.ConfirmRequested += replace =>
        {
            if (pendingFusionPresetChange is not { } change || busy || closing)
                return;
            pendingFusionPresetChange = null;
            if (replace)
                operationTask = ChangeFusionPresetSlotsAsync(change);
            else
                ShowFusionPresetSlots();
        };
        board.FramingRequested += whole => SetFusionFraming(whole ? FusionFraming.Whole : FusionFraming.Face);
        board.SaveRequested += name =>
        {
            if (!CanChooseFusionPreset)
                return;
            if (fusionEditor is { } editor)
                operationTask = SaveFusedPresetAsync(name, editor);
            else if (wholeCharacter is { } character && dna is { } head)
                operationTask = SaveFusionPresetAsync(name, head, character);
        };
        board.VisiblePresetsChanged += ScheduleFusionPresetImages;
        WirePresetOrganization(board.Gallery, text => board.SetHint(text));
    }

    private void AddFusionSource(Guid id) => AddFusionSource(id, null, fusionPanel.PresetBoard.Ring.ForBody);

    private void AddFusionSource(Guid id, int? insertion, bool body)
    {
        if (!CanChooseFusionPreset || fusionPresetEntries.FirstOrDefault(entry => entry.Id == id) is not { } source ||
            fusionPresetSlots.Entries.Any(entry => entry.Id == id))
            return;
        operationTask = ChangeFusionPresetSlotsAsync(fusionPresetSlots.With(fusionPresetSlots.NextOpen, source),
            preserveRatios: true, insertion: insertion, forBody: body);
    }

    private bool CanChooseFusionPreset => fusionSelectionOpen && !busy && !closing && !viewportFailed &&
        pendingFusionPresetChange is null && !FusionGestureActive;

    private bool IsLockedFusionSlot(int slot) => fusionUsesCurrentBase && slot == 0;

    private void ToggleCurrentFusionBase()
    {
        if (!CanChooseFusionPreset || fusionEditor is not null || dna is null || wholeCharacter is null)
            return;
        SetCurrentFusionBase(!fusionUsesCurrentBase);
        ShowFusionPresetSlots();
    }

    private void SetCurrentFusionBase(bool active)
    {
        resumedFusionBase = null;
        fusionUndo.Clear();
        fusionRedo.Clear();
        UpdateFusionHistory();
        fusionUsesCurrentBase = fusionBaseIsLive = active;
        fusionBaseSnapshot = null;
        if (fusionUsesCurrentBase)
        {
            string name = displayedName ?? "当前人物";
            if (name.Length > 80)
                name = name[..80].TrimEnd(' ', '.');
            if (!CharacterLibrary.ValidName(name))
                name = "当前人物";
            fusionPresetSlots = new(new(Guid.NewGuid(), Guid.NewGuid(), name, DateTimeOffset.UtcNow));
        }
        else
        {
            fusionPresetSlots = new();
        }
    }

    private void StartFusionPresetSelection()
    {
        fusionSelectionOpen = true;
        fusionPresetCancellation = new();
        fusionPanel.PresetBoard.SetHint("正在读取本机人物库…");
        UpdateButtons();
    }

    private Task OpenFusionSelectionAsync(bool useCurrentBase = false)
    {
        StartFusionPresetSelection();
        if (useCurrentBase && dna is not null && wholeCharacter is not null)
        {
            SetCurrentFusionBase(active: true);
            ShowFusionPresetSlots();
        }
        return operationTask = ReadFusionPresetEntriesAsync();
    }

    private async Task SyncFusionPresetSourcesAsync(CharacterFusion data)
    {
        if (closing)
            return;
        StartFusionPresetSelection();
        var (first, second, third) = data.SourceEntries;
        fusionBaseSnapshot = data.EmbeddedBase;
        fusionUsesCurrentBase = fusionBaseSnapshot is not null;
        var additional = data.AllSources.Skip(3).ToArray();
        fusionPresetSlots = new(first, second, third, additional.Length == 0 ? null : additional);
        ShowFusionPresetSlots();
        await ReadFusionPresetEntriesAsync();
    }

    private async Task ReadFusionPresetEntriesAsync()
    {
        var board = fusionPanel.PresetBoard;
        if (fusionPresetCancellation is not { } session)
            return;
        var token = session.Token;
        try
        {
            var (entries, unreadable) = await Task.Run(() => characterLibrary.List(token), token);
            if (token.IsCancellationRequested || closing)
                return;
            fusionPresetEntries = entries;
            board.SetEntries(entries);
            ShowFusionPresetSlots();
            if (unreadable > 0)
                board.SetHint($"有 {unreadable} 个人物包无法读取，已显示其余预设。");
            LoadPresetOrganization(text => board.SetHint(text));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closing && !token.IsCancellationRequested)
                board.SetHint($"人物库读取失败。{error.Message}");
        }
    }

    private async Task SaveFusionPresetAsync(string name, DnaDocument head, WholeCharacter character)
    {
        await WriteLibraryCharacterAsync(null, name, head, character, adopt: false);
        if (fusionSelectionOpen && !closing)
            await ReadFusionPresetEntriesAsync();
    }

    private async Task SaveFusedPresetAsync(string name, FusionEditor editor)
    {
        if (!ConfirmFusionBindings(editor)) return;
        var ratios = fusionPanel.Ratios;
        var directions = fusionData.CaptureDirections();
        var pose = viewportLayout.Pose;
        var viewportLook = ViewportLightForDocument;
        var viewportDisplay = viewportDisplaySettings;
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备将当前混合保存为预设", keepLiveUnreal: true);
        try
        {
            fusionPreviewCancellation?.Cancel();
            if (fusionPreviewTask is { } previewing)
                await previewing;
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            await Task.Run(() =>
            {
                using var result = editor.Data.TakeResult(ratios, CreateFitScratch, current.Token, progressSink);
                if (result.Character.Fusion is { } origin)
                    result.Character.Fusion = origin with { Directions = directions };
                characterLibrary.Save(null, name, result.Head, result.Character, pose.Controls(result.Head), pose.Body,
                    null, CreateFitScratch, current.Token, progressSink, viewportLook: viewportLook, viewportDisplay: viewportDisplay);
            }, current.Token);
            status.Text = $"已保存混合预设 · {name}";
            await ReadFusionPresetEntriesAsync();
        }
        catch (OperationCanceledException) { status.Text = "已取消保存混合预设"; }
        catch (Exception error)
        {
            status.Text = "混合预设保存失败";
            if (!closing)
                fusionPanel.PresetBoard.SetHint($"混合预设保存失败。{error.Message}");
        }
        finally
        {
            EndOperation();
            if (fusionEditor == editor && editor.Revision != editor.DisplayedRevision)
                RequestFusionPreview();
            else
                RequestSettledFusionLook();
        }
    }

    private void RequestFusionPresetChange(FusionPresetSlots slots, bool preserveRatios = false)
    {
        if (!CanChooseFusionPreset || slots == fusionPresetSlots)
            return;
        if (!preserveRatios && fusionEditor is { } editor && fusionPanel.Ratios != editor.Data.StartingRatios())
        {
            pendingFusionPresetChange = slots;
            fusionPanel.PresetBoard.SetHint("更换来源会重建当前混合。是否放弃已经调整的配比？", pending: true);
            return;
        }
        operationTask = ChangeFusionPresetSlotsAsync(slots, preserveRatios);
    }

    private bool CancelFusionSourceChoice()
    {
        if (pendingFusionPresetChange is null)
            return fusionPanel.PresetBoard.CancelSourceChoice();
        pendingFusionPresetChange = null;
        ShowFusionPresetSlots();
        return true;
    }

    private async Task ChangeFusionPresetSlotsAsync(FusionPresetSlots slots, bool preserveRatios = false,
        int? insertion = null, bool? forBody = null)
    {
        bool alreadyEditing = fusionEditor is not null;
        var previous = CaptureFusionSources();
        var prior = fusionPresetSlots.Entries;
        var board = fusionPanel.PresetBoard;
        failedFusionSculptDonor = null;
        if (!alreadyEditing) board.ShowSlots(slots, fusionUsesCurrentBase);
        board.Ring.SetNotice("正在准备人物并校验绑定…", "准备中");
        board.SetHint("正在更新混合来源…");
        if (await PreviewFusionPresetSlotsAsync(slots, preserveRatios) && !closing && fusionSelectionOpen)
        {
            if (fusionEditor?.Data.EmbeddedBase is { } snapshot)
            {
                fusionBaseSnapshot = snapshot;
                slots = slots with { First = snapshot.Entry };
                if (previous.SourceState is { } old && old.Slots.First?.Id == snapshot.Entry.Id)
                    previous = previous with { SourceState = old with { Slots = old.Slots with { First = snapshot.Entry } } };
            }
            fusionPresetSlots = slots;
            if (preserveRatios)
                fusionUndo.Push(previous);
            else
                fusionUndo.Clear();
            fusionRedo.Clear();
            UpdateFusionHistory();
            ShowFusionPresetSlots();
            var sources = slots.Entries;
            if (preserveRatios && sources.Length > prior.Length && fusionEditor is { } editor &&
                sources.FirstOrDefault(entry => prior.All(old => old.Id != entry.Id)) is { } added)
            {
                bool startsAtZero = alreadyEditing || editor.KeepLiveBaseAtZero;
                bool body = forBody ?? fusionPanel.PresetBoard.Ring.ForBody;
                fusionData.PlaceAddedSource(added.Id, insertion, body);
                viewportLayout.Feedback.ShowOutcome(new(startsAtZero ? "来源已加入 · 0%" : "来源已加入",
                    added.Name, startsAtZero ? "加入 · 0%" : "已加入", StudioStyle.Accent));
            }
        }
        else if (!closing)
        {
            string reason = status.Text ?? "未能更新来源。";
            if (!alreadyEditing && fusionSelectionOpen && failedFusionSculptDonor is not null)
            {
                fusionPresetSlots = slots;
                fusionUndo.Push(previous);
                fusionRedo.Clear();
                UpdateFusionHistory();
            }
            ShowFusionPresetSlots();
            if (alreadyEditing && failedFusionSculptDonor is { } rejected)
                board.Ring.SetNotice($"「{rejected.Name}」绑定未通过 · 已保留当前融合");
            board.SetHint(reason);
        }
    }

    private void ShowFusionPresetSlots()
    {
        if (closing || !fusionSelectionOpen)
            return;
        var board = fusionPanel.PresetBoard;
        bool canUseCurrent = dna is not null && wholeCharacter is not null;
        bool corrected = fusionEditor?.Data.SculptCorrections.Length > 0;
        board.Ring.SetNotice(corrected ? "雕刻稿已临时绑定 · 应用时确认矫正" : null);
        board.ShowCurrentBaseMode(canUseCurrent, fusionUsesCurrentBase, canUseCurrent && fusionEditor is null);
        board.ShowSlots(fusionPresetSlots, fusionUsesCurrentBase);
        RefreshFusionDirectionRing();
        board.SetSaveSource(fusionEditor is not null || dna is not null && wholeCharacter is not null,
            fusionEditor?.Data.ResultName ?? displayedName);
        board.SetHint(corrected ? "可拖动融合点预览。应用或保存时确认雕刻绑定矫正。" :
            fusionEditor is not null ? "从人物库拖入融合环，或点 ＋ 加入。Ctrl+F 搜索。" :
            fusionUsesCurrentBase ? "底模已固定。将第一个来源拖入环中。" :
            "从人物库拖入底模和来源，或用当前人物作底。");
        if (fusionEditor is null && failedFusionSculptDonor is { } pending &&
            fusionPresetSlots.Entries.Any(entry => entry.Id == pending.Id))
            board.Ring.SetNotice($"「{pending.Name}」待绑定 · 点圆心选择替换人物", "更换", () => board.PickReplacement(pending.Id));
        ScheduleFusionPresetImages();
    }

    private void ScheduleFusionPresetImages()
    {
        if (fusionPresetCancellation is not { IsCancellationRequested: false } session || closing ||
            fusionThumbnailTask is { IsCompleted: false })
            return;
        var board = fusionPanel.PresetBoard;
        if (!board.WantedImages().Any(NeedsFusionPresetImage))
            return;
        fusionThumbnailTask = LoadFusionPresetImagesAsync(session.Token);
    }

    private async Task LoadFusionPresetImagesAsync(CancellationToken token)
    {
        var board = fusionPanel.PresetBoard;
        fusionThumbnails ??= new(characterLibrary, CreateFitScratch);
        while (!token.IsCancellationRequested && !closing && board.WantedImages().FirstOrDefault(NeedsFusionPresetImage) is { } entry)
        {
            try
            {
                var images = fusionBaseSnapshot is { } snapshot && snapshot.Entry == entry
                    ? await fusionThumbnails.LoadAsync(snapshot, token) : await fusionThumbnails.LoadAsync(entry, token);
                if (!token.IsCancellationRequested && !closing)
                {
                    board.SetImage(entry, images);
                    fusionData.RefreshPortrait(entry);
                    if (fusionDrag is not null)
                        RedrawFusionPoints();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine(error);
                if (!token.IsCancellationRequested && !closing)
                    missingFusionImages.Add(entry);
            }
        }
        // A new selector may already be open while the old renderer winds down.
        if (!closing && token.IsCancellationRequested && fusionSelectionOpen && IsHandleCreated)
            BeginInvoke(ScheduleFusionPresetImages);
    }

    private bool NeedsFusionPresetImage(LibraryCharacter entry) => !fusionPanel.PresetBoard.HasImage(entry) &&
        !missingFusionImages.Contains(entry) && (!fusionUsesCurrentBase || fusionPresetSlots.First != entry ||
            fusionBaseSnapshot?.Entry == entry);

    private Task CancelFusionWorkflowAsync()
    {
        if (fusionEditor is not null)
            return CancelFusionAsync();
        CloseFusionPresetSelection();
        UpdateButtons();
        Draw();
        return Task.CompletedTask;
    }

    private void CloseFusionPresetSelection()
    {
        resumedFusionBase = null;
        fusionUndo.Clear();
        fusionRedo.Clear();
        UpdateFusionHistory();
        fusionSelectionOpen = false;
        fusionPresetCancellation?.Cancel();
        fusionPresetCancellation?.Dispose();
        fusionPresetCancellation = null;
        fusionPresetEntries = [];
        acceptedFusionBindings.Clear();
        failedFusionSculptDonor = null;
        fusionPanel.PresetBoard.Ring.SetNotice(null);
        fusionPresetSlots = new();
        fusionUsesCurrentBase = fusionBaseIsLive = false;
        fusionBaseSnapshot = null;
        pendingFusionPresetChange = null;
        missingFusionImages.Clear();
        fusionPanel.PresetBoard.Clear();
    }
}
