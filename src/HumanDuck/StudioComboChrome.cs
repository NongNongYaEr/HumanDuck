using System.Drawing.Drawing2D;

namespace HumanDuck;

// Retain the native ComboBox's selection, keyboard, list and accessibility behavior.
internal sealed class StudioComboChrome : NativeWindow
{
    private const int Paint = 0x000F, Print = 0x0317, PrintClient = 0x0318;
    private readonly ComboBox combo;
    private bool hover;

    internal StudioComboChrome(ComboBox combo)
    {
        this.combo = combo;
        combo.HandleCreated += (_, _) => AssignHandle(combo.Handle);
        combo.HandleDestroyed += (_, _) => ReleaseHandle();
        combo.MouseEnter += (_, _) => { hover = true; combo.Invalidate(); };
        combo.MouseLeave += (_, _) => { hover = false; combo.Invalidate(); };
        combo.GotFocus += (_, _) => combo.Invalidate();
        combo.LostFocus += (_, _) => combo.Invalidate();
        combo.DropDown += (_, _) => combo.Invalidate();
        combo.DropDownClosed += (_, _) => combo.Invalidate();
        if (combo.IsHandleCreated)
            AssignHandle(combo.Handle);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (combo.IsDisposed || !combo.IsHandleCreated || SystemInformation.HighContrast ||
            combo.DropDownStyle != ComboBoxStyle.DropDownList)
            return;
        if (m.Msg == Paint)
        {
            using var graphics = Graphics.FromHwnd(combo.Handle);
            DrawFace(graphics);
        }
        else if (m.Msg is Print or PrintClient && m.WParam != nint.Zero)
        {
            using var graphics = Graphics.FromHdc(m.WParam);
            DrawFace(graphics);
        }
    }

    private void DrawFace(Graphics graphics)
    {
        var bounds = combo.ClientRectangle;
        if (bounds.Width < 12 || bounds.Height < 8)
            return;
        bool enabled = combo.Enabled;
        var parent = combo.Parent?.BackColor ?? StudioStyle.Surface;
        using var underlay = new SolidBrush(parent.A == 255 ? parent : StudioStyle.Surface);
        graphics.FillRectangle(underlay, bounds);
        StudioStyle.PaintTile(graphics, bounds, enabled ? StudioStyle.InputFill : StudioStyle.Raised,
            combo.DroppedDown || enabled && combo.Focused ? StudioStyle.Accent : hover ? StudioStyle.Border : StudioStyle.Edge,
            combo.LogicalToDeviceUnits(5));
        int right = combo.LogicalToDeviceUnits(25), left = combo.LogicalToDeviceUnits(8);
        var text = new Rectangle(left, 0, Math.Max(0, bounds.Width - left - right), bounds.Height);
        TextRenderer.DrawText(graphics, combo.Text, combo.Font, text, enabled ? StudioStyle.Text : StudioStyle.Quiet,
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(enabled ? StudioStyle.Muted : StudioStyle.Quiet, 1.35f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float x = bounds.Width - right / 2f, y = bounds.Height / 2f;
        float half = combo.LogicalToDeviceUnits(3);
        float dy = combo.DroppedDown ? -1 : 1;
        graphics.DrawLines(pen, [new PointF(x - half, y - dy), new PointF(x, y + 2 * dy), new PointF(x + half, y - dy)]);
        graphics.Restore(state);
    }
}
