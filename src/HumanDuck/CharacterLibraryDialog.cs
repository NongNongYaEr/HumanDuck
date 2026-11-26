using System.Drawing;

namespace HumanDuck;

internal sealed class CharacterLibraryDialog : Form
{
    private readonly ListView records = new() { View = View.Details, FullRowSelect = true,
        MultiSelect = false, Dock = DockStyle.Fill };
    internal LibraryCharacter? Selected => records.SelectedItems.Count == 1
        ? records.SelectedItems[0].Tag as LibraryCharacter : null;

    internal CharacterLibraryDialog(LibraryCharacter[] entries, int unreadable)
    {
        Text = "Human鸭 · 离线人物库";
        ClientSize = new Size(660, 480);
        MinimumSize = new Size(500, 370);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        StudioStyle.Dialog(this);
        var search = new TextBox { Name = "characterLibrarySearch", PlaceholderText = "按人物名称搜索", Dock = DockStyle.Top, AccessibleName = "搜索人物",
            Margin = new Padding(0, 8, 0, 10) };
        var searchField = new StudioSearchField(search) { Margin = new Padding(0, 10, 0, 12) };
        StudioStyle.List(records);
        var rowSpacing = new ImageList { ImageSize = LogicalToDeviceUnits(new Size(1, 30)) };
        records.SmallImageList = rowSpacing;
        records.Disposed += (_, _) => rowSpacing.Dispose();
        var summary = StudioStyle.Label("", StudioStyle.Muted);
        summary.Margin = new Padding(0, 8, 0, 7);
        var open = StudioStyle.Button("打开人物", primary: true);
        open.DialogResult = DialogResult.OK;
        open.Enabled = false;
        var close = StudioStyle.Button("关闭");
        close.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([close, open]);
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 6 };
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.Controls.Add(StudioStyle.Heading("离线人物库"), 0, 0);
        rows.Controls.Add(StudioStyle.Label("打开人物，或继续编辑已保存的雕刻稿。", StudioStyle.Muted), 0, 1);
        rows.Controls.Add(searchField, 0, 2);
        rows.Controls.Add(records, 0, 3);
        rows.Controls.Add(summary, 0, 4);
        rows.Controls.Add(buttons, 0, 5);
        Controls.Add(rows);
        records.Columns.Add("人物", 324);
        records.Columns.Add("上次保存", 186);
        StudioStyle.FitFirstColumn(records, 120);
        AcceptButton = open;
        CancelButton = close;
        records.SelectedIndexChanged += (_, _) => open.Enabled = Selected is not null;
        records.DoubleClick += (_, _) =>
        {
            if (Selected is not null)
                DialogResult = DialogResult.OK;
        };
        search.TextChanged += (_, _) => RefreshRecords();
        search.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Down || records.Items.Count == 0) return;
            var row = records.SelectedItems.Count > 0 ? records.SelectedItems[0] : records.Items[0];
            records.Focus();
            row.Selected = row.Focused = true;
            row.EnsureVisible();
            e.SuppressKeyPress = true;
        };
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyData == (Keys.Control | Keys.F) && StudioSearchField.FocusQuery(search))
                e.SuppressKeyPress = true;
        };
        Shown += (_, _) => search.Focus();
        RefreshRecords();

        void RefreshRecords()
        {
            string query = search.Text.Trim();
            var previous = Selected?.Id;
            records.BeginUpdate();
            try
            {
                records.Items.Clear();
                foreach (var entry in entries.Where(entry => entry.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
                {
                    string name = entry.HasSculptDraft ? $"{entry.Name} · 雕刻稿" : entry.Name;
                    var row = records.Items.Add(new ListViewItem([name, entry.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")])
                        { Tag = entry });
                    if (entry.Id == previous)
                        row.Selected = true;
                }
                if (records.Items.Count == 1)
                    records.Items[0].Selected = true;
            }
            finally { records.EndUpdate(); }
            string count = entries.Length == 0 ? "库中暂无人物，可在拟合整人后保存。" :
                records.Items.Count == 0 ? "没有匹配的人物。" : $"显示 {records.Items.Count} / {entries.Length} 个人物";
            summary.Text = unreadable == 0 ? count : $"{count} · 有 {unreadable} 个记录无法读取";
        }
    }
}
