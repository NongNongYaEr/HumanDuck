using System.Text.Json;

namespace HumanDuck;

internal sealed class SculptKeymapDialog : Form
{
    private readonly ComboBox scheme = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 185 };
    private readonly ComboBox pivot = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 145 };
    private readonly ListView bindings = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        HideSelection = false, MultiSelect = false };
    private readonly TextBox find = new() { PlaceholderText = "搜索命令或按键", Width = 160 };
    private readonly CheckBox middle = BodyParameterStyle.Toggle("Alt 左键模拟中键", "sculptEmulateMiddle");
    private readonly CheckBox numpad = BodyParameterStyle.Toggle("顶排模拟小键盘", "sculptEmulateNumpad");
    private readonly CheckBox trackball = BodyParameterStyle.Toggle("轨迹球", "sculptTrackball");
    private readonly CheckBox zoom = BodyParameterStyle.Toggle("向光标下表面缩放", "sculptZoomAtSurface", selected: true);
    private readonly Label hint = StudioStyle.Label("", StudioStyle.Muted);
    private bool refreshing, listening;

    internal SculptKeymap Keymap { get; private set; }

    internal SculptKeymapDialog(SculptKeymap source)
    {
        Keymap = source.Copy();
        Text = "雕刻键位和导航";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(642, 515);
        MinimumSize = new Size(590, 420);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = StudioStyle.Canvas;
        ForeColor = StudioStyle.Text;
        Padding = new Padding(10);
        HandleCreated += (_, _) => StudioStyle.DarkChrome(Handle);
        foreach (var input in new Control[] { scheme, pivot, find })
            StudioStyle.Input(input);
        scheme.AccessibleName = "雕刻键位方案";
        pivot.AccessibleName = "环绕中心";
        scheme.Items.AddRange(["Blender 雕刻", "Human鸭 现有"]);
        pivot.Items.AddRange(["当前取景中心", "光标下表面", "上一笔中心"]);
        bindings.BackColor = StudioStyle.Raised;
        bindings.ForeColor = StudioStyle.Text;
        bindings.Columns.Add("指令", 240);
        bindings.Columns.Add("快捷键", 170);
        bindings.Columns.Add("常用操作", 120);
        var use = StudioStyle.Button("保存设置", primary: true);
        use.DialogResult = DialogResult.OK;
        var cancel = StudioStyle.Button("取消");
        cancel.DialogResult = DialogResult.Cancel;
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        top.Controls.AddRange([scheme, StudioStyle.Label("环绕中心", StudioStyle.Text), pivot, find, middle, numpad, trackball, zoom]);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true };
        AddButton(footer, "修改选中", Listen);
        AddButton(footer, "清除直达键", () => Change(Keys.None));
        AddButton(footer, "恢复该项", RestoreSelected);
        AddButton(footer, "还原本方案", () => { Keymap.ResetKeys(); RefreshList(); });
        AddButton(footer, "设为／取消常用", ToggleFavorite);
        AddButton(footer, "导入…", () => Exchange(import: true));
        AddButton(footer, "导出…", () => Exchange(import: false));
        footer.Controls.AddRange([use, cancel]);
        var notice = new Panel { Dock = DockStyle.Bottom, Height = 28 };
        hint.Dock = DockStyle.Fill;
        notice.Controls.Add(hint);
        Controls.Add(bindings);
        Controls.Add(notice);
        Controls.Add(footer);
        Controls.Add(top);
        CancelButton = cancel;
        bindings.DoubleClick += (_, _) => Listen();
        scheme.SelectedIndexChanged += (_, _) => Edit(() => Keymap.Blender = scheme.SelectedIndex == 0);
        pivot.SelectedIndexChanged += (_, _) => Edit(() => Keymap.OrbitCenter = (SculptOrbitCenter)pivot.SelectedIndex);
        middle.CheckedChanged += (_, _) => Edit(() => Keymap.EmulateMiddle = middle.Checked);
        numpad.CheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            Edit(() => Keymap.EmulateNumpad = numpad.Checked);
            hint.Text = numpad.Checked ? "模拟启用时，普通数字优先切换雕刻视角，书签由「取景」菜单打开。" : "";
        };
        trackball.CheckedChanged += (_, _) => Edit(() => Keymap.Trackball = trackball.Checked);
        zoom.CheckedChanged += (_, _) => Edit(() => Keymap.ZoomAtSurface = zoom.Checked);
        find.TextChanged += (_, _) => RefreshList();
        RefreshOptions();
    }

    private SculptCommand? Selected => bindings.SelectedItems.Count == 1 ? (SculptCommand)bindings.SelectedItems[0].Tag! : null;

    private static void AddButton(FlowLayoutPanel row, string label, Action action)
    {
        var button = StudioStyle.Button(label);
        button.Click += (_, _) => action();
        row.Controls.Add(button);
    }

    private void RefreshOptions()
    {
        refreshing = true;
        scheme.SelectedIndex = Keymap.Blender ? 0 : 1;
        middle.Checked = Keymap.EmulateMiddle;
        numpad.Checked = Keymap.EmulateNumpad;
        trackball.Checked = Keymap.Trackball;
        zoom.Checked = Keymap.ZoomAtSurface;
        pivot.SelectedIndex = (int)Keymap.OrbitCenter;
        refreshing = false;
        RefreshList();
    }

    private void Edit(Action change)
    {
        if (refreshing)
            return;
        change();
        RefreshList();
    }

    private void RefreshList()
    {
        var selected = Selected;
        bindings.BeginUpdate();
        bindings.Items.Clear();
        var query = find.Text.Trim();
        foreach (var binding in SculptKeymap.Bindings)
        {
            string keys = SculptKeymap.Label(Keymap.Key(binding));
            if (keys.Length == 0)
                keys = SculptShelfCatalog.Sequence(Keymap, binding.Command);
            if (!binding.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !keys.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            var row = new ListViewItem([binding.Label, keys, Keymap.Favorites.Contains(binding.Command) ? "✓" : ""])
            {
                Tag = binding.Command,
                Selected = selected == binding.Command
            };
            bindings.Items.Add(row);
        }
        bindings.EndUpdate();
    }

    private void Listen()
    {
        if (!Selected.HasValue)
            return;
        listening = true;
        hint.Text = "按下新组合键。Esc 结束录入。";
        bindings.Focus();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!listening)
            return base.ProcessCmdKey(ref msg, keyData);
        if ((keyData & Keys.KeyCode) is Keys.ControlKey or Keys.ShiftKey or Keys.Menu)
            return true;
        listening = false;
        if (keyData == Keys.Escape)
            hint.Text = "";
        else
            Change(keyData);
        return true;
    }

    private void Change(Keys keys)
    {
        if (Selected is not { } command)
            return;
        hint.Text = Keymap.SetKey(command, keys) ?? "已更新键位。";
        RefreshList();
    }

    private void RestoreSelected()
    {
        if (Selected is not { } command)
            return;
        hint.Text = Keymap.RestoreKey(command) ?? "已恢复默认键位。";
        RefreshList();
    }

    private void ToggleFavorite()
    {
        if (Selected is not { } command || command is SculptCommand.Favorites or SculptCommand.Search)
            return;
        if (!Keymap.Favorites.Remove(command))
            Keymap.Favorites.Add(command);
        RefreshList();
    }

    private void Exchange(bool import)
    {
        using FileDialog file = import ? new OpenFileDialog() : new SaveFileDialog();
        file.Filter = "Human鸭 雕刻键位 (*.json)|*.json";
        file.DefaultExt = ".json";
        if (file.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            if (import)
            {
                Keymap = SculptKeymap.Read(file.FileName);
                RefreshOptions();
            }
            else
                Keymap.Save(file.FileName);
            hint.Text = import ? "已读取键位配置。" : "已导出键位配置。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            hint.Text = error.Message;
        }
    }
}
