namespace HumanDuck;

internal sealed class StudioPageHeading : Label
{
    private readonly Font titleFont = new("Microsoft YaHei UI", 12.5f, FontStyle.Bold);
    private string section = "";
    private StudioIcon icon;

    internal void ShowPage(string title, string group, StudioIcon glyph)
    {
        if (Text == title && section == group && icon == glyph) return;
        section = group;
        icon = glyph;
        Text = title;
        AccessibleName = section.Length > 0 && section != title ? $"{section} · {title}" : title;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        var g = e.Graphics;
        int D(int n) => LogicalToDeviceUnits(n);
        g.Clear(BackColor);
        int left = 0;
        if (Width >= D(110))
        {
            int side = D(32), y = (Height - side) / 2;
            var box = new Rectangle(0, y, side, side);
            StudioStyle.PaintTile(g, box, StudioStyle.Selected, StudioStyle.SelectedBorder, D(8));
            StudioIcons.Draw(g, icon, Rectangle.Inflate(box, -D(6), -D(6)), StudioStyle.Accent);
            left = side + D(8);
        }
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int width = Math.Max(0, Width - left);
        bool context = section.Length != 0 && section != Text && Height >= Font.Height + titleFont.Height;
        int top = 0;
        if (context)
        {
            top = Font.Height;
            TextRenderer.DrawText(g, section, Font, new Rectangle(left, 0, width, top), StudioStyle.Muted, flags);
        }
        TextRenderer.DrawText(g, Text, titleFont, new Rectangle(left, top, width, Height - top), StudioStyle.Text, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) titleFont.Dispose();
        base.Dispose(disposing);
    }
}
