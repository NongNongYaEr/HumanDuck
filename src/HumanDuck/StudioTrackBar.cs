using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace HumanDuck;

// Use the native trackbar for keyboard, pointer capture, accessibility, and the actual thumb position.
internal sealed class StudioTrackBar : TrackBar
{
    internal StudioTrackBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnValueChanged(EventArgs e) { base.OnValueChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        GetRect(Handle, 0x041A, 0, out var rail); // TBM_GETCHANNELRECT
        GetRect(Handle, 0x0419, 0, out var thumb); // TBM_GETTHUMBRECT
        if (rail.Right <= rail.Left || thumb.Right <= thumb.Left) return;
        float scale = DeviceDpi / 96f;
        float x = (thumb.Left + thumb.Right) / 2f, y = (thumb.Top + thumb.Bottom) / 2f;
        bool contrast = SystemInformation.HighContrast;
        var accent = contrast ? SystemColors.Highlight : StudioStyle.Accent;
        var track = contrast ? SystemColors.GrayText : StudioStyle.Border;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var line = new Pen(track, 3 * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float left = rail.Left + (thumb.Right - thumb.Left) / 2f;
        float right = rail.Right - (thumb.Right - thumb.Left) / 2f;
        if (right <= left) return;
        g.DrawLine(line, left, y, right, y);
        bool reversed = RightToLeft == RightToLeft.Yes && RightToLeftLayout;
        float fraction = Minimum < 0 && Maximum > 0 ? -(float)Minimum / ((float)Maximum - Minimum) : 0;
        float origin = left + (right - left) * (reversed ? 1 - fraction : fraction);
        line.Color = Enabled ? accent : track;
        g.DrawLine(line, origin, y, x, y);
        if (fraction > 0)
        {
            using var tick = new Pen(contrast ? SystemColors.WindowText : StudioStyle.Muted, scale);
            g.DrawLine(tick, origin, y - 3 * scale, origin, y + 3 * scale);
        }
        bool focus = Enabled && Focused && ShowFocusCues;
        float radius = (Capture || ClientRectangle.Contains(PointToClient(Cursor.Position)) ? 5.5f : 4.5f) * scale;
        using var halo = new SolidBrush(BackColor);
        g.FillEllipse(halo, x - radius - scale, y - radius - scale, 2 * (radius + scale), 2 * (radius + scale));
        using var knob = new SolidBrush(!Enabled ? track : Capture ? accent : contrast ? SystemColors.WindowText : StudioStyle.Text);
        g.FillEllipse(knob, x - radius, y - radius, radius * 2, radius * 2);
        if (focus)
        {
            using var ring = new Pen(accent, 1.4f * scale);
            radius += 2.4f * scale;
            g.DrawEllipse(ring, x - radius, y - radius, radius * 2, radius * 2);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint GetRect(nint hwnd, int message, nint wParam, out NativeRect rect);
}
