using System.Drawing.Drawing2D;

namespace HumanDuck;

internal enum FusionCardIcon { Decrease, Increase, Replace, Lock, Unlock }

internal static class FusionCardIcons
{
    internal static void Paint(Control control, Graphics g, FusionCardIcon icon, bool selected, bool focus)
    {
        var bounds = control.ClientRectangle;
        bool step = icon is FusionCardIcon.Decrease or FusionCardIcon.Increase;
        bool hot = control.Enabled && bounds.Contains(control.PointToClient(Cursor.Position));
        bool pressed = hot && control.Capture && Control.MouseButtons.HasFlag(MouseButtons.Left);
        g.Clear(control.BackColor);
        var fill = selected || pressed ? StudioStyle.Selected : hot ? StudioStyle.Hover :
            step ? Color.Empty : StudioStyle.Surface;
        var border = focus ? StudioStyle.Accent : selected || pressed ? StudioStyle.SelectedBorder :
            hot || !step ? StudioStyle.Border : Color.Empty;
        StudioStyle.PaintTile(g, bounds, fill, border, control.LogicalToDeviceUnits(6));

        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool caption = icon == FusionCardIcon.Replace && bounds.Width >= control.LogicalToDeviceUnits(50);
        g.TranslateTransform(caption ? control.LogicalToDeviceUnits(13) : bounds.Width / 2f, bounds.Height / 2f);
        g.ScaleTransform(control.DeviceDpi / 96f, control.DeviceDpi / 96f);
        var ink = !control.Enabled ? Color.FromArgb(96, 111, 125) : selected || pressed ? StudioStyle.Accent :
            hot || step ? StudioStyle.Text : StudioStyle.Muted;
        using var p = new Pen(ink, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (icon)
        {
            case FusionCardIcon.Decrease:
            case FusionCardIcon.Increase:
                g.DrawLine(p, -4, 0, 4, 0);
                if (icon == FusionCardIcon.Increase) g.DrawLine(p, 0, -4, 0, 4);
                break;
            case FusionCardIcon.Replace:
                g.DrawLine(p, -6, -3, 5.5f, -3);
                g.DrawLines(p, new PointF[] { new(2.5f, -6), new(5.5f, -3), new(2.5f, 0) });
                g.DrawLine(p, 6, 3, -5.5f, 3);
                g.DrawLines(p, new PointF[] { new(-2.5f, 0), new(-5.5f, 3), new(-2.5f, 6) });
                break;
            case FusionCardIcon.Lock:
            case FusionCardIcon.Unlock:
                bool closed = icon == FusionCardIcon.Lock;
                float left = closed ? -3.5f : 0;
                g.DrawArc(p, left, closed ? -7 : -8.5f, 7, 7, 180, 180);
                g.DrawLine(p, left, closed ? -3.5f : -5, left, -1);
                if (closed) g.DrawLine(p, left + 7, -3.5f, left + 7, -1);
                using (var body = StudioStyle.RoundPath(new RectangleF(-5.5f, -1, 11, 8), 2))
                    g.DrawPath(p, body);
                g.DrawLine(p, 0, 2, 0, 4);
                break;
        }
        g.Restore(state);
        if (caption)
        {
            int start = control.LogicalToDeviceUnits(25);
            TextRenderer.DrawText(g, control.Text, control.Font, new Rectangle(start, 0, bounds.Width - start, bounds.Height),
                ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
        if (step && !hot)
        {
            using var divider = new Pen(StudioStyle.Border);
            int x = icon == FusionCardIcon.Decrease ? bounds.Width - 1 : 0;
            int inset = control.LogicalToDeviceUnits(6);
            g.DrawLine(divider, x, inset, x, bounds.Height - inset - 1);
        }
    }
}

internal sealed class FusionIconButton : Button
{
    private readonly FusionCardIcon icon;
    private readonly System.Windows.Forms.Timer? repeat;
    private bool repeated;
    private bool releasing;

    internal FusionIconButton(FusionCardIcon icon)
    {
        this.icon = icon;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        if (icon is not (FusionCardIcon.Increase or FusionCardIcon.Decrease)) return;
        repeat = new();
        repeat.Tick += (_, _) =>
        {
            if (!Capture || !Enabled) { repeat.Stop(); return; }
            if (!ClientRectangle.Contains(PointToClient(Cursor.Position))) return;
            repeated = true;
            repeat.Interval = 95;
            base.OnClick(EventArgs.Empty);
        };
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (repeat is null || e.Button != MouseButtons.Left) return;
        repeated = false;
        repeat.Interval = 450;
        repeat.Start();
    }

    protected override void OnClick(EventArgs e)
    {
        if (!releasing || !repeated) base.OnClick(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        repeat?.Stop();
        releasing = true;
        try { base.OnMouseUp(e); }
        finally { releasing = false; repeated = false; }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) repeat?.Stop();
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e) =>
        FusionCardIcons.Paint(this, e.Graphics, icon, false, Focused && ShowFocusCues);

    protected override void Dispose(bool disposing)
    {
        if (disposing) repeat?.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class FusionLockButton : CheckBox
{
    internal FusionLockButton()
    {
        Cursor = Cursors.Hand;
        AutoSize = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e) => FusionCardIcons.Paint(this, e.Graphics,
        Checked ? FusionCardIcon.Lock : FusionCardIcon.Unlock, Checked, Focused && ShowFocusCues);
}

internal sealed class FusionPercentStepper : Panel
{
    private readonly FusionIconButton less = new(FusionCardIcon.Decrease);
    private readonly FusionIconButton more = new(FusionCardIcon.Increase);
    private readonly Label unit = StudioStyle.Label("%", StudioStyle.Muted);
    private readonly Panel digits = new() { BackColor = StudioStyle.InputFill };
    private readonly Control nativeSpinner;
    private bool editing;
    private readonly Color tint;
    private readonly Font valueFont = new("Segoe UI", 10f, FontStyle.Bold);
    private int limit = 100;
    internal NumericUpDown Number { get; } = new();

    internal FusionPercentStepper(LibraryCharacter entry, Color tint, ToolTip tips)
    {
        this.tint = tint;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        Number.Name = $"fusionPercent_{entry.Id:N}";
        Number.AccessibleName = entry.Name + " 百分比";
        Number.BorderStyle = BorderStyle.None;
        Number.TextAlign = HorizontalAlignment.Right;
        Number.BackColor = StudioStyle.InputFill;
        Number.ForeColor = StudioStyle.Text;
        Number.Font = valueFont;
        nativeSpinner = Number.Controls.Cast<Control>().Single(child => child is not TextBox);
        nativeSpinner.Visible = false;
        digits.Controls.Add(Number);
        AccessibleName = entry.Name + " 配比";
        AccessibleRole = AccessibleRole.Grouping;
        unit.AutoSize = false;
        unit.TextAlign = ContentAlignment.MiddleLeft;
        unit.BackColor = less.BackColor = more.BackColor = StudioStyle.InputFill;
        unit.Cursor = Cursors.IBeam;
        unit.Click += (_, _) => Number.Focus();
        less.Name = $"fusionDecrease_{entry.Id:N}";
        more.Name = $"fusionIncrease_{entry.Id:N}";
        less.AccessibleName = $"减少 {entry.Name} 的配比";
        more.AccessibleName = $"增加 {entry.Name} 的配比";
        tips.SetToolTip(less, "减少 1%，长按连续调节");
        tips.SetToolTip(more, "增加 1%，长按连续调节");
        less.TabStop = more.TabStop = false;
        less.Click += (_, _) => Number.DownButton();
        more.Click += (_, _) => Number.UpButton();
        Number.Enter += (_, _) => { editing = true; Invalidate(); };
        Number.Leave += (_, _) => { editing = false; Invalidate(); };
        Number.ValueChanged += (_, _) => UpdateButtons();
        Controls.AddRange([less, digits, unit, more]);
        UpdateButtons();
    }

    internal void SetLimit(int value)
    {
        if (limit == value) return;
        limit = value;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        less.Enabled = Number.Value > Number.Minimum;
        more.Enabled = Number.Value < limit;
        if (!Enabled)
        {
            AccessibleDescription = $"{Number.Value:0}%";
            Invalidate();
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Number is null) return;
        int D(int n) => LogicalToDeviceUnits(n);
        int pad = D(3), side = D(24);
        less.SetBounds(pad, pad, side, Height - 2 * pad);
        more.SetBounds(Width - pad - side, pad, side, Height - 2 * pad);
        // The hidden WinForms spinner still reserves space inside NumericUpDown. Clip that strip
        // outside the digit well so the native caret, centered readout, and suffix never overlap.
        int middle = Math.Max(1, more.Left - less.Right);
        digits.SetBounds(less.Right, pad, middle / 2 + D(2), Height - 2 * pad);
        Number.SetBounds(0, (digits.Height - Number.PreferredHeight) / 2,
            digits.Width + nativeSpinner.Width, Number.PreferredHeight);
        unit.SetBounds(digits.Right, pad, Math.Max(1, more.Left - digits.Right), digits.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        StudioStyle.PaintTile(e.Graphics, ClientRectangle, StudioStyle.InputFill,
            editing && Enabled ? tint : StudioStyle.Border, LogicalToDeviceUnits(8));
        if (!Enabled)
        {
            var area = Rectangle.FromLTRB(less.Right, 0, more.Left, Height);
            TextRenderer.DrawText(e.Graphics, $"{Number.Value:0}%", valueFont, area, StudioStyle.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        if (Number is null) return;
        digits.Visible = unit.Visible = Enabled;
        AccessibleDescription = Enabled ? null : $"{Number.Value:0}%";
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) valueFont.Dispose();
    }
}
