namespace HumanDuck;

internal enum FusionDataScope { Point, Head, Body }

internal sealed record FusionDataEdit(FusionHandle? Point, bool Body, FusionBlendMode Mode, int Source, int Percent,
    IReadOnlySet<int> Locked);

internal sealed class FusionDataPanel : UserControl
{
    private readonly RadioButton[] scopes = [StudioStyle.Choice("本点", true), StudioStyle.Choice("头部", false),
        StudioStyle.Choice("身体", false)];
    private readonly ComboBox track = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    internal FusionRegionPicker RegionPicker { get; } = new();
    internal event Action? ScopeChanged;
    private readonly Label participants = StudioStyle.Heading("参与人物", 10);
    private readonly FusionReadout status = new(StudioStyle.Muted);
    private readonly CheckBox onlyUsed = BodyParameterStyle.Toggle("隐藏 0%", "fusionDataUsedOnly");
    private readonly PaneWidthStack weights = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
    private readonly BodyParameterScroller scroller;
    private readonly List<FusionContributorCard> rows = [];
    private readonly ToolTip tips = new();
    private FusionScrubber? activeSlider;
    private bool cancelSlider;
    internal event Action? ShareDragStarted;
    internal event Action<bool>? ShareDragFinished;
    internal Func<LibraryCharacter, Bitmap?>? PortraitFor { get; set; }
    private readonly List<Guid> headDirections = [], bodyDirections = [];
    private int headPage, bodyPage;
    // Six portraits fit the sidebar at its minimum editing width, including their labels.
    internal const int DirectionsPerPage = 6;
    private readonly ContextMenuStrip directionMenu = new() { Renderer = StudioStyle.Renderer };
    private readonly Dictionary<(FusionHandle? Point, bool Body, FusionBlendMode Mode), HashSet<Guid>> locked = [];
    private readonly FusionShareBar shareBar = new();
    private LibraryCharacter[] sources = [];
    private bool[] bodyAvailability = [];
    private FusionPalette? palette;
    private FusionHandle? selectedPoint;
    private FusionDataScope scope;
    private FusionBlendMode headMode, bodyMode;
    private Guid? inspectedSource;
    private bool syncing, dragging, holdFilteredRows;
    private int unlockedAvailable;

    internal event Action<FusionDataEdit>? EditRequested;
    internal event Action<LibraryCharacter>? ReplaceRequested;
    internal event Action<bool, FusionBlendMode>? ModeRequested;
    internal event Action? CloseRequested;
    internal event Action? DirectionsChanged;
    internal event Action<bool, string, LibraryCharacter>? DirectionPlaced;
    internal event Action<Guid>? SourceInspected;
    internal Guid? InspectedSource => inspectedSource;
    internal bool MatchesSources(LibraryCharacter[] entries) => sources.SequenceEqual(entries);

    internal FusionPercentages? ReadWeights(FusionHandle? point, bool body, FusionBlendMode mode)
    {
        var track = palette?.ForMode(mode);
        return point is { } handle ? track?.At(handle) : track?.Default(body);
    }

    internal FusionDataPanel()
    {
        Name = "fusionDataPanel";
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        Padding = new Padding(10);
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var title = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 8) };
        title.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        title.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var heading = StudioStyle.Heading("融合配比", 11);
        heading.Anchor = AnchorStyles.Left;
        var close = StudioStyle.Button("收起");
        close.Name = "fusionDataClose";
        close.Padding = new Padding(6, 1, 6, 1);
        close.Margin = Padding.Empty;
        close.Click += (_, _) => CloseRequested?.Invoke();
        title.Controls.Add(heading, 0, 0);
        title.Controls.Add(close, 1, 0);
        header.Controls.Add(title);
        var tabs = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = scopes.Length,
            Margin = new Padding(0, 0, 0, 7) };
        for (int index = 0; index < scopes.Length; index++)
        {
            var value = (FusionDataScope)index;
            var tab = scopes[index];
            tab.Name = $"fusionData{value}";
            tab.Dock = DockStyle.Fill;
            tab.Margin = new Padding(0, 0, index == scopes.Length - 1 ? 0 : 3, 0);
            tabs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / scopes.Length));
            tab.CheckedChanged += (_, _) =>
            {
                if (!syncing && tab.Checked && scope != value)
                {
                    scope = value;
                    RefreshValues();
                    ScopeChanged?.Invoke();
                }
            };
            tabs.Controls.Add(tab, index, 0);
        }
        header.Controls.Add(tabs);
        track.Name = "fusionDataTrack";
        track.AccessibleName = "当前范围的融合模式";
        track.Items.AddRange(["形状与骨架", "形状", "骨架"]);
        track.SelectedIndex = 0;
        track.Margin = new Padding(0, 0, 0, 7);
        track.SelectedIndexChanged += (_, _) =>
        {
            if (syncing)
                return;
            var (_, body, _) = EditingScope();
            var mode = (FusionBlendMode)track.SelectedIndex;
            if (body) bodyMode = mode;
            else headMode = mode;
            ModeRequested?.Invoke(body, mode);
            RefreshValues();
        };
        StudioStyle.Input(track);
        var coverage = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 2, 0, 4) };
        coverage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        coverage.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        coverage.Controls.Add(RegionPicker, 0, 0);
        track.Width = LogicalToDeviceUnits(120);
        track.Dock = DockStyle.None;
        track.Anchor = AnchorStyles.Right;
        track.Margin = Padding.Empty;
        coverage.Controls.Add(track, 1, 0);
        header.Controls.Add(coverage);
        shareBar.InspectRequested += InspectSource;
        header.Controls.Add(shareBar);
        status.Margin = new Padding(0, 3, 0, 0);
        header.Controls.Add(status);
        onlyUsed.CheckedChanged += (_, _) => RefreshValues();
        var people = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 1, 0, 6) };
        people.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        people.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        participants.Anchor = AnchorStyles.Left;
        onlyUsed.Anchor = AnchorStyles.Right;
        onlyUsed.Margin = Padding.Empty;
        people.Controls.Add(participants, 0, 0);
        people.Controls.Add(onlyUsed, 1, 0);
        header.Controls.Add(people);
        weights.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroller = new BodyParameterScroller(weights) { Dock = DockStyle.Fill, Name = "fusionDataScroll" };
        Controls.Add(scroller);
        Controls.Add(header);
    }

    internal void ShowSources(LibraryCharacter[] next, bool[] available, bool newSession)
    {
        if (newSession)
        {
            locked.Clear();
            headDirections.Clear();
            bodyDirections.Clear();
            headPage = bodyPage = 0;
            selectedPoint = null;
            inspectedSource = null;
            dragging = holdFilteredRows = false;
            scope = FusionDataScope.Head;
            scopes[(int)scope].Checked = true;
            onlyUsed.Checked = false;
        }
        if (sources.SequenceEqual(next) && bodyAvailability.SequenceEqual(available))
            return;
        sources = next;
        shareBar.ShowPeople(next);
        bodyAvailability = available;
        headDirections.RemoveAll(id => !sources.Any(source => source.Id == id));
        bodyDirections.RemoveAll(id => !sources.Any(source => source.Id == id));
        if (!sources.Any(source => source.Id == inspectedSource))
            inspectedSource = null;
        participants.Text = $"参与人物 · {sources.Length}";
        BuildRows();
        RefreshValues();
    }

    internal void ShowRatios(FusionRatios ratios)
    {
        if (sources.Length < 2)
            return;
        bool sameCount = palette?.Count == sources.Length;
        palette = FusionPalette.Read(ratios, sources.Length);
        RefreshValues(weightsOnly: sameCount);
    }

    internal void ShowFrameScope(bool body)
    {
        scope = body ? FusionDataScope.Body : FusionDataScope.Head;
        ShowScope(null, FusionDragScope.Family, dragActive: false);
    }

    internal void ShowScope(FusionHandle? point, FusionDragScope gestureScope, bool dragActive)
    {
        selectedPoint = point;
        dragging = holdFilteredRows = dragActive;
        if (point.HasValue)
            scope = gestureScope == FusionDragScope.Point ? FusionDataScope.Point :
                point.Value.Body.HasValue ? FusionDataScope.Body : FusionDataScope.Head;
        else if (scope == FusionDataScope.Point)
            scope = FusionDataScope.Head;
        scopes[(int)scope].Checked = true;
        RefreshValues();
    }

    internal void SetDragModes(FusionBlendMode head, FusionBlendMode body)
    {
        headMode = head;
        bodyMode = body;
        RefreshValues();
    }

    internal void HoldFilteredRows(bool hold)
    {
        holdFilteredRows = hold;
        if (!hold && onlyUsed.Checked) RefreshValues();
    }

    internal void InspectSource(Guid id)
    {
        int index = Array.FindIndex(sources, item => item.Id == id);
        if (index < 0)
            return;
        inspectedSource = id;
        bool body = EditingScope().Body;
        int position = Array.IndexOf(Directions(body), index);
        if (position >= 0)
        {
            if (body) bodyPage = position / DirectionsPerPage;
            else headPage = position / DirectionsPerPage;
        }
        if (!rows[index].Visible && onlyUsed.Checked) onlyUsed.Checked = false;
        else RefreshValues();
        scroller.Reveal(rows[index]);
        SourceInspected?.Invoke(id);
        DirectionsChanged?.Invoke();
    }

    internal int[] Directions(bool body)
    {
        var available = Enumerable.Range(0, sources.Length).Where(index => !body || bodyAvailability[index]);
        var indices = available.ToDictionary(index => sources[index].Id);
        return (body ? bodyDirections : headDirections).Where(indices.ContainsKey).Select(id => indices[id])
            .Concat(indices.Values).Distinct().ToArray();
    }

    internal int Page(bool body, int total) => Math.Clamp(body ? bodyPage : headPage, 0, Math.Max(0, (total - 1) / DirectionsPerPage));

    internal int[] VisibleDirections(bool body)
    {
        var ordered = Directions(body);
        return ordered.Skip(Page(body, ordered.Length) * DirectionsPerPage).Take(DirectionsPerPage).ToArray();
    }

    internal void ShowPage(bool body, int page)
    {
        if (dragging)
            return;
        if (body) bodyPage = page; else headPage = page;
        RefreshValues();
        DirectionsChanged?.Invoke();
    }

    internal void RevealDirection(Guid id, bool body)
    {
        int position = Array.FindIndex(Directions(body), index => sources[index].Id == id);
        if (position >= 0)
            ShowPage(body, position / DirectionsPerPage);
    }

    internal void PlaceAddedSource(Guid id, int? insertion, bool body)
    {
        var ordered = Directions(body).Select(index => sources[index].Id).ToList();
        if (!ordered.Remove(id))
            return;
        int position = Math.Clamp(insertion ?? ordered.Count, 0, ordered.Count);
        ordered.Insert(position, id);
        var directions = body ? bodyDirections : headDirections;
        directions.Clear();
        directions.AddRange(ordered);
        ShowPage(body, position / DirectionsPerPage);
    }

    internal FusionDirectionLayout? CaptureDirections() => headDirections.Count == 0 && bodyDirections.Count == 0
        ? null : new(headDirections.ToArray(), bodyDirections.ToArray());

    internal void RestoreDirections(FusionDirectionLayout layout)
    {
        headDirections.Clear();
        headDirections.AddRange((layout.Head ?? []).Where(id => sources.Any(source => source.Id == id)).Distinct());
        bodyDirections.Clear();
        var compatible = sources.Where((_, index) => bodyAvailability[index]).Select(source => source.Id).ToHashSet();
        bodyDirections.AddRange((layout.Body ?? []).Where(compatible.Contains).Distinct());
        RefreshValues();
        DirectionsChanged?.Invoke();
    }

    internal void SetDirection(int position, Guid id, bool body)
    {
        if (dragging)
            return;
        int[] ordered = Directions(body);
        int start = Page(body, ordered.Length) * DirectionsPerPage;
        int local = position;
        position += start;
        int source = Array.FindIndex(sources, entry => entry.Id == id);
        if (position < 0 || position >= ordered.Length || source < 0 || body && !bodyAvailability[source] ||
            ordered[position] == source)
            return;
        int previous = Array.IndexOf(ordered, source);
        if (previous >= 0)
            ordered[previous] = ordered[position];
        ordered[position] = source;
        var directions = body ? bodyDirections : headDirections;
        directions.Clear();
        directions.AddRange(ordered.Select(index => sources[index].Id));
        RefreshValues();
        DirectionsChanged?.Invoke();
        DirectionPlaced?.Invoke(body, FusionCircle.SlotName(local, Math.Min(DirectionsPerPage, ordered.Length - start)), sources[source]);
    }

    internal IReadOnlySet<int> Locked(FusionHandle? point, bool body, FusionBlendMode mode)
    {
        var ids = locked.GetValueOrDefault((point, body, mode));
        return ids is null || ids.Count == 0 ? new HashSet<int>() :
            Enumerable.Range(0, sources.Length).Where(index => ids.Contains(sources[index].Id)).ToHashSet();
    }

    internal (FusionHandle? Point, bool Body, FusionBlendMode Mode) EditingScope()
    {
        var point = scope == FusionDataScope.Point ? selectedPoint : null;
        bool body = scope == FusionDataScope.Body || point?.Body.HasValue == true;
        return (point, body, body ? bodyMode : headMode);
    }

    private void ChooseDirection(Control anchor, int source, Guid id)
    {
        bool body = EditingScope().Body;
        int[] directions = VisibleDirections(body);
        foreach (var item in directionMenu.Items.Cast<ToolStripItem>().ToArray())
            item.Dispose();
        for (int index = 0; index < directions.Length; index++)
        {
            int position = index;
            var option = new ToolStripMenuItem(FusionCircle.SlotName(position, directions.Length))
            {
                Checked = directions[position] == source
            };
            option.Click += (_, _) => SetDirection(position, id, body);
            directionMenu.Items.Add(option);
        }
        directionMenu.Show(anchor, new Point(0, anchor.Height));
    }

    internal void RefreshPortrait(LibraryCharacter entry) =>
        rows.FirstOrDefault(row => row.Entry == entry)?.RefreshPortrait();

    internal bool CancelShareDrag()
    {
        if (activeSlider is not { } slider) return false;
        cancelSlider = true;
        slider.Capture = false;
        return true;
    }

    private void BuildRows()
    {
        weights.SuspendLayout();
        foreach (var row in rows)
            row.Dispose();
        rows.Clear();
        for (int index = 0; index < sources.Length; index++)
        {
            int source = index;
            var data = sources[index];
            var row = new FusionContributorCard(data, index, entry => PortraitFor?.Invoke(entry), tips);
            var guard = row.Locked;
            var number = row.Percent;
            var slider = row.Slider;
            _ = new PercentEditWindow(number.Controls.OfType<TextBox>().Single());
            rows.Add(row);
            weights.Controls.Add(row);
            foreach (var control in new Control[] { guard, number, slider, row.Pin, row.Replace })
                control.Enter += (_, _) => scroller.Reveal(control);

            number.ValueChanged += (_, _) => EditValue((int)number.Value);
            slider.ValueChanged += (_, _) => EditValue(slider.Value);
            slider.ScrubStarted += () =>
            {
                activeSlider = slider;
                HoldFilteredRows(true);
                ShareDragStarted?.Invoke();
            };
            slider.ScrubCompleted += () =>
            {
                activeSlider = null;
                ShareDragFinished?.Invoke(!cancelSlider);
                cancelSlider = false;
                HoldFilteredRows(false);
            };

            void EditValue(int value)
            {
                if (syncing || palette is null || dragging) return;
                var (point, body, mode) = EditingScope();
                EditRequested?.Invoke(new(point, body, mode, source, value, Locked(point, body, mode)));
                if (ReadWeights(point, body, mode) is not { } accepted) return;
                syncing = true;
                try
                {
                    if (number.Value != accepted[source]) number.Value = accepted[source];
                    slider.Value = accepted[source];
                }
                finally { syncing = false; }
            }

            guard.CheckedChanged += (_, _) =>
            {
                if (syncing)
                    return;
                var key = EditingScope();
                if (!locked.TryGetValue(key, out var ids))
                    locked[key] = ids = [];
                if (guard.Checked) ids.Add(data.Id);
                else ids.Remove(data.Id);
                RefreshValues();
            };
            row.Pin.Click += (_, _) => ChooseDirection(row.Pin, source, data.Id);
            row.Replace.Click += (_, _) => ReplaceRequested?.Invoke(data);
        }
        weights.ResumeLayout();
    }

    private void RefreshValues(bool weightsOnly = false)
    {
        if (palette is null || palette.Count != sources.Length)
            return;
        var key = EditingScope();
        var (point, body, mode) = key;
        var values = Mix(palette.ForMode(mode));
        var skeleton = Mix(palette.ForMode(FusionBlendMode.Skeleton));
        var locks = locked.GetValueOrDefault(key);
        var previous = shareBar.Values;
        int[] directions = weightsOnly ? [] : VisibleDirections(body);
        syncing = true;
        try
        {
            if (!weightsOnly)
            {
                unlockedAvailable = Enumerable.Range(0, sources.Length).Count(index =>
                    (!body || bodyAvailability[index]) && locks?.Contains(sources[index].Id) != true);
                track.SelectedIndex = (int)mode;
                for (int index = 0; index < scopes.Length; index++)
                    scopes[index].Enabled = index != (int)FusionDataScope.Point || selectedPoint.HasValue;
                RegionPicker.ShowTarget(point, body);
            }
            var separateBones = mode == FusionBlendMode.Both && !values.Equals(skeleton) ? skeleton : null;
            status.Text = unlockedAvailable < 2 && locks is { Count: > 0 } ? "至少解锁两个人物才可调整配比" :
                separateBones is not null ? "数值显示形状，可切换骨架" :
                point is { } handle && !palette.ForMode(mode).HasOverride(handle) ? "使用该区域的默认配比" : "";
            int inspected = inspectedSource is { } idToFind ? Array.FindIndex(sources, source => source.Id == idToFind) : -1;
            shareBar.ShowShares(values, separateBones, inspected);
            int lockedTotal = locks is { Count: > 0 } ? Enumerable.Range(0, sources.Length).Where(i => locks.Contains(sources[i].Id)).Sum(i => values[i]) : 0;
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (!weightsOnly || (onlyUsed.Checked && !holdFilteredRows))
                    row.Visible = !onlyUsed.Checked || values[index] != 0 ||
                        mode == FusionBlendMode.Both && skeleton[index] != 0;
                if (!weightsOnly || previous is null || previous.Count != values.Count || previous[index] != values[index])
                {
                    row.Percent.Value = values[index];
                    row.Slider.Value = values[index];
                }
                row.Stepper.SetLimit(100 - lockedTotal);
                if (weightsOnly) continue;
                bool available = !body || bodyAvailability[index];
                var id = sources[index].Id;
                row.BackColor = inspectedSource == id ? StudioStyle.Selected : StudioStyle.Raised;
                row.Locked.Checked = locks?.Contains(id) == true;
                row.Locked.Enabled = available;
                row.Slider.Enabled = row.Stepper.Enabled = available && !row.Locked.Checked && unlockedAvailable > 1;
                int position = Array.IndexOf(directions, index);
                string role = index == 0 ? "底模" : "来源";
                string direction = position < 0 ? "设置方向" : FusionCircle.SlotName(position, directions.Length);
                row.Pin.Text = available ? $"{role} · {direction} ▾" : $"{role} · 仅头部";
                row.Pin.ForeColor = position >= 0 ? StudioStyle.Accent : StudioStyle.Text;
                row.Pin.Enabled = available && directions.Any(other => other != index);
            }
        }
        finally { syncing = false; }

        FusionPercentages Mix(FusionPaletteTrack layer) => point is { } handle ? layer.At(handle) : layer.Default(body);
    }

    internal static Color Tint(int source) => source switch
    {
        0 => StudioStyle.First, 1 => StudioStyle.Second, 2 => StudioStyle.Third,
        _ => Color.FromArgb(155 + (source * 31) % 88, 151 + (source * 19) % 80, 181 + (source * 11) % 74)
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            directionMenu.Dispose();
            tips.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class PercentEditWindow : NativeWindow
    {
        private readonly TextBox edit;
        internal PercentEditWindow(TextBox edit)
        {
            this.edit = edit;
            edit.HandleCreated += (_, _) => AssignHandle(edit.Handle);
            edit.HandleDestroyed += (_, _) => ReleaseHandle();
            if (edit.IsHandleCreated) AssignHandle(edit.Handle);
        }

        protected override void WndProc(ref Message m)
        {
            // A quick click back after Tab arrives as WM_LBUTTONDBLCLK, bypassing the edit's normal focus-on-press.
            if (m.Msg == 0x0203 && !edit.Focused) edit.Focus();
            base.WndProc(ref m);
        }
    }

}

internal sealed class FusionSourcePicker : Button
{
    internal event Action<Guid>? AddRequested;
    internal event Action? BrowseRequested;

    internal FusionSourcePicker()
    {
        Name = "fusionBrowseSources";
        Text = "＋ 来源";
        AccessibleName = "查找融合来源";
        AccessibleDescription = "可拖入预设继续添加，也可按 Ctrl+F 查找预设。";
        StudioStyle.StyleButton(this);
        Padding = Padding.Empty;
        AllowDrop = true;
        Click += (_, _) => BrowseRequested?.Invoke();
        DragEnter += (_, e) => e.Effect = PresetGallery.DraggedId(e.Data).HasValue ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) =>
        {
            if (PresetGallery.DraggedId(e.Data) is { } id)
                AddRequested?.Invoke(id);
        };
    }

    protected override void OnPaint(PaintEventArgs e) => StudioStyle.PaintButton(this, e);

}
