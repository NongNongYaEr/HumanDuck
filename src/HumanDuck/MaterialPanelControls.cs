using System.Drawing.Drawing2D;
using System.Numerics;

namespace HumanDuck;

internal sealed class PaneWidthStack : TableLayoutPanel
{
    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        if (Parent is { ClientSize.Width: > 0 } pane)
            width = pane.ClientSize.Width;
        base.SetBoundsCore(x, y, width, height, specified);
    }
}

internal static class MaterialPanelControls
{
    private static readonly string[] CreatorEyeMakeup = ["None", "ThinLiner", "SoftSmokey", "FullThinLiner", "CatEye",
        "PandaSmudge", "DramaticSmudge", "DoubleMod", "ClassicBar"];
    private static readonly string[] CreatorBlush = ["None", "Angled", "Apple", "LowSweep", "HighCurve"];
    private static readonly string[] CreatorLips = ["None", "Natural", "Hollywood", "Cupid"];

    internal static TableLayoutPanel Stack(params Control[] items)
    {
        var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty };
        stack.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var item in items)
            Add(stack, item);
        return stack;
    }

    internal static void Add(TableLayoutPanel stack, Control item)
    {
        item.Dock = DockStyle.Top;
        stack.Controls.Add(item, 0, stack.RowCount++);
    }

    internal static BodyParameterScroller Scroll(Control content)
    {
        content.Dock = DockStyle.None;
        content.Padding = new Padding(8, 4, 3, 6);
        var scroll = new BodyParameterScroller(content);
        Reveal(content);
        return scroll;

        void Reveal(Control control)
        {
            if (control.TabStop && control is not (Panel or Label))
                control.Enter += (_, _) => scroll.Reveal(control);
            foreach (Control child in control.Controls)
                Reveal(child);
        }
    }

    internal static Control Property(string label, Control value, Button? reset = null, int? captionWidth = null) => Property(
        new Label { Text = label, ForeColor = StudioStyle.Muted, AutoEllipsis = true, Height = 24,
            TextAlign = ContentAlignment.MiddleLeft }, value, reset, captionWidth);

    internal static Control Property(Control caption, Control value, Button? reset = null, int? captionWidth = null)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = reset is null ? 2 : 3,
            RowCount = 1, Margin = new Padding(0, 0, 0, 2) };
        row.ColumnStyles.Add(captionWidth is { } width ? new(SizeType.Absolute, width) : new(SizeType.Percent, 37));
        row.ColumnStyles.Add(new(SizeType.Percent, captionWidth is null ? 63 : 100));
        if (reset is not null)
            row.ColumnStyles.Add(new(SizeType.Absolute, 24));
        int valueHeight = value switch
        {
            BodyParameterValue => value.Height,
            ComboBox combo => combo.PreferredHeight,
            _ => value.GetPreferredSize(Size.Empty).Height
        };
        row.RowStyles.Add(new(SizeType.Absolute, Math.Max(24, valueHeight + value.Margin.Vertical)));
        caption.Dock = DockStyle.Fill;
        caption.Margin = new Padding(1, 0, 4, 0);
        row.Controls.Add(caption, 0, 0);
        value.Dock = DockStyle.Fill;
        row.Controls.Add(value, 1, 0);
        if (reset is not null)
        {
            reset.Dock = DockStyle.Fill;
            row.Controls.Add(reset, 2, 0);
        }
        return row;
    }

    internal static Control Segments(params (string Text, string Name, Action Select)[] actions)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            ColumnCount = actions.Length, RowCount = 1, Margin = Padding.Empty };
        row.RowStyles.Add(new(SizeType.Absolute, 27));
        foreach (var (text, name, select) in actions)
        {
            row.ColumnStyles.Add(new(SizeType.Percent, 100f / actions.Length));
            var button = StudioStyle.Choice(text, false);
            button.Name = name;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(0, 0, 2, 0);
            button.Padding = Padding.Empty;
            button.Click += (_, _) => select();
            row.Controls.Add(button);
        }
        return row;
    }

    internal static Control Cards(string prefix, string[] names, Func<int, Bitmap> render, Action<int> select,
        Action<Action> refresh, Func<int, bool> selected, bool doubleClick = false, int columns = 4)
    {
        var cards = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            ColumnCount = columns, Margin = Padding.Empty };
        for (int i = 0; i < columns; i++)
            cards.ColumnStyles.Add(new(SizeType.Percent, 100f / columns));
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            if (i % columns == 0)
                cards.RowStyles.Add(new(SizeType.Absolute, 74));
            var card = new MaterialCard(names[i], render(i), () => select(index), doubleClick)
            {
                Name = prefix + index, Dock = DockStyle.Fill, Margin = new Padding(2)
            };
            refresh(() => card.Applied = selected(index));
            cards.Controls.Add(card, i % columns, i / columns);
        }
        return cards;
    }

    internal static Bitmap Iris(int pattern, Vector3 inner, Vector3 outer)
    {
        const int size = 64;
        var bitmap = new Bitmap(size, size);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (x - 31.5f) / 29, dy = (y - 31.5f) / 29;
                float r = MathF.Sqrt(dx * dx + dy * dy), angle = MathF.Atan2(dy, dx);
                if (r > 1)
                {
                    bitmap.SetPixel(x, y, BodyParameterStyle.Track);
                    continue;
                }
                float blend = Math.Clamp((r - .35f) / .44f, 0, 1);
                var color = Vector3.Lerp(inner, outer, blend);
                float fibres = .53f + .26f * MathF.Sin(angle * (34 + 6 * pattern) + r * 11 +
                    MathF.Sin(angle * (13 + pattern) - r * 14)) + .17f * MathF.Sin(angle * (73 + 7 * pattern) - r * 14);
                color *= (.76f + fibres * .53f) * (1 - Math.Clamp((r - .86f) * 5.4f, 0, .65f));
                color = Vector3.Lerp(new(.004f), color, Math.Clamp((r - .31f) * 24, 0, 1));
                float gleam = MathF.Exp(-((dx + .24f) * (dx + .24f) + (dy + .23f) * (dy + .23f)) * 610);
                bitmap.SetPixel(x, y, SurfaceEditPanel.DisplayColor(Vector3.Lerp(color, new(.95f), gleam * .8f)));
            }
        return bitmap;
    }

    internal static Bitmap StyleSample(string kind, int index)
    {
        if (ReadCreatorStyleSample(kind, index) is { } local)
            return local;
        var bitmap = new Bitmap(78, 53);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(202, 187, 179));
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (kind == "freckle")
        {
            if (index == 0)
                return bitmap;
            var random = new Random(421 + index);
            using var dot = new SolidBrush(Color.FromArgb(130, 98, 62, 47));
            int count = 30 + index * 28;
            float spread = index switch { 1 => 17, 2 => 28, _ => 35 };
            for (int i = 0; i < count; i++)
            {
                float x = 39 + (random.NextSingle() - .5f) * spread * 2;
                float y = 28 + (random.NextSingle() - .5f) * (10 + index * 9);
                float size = 1 + random.NextSingle() * 2;
                graphics.FillEllipse(dot, x, y, size, size);
            }
        }
        else if (kind == "blush")
        {
            if (index == 0)
                return bitmap;
            using var shape = new GraphicsPath();
            shape.AddEllipse(14, 15 - (index == 4 ? 5 : 0), index == 2 ? 41 : 52, index == 2 ? 27 : 19);
            using var tilt = new Matrix();
            tilt.RotateAt(index == 1 ? -20 : index == 4 ? -12 : 6, new(39, 26));
            shape.Transform(tilt);
            using var gradient = new PathGradientBrush(shape) { CenterColor = Color.FromArgb(190, 176, 54, 64),
                SurroundColors = [Color.Transparent] };
            graphics.FillPath(gradient, shape);
        }
        else if (kind == "lipMakeup")
        {
            using var lip = new SolidBrush(index == 0 ? Color.FromArgb(166, 123, 119) : Color.FromArgb(160, 47, 63));
            using var seam = new Pen(Color.FromArgb(99, 55, 58), 1.2f);
            using var shape = new GraphicsPath();
            float width = index == 2 ? 31 : 26;
            shape.AddBezier(39 - width, 28, 25, 25, 30, index == 3 ? 14 : 19, 39, 23);
            shape.AddBezier(39, 23, 48, index == 3 ? 14 : 19, 53, 25, 39 + width, 28);
            shape.AddBezier(39 + width, 28, 49, 40, 29, 40, 39 - width, 28);
            graphics.FillPath(lip, shape);
            graphics.DrawBezier(seam, 39 - width, 28, 30, 31, 47, 31, 39 + width, 28);
        }
        else
        {
            using var eye = new SolidBrush(Color.FromArgb(227, 218, 213));
            using var outline = new Pen(index == 0 ? Color.FromArgb(133, 112, 105) : Color.FromArgb(60, 47, 48),
                index is 5 or 6 or 8 ? 3.6f : 1.6f);
            using var shape = new GraphicsPath();
            shape.AddBezier(11, 30, 28, 11, 50, 15, 67, 30);
            shape.AddBezier(67, 30, 50, 38, 28, 42, 11, 30);
            graphics.FillPath(eye, shape);
            if (index is 3 or 5 or 6 or 7)
                graphics.DrawPath(outline, shape);
            graphics.DrawBezier(outline, 11, 30, 29, 11, 51, 15, index == 4 ? 73 : 67, index == 4 ? 20 : 30);
            if (index is 2 or 6 or 7)
            {
                using var shadow = new Pen(Color.FromArgb(128, 99, 83, 108), index == 7 ? 2 : 5);
                graphics.DrawBezier(shadow, 13, 26, 29, 5, 51, 12, 66, 25);
            }
        }
        return bitmap;
    }

    private static Bitmap? ReadCreatorStyleSample(string kind, int index)
    {
        string? relative = kind switch
        {
            "freckle" when index is >= 0 and <= 3 => $"Freckles/Freckles_{index:D3}.png",
            "eyeMakeup" when index >= 0 && index < CreatorEyeMakeup.Length => $"EyeMakeup/{CreatorEyeMakeup[index]}.png",
            "blush" when index >= 0 && index < CreatorBlush.Length => $"BlushMakeup/{CreatorBlush[index]}.png",
            "lipMakeup" when index >= 0 && index < CreatorLips.Length => $"LipsMakeup/{CreatorLips[index]}.png",
            _ => null
        };
        if (relative is null)
            return null;
        var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorMaterialThumbnails", relative));
        try
        {
            if (!file.Exists || file.Length is < 33 or > 1024 * 1024)
                return null;
            using var image = Image.FromFile(file.FullName);
            if (image is not { Width: 500, Height: 500 })
                return null;
            return new Bitmap(image, 96, 96);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }
}

internal sealed class MaterialSection : TableLayoutPanel
{
    private readonly StudioDisclosure header;
    private readonly Control body;

    internal bool Expanded { get; private set; }
    internal event Action<bool>? ExpansionChanged;

    internal MaterialSection(string name, string title, Control content, bool expanded = false, Control? headerAction = null)
    {
        Name = name;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 1;
        ColumnStyles.Add(new(SizeType.Percent, 100));
        Margin = new Padding(0, 0, 0, 7);
        BackColor = BodyParameterStyle.Group;
        header = new StudioDisclosure(title) { Name = name + "Toggle" };
        header.Click += (_, _) => SetExpanded(!Expanded);
        body = content;
        body.Padding = new Padding(6, 4, 5, 3);
        if (headerAction is null)
            MaterialPanelControls.Add(this, header);
        else
        {
            var row = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Margin = Padding.Empty,
                Height = Math.Max(header.Height, headerAction.PreferredSize.Height + 4) };
            row.ColumnStyles.Add(new(SizeType.Percent, 100));
            row.ColumnStyles.Add(new(SizeType.AutoSize));
            header.Dock = DockStyle.Fill;
            headerAction.Anchor = AnchorStyles.Right;
            row.Controls.Add(header, 0, 0);
            row.Controls.Add(headerAction, 1, 0);
            MaterialPanelControls.Add(this, row);
        }
        MaterialPanelControls.Add(this, body);
        SetExpanded(expanded);
    }

    internal void SetExpanded(bool expanded)
    {
        Expanded = expanded;
        body.Visible = expanded;
        header.Expanded = expanded;
        ExpansionChanged?.Invoke(expanded);
    }
}

internal sealed class MaterialCard : Button
{
    private readonly Bitmap thumbnail;
    private readonly Action apply;
    private readonly bool doubleClick;
    private bool applied, pointerInput;

    internal bool Applied
    {
        get => applied;
        set
        {
            if (applied == value)
                return;
            applied = value;
            AccessibleDescription = value ? "当前样式" : doubleClick ? "双击或按 Enter 应用" : "单击应用";
            Invalidate();
        }
    }

    internal MaterialCard(string label, Bitmap thumbnail, Action apply, bool doubleClick)
    {
        this.thumbnail = thumbnail;
        this.apply = apply;
        this.doubleClick = doubleClick;
        Text = AccessibleName = label;
        AccessibleDescription = doubleClick ? "双击或按 Enter 应用" : "单击应用";
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        pointerInput = e.Button == MouseButtons.Left;
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        pointerInput = false;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (doubleClick && e.Button == MouseButtons.Left && Enabled)
            apply();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (Enabled && (!doubleClick || !pointerInput))
            apply();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Enter)
            return base.ProcessDialogKey(keyData);
        PerformClick();
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        var frame = Rectangle.Inflate(ClientRectangle, -1, -1);
        int radius = LogicalToDeviceUnits(5), captionHeight = LogicalToDeviceUnits(19);
        StudioStyle.PaintTile(e.Graphics, frame, applied ? StudioStyle.Selected : StudioStyle.InputFill, Color.Empty, radius);
        int imageHeight = frame.Height - captionHeight;
        float scale = Math.Min((frame.Width - 5) / (float)thumbnail.Width, imageHeight / (float)thumbnail.Height);
        if (scale > 0)
        {
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            float width = thumbnail.Width * scale, height = thumbnail.Height * scale;
            e.Graphics.DrawImage(thumbnail, (Width - width) / 2, 2 + (imageHeight - height) / 2, width, height);
        }
        StudioStyle.PaintTile(e.Graphics, frame, Color.Empty,
            applied ? StudioStyle.Accent : Focused ? StudioStyle.Muted : StudioStyle.Edge, radius);
        var caption = new Rectangle(4, Height - captionHeight, Math.Max(0, Width - 8), captionHeight - 2);
        TextRenderer.DrawText(e.Graphics, Text, Font, caption, applied ? StudioStyle.Accent : StudioStyle.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            thumbnail.Dispose();
        base.Dispose(disposing);
    }
}
