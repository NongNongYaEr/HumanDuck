namespace HumanDuck;

internal sealed class CharacterPresetPanel : UserControl
{
    private readonly TextBox search = new() { Name = "characterPresetSearch", Dock = DockStyle.Fill,
        PlaceholderText = "搜索预设", AccessibleName = "搜索预设" };
    private readonly Button apply = StudioStyle.Button("应用预设", primary: true);
    private readonly Button save = StudioStyle.Button("＋ 新建预设");
    private readonly Button undo = StudioStyle.Button("撤销应用");
    private readonly Button redo = StudioStyle.Button("重做应用");
    private readonly Label hint = StudioStyle.Label("", StudioStyle.Muted);
    private readonly PresetFilterBar filters;
    private LibraryCharacter? selection;

    internal PresetGallery Gallery { get; } = new("characterPreset_");
    internal event Action<LibraryCharacter>? ApplyRequested;
    internal event Action? ReloadRequested, SaveRequested, BrowseImportRequested;
    internal event Action<string>? FileImportRequested;
    internal event Action<bool>? HistoryRequested;

    internal bool FocusSearch() => StudioSearchField.FocusQuery(search);

    internal CharacterPresetPanel()
    {
        Name = "characterPresetsPage";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        Padding = new Padding(12, 4, 12, 10);

        var header = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Top,
            Padding = new Padding(0, 0, 0, 7) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var import = StudioStyle.Button("导入人物包…");
        import.Name = "characterPresetImport";
        import.Click += (_, _) => BrowseImportRequested?.Invoke();
        save.Name = "characterPresetNew";
        save.AccessibleName = "保存当前整人为新预设";
        save.Click += (_, _) => SaveRequested?.Invoke();
        var libraryActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        libraryActions.Controls.AddRange([save, import]);
        header.Controls.Add(libraryActions, 0, 0);
        header.SetColumnSpan(libraryActions, 3);
        var searchField = new StudioSearchField(search) { Margin = new Padding(0, 0, 6, 5) };
        header.Controls.Add(searchField, 0, 1);
        header.SetColumnSpan(searchField, 2);
        var options = new StudioGlyphButton(StudioIcon.Settings) { AutoSize = false,
            Size = LogicalToDeviceUnits(new Size(32, 32)) };
        options.Name = "characterPresetViewOptions";
        options.AccessibleName = "缩略图显示选项";
        options.Margin = new Padding(0, 0, 0, 4);
        header.Controls.Add(options, 2, 1);
        var viewMenu = MakeMenu();
        var normal = new ToolStripMenuItem("标准缩略图") { Name = "characterPresetNormalCards", Checked = true };
        var large = new ToolStripMenuItem("大缩略图") { Name = "characterPresetLargeCards" };
        normal.Click += (_, _) => SetCardSize(false);
        large.Click += (_, _) => SetCardSize(true);
        viewMenu.Items.AddRange([normal, large, new ToolStripSeparator()]);
        viewMenu.Items.Add("刷新预设列表", null, (_, _) => ReloadRequested?.Invoke());
        options.Click += (_, _) => viewMenu.Show(options, new Point(0, options.Height));
        var head = StudioStyle.Choice("头像", true);
        var body = StudioStyle.Choice("整身", false);
        head.Name = "characterPresetHeadView";
        body.Name = "characterPresetBodyView";
        head.CheckedChanged += (_, _) => { if (head.Checked) Gallery.SetDefaultBodyView(false); };
        body.CheckedChanged += (_, _) => { if (body.Checked) Gallery.SetDefaultBodyView(true); };
        var viewModes = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        viewModes.Controls.AddRange([head, body]);
        header.Controls.Add(viewModes, 0, 2);
        header.SetColumnSpan(viewModes, 2);
        var count = StudioStyle.Label("", StudioStyle.Muted);
        count.Name = "characterPresetCount";
        count.Anchor = AnchorStyles.Right;
        header.Controls.Add(count, 2, 2);
        filters = new(Gallery, "characterPreset");
        header.Controls.Add(filters, 0, 3);
        header.SetColumnSpan(filters, 3);
        Gallery.ResultsChanged += () =>
        {
            count.Text = $"{Gallery.ResultCount} 项";
            if (selection is null || !Gallery.HasResult(selection))
                SelectEntry(null);
        };

        var footer = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1,
            Padding = new Padding(0, 7, 0, 0) };
        hint.Name = "characterPresetStatus";
        footer.Controls.Add(hint);
        undo.Name = "characterPresetUndo";
        redo.Name = "characterPresetRedo";
        undo.AccessibleDescription = "撤销应用预设，Ctrl+Z";
        redo.AccessibleDescription = "重做应用预设，Ctrl+Y";
        var actions = new TableLayoutPanel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(36), ColumnCount = 3,
            Margin = new Padding(0, 6, 0, 0) };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        undo.AutoSize = redo.AutoSize = apply.AutoSize = false;
        undo.Dock = redo.Dock = DockStyle.Fill;
        undo.Margin = redo.Margin = new Padding(0, 0, 6, 0);
        actions.Controls.Add(undo, 0, 0);
        actions.Controls.Add(redo, 1, 0);
        apply.Name = "characterPresetApply";
        apply.Dock = DockStyle.Fill;
        apply.Margin = Padding.Empty;
        actions.Controls.Add(apply, 2, 0);
        footer.Controls.Add(actions);

        Gallery.Dock = DockStyle.Fill;
        Gallery.BackColor = StudioStyle.Surface;
        Controls.Add(Gallery);
        Controls.Add(footer);
        Controls.Add(header);
        SizeChanged += (_, _) => FitFooter();
        actions.FontChanged += (_, _) => FitFooter();
        FitFooter();
        WireFileDrop(this);
        WireFileDrop(Gallery);
        search.TextChanged += (_, _) =>
        {
            Gallery.Search(search.Text);
        };
        search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && Gallery.FocusFirstCard()) e.SuppressKeyPress = true;
        };
        Gallery.Selected += SelectEntry;
        Gallery.Activated += entry =>
        {
            SelectEntry(entry);
            Apply();
        };
        apply.Click += (_, _) => Apply();
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        apply.Enabled = undo.Enabled = redo.Enabled = false;

        void SetCardSize(bool big)
        {
            normal.Checked = !big;
            large.Checked = big;
            Gallery.SetLargeCards(big);
        }

        void FitFooter()
        {
            int width = Math.Max(1, ClientSize.Width - Padding.Horizontal);
            hint.MaximumSize = new Size(Math.Min(width, 330), 0);
            var historyText = MeasureAction(undo);
            var redoText = MeasureAction(redo);
            var applyText = MeasureAction(apply);
            int history = Math.Max(historyText.Width, redoText.Width);
            int rowHeight = Math.Max(LogicalToDeviceUnits(36), Math.Max(historyText.Height, applyText.Height));
            bool stacked = width < 2 * history + applyText.Width;
            int historyWidth = stacked ? width / 2 : Math.Clamp(width * 28 / 100, history, (width - applyText.Width) / 2);
            int gap = stacked ? LogicalToDeviceUnits(5) : 0;

            actions.SuspendLayout();
            actions.SetColumnSpan(apply, 1);
            actions.SetCellPosition(apply, stacked ? new TableLayoutPanelCellPosition(0, 1) : new(2, 0));
            actions.SetColumnSpan(apply, stacked ? 3 : 1);
            actions.ColumnStyles[0].Width = historyWidth;
            actions.ColumnStyles[1].Width = stacked ? width - historyWidth : historyWidth;
            actions.RowCount = stacked ? 2 : 1;
            actions.RowStyles.Clear();
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
            if (stacked)
                actions.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight + gap));
            apply.Margin = new Padding(0, gap, 0, 0);
            actions.Height = stacked ? 2 * rowHeight + gap : rowHeight;
            actions.ResumeLayout();
        }

        Size MeasureAction(Button button)
        {
            var text = TextRenderer.MeasureText(button.Text, actions.Font, Size.Empty, TextFormatFlags.SingleLine);
            return new(text.Width + button.Padding.Horizontal + button.Margin.Horizontal + LogicalToDeviceUnits(2),
                text.Height + button.Padding.Vertical + LogicalToDeviceUnits(6));
        }

        void WireFileDrop(Control target)
        {
            target.AllowDrop = true;
            target.DragEnter += (_, e) => e.Effect = Enabled && PresetFile(e.Data) is not null
                ? DragDropEffects.Copy : DragDropEffects.None;
            target.DragDrop += (_, e) =>
            {
                if (Enabled && PresetFile(e.Data) is { } path)
                    FileImportRequested?.Invoke(path);
            };
        }

        ContextMenuStrip MakeMenu()
        {
            var menu = new ContextMenuStrip { Renderer = StudioStyle.Renderer };
            Disposed += (_, _) => menu.Dispose();
            return menu;
        }
    }

    private static string? PresetFile(IDataObject? data) =>
        data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        files[0].EndsWith(".hduckchar", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    internal void SetEntries(LibraryCharacter[] entries)
    {
        Gallery.SetEntries(entries);
        SelectEntry(entries.Contains(selection) ? selection : null);
    }

    internal void SetOrganization(IReadOnlyDictionary<Guid, PresetOrganization> items)
    {
        filters.SetCategories(items.Values.Select(item => item.Category));
        Gallery.SetOrganization(items);
    }

    internal void SetInteractive(bool interactive, bool canSave)
    {
        Enabled = interactive;
        apply.Enabled = interactive && selection is not null;
        save.Enabled = interactive && canSave;
    }

    internal void SetHint(string message) => hint.Text = message;

    internal void SetHistory(bool canUndo, bool canRedo)
    {
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
    }

    internal void ShowImported(LibraryCharacter entry)
    {
        search.Clear();
        SelectEntry(entry);
        SetHint($"预设已在本机库 · {entry.Name}");
    }

    internal void ResetPage()
    {
        SelectEntry(null);
        search.Clear();
        Gallery.Clear();
        SetHint("");
    }

    private void SelectEntry(LibraryCharacter? entry)
    {
        selection = entry;
        Gallery.ShowSelection(entry);
        apply.Enabled = Enabled && entry is not null;
        SetHint(entry is not null ? $"已选择 {entry.Name} · 应用后替换视口中的整个人物。" :
            Gallery.ResultCount == 0 ? "" : "选择一个本地预设。");
    }

    private void Apply()
    {
        if (apply.Enabled && selection is { } entry)
            ApplyRequested?.Invoke(entry);
    }
}
