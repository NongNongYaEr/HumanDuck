using System.Drawing.Drawing2D;

namespace HumanDuck;

internal static class BodyParameterStyle
{
    internal static readonly Color Panel = StudioStyle.Surface;
    internal static readonly Color Group = StudioStyle.Raised;
    internal static readonly Color Heading = StudioStyle.Hover;
    internal static readonly Color Track = StudioStyle.InputFill;
    internal static readonly Color Outline = StudioStyle.Border;
    internal static readonly Color Text = StudioStyle.Text;
    internal static readonly Color Muted = StudioStyle.Muted;
    internal static readonly Color Blue = StudioStyle.First;

    internal static CheckBox Toggle(string text, string name, bool selected = false)
    {
        var toggle = new TextToggle { Appearance = Appearance.Button, Text = text, Name = name, Checked = selected,
            AutoSize = true, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 5, 0),
            Padding = new Padding(7, 1, 7, 1), BackColor = Group, ForeColor = Text };
        toggle.FlatAppearance.BorderColor = StudioStyle.Edge;
        toggle.FlatAppearance.MouseOverBackColor = StudioStyle.Hover;
        toggle.FlatAppearance.MouseDownBackColor = StudioStyle.Selected;
        return toggle;
    }

    private sealed class TextToggle : CheckBox
    {
        internal TextToggle() => SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        protected override void OnPaint(PaintEventArgs e) => StudioStyle.PaintButton(this, e, Checked);
    }
}

internal sealed class BodyParameterToggle : CheckBox
{
    private readonly bool guide;
    private bool hover;

    internal BodyParameterToggle(string name, string description, bool guide = false)
    {
        this.guide = guide;
        Name = name;
        AccessibleName = description;
        AutoSize = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
        Cursor = Cursors.Hand;
    }

    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var background = Checked ? StudioStyle.Selected : hover && Enabled ? StudioStyle.Hover : BackColor;
        e.Graphics.Clear(BackColor);
        StudioStyle.PaintTile(e.Graphics, ClientRectangle, background, Focused && ShowFocusCues ? StudioStyle.Accent :
            Checked ? StudioStyle.SelectedBorder : Color.Empty, LogicalToDeviceUnits(5));
        Color ink = !Enabled ? StudioStyle.Quiet : Checked ? StudioStyle.Accent : BodyParameterStyle.Muted;
        using var pen = new Pen(ink, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(ink);
        var state = e.Graphics.Save();
        e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
        float scale = DeviceDpi / 96f;
        e.Graphics.ScaleTransform(scale, scale);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (guide)
        {
            e.Graphics.DrawLine(pen, -5, 0, 5, 0);
            e.Graphics.DrawLine(pen, -5, -2.5f, -5, 2.5f);
            e.Graphics.DrawLine(pen, 5, -2.5f, 5, 2.5f);
        }
        else
        {
            e.Graphics.RotateTransform(24);
            PointF[] head = [new(-3.5f, -5.3f), new(3.5f, -5.3f), new(2.2f, -3.8f), new(2.2f, -.6f),
                new(4, 1.4f), new(-4, 1.4f), new(-2.2f, -.6f), new(-2.2f, -3.8f)];
            if (CheckState == CheckState.Checked)
                e.Graphics.FillPolygon(brush, head);
            else
                e.Graphics.DrawPolygon(pen, head);
            if (CheckState == CheckState.Indeterminate)
                e.Graphics.DrawLine(pen, -3, 0, 3, 0);
            e.Graphics.DrawLine(pen, 0, 1.5f, 0, 6f);
        }
        e.Graphics.Restore(state);

    }
}

internal sealed class BodyParameterScroller : Panel
{
    private readonly Panel viewport = new() { Dock = DockStyle.Fill };
    private readonly Control content;
    private readonly ScrollTrack track;
    private readonly bool constrainContentWidth;
    private int offset;

    internal BodyParameterScroller(Control content, bool constrainContentWidth = false)
    {
        this.content = content;
        this.constrainContentWidth = constrainContentWidth;
        Dock = DockStyle.Fill;
        BackColor = viewport.BackColor = BodyParameterStyle.Panel;
        track = new(this) { Name = "parameterScrollTrack", Dock = DockStyle.Right, Width = LogicalToDeviceUnits(12),
            AccessibleName = "滚动面板", AccessibleRole = AccessibleRole.ScrollBar,
            AccessibleDescription = "方向键逐行滚动，Page Up 和 Page Down 翻页，Home 和 End 跳到两端", TabStop = false };
        viewport.Controls.Add(content);
        Controls.Add(viewport);
        Controls.Add(track);
        viewport.SizeChanged += (_, _) => FitContent();
        content.SizeChanged += (_, _) => ScrollTo(offset);
    }

    internal void ScrollToStart() => ScrollTo(0);

    internal void Reveal(Control control)
    {
        if (!control.Visible)
            return;
        var location = viewport.PointToClient(control.PointToScreen(Point.Empty));
        if (location.Y < 0)
            ScrollTo(offset + location.Y);
        else if (location.Y + control.Height > viewport.ClientSize.Height)
            ScrollTo(offset + location.Y + control.Height - viewport.ClientSize.Height);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Maximum == 0)
        {
            base.OnMouseWheel(e);
            return;
        }
        ScrollTo(offset - e.Delta * LogicalToDeviceUnits(50) / SystemInformation.MouseWheelScrollDelta);
        if (e is HandledMouseEventArgs handled)
            handled.Handled = true;
    }

    private int Maximum => Math.Max(0, content.Height - viewport.ClientSize.Height);

    private void FitContent()
    {
        int width = viewport.ClientSize.Width;
        if (constrainContentWidth)
            content.MaximumSize = new Size(width, 0);
        content.Width = width;
        ScrollTo(offset);
    }

    private void ScrollTo(int position)
    {
        int maximum = Maximum;
        offset = Math.Clamp(position, 0, maximum);
        track.TabStop = maximum > 0;
        content.Top = -offset;
        track.Invalidate();
    }

    private sealed class ScrollTrack(BodyParameterScroller owner) : Control
    {
        private int? grab;
        private bool hot;

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override bool ProcessDialogKey(Keys key)
        {
            if (owner.Maximum == 0) return base.ProcessDialogKey(key);
            int line = Math.Max(Font.Height, LogicalToDeviceUnits(16));
            int page = Math.Max(line, owner.viewport.ClientSize.Height - line);
            int position;
            switch (key)
            {
                case Keys.Up: position = owner.offset - line; break;
                case Keys.Down: position = owner.offset + line; break;
                case Keys.PageUp: position = owner.offset - page; break;
                case Keys.PageDown: position = owner.offset + page; break;
                case Keys.Home: position = 0; break;
                case Keys.End: position = owner.Maximum; break;
                default: return base.ProcessDialogKey(key);
            }
            owner.ScrollTo(position);
            return true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BodyParameterStyle.Panel);
            if (owner.Maximum == 0)
                return;
            bool keyboardFocus = Focused && ShowFocusCues;
            var color = SystemInformation.HighContrast ? SystemColors.WindowText :
                Capture || keyboardFocus ? StudioStyle.Accent : hot ? StudioStyle.Muted : BodyParameterStyle.Outline;
            var thumb = Thumb;
            if (hot || Capture || keyboardFocus) thumb.Inflate(LogicalToDeviceUnits(1), 0);
            StudioStyle.PaintTile(e.Graphics, thumb, color, Color.Empty, LogicalToDeviceUnits(4));
        }

        private Rectangle Thumb
        {
            get
            {
                int height = Math.Min(Height, Math.Max(LogicalToDeviceUnits(23),
                    (int)(Height * (double)owner.viewport.Height / Math.Max(1, owner.content.Height))));
                int top = owner.Maximum == 0 ? 0 : (int)Math.Round((Height - height) * (double)owner.offset / owner.Maximum);
                int inset = LogicalToDeviceUnits(3);
                return new(inset, top, Math.Max(1, Width - 2 * inset), height);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || owner.Maximum == 0)
                return;
            var thumb = Thumb;
            Focus();
            grab = e.Y >= thumb.Top && e.Y < thumb.Bottom ? e.Y - thumb.Top : thumb.Height / 2;
            Capture = true;
            Invalidate();
            MoveThumb(e.Y);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Capture)
                MoveThumb(e.Y);
        }

        protected override void OnMouseUp(MouseEventArgs e) { grab = null; Capture = false; }
        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) grab = null; Invalidate(); }

        private void MoveThumb(int y)
        {
            if (grab is { } anchor)
                owner.ScrollTo((int)Math.Round((y - anchor) * (double)owner.Maximum / Math.Max(1, Height - Thumb.Height)));
        }
    }
}

internal sealed class BodyParameterValue : Panel
{
    private readonly Slider slider;
    private readonly NumericUpDown? input;
    private readonly bool showMeasurement;
    private readonly bool dragModifiers;
    private readonly bool measurementTarget;
    private readonly bool fineDrag;
    private (decimal Minimum, decimal Maximum)? fallbackTrack;
    private decimal value, measured;
    private decimal? dragOrigin;
    private decimal? dragged;
    private bool available, editable, pinned, editing, updating;
    private string description = "";

    internal event Action<decimal>? Committed, Dragged;
    internal event Action? DragStarted;
    internal event Action<bool, decimal>? DragFinished;
    internal NumericUpDown? Input => input;
    internal (decimal Minimum, decimal Maximum)? CreatorRange { get; private set; }
    internal string? RangeDescription
    {
        get
        {
            string? creator = CreatorRange is { } track ? $"Creator 参考滑轨 {track.Minimum:0.00}–{track.Maximum:0.00} cm" : null;
            if (input is null)
                return creator is null ? null : creator + "。只读";
            if (!measurementTarget)
                return creator;
            const string target = "可拖过参考区间或直接输入目标尺寸，提交时复测身形和固定项";
            return creator is null ? target : creator + "。" + target;
        }
    }
    internal bool CancelDrag() => slider.CancelDrag();

    internal BodyParameterValue(string prefix, string label, decimal? step, bool showMeasurement = true,
        bool dragModifiers = false, bool fineDrag = false, bool measurementTarget = false)
    {
        this.showMeasurement = showMeasurement;
        this.dragModifiers = dragModifiers;
        this.measurementTarget = measurementTarget;
        this.fineDrag = fineDrag;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 1, 0, 1);
        slider = new(this) { Name = prefix + "Slider", AccessibleName = label, Dock = DockStyle.Fill };
        Controls.Add(slider);
        if (step is null)
            return;
        input = new SliderNumericInput(this) { Name = prefix + "Target", AccessibleName = label + "目标厘米",
            Dock = DockStyle.Fill, DecimalPlaces = 2, Increment = step.Value, Visible = false,
            BorderStyle = BorderStyle.FixedSingle, Margin = Padding.Empty, BackColor = BodyParameterStyle.Track,
            ForeColor = BodyParameterStyle.Text };
        StudioStyle.Input(input);
        Controls.Add(input);
        input.BringToFront();
        input.ValueChanged += (_, _) =>
        {
            if (!updating && !editing && editable)
                Committed?.Invoke(input.Value);
        };
        input.Leave += (_, _) => FinishInput(commit: true, focusSlider: false);
        input.KeyDown += (_, e) =>
        {
            if (FinishInputKey(e.KeyData))
                e.SuppressKeyPress = true;
        };
    }

    internal void SetFallbackTrack(decimal minimum, decimal maximum)
    {
        if (fallbackTrack == (minimum, maximum))
            return;
        fallbackTrack = (minimum, maximum);
        slider.Invalidate();
    }

    internal void SetRange(decimal minimum, decimal maximum)
    {
        if (input is null || (input.Minimum == minimum && input.Maximum == maximum))
            return;
        updating = true;
        try
        {
            input.Maximum = decimal.MaxValue;
            input.Minimum = minimum;
            input.Maximum = maximum;
        }
        finally { updating = false; }
        DescribeSlider();
        slider.Invalidate();
    }

    internal void SetCreatorRange((decimal Minimum, decimal Maximum)? range)
    {
        if (range == CreatorRange)
            return;
        CreatorRange = range;
        DescribeSlider();
        slider.Invalidate();
    }

    private void DescribeSlider()
    {
        string? ranges = RangeDescription;
        string text = ranges is null ? description : description + "。" + ranges;
        if (slider.AccessibleDescription != text)
            slider.AccessibleDescription = text;
    }

    internal void Display(decimal? current, decimal? target, bool selected, bool canEdit, string description, bool targetPending = false)
    {
        decimal measuredValue = current.GetValueOrDefault();
        decimal nextValue = target ?? measuredValue;
        decimal? nextDragOrigin = targetPending ? current : null;
        bool canChange = canEdit && input is not null;
        if (available == current.HasValue && measured == measuredValue && value == nextValue && pinned == selected &&
            editable == canChange && this.description == description && dragOrigin == nextDragOrigin)
            return;
        available = current.HasValue;
        measured = measuredValue;
        pinned = selected;
        editable = canChange;
        value = nextValue;
        dragOrigin = nextDragOrigin;
        slider.TabStop = editable;
        slider.Cursor = editable ? Cursors.SizeWE : Cursors.Default;
        this.description = description;
        DescribeSlider();
        if (input is not null && !editing)
        {
            updating = true;
            try
            {
                input.Enabled = editable;
                input.Value = Math.Clamp(value, input.Minimum, input.Maximum);
            }
            finally { updating = false; }
        }
        if (!editable)
            FinishInput(commit: false, focusSlider: false);
        slider.Invalidate();
    }

    private void BeginInput()
    {
        if (input is null || !editable)
            return;
        editing = true;
        input.Visible = true;
        input.Focus();
        input.Select(0, input.Text.Length);
    }

    private void FinishInput(bool commit, bool focusSlider)
    {
        if (input is null || !editing)
            return;
        decimal result = Math.Clamp(commit ? input.Value : value, input.Minimum, input.Maximum);
        // Resolve pending NumericUpDown text while editing still suppresses ValueChanged.
        input.Text = result.ToString($"F{input.DecimalPlaces}");
        editing = false;
        input.Visible = false;
        if (focusSlider)
            slider.Focus();
        if (commit && editable && result != value)
            Committed?.Invoke(result);
    }

    private bool FinishInputKey(Keys key)
    {
        if (!editing || key is not (Keys.Enter or Keys.Escape))
            return false;
        FinishInput(key == Keys.Enter, focusSlider: true);
        return true;
    }

    private sealed class SliderNumericInput(BodyParameterValue bar) : NumericUpDown
    {
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            bar.FinishInputKey(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    private sealed class Slider : Control
    {
        private readonly BodyParameterValue bar;
        private bool pressed, dragging, hover;
        private int startX, lastX;
        private decimal initial, continuous, dragMinimum, dragMaximum, dragSpan;

        internal Slider(BodyParameterValue bar)
        {
            this.bar = bar;
            AccessibleRole = AccessibleRole.Slider;
            SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle bounds = ClientRectangle;
            if (bounds.Width < 2 || bounds.Height < 2)
                return;
            e.Graphics.Clear(Parent?.Parent?.BackColor is { A: 255 } background ? background : StudioStyle.Surface);
            int radius = LogicalToDeviceUnits(5);
            StudioStyle.PaintTile(e.Graphics, bounds, bar.pinned ? StudioStyle.Selected : StudioStyle.InputFill,
                Focused || dragging ? StudioStyle.Accent : hover && bar.editable ? StudioStyle.Border : StudioStyle.Edge, radius);
            var value = bar.dragged ?? bar.value;
            var range = bar.CreatorRange ?? bar.fallbackTrack;
            if (range is null && bar.input is { } edit)
                range = (edit.Minimum, edit.Maximum);
            if (range is { } limits && bar.available && limits.Maximum > limits.Minimum)
            {
                float padding = LogicalToDeviceUnits(7), start = padding, end = bounds.Width - padding;
                float position = (float)Math.Clamp((value - limits.Minimum) / (limits.Maximum - limits.Minimum), 0m, 1m);
                float neutral = limits.Minimum < 0 && limits.Maximum > 0 ? (float)(-limits.Minimum / (limits.Maximum - limits.Minimum)) : 0;
                if (end > start)
                {
                    float x = start + (end - start) * position, y = bounds.Bottom - LogicalToDeviceUnits(3);
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float scale = DeviceDpi / 96f;
                    using var line = new Pen(StudioStyle.Border, 1.6f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(line, start, y, end, y);
                    line.Color = dragging || Focused || bar.pinned ? StudioStyle.Accent : bar.editable ? StudioStyle.Muted : StudioStyle.Quiet;
                    g.DrawLine(line, start + (end - start) * neutral, y, x, y);
                    using var marker = new SolidBrush(line.Color);
                    g.FillEllipse(marker, x - 2 * scale, y - 2 * scale, 4 * scale, 4 * scale);
                }
            }
            string format = "F" + (bar.input?.DecimalPlaces ?? 2);
            decimal measured = bar.measured;
            bool showActual = bar.showMeasurement && (bar.pinned || dragging || value != measured) || bar.dragOrigin != null;
            string text = !bar.available ? "—" : showActual ?
                $"{value.ToString(format)}  (实测 {measured.ToString(format)})" : value.ToString(format);
            int inset = LogicalToDeviceUnits(7);
            var textBounds = new Rectangle(inset, 0, Math.Max(0, bounds.Width - 2 * inset), Math.Max(1, bounds.Height - LogicalToDeviceUnits(3)));
            TextRenderer.DrawText(e.Graphics, text, Font, textBounds,
                bar.input is null ? BodyParameterStyle.Muted : BodyParameterStyle.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !bar.editable || bar.input is not { } input)
                return;
            Focus();
            startX = lastX = e.X;
            initial = bar.dragOrigin ?? bar.value;
            dragMinimum = input.Minimum;
            dragMaximum = input.Maximum;
            continuous = Math.Clamp(initial, dragMinimum, dragMaximum);
            var fallback = bar.fallbackTrack ?? (dragMinimum, dragMaximum);
            decimal fallbackSpan = fallback.Maximum - fallback.Minimum;
            dragSpan = bar.CreatorRange is { } range ? range.Maximum - range.Minimum : fallbackSpan;
            if (bar.fineDrag)
                dragSpan = Math.Min(dragSpan, fallbackSpan * 2);
            pressed = Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!pressed || !Capture || bar.input is not { } input)
                return;
            int delta = e.X - startX;
            if (!dragging && Math.Abs(delta) < LogicalToDeviceUnits(4))
                return;
            // Integrate new motion from the last accepted value so reversing at a stop takes effect immediately.
            decimal pixels = e.X - lastX;
            lastX = e.X;
            if (bar.dragModifiers || bar.measurementTarget)
                pixels *= DragMultiplier(ModifierKeys);
            continuous = Math.Clamp(continuous + pixels * dragSpan / Math.Max(Width, LogicalToDeviceUnits(220)),
                dragMinimum, dragMaximum);
            decimal amount = decimal.Round(continuous, input.DecimalPlaces);
            if (!dragging)
            {
                dragging = true;
                bar.DragStarted?.Invoke();
            }
            if (amount != bar.dragged)
            {
                decimal previous = bar.dragged ?? initial;
                bar.dragged = amount;
                if (previous != amount)
                    bar.Dragged?.Invoke(amount);
                Invalidate();
            }
        }

        private static decimal DragMultiplier(Keys keys)
        {
            bool alt = (keys & Keys.Alt) != 0;
            if ((keys & Keys.Shift) != 0)
                return alt ? 100m : 10m;
            if ((keys & Keys.Control) != 0)
                return alt ? .01m : .1m;
            return 1m;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !pressed)
                return;
            bool moved = dragging;
            if (moved)
                OnMouseMove(e);
            FinishPointer(commit: true);
            if (!moved)
                bar.BeginInput();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (pressed && !Capture)
                FinishPointer(commit: false);
        }

        protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is
            Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && CancelDrag())
                return true;
            if (bar.editable && keyData is Keys.Enter or Keys.Space)
            {
                bar.BeginInput();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!bar.editable || bar.input is not { } input)
                return;
            int direction = e.KeyCode switch { Keys.Left or Keys.Down => -1, Keys.Right or Keys.Up => 1, _ => 0 };
            if (direction != 0)
            {
                e.Handled = true;
                bar.Committed?.Invoke(Math.Clamp((bar.dragOrigin ?? bar.value) + direction * input.Increment, input.Minimum, input.Maximum));
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        internal bool CancelDrag()
        {
            if (!pressed)
                return false;
            FinishPointer(commit: false);
            return true;
        }

        private void FinishPointer(bool commit)
        {
            bool moved = dragging;
            decimal last = bar.dragged ?? initial;
            pressed = dragging = false;
            bar.dragged = null;
            bar.DescribeSlider();
            Capture = false;
            if (moved)
                bar.DragFinished?.Invoke(commit, last);
            Invalidate();
        }
    }
}
