namespace HumanDuck;

internal class StudioGlyphButton : Button
{
    internal StudioIcon Icon { get; set; }
    internal StudioGlyphButton(StudioIcon icon)
    {
        Icon = icon;
        StudioStyle.StyleButton(this);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Padding = Margin = Padding.Empty;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var bounds = ClientRectangle;
        bool hot = Enabled && bounds.Contains(PointToClient(Cursor.Position));
        bool down = hot && Capture && MouseButtons.HasFlag(MouseButtons.Left);
        var fg = SystemInformation.HighContrast ? SystemColors.ControlText :
            !Enabled ? StudioStyle.Quiet : down ? StudioStyle.Accent : hot ? StudioStyle.Text : StudioStyle.Muted;
        var fill = SystemInformation.HighContrast ? SystemColors.Control : down ? StudioStyle.Selected : hot ? StudioStyle.Hover : BackColor;
        e.Graphics.Clear(Parent?.BackColor is { A: 255 } bg ? bg : StudioStyle.Surface);
        StudioStyle.PaintTile(e.Graphics, bounds, fill, Focused && ShowFocusCues ? fg :
            FlatAppearance.BorderSize == 0 ? Color.Empty : StudioStyle.Border, LogicalToDeviceUnits(5));
        int size = Math.Min(Math.Min(Width, Height) - 4, LogicalToDeviceUnits(16));
        StudioIcons.Draw(e.Graphics, Icon, new Rectangle((Width - size) / 2, (Height - size) / 2, size, size), fg);
    }
}

internal sealed class StudioSearchField : Panel
{
    private readonly TextBox edit;
    internal Button ClearButton { get; }

    internal StudioSearchField(TextBox edit, string? clearName = null)
    {
        this.edit = edit;
        Name = edit.Name + "Field";
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = edit.AccessibleName ?? edit.PlaceholderText;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Margin = Padding.Empty;
        Dock = DockStyle.Top;
        BackColor = StudioStyle.InputFill;
        StudioStyle.Input(edit);
        edit.BorderStyle = BorderStyle.None;
        edit.Dock = DockStyle.None;
        edit.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        edit.Margin = Padding.Empty;
        edit.AccessibleName ??= edit.PlaceholderText;
        edit.TabIndex = 0;
        ClearButton = new StudioGlyphButton(StudioIcon.Clear) { Name = clearName ?? edit.Name + "Clear",
            Text = "清空", AccessibleName = "清空搜索", TabIndex = 1, BackColor = BackColor };
        ClearButton.FlatAppearance.BorderSize = 0;
        Controls.AddRange([edit, ClearButton]);
        ClearButton.Click += (_, _) => { edit.Clear(); edit.Focus(); };
        edit.TextChanged += (_, _) => UpdateClear();
        edit.GotFocus += (_, _) => Invalidate();
        edit.LostFocus += (_, _) => Invalidate();
        ClearButton.GotFocus += (_, _) => Invalidate();
        ClearButton.LostFocus += (_, _) => Invalidate();
        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) edit.Focus(); };
        Height = Math.Max(LogicalToDeviceUnits(32), edit.PreferredHeight + LogicalToDeviceUnits(10));
        UpdateClear();
    }

    internal static bool FocusQuery(TextBox box)
    {
        if (!box.CanFocus || !box.Focus()) return false;
        box.SelectAll();
        return true;
    }

    private void UpdateClear()
    {
        bool hasText = edit.TextLength != 0;
        ClearButton.Enabled = hasText;
        ClearButton.Visible = hasText;
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (ClearButton is null) return;
        int inset = LogicalToDeviceUnits(4), side = Math.Min(LogicalToDeviceUnits(24), Height - 2 * inset);
        ClearButton.SetBounds(Width - side - inset, (Height - side) / 2, side, side);
        int left = LogicalToDeviceUnits(31);
        edit.SetBounds(left, (Height - edit.Height) / 2, Math.Max(1, ClearButton.Left - left - inset), edit.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var bg = Parent?.BackColor;
        e.Graphics.Clear(bg is { A: 255 } color ? color : StudioStyle.Surface);
        StudioStyle.PaintTile(e.Graphics, ClientRectangle, BackColor,
            ContainsFocus ? StudioStyle.Accent : StudioStyle.Border, LogicalToDeviceUnits(7));
        int icon = LogicalToDeviceUnits(15);
        StudioIcons.Draw(e.Graphics, StudioIcon.Search, new Rectangle(LogicalToDeviceUnits(9), (Height - icon) / 2, icon, icon),
            ContainsFocus ? StudioStyle.Accent : StudioStyle.Muted);
    }
}
