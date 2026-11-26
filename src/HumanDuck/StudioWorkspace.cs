namespace HumanDuck;

internal sealed class StudioTabs : TabControl
{
    internal StudioTabs()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Multiline = true;
        ItemSize = new Size(0, 36);
        Padding = new Point(11, 5);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(StudioStyle.Surface);
        for (int i = 0; i < TabCount; i++)
        {
            var bounds = GetTabRect(i);
            bool active = i == SelectedIndex;
            bounds.Inflate(-2, -2);
            StudioStyle.PaintTile(e.Graphics, bounds, active ? StudioStyle.Selected : StudioStyle.Surface,
                active ? StudioStyle.SelectedBorder : Color.Empty, LogicalToDeviceUnits(5));
            TextRenderer.DrawText(e.Graphics, TabPages[i].Text, Font, bounds,
                active ? StudioStyle.Accent : StudioStyle.Muted, TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            if (active)
            {
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -4, -4), StudioStyle.Accent, StudioStyle.Selected);
            }
        }
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }
}

internal sealed class WorkspaceStart : Panel
{
    internal Button Open { get; } = StudioStyle.Button("导入 GLB", primary: true);
    internal Button Library { get; } = StudioStyle.Button("浏览人物库");

    internal WorkspaceStart()
    {
        Name = "workspaceStart";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Canvas;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            BackColor = Color.Transparent, Padding = new Padding(36, 8, 16, 8) };
        rows.RowStyles.Add(new RowStyle(SizeType.Percent, 44));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.Percent, 56));
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, BackColor = Color.Transparent };
        var actions = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty, BackColor = Color.Transparent };
        actions.Controls.AddRange([Open, Library]);
        Add(StudioStyle.Heading("开始编辑人物", 25), 12);
        Add(StudioStyle.Label("拖入自己的 GLB 开始预览，或打开已保存的人物。", StudioStyle.Muted), 20);
        Add(actions, 0);
        rows.Controls.Add(content, 0, 1);
        Controls.Add(rows);

        void Add(Control control, int spacing)
        {
            control.Anchor = AnchorStyles.Left;
            control.Margin = new Padding(0, 0, 0, spacing);
            content.Controls.Add(control);
        }
    }

}

internal sealed class StudioNoticeDialog : Form
{
    internal StudioNoticeDialog(string action, string message, string? detail = null, string? accept = null,
        bool preferCancel = false, string? cancelText = null, string? secondary = null)
    {
        Text = "Human鸭";
        ClientSize = new Size(560, 256);
        MinimumSize = new Size(420, 236);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        StudioStyle.Dialog(this);
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var heading = StudioStyle.Heading(action);
        heading.Margin = Padding.Empty;
        heading.Dock = DockStyle.Fill;
        heading.TextAlign = ContentAlignment.MiddleLeft;
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 12) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var symbol = new Panel { Size = LogicalToDeviceUnits(new Size(34, 34)), Margin = new Padding(0, 0, 10, 0) };
        symbol.Paint += (_, e) =>
        {
            StudioStyle.PaintTile(e.Graphics, symbol.ClientRectangle, StudioStyle.Selected, StudioStyle.SelectedBorder,
                symbol.LogicalToDeviceUnits(8));
            int inset = symbol.LogicalToDeviceUnits(7);
            StudioIcons.Draw(e.Graphics, StudioIcon.Info, Rectangle.Inflate(symbol.ClientRectangle, -inset, -inset), StudioStyle.Accent);
        };
        header.Controls.Add(symbol, 0, 0);
        header.Controls.Add(heading, 1, 0);
        rows.Controls.Add(header);
        var body = new RichTextBox { Text = message, ReadOnly = true, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
            Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12), AccessibleName = "错误详情" };
        StudioStyle.Input(body);
        if (accept is not null) body.AccessibleName = action;
        body.BorderStyle = BorderStyle.None;
        var messagePanel = new Panel { Dock = DockStyle.Fill, BackColor = StudioStyle.InputFill,
            Padding = new Padding(12, 9, 9, 9), Margin = new Padding(0, 0, 0, 12) };
        messagePanel.Controls.Add(body);
        rows.Controls.Add(messagePanel);
        var dismiss = StudioStyle.Button(cancelText ?? (accept is null ? "关闭" : preferCancel ? "继续编辑" : "返回编辑"),
            primary: accept is null || preferCancel);
        dismiss.DialogResult = accept is null ? DialogResult.OK : DialogResult.Cancel;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.Add(dismiss);
        if (secondary is not null)
        {
            var alternative = StudioStyle.Button(secondary);
            alternative.Name = "noticeSecondary";
            alternative.DialogResult = DialogResult.Yes;
            actions.Controls.Add(alternative);
        }
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var copy = StudioStyle.Button("复制详情");
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(detail); copy.Text = "已复制"; }
                catch (System.Runtime.InteropServices.ExternalException) { copy.Text = "请重试复制"; }
            };
            actions.Controls.Add(copy);
        }
        rows.Controls.Add(actions);
        Controls.Add(rows);
        AcceptButton = CancelButton = dismiss;
        if (accept is not null)
        {
            var proceed = StudioStyle.Button(accept, primary: !preferCancel);
            proceed.Name = preferCancel ? "noticeConfirmDiscard" : "fusionAcceptSculptBinding";
            proceed.DialogResult = DialogResult.OK;
            actions.Controls.Add(proceed);
            if (!preferCancel)
            {
                actions.Controls.SetChildIndex(proceed, 0);
                AcceptButton = proceed;
            }
        }
        int measured = TextRenderer.MeasureText(message, Font,
            new Size(Math.Max(1, ClientSize.Width - LogicalToDeviceUnits(76)), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height;
        ClientSize = new Size(ClientSize.Width, Math.Clamp(measured + LogicalToDeviceUnits(172),
            LogicalToDeviceUnits(200), LogicalToDeviceUnits(440)));
        ActiveControl = AcceptButton as Button;
        body.Select(0, 0);
    }
}
