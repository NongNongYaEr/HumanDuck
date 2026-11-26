using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class StudioModeTile : RadioButton
{
    private readonly StudioIcon icon;
    private readonly string detail;

    internal StudioModeTile(string title, string detail, StudioIcon icon)
    {
        this.icon = icon;
        this.detail = detail;
        Text = AccessibleName = title;
        AccessibleDescription = detail;
        Appearance = Appearance.Button;
        AutoSize = false;
        Dock = DockStyle.Fill;
        Cursor = Cursors.Hand;
        MinimumSize = new Size(0, LogicalToDeviceUnits(54));
        Margin = new Padding(0, 0, 5, 5);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        DrawTile(this, e, icon, detail, Checked, Focused && ShowFocusCues);
    }

    internal static void DrawTile(ButtonBase button, PaintEventArgs e, StudioIcon icon, string detail, bool selected, bool keyboardFocus)
    {
        var g = e.Graphics;
        int D(int n) => button.LogicalToDeviceUnits(n);
        bool hot = button.Enabled && button.ClientRectangle.Contains(button.PointToClient(Cursor.Position));
        Color ink = button.Enabled ? StudioStyle.Text : StudioStyle.Quiet;
        Color accent = selected && button.Enabled ? StudioStyle.Accent : StudioStyle.Muted;
        g.Clear(button.Parent?.BackColor ?? StudioStyle.Surface);
        StudioStyle.PaintTile(g, button.ClientRectangle, selected ? StudioStyle.Selected : hot ? StudioStyle.Hover : StudioStyle.Raised,
            keyboardFocus ? StudioStyle.Accent : selected ? StudioStyle.SelectedBorder : StudioStyle.Border, D(7));
        int left = D(10);
        bool room = button.Width >= D(130);
        if (room)
        {
            int iconSize = D(21);
            StudioIcons.Draw(g, icon, new Rectangle(left, (button.Height - iconSize) / 2, iconSize, iconSize), accent);
            left += iconSize + D(8);
        }
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int h = button.Font.Height + D(1), top = (button.Height - 2 * h) / 2;
        int width = Math.Max(1, button.Width - left - D(8));
        TextRenderer.DrawText(g, button.Text, button.Font, new Rectangle(left, top, width, h), ink, flags);
        TextRenderer.DrawText(g, detail, button.Font, new Rectangle(left, top + h, width, h), accent, flags);
        if (selected)
        {
            using var marker = new SolidBrush(accent);
            g.FillRectangle(marker, 0, button.Height / 3, D(3), button.Height / 3);
        }
    }
}

internal sealed class StudioDisclosure : Button
{
    private bool expanded;
    internal bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            AccessibleDescription = value ? "已展开" : "已收起";
            Invalidate();
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }

    internal StudioDisclosure(string label)
    {
        Text = AccessibleName = label;
        AccessibleDescription = "已收起";
        AutoSize = false;
        Dock = DockStyle.Top;
        Height = Math.Max(LogicalToDeviceUnits(32), Font.Height + LogicalToDeviceUnits(10));
        Margin = Padding.Empty;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        var g = e.Graphics;
        int D(int n) => LogicalToDeviceUnits(n);
        bool hot = Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position));
        g.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        var bg = hot ? StudioStyle.Hover : expanded ? StudioStyle.Raised : StudioStyle.Surface;
        var border = Focused && ShowFocusCues ? StudioStyle.Accent : expanded ? StudioStyle.Border : StudioStyle.Edge;
        StudioStyle.PaintTile(g, ClientRectangle, bg, border, D(5));
        var ink = Enabled ? StudioStyle.Text : StudioStyle.Quiet;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(D(11), 0, Math.Max(1, Width - D(38)), Height), ink,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        float x = Width - D(15), y = Height / 2f, t = DeviceDpi / 96f;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(expanded && Enabled ? StudioStyle.Accent : StudioStyle.Muted, 1.6f * t)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (expanded) g.DrawLines(pen, new PointF[] { new(x - 4*t, y - 2*t), new(x, y + 2*t), new(x + 4*t, y - 2*t) });
        else g.DrawLines(pen, new PointF[] { new(x - 2*t, y - 4*t), new(x + 2*t, y), new(x - 2*t, y + 4*t) });
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (Enabled && keyData is Keys.Left or Keys.Right)
        {
            if ((keyData == Keys.Right) != Expanded) PerformClick();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }
}

internal sealed class WardrobeCategoryButton : Button
{
    private readonly Bitmap? preview;
    private readonly Color backdrop = StudioStyle.InputFill;
    internal WardrobeCategoryButton(WardrobeSlot slot, string key)
    {
        Text = AccessibleName = slot.Label();
        Name = $"characterWardrobe{slot}";
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 6, 7);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        using var stream = typeof(WardrobeCategoryButton).Assembly.GetManifestResourceStream($"HumanDuck.WardrobeThumbnails.{key}.png");
        if (stream is not null)
        {
            using var source = Image.FromStream(stream);
            preview = new Bitmap(source);
            var sample = preview.GetPixel(0, 0);
            if (sample.A == 255) backdrop = sample;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        var g = e.Graphics;
        int D(int n) => LogicalToDeviceUnits(n);
        bool hot = Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position));
        var panel = Enabled ? StudioStyle.Raised : StudioStyle.Surface;
        var ink = Enabled ? StudioStyle.Text : StudioStyle.Quiet;
        g.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        StudioStyle.PaintTile(g, ClientRectangle, panel, hot || Focused ? StudioStyle.Accent : StudioStyle.Border, D(8));
        int label = Math.Max(D(28), Font.Height + D(6)), h = Height - label - D(3);
        if (preview is not null && h > 0)
        {
            var state = g.Save();
            var inside = Rectangle.Inflate(ClientRectangle, -1, -1);
            using var outline = StudioStyle.RoundPath(inside, D(7));
            g.SetClip(outline, CombineMode.Intersect);
            using var fill = new SolidBrush(backdrop);
            g.FillRectangle(fill, 1, 1, Width - 2, h + D(2));
            float scale = Math.Min((Width - D(6)) / (float)preview.Width, h / (float)preview.Height);
            float w = preview.Width * scale, height = preview.Height * scale;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(preview, (Width - w) / 2, D(2), w, height);
            if (!Enabled)
            {
                using var veil = new SolidBrush(Color.FromArgb(125, StudioStyle.Surface));
                g.FillRectangle(veil, 1, 1, Width - 2, h + D(2));
            }
            g.Restore(state);
        }
        var caption = new Rectangle(D(9), Height - label, Math.Max(1, Width - D(33)), label);
        TextRenderer.DrawText(g, Text, Font, caption, ink, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        var x = Width - D(15);
        var y = Height - label / 2;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(hot ? StudioStyle.Accent : StudioStyle.Muted, 1.5f * DeviceDpi / 96f) { LineJoin = LineJoin.Round };
        g.DrawLines(pen, new Point[] { new(x - D(2), y - D(3)), new(x + D(1), y), new(x - D(2), y + D(3)) });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) preview?.Dispose();
        base.Dispose(disposing);
    }
}
