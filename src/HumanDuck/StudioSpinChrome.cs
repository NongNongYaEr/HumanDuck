using System.Drawing.Drawing2D;

namespace HumanDuck;

// Only draw the face of the native spin buttons. Their two hit targets and press-repeat remain native.
internal sealed class StudioSpinChrome : NativeWindow
{
    private readonly NumericUpDown number;
    private readonly Control arrows;

    internal StudioSpinChrome(NumericUpDown number)
    {
        this.number = number;
        arrows = number.Controls.Cast<Control>().Single(control => control is not TextBox);
        arrows.HandleCreated += (_, _) => AssignHandle(arrows.Handle);
        arrows.HandleDestroyed += (_, _) => ReleaseHandle();
        arrows.MouseMove += (_, _) =>
        {
            int half = arrows.PointToClient(Cursor.Position).Y < arrows.Height / 2 ? 0 : 1;
            if (hover == half) return;
            hover = half;
            arrows.Invalidate();
        };
        arrows.MouseLeave += (_, _) => { hover = -1; arrows.Invalidate(); };
        if (arrows.IsHandleCreated) AssignHandle(arrows.Handle);
    }

    private int hover = -1;
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (SystemInformation.HighContrast || arrows.IsDisposed || !arrows.IsHandleCreated) return;
        if (m.Msg == 0x000f)
        {
            using var g = Graphics.FromHwnd(arrows.Handle);
            Draw(g);
        }
        else if (m.Msg is 0x0317 or 0x0318 && m.WParam != 0)
        {
            using var g = Graphics.FromHdc(m.WParam);
            Draw(g);
        }
    }

    private void Draw(Graphics g)
    {
        var size = arrows.ClientSize;
        if (size.Width < 3 || size.Height < 4) return;
        g.Clear(StudioStyle.Raised);
        using var edge = new Pen(StudioStyle.Border);
        g.DrawLine(edge, 0, 0, 0, size.Height);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < 2; i++)
        {
            int top = i * size.Height / 2, bottom = (i + 1) * size.Height / 2;
            // Reading NumericUpDown.Value during paint would commit partially typed text.
            bool hot = number.Enabled && hover == i;
            if (hot)
            {
                using var brush = new SolidBrush(arrows.Capture ? StudioStyle.Selected : StudioStyle.Hover);
                g.FillRectangle(brush, 1, top, size.Width - 1, bottom - top);
            }
            using var p = new Pen(!number.Enabled ? StudioStyle.Quiet : hot ? StudioStyle.Accent : StudioStyle.Muted,
                Math.Max(1f, 1.4f * arrows.DeviceDpi / 96f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            float x = size.Width / 2f, y = (top + bottom) / 2f;
            float half = Math.Min(size.Width * .20f, (bottom - top) * .31f);
            float dy = i == 0 ? -half * .39f : half * .39f;
            g.DrawLines(p, new PointF[] { new(x - half, y - dy), new(x, y + dy), new(x + half, y - dy) });
        }
    }
}
