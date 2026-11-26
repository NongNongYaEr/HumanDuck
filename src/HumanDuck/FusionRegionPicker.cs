namespace HumanDuck;

internal sealed class FusionRegionPicker : Button
{
    internal Func<IEnumerable<FusionHandle>>? AvailablePoints { get; set; }
    internal event Action<FusionHandle>? PointRequested;
    internal ContextMenuStrip Choices { get; } = new() { Renderer = StudioStyle.Renderer };
    private FusionHandle? selected;

    internal FusionRegionPicker()
    {
        Name = "fusionRegionPicker";
        AccessibleName = "选择融合部位";
        AccessibleDescription = "选择要调整的五官或身体部位";
        AccessibleRole = AccessibleRole.ButtonDropDown;
        Dock = DockStyle.Fill;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 0, 6, 0);
        Height = Math.Max(LogicalToDeviceUnits(32), Font.Height + LogicalToDeviceUnits(12));
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Click += (_, _) => OpenChoices();
    }

    internal void ShowTarget(FusionHandle? point, bool body)
    {
        selected = point;
        string name = point?.Name ?? (body ? "身体默认" : "头部默认");
        if (Text == name) return;
        Text = name;
        AccessibleName = $"选择融合部位，当前{name}";
    }

    private void OpenChoices()
    {
        var points = AvailablePoints?.Invoke();
        if (points is null) return;
        foreach (var item in Choices.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        foreach (var group in points.GroupBy(Group))
        {
            var submenu = new ToolStripMenuItem(group.Key);
            foreach (var point in group)
            {
                var item = new ToolStripMenuItem(point.Name) { Tag = point, Checked = selected == point };
                item.Click += (_, _) => PointRequested?.Invoke(point);
                submenu.DropDownItems.Add(item);
            }
            Choices.Items.Add(submenu);
        }
        if (Choices.Items.Count > 0) Choices.Show(this, new Point(0, Height));
    }

    private static string Group(FusionHandle point) => point.Face is { } face ? face switch
    {
        FusionRegion.Nose or FusionRegion.Mouth or FusionRegion.Chin or FusionRegion.EyeLeft or FusionRegion.EyeRight or
            FusionRegion.EarLeft or FusionRegion.EarRight => "五官与下巴",
        _ => "头部轮廓"
    } : point.Body switch
    {
        FusionBodyRegion.UpperArmLeft or FusionBodyRegion.UpperArmRight or FusionBodyRegion.ElbowLeft or FusionBodyRegion.ElbowRight or
            FusionBodyRegion.ForearmLeft or FusionBodyRegion.ForearmRight or FusionBodyRegion.HandLeft or FusionBodyRegion.HandRight or
            FusionBodyRegion.WristLeft or FusionBodyRegion.WristRight => "手臂与手",
        FusionBodyRegion.ThighLeft or FusionBodyRegion.ThighRight or FusionBodyRegion.KneeLeft or FusionBodyRegion.KneeRight or
            FusionBodyRegion.CalfLeft or FusionBodyRegion.CalfRight or FusionBodyRegion.FootLeft or FusionBodyRegion.FootRight => "腿与脚",
        _ => "躯干"
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        int D(int n) => LogicalToDeviceUnits(n);
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        bool hot = ClientRectangle.Contains(PointToClient(Cursor.Position));
        StudioStyle.PaintTile(g, ClientRectangle, hot ? StudioStyle.Hover : StudioStyle.Raised,
            Focused && ShowFocusCues ? StudioStyle.Accent : StudioStyle.Edge, D(6));
        int left = D(8);
        var ink = Enabled ? StudioStyle.Text : StudioStyle.Quiet;
        if (Width >= D(99))
        {
            StudioIcons.Draw(g, StudioIcon.Frame, new Rectangle(left, (Height - D(16)) / 2, D(16), D(16)), StudioStyle.Accent);
            left += D(22);
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Math.Max(1, Width - left - D(20)), Height), ink,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
        int x = Width - D(11), y = Height / 2;
        using var pen = new Pen(StudioStyle.Muted, Math.Max(1, D(1)));
        g.DrawLines(pen, new Point[] { new(x - D(3), y - D(1)), new(x, y + D(2)), new(x + D(3), y - D(1)) });
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Down || keyData == (Keys.Alt | Keys.Down))
        {
            PerformClick();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Choices.Dispose();
        base.Dispose(disposing);
    }
}
