using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class StudioCheckBox : CheckBox
{
    internal StudioCheckBox()
    {
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast || Image is not null || RightToLeft == RightToLeft.Yes)
        {
            base.OnPaint(e);
            return;
        }
        if (Appearance == Appearance.Button)
        {
            StudioStyle.PaintButton(this, e, Checked);
            return;
        }
        var g = e.Graphics;
        int gap = LogicalToDeviceUnits(4);
        var area = Rectangle.FromLTRB(Padding.Left, Padding.Top, Width - Padding.Right, Height - Padding.Bottom);
        int side = Math.Min(Math.Min(area.Width, area.Height), LogicalToDeviceUnits(14));
        if (side < 3) return;
        bool right = CheckAlign is ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight;
        bool center = CheckAlign is ContentAlignment.MiddleCenter or ContentAlignment.TopCenter or ContentAlignment.BottomCenter;
        int x = right ? area.Right - side : center ? area.Left + (area.Width - side) / 2 : area.Left;
        int y = CheckAlign is ContentAlignment.TopLeft or ContentAlignment.TopRight or ContentAlignment.TopCenter ? area.Top :
            CheckAlign is ContentAlignment.BottomLeft or ContentAlignment.BottomRight or ContentAlignment.BottomCenter ?
            area.Bottom - side : area.Top + (area.Height - side) / 2;
        bool marked = CheckState != CheckState.Unchecked;
        bool hot = Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position));
        var box = new Rectangle(x, y, side, side);
        StudioStyle.PaintTile(g, box, marked ? Enabled ? StudioStyle.Accent : StudioStyle.Border : StudioStyle.InputFill,
            Enabled && (hot || Focused && ShowFocusCues) ? StudioStyle.Accent : marked ? Color.Empty : StudioStyle.Quiet, LogicalToDeviceUnits(4));
        if (marked)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var ink = new Pen(Enabled ? StudioStyle.Canvas : StudioStyle.Muted, Math.Max(1.4f, side * .12f))
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            if (CheckState == CheckState.Indeterminate)
                g.DrawLine(ink, x + side * .25f, y + side * .5f, x + side * .75f, y + side * .5f);
            else
                g.DrawLines(ink, new PointF[] { new(x + side * .23f, y + side * .51f), new(x + side * .43f, y + side * .70f),
                    new(x + side * .79f, y + side * .30f) });
        }
        var caption = right ? Rectangle.FromLTRB(area.Left, area.Top, box.Left - gap, area.Bottom) :
            Rectangle.FromLTRB(box.Right + gap, area.Top, area.Right, area.Bottom);
        if (Text.Length > 0 && caption.Width > 0)
            TextRenderer.DrawText(g, Text, Font, caption, Enabled ? ForeColor : StudioStyle.Quiet, TextFormatFlags.NoPadding |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
                (UseMnemonic ? (ShowKeyboardCues ? 0 : TextFormatFlags.HidePrefix) : TextFormatFlags.NoPrefix));
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Text.Length > 0 ? caption : ClientRectangle, StudioStyle.Accent, BackColor);
    }
}
