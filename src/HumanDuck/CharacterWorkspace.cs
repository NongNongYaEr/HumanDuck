namespace HumanDuck;

internal enum CharacterTool
{
    Blend, Body, Transform, Sculpt, Mouth, Presets, Import, HeadBody, Material, Surface, Texture, MaterialMouth,
    Wardrobe, WardrobeHome, Export, Assembly, FreeSculpt
}

internal enum CharacterMaterialTool { Skin, Eyes, Makeup, Texture, Mouth, UeInstances }

internal sealed class CharacterWorkspace : UserControl
{
    private readonly Dictionary<CharacterTool, WorkspaceButton> tools = [];
    private readonly Dictionary<CharacterMaterialTool, WorkspaceButton> materialTools = [];
    private readonly Dictionary<WardrobeSlot, Button> wardrobeTools = [];
    private readonly Panel content = new() { Dock = DockStyle.Fill };
    private readonly Label empty = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label switchLabel = StudioStyle.Label("", StudioStyle.Text);
    private readonly Button apply = StudioStyle.Button("应用并切换", primary: true);
    private readonly Button discard = StudioStyle.Button("放弃并切换");
    private readonly Button stay = StudioStyle.Button("继续编辑");
    private readonly Button back = StudioStyle.Button("‹ 返回上一页");
    private readonly Button close = StudioStyle.Button("主视图");
    private readonly ToolTip navigationTips = new();
    private readonly WorkspaceButton presetTab, importTab, headBodyTab, materialTab, wardrobeTab, exportTab, assemblyTab;
    private readonly StudioPageHeading heading = new();
    private readonly StudioGlyphButton foldTools = new(StudioIcon.Fold);
    private bool editGroup, materialGroup, canFold, editFolded, materialFolded;
    private readonly TableLayoutPanel grid;
    private readonly TableLayoutPanel materialGrid;
    private readonly Panel wardrobeChoices;
    private readonly TableLayoutPanel confirmation;
    private Control? blend, body, head, mouth, presets, import, surface, texture, wardrobe, export, assembly, freeSculpt;

    internal event Action<CharacterTool?>? ToolRequested;
    internal event Action? BackRequested;
    internal event Action<bool>? SwitchConfirmed;
    internal event Action? SwitchDismissed;
    internal event Action<CharacterMaterialTool>? MaterialRequested;
    internal event Action<WardrobeSlot>? WardrobeRequested;

    internal CharacterWorkspace()
    {
        Name = "characterWorkspace";
        BackColor = StudioStyle.Surface;
        Dock = DockStyle.Left;
        Visible = false;

        Disposed += (_, _) => navigationTips.Dispose();
        presetTab = RailButton("预设", StudioIcon.Presets);
        importTab = RailButton("导入", StudioIcon.Import);
        headBodyTab = RailButton("编辑", StudioIcon.Edit);
        materialTab = RailButton("材质", StudioIcon.Material);
        wardrobeTab = RailButton("发型服装", StudioIcon.Wardrobe);
        exportTab = RailButton("导出", StudioIcon.Export);
        assemblyTab = RailButton("装配", StudioIcon.Assembly);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = new Padding(12, 6, 10, 7) };
        var title = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = false, ColumnCount = 4, RowCount = 1,
            Margin = new Padding(0, 0, 0, 2) };
        title.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        title.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        title.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        title.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        title.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        heading.AutoSize = false;
        heading.Dock = DockStyle.Fill;
        heading.TextAlign = ContentAlignment.MiddleLeft;
        heading.AutoEllipsis = true;
        heading.Margin = new Padding(4, 0, 0, 0);
        heading.Name = "characterWorkspacePageTitle";
        back.Name = "characterWorkspaceBack";
        back.AccessibleName = "返回上一页";
        back.Anchor = AnchorStyles.Right;
        back.Padding = new Padding(6, 1, 6, 1);
        back.Margin = new Padding(0, 0, 4, 0);
        close.Name = "characterWorkspaceClose";
        close.AccessibleName = "返回主视图";
        close.Anchor = AnchorStyles.Right;
        close.Padding = new Padding(7, 1, 7, 1);
        close.Margin = Padding.Empty;
        close.FlatAppearance.BorderSize = 0;
        navigationTips.SetToolTip(close, "返回主视图");
        title.Controls.Add(heading, 0, 0);
        foldTools.Name = "characterWorkspaceFoldTools";
        foldTools.Size = LogicalToDeviceUnits(new Size(29, 29));
        foldTools.Anchor = AnchorStyles.Right;
        foldTools.Margin = new Padding(0, 0, 5, 0);
        foldTools.Click += (_, _) =>
        {
            if (!canFold) return;
            if (editGroup) editFolded = !editFolded;
            else materialFolded = !materialFolded;
            UpdateToolList();
        };
        title.Controls.Add(foldTools, 1, 0);
        title.Controls.Add(back, 2, 0);
        title.Controls.Add(close, 3, 0);
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(46)));
        top.Controls.Add(title, 0, 0);

        grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 3, Margin = new Padding(0, 3, 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        int rowHeight = Math.Max(LogicalToDeviceUnits(33), Font.Height + LogicalToDeviceUnits(12));
        for (int row = 0; row < grid.RowCount; row++)
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
        var editTools = new[]
        {
            (CharacterTool.Blend, StudioIcon.Blend, "混合多个人物"),
            (CharacterTool.Transform, StudioIcon.Transform, "移动五官与轮廓"),
            (CharacterTool.Sculpt, StudioIcon.HeadSculpt, "调整头部形状"),
            (CharacterTool.FreeSculpt, StudioIcon.Brush, "用笔刷雕刻表面"),
            (CharacterTool.Body, StudioIcon.Body, "调节身体尺寸"),
            (CharacterTool.Mouth, StudioIcon.Teeth, "调整牙齿与睫毛")
        };
        for (int index = 0; index < editTools.Length; index++)
        {
            var (tool, glyph, hint) = editTools[index];
            var button = new WorkspaceButton(ToolName(tool), glyph, vertical: false)
            {
                AccessibleDescription = hint, Name = $"characterTool{tool}", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 4, 3)
            };
            button.Click += (_, _) => ToolRequested?.Invoke(tool);
            tools.Add(tool, button);
            grid.Controls.Add(button, index % 2, index / 2);
        }
        top.Controls.Add(grid);

        materialGrid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 3, Margin = Padding.Empty, Visible = false };
        materialGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        materialGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int row = 0; row < materialGrid.RowCount; row++)
            materialGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
        foreach (var (tool, label, icon, hint) in new[]
        {
            (CharacterMaterialTool.Skin, "皮肤", StudioIcon.Material, "肤色、雀斑与纹理"),
            (CharacterMaterialTool.Eyes, "眼睛", StudioIcon.Eye, "虹膜、瞳孔与巩膜"),
            (CharacterMaterialTool.Makeup, "妆容", StudioIcon.Brush, "粉底、眼妆与唇妆"),
            (CharacterMaterialTool.Texture, "纹理与材质重载", StudioIcon.Layers, "替换人物贴图"),
            (CharacterMaterialTool.Mouth, "牙齿与睫毛", StudioIcon.Teeth, "牙釉质与睫毛外观"),
            (CharacterMaterialTool.UeInstances, "UE 材质关联", StudioIcon.Assembly, "关联材质实例")
        })
        {
            var button = new WorkspaceButton(label, icon, vertical: false)
            {
                AccessibleDescription = hint, Name = $"characterMaterial{tool}", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 4, 3)
            };
            button.Click += (_, _) => MaterialRequested?.Invoke(tool);
            materialTools.Add(tool, button);
            materialGrid.Controls.Add(button, (int)tool % 2, (int)tool / 2);
        }
        top.Controls.Add(materialGrid);

        wardrobeChoices = new Panel { Name = "characterWardrobeCategories", Dock = DockStyle.Fill,
            AutoScroll = true, Padding = new Padding(12, 4, 6, 8), Visible = false };
        wardrobeChoices.HandleCreated += (_, _) => StudioStyle.ApplyNativeTheme(wardrobeChoices);
        var catalog = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, Margin = Padding.Empty };
        catalog.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        catalog.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        foreach (var (slot, thumbnail) in new[] {
            (WardrobeSlot.Hair, "hair-bob"), (WardrobeSlot.Eyebrows, "eyebrows-natural"),
            (WardrobeSlot.Beard, "beard-stubble"), (WardrobeSlot.PeachFuzz, "peachfuzz-fine"),
            (WardrobeSlot.Top, "top-tee"), (WardrobeSlot.Bottom, "bottom-pants") })
        {
            var button = new WardrobeCategoryButton(slot, thumbnail);
            int index = wardrobeTools.Count;
            if (index % 2 == 0) catalog.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(128)));
            catalog.Controls.Add(button, index % 2, index / 2);
            button.Click += (_, _) => WardrobeRequested?.Invoke(slot);
            wardrobeTools.Add(slot, button);
        }
        wardrobeChoices.Controls.Add(catalog);
        content.Controls.Add(wardrobeChoices);

        apply.Name = "characterSwitchApply";
        discard.Name = "characterSwitchDiscard";
        stay.Name = "characterSwitchStay";
        switchLabel.Name = "characterSwitchMessage";
        confirmation = new TableLayoutPanel { Name = "characterSwitchPrompt", Dock = DockStyle.Bottom,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 2,
            Visible = false, Padding = new Padding(7),
            BackColor = StudioStyle.Raised };
        confirmation.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        confirmation.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(39)));
        confirmation.Controls.Add(switchLabel, 0, 0);
        confirmation.SetColumnSpan(switchLabel, confirmation.ColumnCount);
        Button[] choices = [apply, discard, stay];
        for (int i = 0; i < choices.Length; i++)
        {
            confirmation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / choices.Length));
            choices[i].AutoSize = false;
            choices[i].Dock = DockStyle.Fill;
            choices[i].Padding = new Padding(0, 3, 0, 3);
            choices[i].Margin = new Padding(0, 5, i == choices.Length - 1 ? 0 : 4, 0);
            confirmation.Controls.Add(choices[i], i, 1);
        }
        empty.Name = "characterWorkspaceEmpty";
        empty.MaximumSize = new Size(330, 0);
        empty.Location = new Point(14, 9);
        content.Controls.Add(empty);
        var toolsPanel = new Panel { Dock = DockStyle.Fill };
        toolsPanel.SizeChanged += (_, _) =>
            switchLabel.MaximumSize = new Size(Math.Max(1, toolsPanel.ClientSize.Width - confirmation.Padding.Horizontal), 0);
        toolsPanel.Controls.Add(content);
        toolsPanel.Controls.Add(confirmation);
        toolsPanel.Controls.Add(top);
        var navigation = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, BackColor = StudioStyle.Canvas, Padding = new Padding(4, 7, 2, 0) };
        var rail = new Panel { Dock = DockStyle.Left, Width = LogicalToDeviceUnits(57), BackColor = StudioStyle.Edge,
            Padding = new Padding(0, 0, LogicalToDeviceUnits(1), 0) };
        presetTab.Name = "characterWorkspacePresets";
        presetTab.AccessibleName = "预设";
        importTab.Name = "characterWorkspaceImport";
        importTab.AccessibleName = "导入";
        headBodyTab.Name = "characterPresetHeadBody";
        headBodyTab.AccessibleName = "人物编辑";
        materialTab.Name = "characterWorkspaceMaterial";
        materialTab.AccessibleName = "材质";
        wardrobeTab.Name = "characterWorkspaceWardrobe";
        wardrobeTab.AccessibleName = "发型与服装";
        exportTab.Name = "characterWorkspaceExport";
        exportTab.AccessibleName = "导出";
        assemblyTab.Name = "characterWorkspaceAssembly";
        assemblyTab.AccessibleName = "装配";
        foreach (var tab in new[] { presetTab, importTab, headBodyTab, materialTab, wardrobeTab, exportTab, assemblyTab })
        {
            tab.Size = new Size(LogicalToDeviceUnits(49), LogicalToDeviceUnits(47));
            tab.Margin = new Padding(0, 0, 0, 3);
            navigation.Controls.Add(tab);
        }
        rail.Controls.Add(navigation);
        Controls.Add(toolsPanel);
        Controls.Add(rail);

        back.Click += (_, _) => BackRequested?.Invoke();
        close.Click += (_, _) => ToolRequested?.Invoke(null);
        presetTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.Presets);
        importTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.Import);
        headBodyTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.HeadBody);
        materialTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.Material);
        wardrobeTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.WardrobeHome);
        exportTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.Export);
        assemblyTab.Click += (_, _) => ToolRequested?.Invoke(CharacterTool.Assembly);
        apply.Click += (_, _) => SwitchConfirmed?.Invoke(true);
        discard.Click += (_, _) => SwitchConfirmed?.Invoke(false);
        stay.Click += (_, _) => SwitchDismissed?.Invoke();

        WorkspaceButton RailButton(string label, StudioIcon icon) => new(label, icon, vertical: true);
    }

    internal void Mount(Control blendPanel, Control bodyPanel, Control headPanel, Control mouthPanel, Control presetPanel,
        Control importPanel, Control surfacePanel, Control texturePanel, Control wardrobePanel, Control exportPanel,
        Control assemblyPanel, Control freeSculptPanel)
    {
        blend = blendPanel;
        body = bodyPanel;
        head = headPanel;
        mouth = mouthPanel;
        presets = presetPanel;
        import = importPanel;
        surface = surfacePanel;
        texture = texturePanel;
        wardrobe = wardrobePanel;
        export = exportPanel;
        assembly = assemblyPanel;
        freeSculpt = freeSculptPanel;
        foreach (var panel in new[] { blend, body, head, mouth, presets, import, surface, texture, wardrobe, export, assembly, freeSculpt })
        {
            panel.Visible = false;
            panel.Dock = DockStyle.Fill;
            content.Controls.Add(panel);
        }
    }

    internal void Display(CharacterTool? active, bool interactive, Func<CharacterTool, bool> available,
        string? prompt, bool returning, bool canApply, bool canDiscard, bool hasHead, bool hasWhole, SurfacePage? surfacePage,
        string pageTitle, string? previousPage, bool canReturnHome)
    {
        foreach (var (tool, button) in tools)
        {
            button.Enabled = interactive && available(tool);
            button.SetSelected(active == tool);
        }

        close.Enabled = canReturnHome;
        back.Enabled = previousPage is not null;
        string backHint = previousPage is null ? "返回上一页" : $"返回{previousPage}（Alt+←）";
        if (back.AccessibleDescription != backHint)
        {
            back.AccessibleDescription = backHint;
            navigationTips.SetToolTip(back, backHint);
        }
        bool showingPresets = active == CharacterTool.Presets;
        bool showingImport = active == CharacterTool.Import;
        bool showingMaterials = active is CharacterTool.Material or CharacterTool.Surface or CharacterTool.Texture or CharacterTool.MaterialMouth;
        bool showingWardrobe = active is CharacterTool.Wardrobe or CharacterTool.WardrobeHome;
        bool showingExport = active == CharacterTool.Export;
        bool showingAssembly = active == CharacterTool.Assembly;
        bool showingHeadBody = !showingPresets && !showingImport && !showingMaterials && !showingWardrobe &&
            !showingExport && !showingAssembly;
        var pageIcon = active switch
        {
            CharacterTool.Blend => StudioIcon.Blend, CharacterTool.Transform => StudioIcon.Transform,
            CharacterTool.Sculpt => StudioIcon.HeadSculpt, CharacterTool.Body => StudioIcon.Body,
            CharacterTool.FreeSculpt => StudioIcon.Brush, CharacterTool.Mouth or CharacterTool.MaterialMouth => StudioIcon.Teeth,
            CharacterTool.Presets => StudioIcon.Presets, CharacterTool.Import => StudioIcon.Import, CharacterTool.Export => StudioIcon.Export,
            CharacterTool.Assembly => StudioIcon.Assembly, CharacterTool.Texture => StudioIcon.Layers,
            _ when showingMaterials => StudioIcon.Material, _ when showingWardrobe => StudioIcon.Wardrobe, _ => StudioIcon.Edit
        };
        heading.ShowPage(pageTitle, showingMaterials ? "材质" : showingWardrobe ? "发型与服装" : showingHeadBody ? "人物编辑" : "", pageIcon);
        editGroup = showingHeadBody;
        materialGroup = showingMaterials;
        canFold = (showingHeadBody || showingMaterials) && active is not (null or CharacterTool.HeadBody or CharacterTool.Material);
        SetDetailLevel(grid, tools.Values, active is null or CharacterTool.HeadBody);
        SetDetailLevel(materialGrid, materialTools.Values, active == CharacterTool.Material);
        UpdateToolList();
        wardrobeChoices.Visible = active == CharacterTool.WardrobeHome;
        CharacterMaterialTool? selectedMaterial = active switch
        {
            CharacterTool.Surface when surfacePage is { } page => (CharacterMaterialTool)page,
            CharacterTool.Texture => CharacterMaterialTool.Texture,
            CharacterTool.MaterialMouth => CharacterMaterialTool.Mouth,
            _ => null
        };
        foreach (var (tool, button) in materialTools)
        {
            button.Enabled = interactive && (tool == CharacterMaterialTool.Mouth
                ? available(CharacterTool.MaterialMouth) : hasHead);
            button.SetSelected(selectedMaterial == tool);
        }
        foreach (var (slot, button) in wardrobeTools)
            button.Enabled = interactive && hasHead && (!slot.UsesBody() || hasWhole);
        presetTab.Enabled = interactive && available(CharacterTool.Presets);
        importTab.Enabled = interactive && available(CharacterTool.Import);
        headBodyTab.Enabled = interactive;
        materialTab.Enabled = interactive && available(CharacterTool.Material);
        wardrobeTab.Enabled = interactive && available(CharacterTool.WardrobeHome);
        exportTab.Enabled = interactive && available(CharacterTool.Export);
        assemblyTab.Enabled = interactive && available(CharacterTool.Assembly);
        presetTab.SetSelected(showingPresets);
        importTab.SetSelected(showingImport);
        headBodyTab.SetSelected(showingHeadBody);
        materialTab.SetSelected(showingMaterials);
        wardrobeTab.SetSelected(showingWardrobe);
        exportTab.SetSelected(showingExport);
        assemblyTab.SetSelected(showingAssembly);
        confirmation.Visible = prompt is not null;
        switchLabel.Text = prompt ?? "";
        apply.Text = returning ? "应用并返回" : "应用并切换";
        discard.Text = returning ? "放弃并返回" : "放弃并切换";
        apply.Enabled = interactive && canApply;
        discard.Enabled = interactive && canDiscard;
        stay.Enabled = interactive;
        if (blend is not null && body is not null && head is not null && mouth is not null)
        {
            blend.Visible = active == CharacterTool.Blend;
            body.Visible = active == CharacterTool.Body;
            head.Visible = active is CharacterTool.Transform or CharacterTool.Sculpt;
            mouth.Visible = active is CharacterTool.Mouth or CharacterTool.MaterialMouth;
        }
        if (presets is not null)
            presets.Visible = showingPresets;
        if (import is not null)
            import.Visible = showingImport;
        if (surface is not null)
            surface.Visible = active == CharacterTool.Surface;
        if (texture is not null)
            texture.Visible = active == CharacterTool.Texture;
        if (wardrobe is not null)
            wardrobe.Visible = active == CharacterTool.Wardrobe;
        if (export is not null)
            export.Visible = showingExport;
        if (assembly is not null)
            assembly.Visible = showingAssembly;
        if (freeSculpt is not null)
            freeSculpt.Visible = active == CharacterTool.FreeSculpt;
        empty.Text = "打开人物开始编辑，或在「人物融合」选择来源。";
        empty.Visible = !hasHead && (active is null or CharacterTool.HeadBody);

        void SetDetailLevel(TableLayoutPanel list, IEnumerable<WorkspaceButton> buttons, bool detailed)
        {
            int height = detailed ? Math.Max(LogicalToDeviceUnits(56), 2 * Font.Height + LogicalToDeviceUnits(12))
                : Math.Max(LogicalToDeviceUnits(33), Font.Height + LogicalToDeviceUnits(12));
            if (list.RowStyles[0].Height == height) return;
            list.SuspendLayout();
            foreach (var button in buttons) button.Detailed = detailed;
            foreach (RowStyle row in list.RowStyles) row.Height = height;
            list.ResumeLayout(true);
        }
    }

    private void UpdateToolList()
    {
        bool folded = canFold && (editGroup ? editFolded : materialFolded);
        grid.Visible = editGroup && !folded;
        materialGrid.Visible = materialGroup && !folded;
        foldTools.Visible = canFold;
        if (!canFold) return;
        string action = (folded ? "展开" : "收起") + (editGroup ? "编辑工具" : "材质工具");
        if (foldTools.AccessibleName == action) return;
        foldTools.AccessibleName = action;
        navigationTips.SetToolTip(foldTools, action);
        foldTools.Icon = folded ? StudioIcon.Unfold : StudioIcon.Fold;
        foldTools.Invalidate();
    }

    internal static string ToolName(CharacterTool tool) => tool switch
    {
        CharacterTool.Blend => "人物融合",
        CharacterTool.Body => "身体参数",
        CharacterTool.Transform => "头部变换",
        CharacterTool.Sculpt => "头部雕刻",
        CharacterTool.FreeSculpt => "自由雕刻",
        CharacterTool.Mouth => "牙齿与睫毛",
        CharacterTool.Presets => "预设",
        CharacterTool.Import => "导入",
        CharacterTool.Export => "导出",
        CharacterTool.Assembly => "装配",
        CharacterTool.HeadBody => "人物编辑",
        CharacterTool.Material or CharacterTool.Surface => "材质",
        CharacterTool.Texture => "纹理与材质重载",
        CharacterTool.MaterialMouth => "牙齿与睫毛材质",
        CharacterTool.Wardrobe or CharacterTool.WardrobeHome => "发型与服装",
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    };

    private sealed class WorkspaceButton : Button
    {
        private readonly StudioIcon glyph;
        private readonly bool vertical;
        private bool selected, hover;

        internal WorkspaceButton(string label, StudioIcon glyph, bool vertical)
        {
            Text = AccessibleName = label;
            this.glyph = glyph;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.vertical = vertical;
            FlatStyle = FlatStyle.Flat;
            UseVisualStyleBackColor = false;
            MouseEnter += (_, _) => { hover = true; Invalidate(); };
            MouseLeave += (_, _) => { hover = false; Invalidate(); };
        }

        internal bool Detailed { get; set; }

        internal void SetSelected(bool value)
        {
            if (selected == value)
                return;
            selected = value;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Detailed && !SystemInformation.HighContrast)
            {
                StudioModeTile.DrawTile(this, e, glyph, AccessibleDescription ?? "", selected, Focused && ShowFocusCues);
                return;
            }
            var underlay = vertical ? StudioStyle.Canvas : StudioStyle.Surface;
            var background = selected ? StudioStyle.Selected : Enabled && hover ? StudioStyle.Hover :
                vertical ? underlay : StudioStyle.Raised;
            var foreground = Enabled ? (selected ? StudioStyle.Accent : vertical ? StudioStyle.Muted : StudioStyle.Text) : StudioStyle.Quiet;
            e.Graphics.Clear(underlay);
            const TextFormatFlags common = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            int icon = LogicalToDeviceUnits(vertical ? 21 : 17);
            var bounds = ClientRectangle;
            StudioStyle.PaintTile(e.Graphics, bounds, background,
                Focused && ShowFocusCues ? StudioStyle.Accent : selected ? StudioStyle.SelectedBorder : hover ? StudioStyle.Border : Color.Empty,
                LogicalToDeviceUnits(6));
            if (vertical)
            {
                int top = Math.Max(1, (bounds.Height - icon - Font.Height) / 2);
                if (selected)
                {
                    using var marker = new SolidBrush(StudioStyle.Accent);
                    e.Graphics.FillRectangle(marker, 0, bounds.Height / 3, LogicalToDeviceUnits(3), bounds.Height / 3);
                }
                StudioIcons.Draw(e.Graphics, glyph, new Rectangle((bounds.Width - icon) / 2, top, icon, icon), foreground);
                TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(0, top + icon, bounds.Width, Font.Height), foreground,
                    common | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                int left = LogicalToDeviceUnits(7);
                StudioIcons.Draw(e.Graphics, glyph, new Rectangle(left, (bounds.Height - icon) / 2, icon, icon),
                    selected ? StudioStyle.Accent : StudioStyle.Muted);
                bounds.X = left + icon + LogicalToDeviceUnits(5);
                bounds.Width = Math.Max(0, bounds.Width - bounds.X - left);
                TextRenderer.DrawText(e.Graphics, Text, Font, bounds, foreground, common | TextFormatFlags.EndEllipsis);
            }

        }
    }
}
