namespace HumanDuck;

internal sealed class CharacterOutputPanel : UserControl
{
    private readonly TableLayoutPanel sections = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
        Padding = new Padding(12, 5, 12, 12)
    };
    private readonly TableLayoutPanel formats = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
    private readonly List<(StudioModeTile Tile, TableLayoutPanel Page)> pages = [];
    private readonly List<(Button Button, ToolStripMenuItem Action)> actions = [];
    private readonly ComboBox geometryScope = GeometryChoice("characterExportGeometryScope");
    private readonly ComboBox geometryPose = GeometryChoice("characterExportGeometryPose");
    private readonly CheckBox nativeFacialGrooms = UnrealAssemblyPanel.FacialGroomOption("characterExportNativeFacialGrooms");
    private readonly CheckBox zipDcc = new StudioCheckBox() { Name = "characterExportDccZip", Text = "压缩为 ZIP",
        Checked = true, AutoSize = true, Margin = new Padding(0, 3, 0, 7) };
    private readonly CheckBox riggedDcc = new StudioCheckBox() { Name = "characterExportDccRigged", Text = "包含中性蒙皮 GLB",
        AccessibleDescription = "导出 LOD0 的骨骼蒙皮，面部绑定数据保存在 DNA 中。",
        AutoSize = true, Margin = new Padding(0, 0, 0, 7) };

    internal event Action<bool>? NativeFacialGroomsChanged;
    internal bool ZipDcc => zipDcc.Checked;
    internal bool RiggedDcc => riggedDcc.Checked;

    internal CharacterOutputPanel(string name)
    {
        Name = name;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        formats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        formats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        MaterialPanelControls.Add(sections, formats);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Controls = { sections } };
        scroll.HandleCreated += (_, _) => StudioStyle.ApplyNativeTheme(scroll);
        Controls.Add(scroll);
        nativeFacialGrooms.CheckedChanged += (_, _) => NativeFacialGroomsChanged?.Invoke(nativeFacialGrooms.Checked);
    }

    internal void AddUnrealPackage(ToolStripMenuItem action)
    {
        var group = AddSection("Unreal", "Unreal Engine", ".hdue 角色包", StudioIcon.Assembly, "将已绑定整人保存为本地 .hdue 角色包。");
        MaterialPanelControls.Add(group, nativeFacialGrooms);
        AddAction(group, "characterExportUnrealPackage", "导出 UE 角色包…", action, action.PerformClick);
    }

    internal void AddDccSource(ToolStripMenuItem action)
    {
        var group = AddSection("Dcc", "DCC 源数据", "绑定与贴图", StudioIcon.Layers, "导出头身绑定 DNA、已有的本地贴图和材质参数。贴图保留源图，材质参数另存。");
        MaterialPanelControls.Add(group, riggedDcc);
        MaterialPanelControls.Add(group, zipDcc);
        AddAction(group, "characterExportDccSource", "导出 DCC 源数据…", action, action.PerformClick);
    }

    internal void AddGroup(string title, string detail,
        params (string Name, string Text, ToolStripMenuItem Action)[] entries)
    {
        var group = AddSection("Dna", title, "头部与身体绑定", StudioIcon.Blend, detail);
        foreach (var (name, label, action) in entries)
            AddAction(group, name, label, action, action.PerformClick);
    }

    internal void AddGeometry(ToolStripMenuItem action, Action<GeometryExportScope, bool> export)
    {
        var group = AddSection("Geometry", "静态几何 GLB", "网格与姿势", StudioIcon.Body, "网格、UV 和顶点色。骨骼与表情绑定可随 DNA 或 UE 角色包交接。");
        geometryScope.Items.Add("头部");
        geometryScope.SelectedIndex = 0;
        geometryPose.Items.AddRange(["中性姿势", "当前表情与身体姿势"]);
        geometryPose.SelectedIndex = 0;
        AddOption(group, "导出范围", geometryScope);
        AddOption(group, "导出姿势", geometryPose);
        AddAction(group, "characterExportGeometry", "导出静态网格 GLB…", action,
            () => export((GeometryExportScope)geometryScope.SelectedIndex, geometryPose.SelectedIndex == 1));
    }

    private TableLayoutPanel AddSection(string id, string title, string caption, StudioIcon icon, string detail)
    {
        var group = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
            Padding = new Padding(10, 8, 10, 6), BackColor = StudioStyle.InputFill, Margin = new Padding(0, 0, 0, 9)
        };
        group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var tile = new StudioModeTile(title, caption, icon) { Name = "characterExportFormat" + id };
        int index = pages.Count;
        group.Name = "characterExportSettings" + id;
        group.Visible = false;
        pages.Add((tile, group));
        formats.Controls.Add(tile, index % 2, index / 2);
        tile.CheckedChanged += (_, _) =>
        {
            if (!tile.Checked) return;
            sections.SuspendLayout();
            try { foreach (var page in pages) page.Page.Visible = page.Tile == tile; }
            finally { sections.ResumeLayout(true); }
        };
        var heading = StudioStyle.Heading(title, 12);
        heading.Margin = new Padding(0, 0, 0, 5);
        MaterialPanelControls.Add(group, heading);
        var note = StudioStyle.Label(detail, StudioStyle.Muted);
        note.Margin = new Padding(0, 0, 0, 7);
        group.SizeChanged += (_, _) =>
            note.MaximumSize = new Size(Math.Max(1, group.ClientSize.Width - group.Padding.Horizontal), 0);
        MaterialPanelControls.Add(group, note);
        MaterialPanelControls.Add(sections, group);
        if (index == 0) tile.Checked = true;
        return group;
    }

    private void AddAction(TableLayoutPanel group, string name, string label, ToolStripMenuItem action, Action run)
    {
        var button = StudioStyle.Button(label, primary: !actions.Any(item => item.Button.Parent == group));
        button.Name = name;
        button.AccessibleName = label;
        button.AutoSize = false;
        button.Height = LogicalToDeviceUnits(33);
        button.TextAlign = ContentAlignment.MiddleCenter;
        button.Margin = new Padding(0, 0, 0, 4);
        button.Click += (_, _) => run();
        MaterialPanelControls.Add(group, button);
        actions.Add((button, action));
    }

    private static void AddOption(TableLayoutPanel group, string label, ComboBox choice)
    {
        choice.AccessibleName = label;
        MaterialPanelControls.Add(group, StudioStyle.Label(label, StudioStyle.Muted));
        MaterialPanelControls.Add(group, choice);
    }

    private static ComboBox GeometryChoice(string name)
    {
        var choice = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 6) };
        StudioStyle.Input(choice);
        return choice;
    }

    internal void SetInteractive(bool interactive, bool hasHead, bool hasWhole, bool canUseGrooms, bool useGrooms)
    {
        formats.Enabled = interactive;
        foreach (var (button, action) in actions)
            button.Enabled = interactive && action.Enabled;
        if (interactive && hasHead)
        {
            foreach (var page in pages)
                page.Tile.Enabled = actions.Any(item => item.Button.Parent == page.Page && item.Action.Enabled);
            if (pages.Any(page => page.Tile.Checked && !page.Tile.Enabled))
            {
                var next = pages.Select(page => page.Tile).FirstOrDefault(tile => tile.Enabled);
                if (next is not null) next.Checked = true;
            }
        }
        else if (interactive)
        {
            foreach (var page in pages) page.Tile.Enabled = true;
        }
        if (hasWhole != (geometryScope.Items.Count == 3))
        {
            if (hasWhole)
            {
                geometryScope.Items.AddRange(["身体", "整人"]);
                geometryScope.SelectedIndex = (int)GeometryExportScope.Whole;
            }
            else
            {
                geometryScope.SelectedIndex = (int)GeometryExportScope.Head;
                geometryScope.Items.RemoveAt(2);
                geometryScope.Items.RemoveAt(1);
            }
        }
        geometryScope.Enabled = geometryPose.Enabled = interactive && hasHead;
        zipDcc.Enabled = riggedDcc.Enabled = interactive && hasWhole;
        nativeFacialGrooms.Visible = canUseGrooms;
        nativeFacialGrooms.Enabled = interactive && canUseGrooms;
        nativeFacialGrooms.Checked = useGrooms;
    }
}
