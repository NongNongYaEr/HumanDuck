namespace HumanDuck;

internal sealed class StudioFileField : TableLayoutPanel
{
    private readonly string extension;
    private readonly string? exactName;

    internal StudioFileField(string label, TextBox path, string extension, string? exactName = null)
    {
        this.extension = extension;
        this.exactName = exactName;
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = RowCount = 2;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var entryRow = new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(34));
        RowStyles.Add(entryRow);
        Margin = new Padding(0, 2, 0, 6);
        Padding = new Padding(9, 6, 9, 7);
        BackColor = StudioStyle.Raised;

        var title = StudioStyle.Label(label, StudioStyle.Text);
        title.Margin = new Padding(0, 0, 0, 4);
        title.AutoSize = false;
        title.AutoEllipsis = true;
        title.Dock = DockStyle.Fill;
        title.Height = title.PreferredHeight;
        path.TextChanged += (_, _) =>
        {
            string file = path.Text.Trim().Trim('"');
            title.Text = file.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && File.Exists(file)
                ? $"{label} · {Path.GetFileName(file)}" : label;
        };
        var type = StudioStyle.Label($"拖入 {extension}", StudioStyle.Muted);
        type.Anchor = AnchorStyles.Right;
        type.Margin = new Padding(3, 0, 0, 4);
        Controls.Add(title, 0, 0);
        Controls.Add(type, 1, 0);
        var input = new Panel { Dock = DockStyle.Fill, BackColor = StudioStyle.InputFill, Margin = new Padding(0, 0, 6, 0) };
        StudioStyle.Input(path);
        path.BorderStyle = BorderStyle.None;
        path.Dock = DockStyle.None;
        path.Margin = Padding.Empty;
        path.AccessibleName = label;
        path.PlaceholderText = exactName ?? $"选择或拖入 {extension} 文件";
        path.BackColor = input.BackColor;
        path.AccessibleDescription = path.PlaceholderText;
        input.Controls.Add(path);
        input.SizeChanged += (_, _) => FitText();
        path.FontChanged += (_, _) => FitText();
        path.GotFocus += (_, _) => input.Invalidate();
        path.LostFocus += (_, _) => input.Invalidate();
        input.Paint += (_, e) =>
        {
            using var pen = new Pen(path.Focused ? StudioStyle.Accent : StudioStyle.Border);
            var rect = Rectangle.Inflate(input.ClientRectangle, -1, -1);
            if (rect.Width > 0 && rect.Height > 0)
            {
                using var outline = StudioStyle.RoundPath(rect, LogicalToDeviceUnits(4));
                e.Graphics.DrawPath(pen, outline);
            }
        };
        input.Click += (_, _) => path.Focus();
        Controls.Add(input, 0, 1);
        var browse = StudioStyle.Button("浏览…");
        void FitEntryHeight() => entryRow.Height = Math.Max(browse.GetPreferredSize(Size.Empty).Height, path.PreferredHeight + LogicalToDeviceUnits(12));
        browse.FontChanged += (_, _) => FitEntryHeight();
        FitEntryHeight();
        browse.Name = path.Name + "Browse";
        browse.AccessibleName = "浏览" + label;
        browse.Margin = Padding.Empty;
        browse.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog { Title = label, CheckFileExists = true,
                Filter = exactName is null ? $"{extension[1..].ToUpperInvariant()} (*{extension})|*{extension}" : $"{exactName}|{exactName}" };
            if (File.Exists(path.Text)) picker.FileName = path.Text;
            if (picker.ShowDialog(FindForm()) == DialogResult.OK) path.Text = picker.FileName;
        };
        Controls.Add(browse, 1, 1);
        foreach (Control target in new Control[] { this, title, type, input, path, browse })
        {
            target.AllowDrop = true;
            target.DragEnter += (_, e) => e.Effect = DropFile(e.Data) is null ? DragDropEffects.None : DragDropEffects.Copy;
            target.DragDrop += (_, e) => { if (DropFile(e.Data) is { } file) path.Text = file; };
        }
        void FitText()
        {
            int inset = LogicalToDeviceUnits(7);
            path.SetBounds(inset, Math.Max(0, (input.ClientSize.Height - path.PreferredHeight) / 2),
                Math.Max(1, input.ClientSize.Width - inset * 2), path.PreferredHeight);
        }
    }

    private string? DropFile(IDataObject? data) =>
        data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        files[0].EndsWith(extension, StringComparison.OrdinalIgnoreCase) && File.Exists(files[0]) &&
        (exactName is null || string.Equals(Path.GetFileName(files[0]), exactName, StringComparison.OrdinalIgnoreCase)) ? files[0] : null;
}
