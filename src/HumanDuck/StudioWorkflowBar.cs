namespace HumanDuck;

internal sealed class StudioWorkflowBar : Panel
{
    private static readonly string[] Titles = ["角色来源", "形体塑造", "外观设计", "预览与交付"];
    private readonly ToolStrip[] strips = new ToolStrip[6];
    private readonly Caption?[] captions = new Caption?[6];
    private readonly Size[] measured = new Size[6];
    private readonly ToolStripLabel brand, compactBrand;
    private bool ready, arranging;

    internal int ActiveStep { get; private set; } = -1;

    internal StudioWorkflowBar(ToolStripLabel brand, ToolStripItem[][] steps, ToolStripItem[] utilities)
    {
        if (steps.Length != Titles.Length)
            throw new ArgumentException("需要四个流程步骤。", nameof(steps));
        Name = "workflowBar";
        AccessibleName = "人物制作流程";
        Dock = DockStyle.Top;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        DoubleBuffered = true;
        ResizeRedraw = true;
        this.brand = brand;
        compactBrand = new ToolStripLabel
        {
            AccessibleName = brand.Text, ToolTipText = brand.Text, Image = brand.Image,
            ImageScaling = brand.ImageScaling, DisplayStyle = ToolStripItemDisplayStyle.Image,
            Available = false, Margin = Padding.Empty
        };
        AddStrip(0, "workflowBrand", brand.Text ?? "Human鸭", [brand, compactBrand]);
        for (int i = 0; i < steps.Length; i++)
        {
            AddStrip(i + 1, $"workflowStep{i + 1}", Titles[i], steps[i]);
            AddCaption(i + 1, Titles[i], (i + 1).ToString());
        }
        AddStrip(5, "workflowUtilities", "常用", utilities);
        AddCaption(5, "常用", null);
        ready = true;
        PerformLayout();
    }

    internal void SetActiveStep(int index)
    {
        if (ActiveStep == index || index is < -1 or > 3) return;
        if (ActiveStep >= 0) captions[ActiveStep + 1]!.SetActive(false);
        ActiveStep = index;
        if (index >= 0) captions[index + 1]!.SetActive(true);
    }

    private void AddCaption(int slot, string title, string? number)
    {
        var caption = new Caption(title, number) { Name = strips[slot].Name + "Title" };
        captions[slot] = caption;
        Controls.Add(caption);
    }

    private void AddStrip(int slot, string name, string title, ToolStripItem[] items)
    {
        var strip = new ToolStrip
        {
            Name = name, AccessibleName = title, Dock = DockStyle.None, AutoSize = false,
            GripStyle = ToolStripGripStyle.Hidden, CanOverflow = false,
            LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow,
            BackColor = StudioStyle.Surface, ForeColor = StudioStyle.Text, Renderer = StudioStyle.Renderer,
            ImageScalingSize = LogicalToDeviceUnits(new Size(18, 18)), Padding = Padding.Empty,
            ShowItemToolTips = true, TabStop = false, TabIndex = slot
        };
        strips[slot] = strip;
        foreach (var item in items)
        {
            item.Overflow = ToolStripItemOverflow.Never;
            if (slot == 0) continue;
            item.ForeColor = StudioStyle.Text;
            item.Padding = new Padding(LogicalToDeviceUnits(4), 0, LogicalToDeviceUnits(4), 0);
            item.Margin = new Padding(0, 0, LogicalToDeviceUnits(2), 0);
            item.AvailableChanged += UpdateTabStop;
            item.EnabledChanged += UpdateTabStop;
        }
        strip.Items.AddRange(items);
        if (slot != 0) UpdateTabStop(null, EventArgs.Empty);
        Controls.Add(strip);
        // ToolStrip also raises this for text, image, font and availability changes within original commands.
        strip.LayoutCompleted += (_, _) =>
        {
            if (ready && !arranging && !IsDisposed && !Disposing && MeasureStrip(strip) != measured[slot])
                PerformLayout();
        };

        void UpdateTabStop(object? sender, EventArgs e)
        {
            bool selectable = Array.Exists(items, item => item.Available && item.Enabled && item.CanSelect);
            if (strip.TabStop != selectable) strip.TabStop = selectable;
        }
    }

    private static Size MeasureStrip(ToolStrip strip)
    {
        var size = Size.Empty;
        foreach (ToolStripItem item in strip.Items)
        {
            if (!item.Available) continue;
            var itemSize = item.AutoSize ? item.GetPreferredSize(Size.Empty) : item.Size;
            size.Width += itemSize.Width + item.Margin.Horizontal;
            size.Height = Math.Max(size.Height, itemSize.Height + item.Margin.Vertical);
        }
        return size + strip.Padding.Size;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (!ready || arranging || Disposing || IsDisposed || ClientSize.Width == 0) return;
        arranging = true;
        try { Arrange(); }
        finally { arranging = false; }
    }

    private void Arrange()
    {
        int outer = LogicalToDeviceUnits(9), top = LogicalToDeviceUnits(4), gap = LogicalToDeviceUnits(12);
        int available = Math.Max(1, ClientSize.Width - 2 * outer);
        int captionHeight = Math.Max(Font.Height + LogicalToDeviceUnits(2), LogicalToDeviceUnits(17));
        int toolHeight = LogicalToDeviceUnits(27);
        var widths = new int[strips.Length];
        for (int i = 1; i < strips.Length; i++)
        {
            measured[i] = MeasureStrip(strips[i]);
            // A pixel of slack accommodates the end of WinForms' horizontal stack at fractional DPI.
            widths[i] = Math.Max(measured[i].Width + LogicalToDeviceUnits(2), captions[i]!.PreferredSize.Width);
            toolHeight = Math.Max(toolHeight, measured[i].Height);
        }
        widths[0] = brand.GetPreferredSize(Size.Empty).Width + brand.Margin.Horizontal + LogicalToDeviceUnits(2);
        bool compact = WidthOf(0, strips.Length) > available;
        if (brand.Available == compact)
        {
            brand.Available = !compact;
            compactBrand.Available = compact;
        }
        measured[0] = MeasureStrip(strips[0]);
        widths[0] = measured[0].Width + LogicalToDeviceUnits(2);
        int rowHeight = Math.Max(captionHeight + toolHeight, measured[0].Height);
        int betweenRows = LogicalToDeviceUnits(6), y = top;
        int firstBreak = strips.Length;
        if (WidthOf(0, strips.Length) > available)
        {
            int best = int.MaxValue;
            for (int i = 1; i < strips.Length; i++)
            {
                int widest = Math.Max(WidthOf(0, i), WidthOf(i, strips.Length));
                if (widest <= available && widest < best)
                    (firstBreak, best) = (i, widest);
            }
        }
        for (int start = 0; start < strips.Length;)
        {
            int end = start + 1;
            while (end < strips.Length && end != firstBreak && WidthOf(start, end + 1) <= available) end++;
            int spaces = end - start - 1;
            int rowGap = spaces == 0 ? gap : gap + Math.Clamp((available - WidthOf(start, end)) / spaces,
                0, LogicalToDeviceUnits(12));
            int x = outer;
            for (int i = start; i < end; i++)
            {
                var strip = strips[i];
                if (i == strips.Length - 1)
                    x = Math.Max(x, ClientSize.Width - outer - widths[i]);
                int stripTop = y + rowHeight - toolHeight;
                if (captions[i] is { } caption)
                    caption.SetBounds(x, y, widths[i], captionHeight);
                else
                    stripTop = y + (rowHeight - toolHeight) / 2;
                strip.SetBounds(x, stripTop, widths[i], toolHeight);
                x += widths[i] + rowGap;
            }
            y += rowHeight + betweenRows;
            start = end;
        }
        Height = y - betweenRows + top + 1;
        Invalidate();

        int WidthOf(int start, int end)
        {
            int width = (end - start - 1) * gap;
            for (int i = start; i < end; i++) width += widths[i];
            return width;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!ready) return;
        using var line = new Pen(StudioStyle.Edge);
        int inset = LogicalToDeviceUnits(6);
        for (int i = 1; i < strips.Length; i++)
        {
            var title = captions[i]!;
            if (title.Left <= LogicalToDeviceUnits(9)) continue;
            int x = title.Left - inset;
            e.Graphics.DrawLine(line, x, title.Top + 2, x, strips[i].Bottom - 2);
        }
        e.Graphics.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }

    private sealed class Caption : Control
    {
        private readonly string? number;
        private bool active;
        private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

        internal Caption(string title, string? number)
        {
            this.number = number;
            Text = title;
            AccessibleName = number is null ? title : $"第 {number} 步 {title}";
            AccessibleRole = AccessibleRole.StaticText;
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            DoubleBuffered = true;
        }

        internal void SetActive(bool value)
        {
            active = value;
            AccessibleDescription = value ? "当前步骤" : null;
            Invalidate();
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var text = TextRenderer.MeasureText(Text, Font, Size.Empty, Flags);
            int prefix = number is null ? 0 : Math.Max(Font.Height, LogicalToDeviceUnits(16)) + LogicalToDeviceUnits(5);
            return new(text.Width + prefix + LogicalToDeviceUnits(4), text.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int left = LogicalToDeviceUnits(2);
            if (number is not null)
            {
                int size = Math.Min(Height, Math.Max(Font.Height, LogicalToDeviceUnits(16)));
                var tile = new Rectangle(left, (Height - size) / 2, size, size);
                StudioStyle.PaintTile(e.Graphics, tile, active ? StudioStyle.Selected : StudioStyle.Raised,
                    active ? StudioStyle.SelectedBorder : Color.Empty, LogicalToDeviceUnits(4));
                TextRenderer.DrawText(e.Graphics, number, Font, tile, active ? StudioStyle.Accent : StudioStyle.Muted,
                    Flags | TextFormatFlags.HorizontalCenter);
                left = tile.Right + LogicalToDeviceUnits(5);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(left, 0, Math.Max(0, Width - left), Height),
                active ? StudioStyle.Accent : StudioStyle.Muted, Flags);
        }
    }
}
