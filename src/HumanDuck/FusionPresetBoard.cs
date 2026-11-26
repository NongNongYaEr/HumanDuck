using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed record FusionPresetSlots(LibraryCharacter? First = null, LibraryCharacter? Second = null,
    LibraryCharacter? Third = null, LibraryCharacter[]? Additional = null)
{
    internal int SlotCount => 3 + (Additional?.Length ?? 0);
    internal int NextOpen => First is null ? 0 : Second is null ? 1 : Third is null ? 2 : SlotCount;
    internal LibraryCharacter[] Entries => Enumerable.Range(0, SlotCount).Select(At).OfType<LibraryCharacter>().ToArray();
    internal FusionDonor[]? ExtraDonors => Additional?.Select(entry => new FusionDonor(entry.Id, entry.Revision)).ToArray();

    internal LibraryCharacter? At(int slot) => slot switch
    {
        0 => First, 1 => Second, 2 => Third,
        _ => Additional is { } extra && slot >= 3 && slot < SlotCount ? extra[slot - 3] : null
    };

    internal FusionPresetSlots With(int slot, LibraryCharacter? entry)
    {
        if (At(slot) == entry)
            return this;
        switch (slot)
        {
            case 0: return this with { First = entry };
            case 1:
                if (entry is null && Third is not null)
                    return With(2, null) with { Second = Third };
                return this with { Second = entry };
            case 2:
                if (entry is null && Additional is { Length: > 0 } rest)
                    return this with { Third = rest[0], Additional = rest.Length > 1 ? rest[1..] : null };
                return this with { Third = entry };
            default:
                var items = Additional?.ToList() ?? [];
                int index = slot - 3;
                if (entry is null)
                    items.RemoveAt(index);
                else if (index == items.Count)
                    items.Add(entry);
                else
                    items[index] = entry;
                return this with { Additional = items.Count > 0 ? items.ToArray() : null };
        }
    }
}

internal sealed class FusionPresetBoard : TableLayoutPanel
{
    private const int SourceColumns = 2;
    private const int VisibleSourceRows = 3;
    private readonly FlowLayoutPanel sourceList = new()
    {
        BackColor = StudioStyle.Surface, Margin = Padding.Empty
    };
    private readonly BodyParameterScroller sourceScroll;
    private readonly FusionDirectionRing directionRing;
    private readonly RadioButton directionsView = StudioStyle.Choice("融合环", true);
    private readonly RadioButton sourcesView = StudioStyle.Choice("来源列表", false);
    private readonly List<SourceCard> sourceCards = [];
    private readonly ToolTip sourceTips = new();
    private readonly ContextMenuStrip sourceMenu = new() { Renderer = StudioStyle.Renderer };
    private readonly Label sourceHeading = new BoardLabel("融合来源 · 0", StudioStyle.Text, 11);
    private readonly Button cancelTarget = StudioStyle.Button("取消选择");
    private readonly PresetGallery grid;
    private readonly PresetFilterBar filters;
    private int? armedSlot;
    private Guid? inspectedSource;
    private bool lockedBase;
    private string idleHint = "";
    private bool previewReady;
    private FusionPresetSlots visibleSlots = new();
    private readonly TextBox search = new() { Name = "fusionPresetSearch", Dock = DockStyle.Fill,
        PlaceholderText = "搜索名称、分类或标签", AccessibleName = "搜索预设" };
    private readonly TextBox newName = new() { Name = "fusionNewPresetName", Dock = DockStyle.Fill,
        MaxLength = 80, AccessibleName = "新预设名称" };
    private readonly TableLayoutPanel saveRow = new() { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3 };
    private readonly Button newPreset = StudioStyle.Button("新建预设");
    private readonly Button resetHead = StudioStyle.Button("重置头部");
    private readonly Button resetBody = StudioStyle.Button("重置身体");
    private readonly Button headView = StudioStyle.Button("头部");
    private readonly Button bodyView = StudioStyle.Button("整身");
    private readonly Button currentBase = StudioStyle.Button("用当前人物作底");
    private readonly FlowLayoutPanel confirm = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly Label hint = new BoardLabel("", StudioStyle.Muted);
    private readonly Label libraryLabel = new BoardLabel("人物库", StudioStyle.Text, 10);
    private readonly Dictionary<LibraryCharacter, (Bitmap Head, Bitmap Body)> images = [];
    private LibraryCharacter[] entries = [];
    private bool whole;
    internal bool ShowsBody => whole;
    internal PresetGallery Gallery => grid;
    internal FusionDirectionRing Ring => directionRing;

    internal event Action<int>? ClearRequested;
    internal event Action<int, Guid>? AssignmentRequested;
    internal event Action<Guid>? AddSourceRequested;
    internal event Action<Guid>? InspectSourceRequested;
    internal event Action<int, Guid, bool>? DirectionRequested;
    internal event Action<bool>? ConfirmRequested, FramingRequested;
    internal event Action? VisiblePresetsChanged, ResetHeadRequested, ResetBodyRequested;
    internal event Action? CurrentBaseRequested;
    internal event Action<string>? SaveRequested;

    internal FusionPresetBoard()
    {
        Dock = DockStyle.Fill;
        AutoSize = true;
        ColumnCount = 1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid = new("fusionPreset_", fusion: true, images: images);
        filters = new(grid, "fusionPreset");
        var replaceSource = sourceMenu.Items.Add("更换来源…");
        replaceSource.Click += (_, _) =>
        {
            if (sourceMenu.SourceControl is SourceCard { Entry: { } entry })
                PickReplacement(entry.Id);
        };
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sourceHeading.Name = "fusionSourceHeading";
        sourceHeading.Anchor = AnchorStyles.Left;
        currentBase.Name = "fusionUseCurrentBase";
        currentBase.Margin = Padding.Empty;
        currentBase.Visible = false;
        header.Controls.Add(sourceHeading, 0, 0);
        header.Controls.Add(currentBase, 1, 0);
        Add(header, 5);
        headView.Name = "fusionPresetHeadView";
        bodyView.Name = "fusionPresetBodyView";
        headView.AccessibleName = "查看预设头像与结果头部";
        bodyView.AccessibleName = "查看预设全身与结果整身";
        var sourceViews = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        directionsView.Name = "fusionDirectionsView";
        sourcesView.Name = "fusionSourcesView";
        sourceViews.Controls.AddRange([directionsView, sourcesView]);
        Add(sourceViews, 4);
        directionRing = new(Portrait, DroppedEntry) { Dock = DockStyle.Fill, Height = LogicalToDeviceUnits(154) };
        directionRing.AddRequested += () =>
        {
            SetArmedSlot(visibleSlots.NextOpen);
            FocusPresetSearch();
        };
        directionRing.InspectRequested += InspectSource;
        directionRing.ReplaceRequested += PickReplacement;
        directionRing.DirectionRequested += (slot, id, body) => DirectionRequested?.Invoke(slot, id, body);
        directionRing.RemoveRequested += id =>
        {
            if (sourceCards.Find(card => card.Entry?.Id == id) is { } card)
                ClearRequested?.Invoke(card.Slot);
        };
        Add(directionRing, 5);
        sourceScroll = new(sourceList) { Name = "fusionSourceList", AccessibleName = "融合来源" };
        sourceList.Resize += (_, _) => FitSourceCards();
        sourceList.DpiChangedAfterParent += (_, _) => LayoutSourceCards();
        WireDrop(sourceList, CanAddSource, AddSource);
        Add(sourceScroll, 5);
        directionsView.CheckedChanged += (_, _) =>
        {
            directionRing.Visible = directionsView.Checked;
            sourceScroll.Visible = !directionsView.Checked;
        };
        sourceScroll.Visible = false;
        resetHead.Name = "fusionResetFace";
        resetBody.Name = "fusionResetBody";
        var sourceActions = new TableLayoutPanel { Height = LogicalToDeviceUnits(30), Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        Button[] actions = [headView, bodyView, resetHead, resetBody];
        for (int index = 0; index < actions.Length; index++)
        {
            var action = actions[index];
            action.AutoSize = false;
            action.Dock = DockStyle.Fill;
            action.Padding = Padding.Empty;
            action.Margin = new Padding(0, 0, index == actions.Length - 1 ? 0 : 4, 0);
            sourceActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            sourceActions.Controls.Add(action, index, 0);
        }
        Add(sourceActions, 12);

        var libraryHeader = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        libraryHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        libraryHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        libraryLabel.Anchor = AnchorStyles.Left;
        newPreset.Name = "fusionNewPreset";
        newPreset.Margin = Padding.Empty;
        libraryHeader.Controls.Add(libraryLabel, 0, 0);
        libraryHeader.Controls.Add(newPreset, 1, 0);
        Add(libraryHeader, 5);

        hint.Name = "fusionPresetStatus";
        var message = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2 };
        message.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        message.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        cancelTarget.Name = "fusionCancelSourceSelection";
        cancelTarget.Visible = false;
        cancelTarget.Click += (_, _) => SetArmedSlot(null);
        message.SizeChanged += (_, _) => FitHint();
        cancelTarget.VisibleChanged += (_, _) => FitHint();
        message.Controls.Add(hint, 0, 0);
        message.Controls.Add(cancelTarget, 1, 0);
        var change = StudioStyle.Button("更换来源", primary: true);
        change.Name = "fusionConfirmSourceChange";
        var keep = StudioStyle.Button("保留草稿");
        keep.Name = "fusionKeepSourceDraft";
        confirm.Controls.AddRange([change, keep]);
        confirm.Visible = false;
        saveRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        saveRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        saveRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var save = StudioStyle.Button("保存");
        var cancelSave = StudioStyle.Button("取消");
        StudioStyle.Input(newName);
        saveRow.Controls.Add(newName, 0, 0);
        saveRow.Controls.Add(save, 1, 0);
        saveRow.Controls.Add(cancelSave, 2, 0);
        saveRow.Visible = false;
        Add(saveRow, 3);
        var searchField = new StudioSearchField(search, "fusionClearPresetSearch");
        searchField.ClearButton.AccessibleName = "清空预设搜索";
        Add(searchField, 5);
        Add(filters, 4);
        Add(message, 4);
        Add(confirm, 4);
        Add(grid, 5);

        change.Click += (_, _) => ConfirmRequested?.Invoke(true);
        keep.Click += (_, _) => ConfirmRequested?.Invoke(false);
        currentBase.Click += (_, _) => CurrentBaseRequested?.Invoke();
        resetHead.Click += (_, _) => ResetHeadRequested?.Invoke();
        resetBody.Click += (_, _) => ResetBodyRequested?.Invoke();
        headView.Click += (_, _) => ChangeView(false);
        bodyView.Click += (_, _) => ChangeView(true);
        newPreset.Click += (_, _) =>
        {
            saveRow.Visible = !saveRow.Visible;
            if (saveRow.Visible)
            {
                newName.Focus();
                newName.SelectAll();
            }
        };
        cancelSave.Click += (_, _) => saveRow.Visible = false;
        save.Click += (_, _) => SaveName();
        newName.TextChanged += (_, _) => save.Enabled = CharacterLibrary.ValidName(newName.Text.Trim());
        newName.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && save.Enabled)
            {
                e.SuppressKeyPress = true;
                SaveName();
            }
        };
        search.TextChanged += (_, _) => grid.Search(search.Text);
        search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && grid.FocusFirstCard())
                e.SuppressKeyPress = true;
        };
        EnabledChanged += (_, _) => UpdateViewButtons();
        grid.Selected += entry =>
        {
            grid.ShowSelection(entry);
            if (armedSlot is { } slot)
                AssignSource(slot, entry.Id);
        };
        grid.AddToFusionRequested += entry =>
        {
            if (armedSlot is { } slot) AssignSource(slot, entry.Id);
            else AddSource(entry.Id);
        };
        grid.Activated += entry =>
        {
            if (armedSlot is { } slot)
                AssignSource(slot, entry.Id);
            else if (CanAddSource(entry.Id))
                AddSource(entry.Id);
            else
                InspectSource(entry.Id);
        };
        grid.ResultsChanged += () => libraryLabel.Text = grid.ResultCount > 0 ? $"人物库 · {grid.ResultCount}" : "人物库 · 无匹配项";
        grid.VisiblePresetsChanged += () => VisiblePresetsChanged?.Invoke();
        ShowFraming(false);
        ShowSlots(new());

        void Add(Control control, int space)
        {
            control.Margin = new Padding(0, 0, 0, space);
            Controls.Add(control, 0, RowCount++);
        }

        void FitHint() => hint.MaximumSize = new Size(Math.Max(1, message.Width -
            (cancelTarget.Visible ? cancelTarget.Width + cancelTarget.Margin.Horizontal : 0)), 0);

        void SaveName()
        {
            saveRow.Visible = false;
            SaveRequested?.Invoke(newName.Text.Trim());
        }
    }

    private LibraryCharacter? DroppedEntry(IDataObject? data) =>
        PresetGallery.DraggedId(data) is { } id ? Array.Find(entries, entry => entry.Id == id) : null;

    private Guid? DroppedPreset(IDataObject? data) => DroppedEntry(data)?.Id;

    internal void SetEntries(LibraryCharacter[] next)
    {
        entries = next;
        grid.SetEntries(next);
    }

    internal void SetOrganization(IReadOnlyDictionary<Guid, PresetOrganization> items)
    {
        filters.SetCategories(items.Values.Select(item => item.Category));
        grid.SetOrganization(items);
    }

    internal void SetSaveSource(bool canSave, string? name)
    {
        newPreset.Enabled = canSave;
        if (!saveRow.Visible)
            newName.Text = name is { Length: > 80 } ? name[..80] : name ?? "未命名人物";
        if (!canSave)
            saveRow.Visible = false;
    }

    internal void SetPreviewReady(bool ready)
    {
        previewReady = ready;
        if (!ready)
        {
            directionRing.ShowMotion(null);
            ShowInitialDirections();
        }
        resetHead.Enabled = resetBody.Enabled = ready;
    }

    internal void ShowCurrentBaseMode(bool available, bool active, bool canSwitch)
    {
        currentBase.Visible = available || active;
        currentBase.Enabled = canSwitch;
        currentBase.Text = active ? (canSwitch ? "改用库中人物作底" : "当前人物作底") : "用当前人物作底";
        currentBase.AccessibleDescription = active ? "底模使用当前人物的头身和绑定。" : "固定当前人物作为融合底模。";
    }

    internal void SetHint(string message, bool pending = false)
    {
        idleHint = message;
        confirm.Visible = pending;
        sourceScroll.Enabled = directionRing.Enabled = grid.Enabled = !pending;
        if (pending)
        {
            SetArmedSlot(null);
            RevealInSidebar(confirm);
        }
        else
            RefreshSourceChoice();
    }

    internal void ShowSlots(FusionPresetSlots sources, bool lockFirst = false)
    {
        if (sourceCards.Count > 0 && visibleSlots == sources && lockedBase == lockFirst)
            return;

        var added = sources.Entries.Except(visibleSlots.Entries).LastOrDefault();
        visibleSlots = sources;
        lockedBase = lockFirst;
        armedSlot = null;
        var active = sources.Entries;
        if (!active.Any(entry => entry.Id == inspectedSource))
            inspectedSource = null;
        sourceHeading.Text = $"融合来源 · {active.Length - (sources.First is null ? 0 : 1)}";
        directionRing.Height = LogicalToDeviceUnits(active.Length < 2 ? 170 : 250);
        if (!previewReady)
            ShowInitialDirections();
        grid.ShowFusionSources(active);

        sourceList.SuspendLayout();
        sourceTips.RemoveAll();
        foreach (var card in sourceCards)
            card.Dispose();
        sourceCards.Clear();
        for (int slot = 0; slot < sources.SlotCount; slot++)
        {
            if (slot < 2 || sources.At(slot) is not null)
                AddSourceCard(slot);
        }
        if (sources.NextOpen >= 2)
            AddSourceCard(sources.NextOpen);
        LayoutSourceCards();
        sourceList.ResumeLayout(performLayout: true);
        if (added is not null && sourceCards.Find(card => card.Entry == added) is { } cardToReveal)
            sourceScroll.Reveal(cardToReveal);
        RefreshSourceChoice();
    }

    internal void ShowFraming(bool body)
    {
        whole = body;
        UpdateViewButtons();
        grid.ShowFraming(body);
        InvalidateSlots();
    }

    private void UpdateViewButtons()
    {
        StyleView(headView, !whole);
        StyleView(bodyView, whole);

        void StyleView(Button button, bool selected)
        {
            button.BackColor = Enabled && selected ? StudioStyle.Selected : StudioStyle.Raised;
            button.ForeColor = Enabled ? (selected ? StudioStyle.Accent : StudioStyle.Text) : StudioStyle.Quiet;
        }
    }

    private void ChangeView(bool body)
    {
        ShowFraming(body);
        FramingRequested?.Invoke(body);
    }

    internal IEnumerable<LibraryCharacter> WantedImages()
    {
        foreach (var entry in visibleSlots.Entries)
            yield return entry;
        foreach (var entry in grid.WantedImages())
            yield return entry;
    }

    internal bool HasImage(LibraryCharacter entry) => grid.HasImage(entry);
    internal Bitmap? Portrait(LibraryCharacter entry) => SlotImage(entry, false);

    internal void ShowDirections(LibraryCharacter[] sources, int[] order, int page, bool body) =>
        directionRing.ShowDirections(sources, order, page, body, ready: true, chooseBase: false, lockedBase);

    internal void ShowDirectionMotion(FusionRingMotion? motion) => directionRing.ShowMotion(motion);

    private void ShowInitialDirections()
        => ShowInitialPage(0);

    internal void ShowInitialPage(int page)
    {
        var active = visibleSlots.Entries;
        int group = Math.Clamp(page, 0, Math.Max(0, (active.Length - 1) / FusionDataPanel.DirectionsPerPage));
        directionRing.ShowDirections(active, Enumerable.Range(0, active.Length).ToArray(), group,
            forBody: false, ready: false, chooseBase: visibleSlots.First is null, lockedBase);
    }

    internal void SetImage(LibraryCharacter entry, FusionPresetImages source)
    {
        grid.SetImage(entry, source, WantedImages());
        foreach (var card in sourceCards)
            if (card.Entry == entry) card.Invalidate();
        directionRing.RefreshPortrait(entry);
    }

    internal void Clear()
    {
        search.Clear();
        saveRow.Visible = false;
        entries = [];
        grid.Clear();
        SetArmedSlot(null);
        inspectedSource = null;
        directionsView.Checked = true;
        ShowSlots(new());
        ShowCurrentBaseMode(false, false, false);
        SetHint("");
        ShowFraming(false);
    }

    private Bitmap? SlotImage(LibraryCharacter entry, bool body) =>
        images.TryGetValue(entry, out var pair) ? (body ? pair.Body : pair.Head) : null;

    private void AddSourceCard(int slot)
    {
        var entry = visibleSlots.At(slot);
        bool locked = lockedBase && slot == 0;
        string key = slot switch { 0 => "A", 1 => "B", 2 => "C", _ => (slot + 1).ToString() };
        string role = entry is not null ? SourceRole(slot) : slot == 0 ? "选择底模" : "添加来源";
        var card = new SourceCard(slot, role, entry, locked, source => SlotImage(source, whole))
        {
            Name = "fusionSource" + key,
            AccessibleName = entry is null ? role : $"{role} · {entry.Name}"
        };
        var remove = StudioStyle.Button("×");
        remove.Name = "fusionSourceClear" + key;
        remove.AccessibleName = $"移除 {entry?.Name ?? role}";
        remove.AutoSize = false;
        remove.Padding = Padding.Empty;
        remove.Margin = Padding.Empty;
        remove.Visible = entry is not null && !locked;
        card.Controls.Add(remove);
        card.SizeChanged += (_, _) =>
        {
            int side = LogicalToDeviceUnits(22), inset = LogicalToDeviceUnits(3);
            remove.Bounds = new Rectangle(card.Width - side - inset, inset, side, side);
        };
        remove.Click += (_, _) =>
        {
            SetArmedSlot(null);
            ClearRequested?.Invoke(slot);
        };
        card.Click += (_, _) =>
        {
            if (entry is not null && previewReady)
                InspectSource(entry.Id);
            else if (!locked)
            {
                SetArmedSlot(slot);
                FocusPresetSearch();
            }
        };
        card.Enter += (_, _) => sourceScroll.Reveal(card);
        if (!locked)
            WireDrop(card, id => CanAddSource(id) || entry?.Id == id, id => AssignSource(slot, id));
        if (!locked && entry is not null)
            card.ContextMenuStrip = sourceMenu;
        sourceTips.SetToolTip(card, entry is null ? role : locked ? $"{entry.Name} · 点击查看配比" :
            $"{entry.Name} · 点击看配比，右击更换");
        sourceTips.SetToolTip(remove, remove.AccessibleName);
        sourceCards.Add(card);
        sourceList.Controls.Add(card);
    }

    private static string SourceRole(int index) => index == 0 ? "底模" : $"来源 {index}";

    private bool CanAddSource(Guid id) => !visibleSlots.Entries.Any(source => source.Id == id);

    internal bool FocusPresetSearch()
    {
        if (!search.Visible || !search.Enabled)
            return false;
        RevealInSidebar(search);
        if (!search.Focus())
            return false;
        search.SelectAll();
        return true;
    }

    internal void PickReplacement(Guid id)
    {
        if (sourceCards.Find(card => card.Entry?.Id == id) is not { } target || lockedBase && target.Slot == 0)
            return;
        SetArmedSlot(target.Slot);
        FocusPresetSearch();
    }

    internal bool CancelSourceChoice()
    {
        if (armedSlot is null)
            return false;
        SetArmedSlot(null);
        return true;
    }

    private void InspectSource(Guid id)
    {
        ShowInspectedSource(id);
        InspectSourceRequested?.Invoke(id);
    }

    internal void ShowInspectedSource(Guid id)
    {
        if (inspectedSource == id && armedSlot is null) return;
        inspectedSource = id;
        SetArmedSlot(null);
    }

    private void RevealInSidebar(Control control)
    {
        for (Control? parent = Parent; parent is not null; parent = parent.Parent)
            if (parent is BodyParameterScroller scroller)
            {
                scroller.Reveal(control);
                break;
            }
    }

    private void AddSource(Guid id)
    {
        if (CanAddSource(id))
        {
            SetArmedSlot(null);
            AddSourceRequested?.Invoke(id);
        }
    }

    private void AssignSource(int slot, Guid id)
    {
        SetArmedSlot(null);
        AssignmentRequested?.Invoke(slot, id);
    }

    private void WireDrop(Control control, Func<Guid, bool> canDrop, Action<Guid> drop, Action<bool>? target = null)
    {
        control.AllowDrop = true;
        control.DragEnter += Preview;
        if (target is not null)
        {
            control.DragOver += Preview;
            control.DragLeave += (_, _) => target(false);
        }
        control.DragDrop += (_, e) =>
        {
            target?.Invoke(false);
            if (DroppedPreset(e.Data) is { } id && canDrop(id))
                drop(id);
        };

        void Preview(object? sender, DragEventArgs e)
        {
            e.Effect = DroppedPreset(e.Data) is { } id && canDrop(id) ? DragDropEffects.Copy : DragDropEffects.None;
            target?.Invoke(e.Effect != DragDropEffects.None);
        }
    }

    private void SetArmedSlot(int? slot)
    {
        armedSlot = slot;
        RefreshSourceChoice();
    }

    private void RefreshSourceChoice()
    {
        cancelTarget.Visible = armedSlot.HasValue;
        grid.ShowReplacement(armedSlot is { } target && visibleSlots.At(target) is not null);
        hint.Text = armedSlot is not { } slot ? idleHint : visibleSlots.At(slot) is not null
            ? $"从人物库选择替换{SourceRole(slot)}的人物，Esc 取消。" : slot == 0 ? "从人物库选择底模。" : "从人物库选择要加入的来源。";
        foreach (var card in sourceCards)
        {
            bool selected = armedSlot is { } armed ? card.Slot == armed : inspectedSource.HasValue && card.Entry?.Id == inspectedSource;
            if (card.Selected == selected) continue;
            card.Selected = selected;
            card.Invalidate();
        }
    }

    private void LayoutSourceCards()
    {
        int step = LogicalToDeviceUnits(48) + LogicalToDeviceUnits(4);
        int rows = (sourceCards.Count + SourceColumns - 1) / SourceColumns;
        sourceList.Height = Math.Max(1, rows * step);
        sourceScroll.Height = Math.Max(1, Math.Min(rows, VisibleSourceRows) * step);
        FitSourceCards();
    }

    private void FitSourceCards()
    {
        int height = LogicalToDeviceUnits(48), gap = LogicalToDeviceUnits(4);
        int width = Math.Max(1, sourceList.Width / SourceColumns - gap);
        sourceList.SuspendLayout();
        foreach (var card in sourceCards)
        {
            card.Margin = new Padding(0, 0, gap, gap);
            card.Size = new Size(width, height);
        }
        sourceList.ResumeLayout(performLayout: true);
    }

    private void InvalidateSlots()
    {
        foreach (var card in sourceCards)
            card.Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            sourceTips.Dispose();
            sourceMenu.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class BoardLabel : Label
    {
        internal BoardLabel(string text, Color color, float? headingSize = null)
        {
            Text = text;
            ForeColor = color;
            AutoSize = true;
            Margin = Padding.Empty;
            if (headingSize is { } size)
            {
                var heading = new Font("Segoe UI", size, FontStyle.Bold);
                Font = heading;
                Disposed += (_, _) => heading.Dispose();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled)
                base.OnPaint(e);
            else
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, StudioStyle.Quiet,
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
        }
    }

    private sealed class SourceCard : Button
    {
        internal int Slot { get; }
        internal LibraryCharacter? Entry { get; }
        internal bool Selected;
        private readonly string role;
        private readonly bool locked;
        private readonly Func<LibraryCharacter, Bitmap?> imageFor;

        internal SourceCard(int slot, string role, LibraryCharacter? entry, bool locked, Func<LibraryCharacter, Bitmap?> imageFor)
        {
            Slot = slot;
            Entry = entry;
            this.role = role;
            this.locked = locked;
            this.imageFor = imageFor;
            Text = entry?.Name ?? role;
            FlatStyle = FlatStyle.Flat;
            BackColor = StudioStyle.Surface;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(StudioStyle.Surface);
            var box = Rectangle.Inflate(ClientRectangle, -1, -1);
            if (box.Width <= 0 || box.Height <= 0)
                return;
            var tint = Entry is null ? StudioStyle.Accent : FusionDataPanel.Tint(Slot);
            StudioStyle.PaintTile(graphics, box, Selected ? StudioStyle.Selected : StudioStyle.Raised,
                Selected ? StudioStyle.Accent : StudioStyle.Edge, LogicalToDeviceUnits(6));
            int gap = LogicalToDeviceUnits(6), side = Math.Max(1, Height - 2 * gap);
            var portrait = new Rectangle(gap, gap, side, side);
            if (Entry is { } entry && imageFor(entry) is { } image)
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(image, portrait);
            }
            else
                TextRenderer.DrawText(graphics, Entry is null ? "＋" : "···", Font, portrait, tint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            int textLeft = portrait.Right + gap;
            int command = Entry is null ? gap : LogicalToDeviceUnits(27);
            int width = Math.Max(1, Width - textLeft - command);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(graphics, role, Font, new Rectangle(textLeft, gap, width, Font.Height), tint, flags);
            TextRenderer.DrawText(graphics, Entry?.Name ?? "从预设库选择", Font,
                new Rectangle(textLeft, gap + Font.Height + 1, Math.Max(1, Width - textLeft - gap), Font.Height),
                Entry is null ? StudioStyle.Muted : StudioStyle.Text, flags);
            if (locked)
                TextRenderer.DrawText(graphics, "锁", Font,
                    new Rectangle(Width - command, gap, command - gap, Font.Height), StudioStyle.Muted, flags);
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(box, -2, -2));
        }
    }
}
