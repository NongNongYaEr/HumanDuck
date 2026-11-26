using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class SkinAccentRegionPicker : Panel
{
    private static readonly string[] RegionNames = ["头皮", "额头", "鼻部", "眼下", "面颊", "唇部", "下巴", "耳朵"];
    private const int DiagramWidth = 200;
    private readonly Label caption = StudioStyle.Label(RegionNames[0], BodyParameterStyle.Text);
    private readonly ToolTip tips = new();
    private readonly List<RegionButton> regions = [];

    internal int SelectedIndex { get; private set; }
    internal event EventHandler? SelectedIndexChanged;

    internal SkinAccentRegionPicker()
    {
        Name = "skinRegion";
        AccessibleName = "脸部区域图";
        BackColor = BodyParameterStyle.Panel;
        Height = 266;
        Dock = DockStyle.Top;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Add(0, "Scalp", new(56, 14, 88, 27));
        Add(1, "Forehead", new(46, 44, 108, 42));
        Add(2, "Nose", new(82, 98, 36, 65));
        Add(3, "UnderEyeLeft", new(121, 118, 45, 21));
        Add(3, "UnderEyeRight", new(34, 118, 45, 21), paired: true);
        Add(4, "CheekLeft", new(124, 143, 46, 53));
        Add(4, "CheekRight", new(30, 143, 46, 53), paired: true);
        Add(5, "Lips", new(72, 174, 56, 27));
        Add(6, "Chin", new(72, 207, 56, 27));
        Add(7, "EarLeft", new(176, 114, 22, 61));
        Add(7, "EarRight", new(2, 114, 22, 61), paired: true);
        caption.Dock = DockStyle.Bottom;
        caption.TextAlign = ContentAlignment.MiddleCenter;
        caption.AutoSize = false;
        caption.Height = 23;
        Controls.Add(caption);
        PlaceRegions();
    }

    private int DiagramLeft => (ClientSize.Width - DiagramWidth) / 2;

    private void Add(int index, string name, Rectangle position, bool paired = false)
    {
        string label = RegionNames[index];
        var button = new RegionButton(position, () => SelectedIndex == index)
        {
            Name = "skinAccent" + name, AccessibleName = label, TabIndex = index, TabStop = !paired,
            AccessibleDescription = SelectedIndex == index ? "已选区域" : "选择区域"
        };
        button.Click += (_, _) => SelectRegion(index);
        tips.SetToolTip(button, label);
        regions.Add(button);
        Controls.Add(button);
    }

    private void SelectRegion(int index)
    {
        if (index == SelectedIndex)
            return;
        SelectedIndex = index;
        caption.Text = RegionNames[index];
        foreach (var region in regions)
        {
            region.AccessibleDescription = region.IsSelected ? "已选区域" : "选择区域";
            region.Invalidate();
        }
        SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        PlaceRegions();
    }

    private void PlaceRegions()
    {
        foreach (var region in regions)
        {
            var bounds = region.DiagramBounds;
            bounds.Offset(DiagramLeft, 0);
            region.Bounds = bounds;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TranslateTransform(DiagramLeft, 0);
        using var edge = new Pen(BodyParameterStyle.Outline, 1.35f);
        using var head = new GraphicsPath();
        head.StartFigure();
        head.AddBezier(100, 7, 42, 7, 17, 43, 20, 110);
        head.AddBezier(20, 110, 20, 183, 58, 237, 100, 242);
        head.AddBezier(100, 242, 142, 237, 180, 183, 180, 110);
        head.AddBezier(180, 110, 183, 43, 158, 7, 100, 7);
        head.CloseFigure();
        graphics.DrawPath(edge, head);
        graphics.DrawArc(edge, 36, 95, 43, 20, 198, 154);
        graphics.DrawArc(edge, 121, 95, 43, 20, 188, 154);
        graphics.DrawArc(edge, 36, 96, 43, 21, 15, 146);
        graphics.DrawArc(edge, 121, 96, 43, 21, 19, 144);
        graphics.DrawEllipse(edge, 55, 101, 8, 9);
        graphics.DrawEllipse(edge, 137, 101, 8, 9);
        graphics.Restore(state);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            tips.Dispose();
        base.Dispose(disposing);
    }

    private sealed class RegionButton : Button
    {
        private readonly Func<bool> isSelected;
        private bool hovered;
        internal Rectangle DiagramBounds { get; }
        internal bool IsSelected => isSelected();

        internal RegionButton(Rectangle diagramBounds, Func<bool> isSelected)
        {
            DiagramBounds = diagramBounds;
            this.isSelected = isSelected;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            AccessibleRole = AccessibleRole.RadioButton;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var area = new Rectangle(1, 1, Width - 3, Height - 3);
            bool selected = IsSelected;
            var fill = selected ? Color.FromArgb(45, 98, 147) : hovered ? BodyParameterStyle.Heading : BodyParameterStyle.Group;
            using var brush = new SolidBrush(fill);
            using var border = new Pen(selected ? BodyParameterStyle.Blue : BodyParameterStyle.Outline, selected ? 1.5f : 1);
            e.Graphics.FillEllipse(brush, area);
            e.Graphics.DrawEllipse(border, area);
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(area, -5, -5));
        }
    }
}
