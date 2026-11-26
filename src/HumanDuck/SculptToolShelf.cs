using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class SculptToolShelf : Panel
{
    internal const int LogicalWidth = 184;
    private readonly ToolTip tips = new() { InitialDelay = 300, ReshowDelay = 120, AutoPopDelay = 7000 };
    private readonly Dictionary<SculptCommand, ShelfButton> buttons = [];
    private readonly Label brushKeys = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label parameterKeys = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Panel brushList = ScrollPane("sculptShelfBrushList");
    private readonly Panel parameterList = ScrollPane("sculptShelfParameterList");
    private readonly Panel parameterSection = new() { Dock = DockStyle.Bottom };
    private readonly Control parameterHeader;
    private readonly TableLayoutPanel parameterStack;
    private readonly Label editorLabel = StudioStyle.Label("", StudioStyle.Accent);
    private readonly Panel editorHost = new() { Dock = DockStyle.Top };
    private readonly TableLayoutPanel editorPanel;
    private EditorPlacement? editor;
    private SculptBrush? currentBrush;

    private sealed record EditorPlacement(SculptCommand Command, Control Field, Control Parent,
        int Index, DockStyle Dock);

    internal event Action<SculptCommand>? Invoked;
    internal SculptCommand? Editing => editor?.Command;
    internal bool CanCloseFocusedEditor => editorHost.ContainsFocus &&
        editor?.Field is ComboBox { DroppedDown: false } or NumericUpDown;

    internal SculptToolShelf()
    {
        Name = "sculptToolShelf";
        AccessibleName = "自由雕刻工具架";
        BackColor = StudioStyle.Canvas;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        var brushStack = Column();
        brushStack.Padding = new Padding(8, 0, 4, 4);
        foreach (var entry in SculptShelfCatalog.Brushes)
        {
            var row = AddButton(entry.Command, SurfaceSculptPanel.BrushLabel(entry.Type), showLabel: true);
            row.Dock = DockStyle.Top;
            row.Height = 29;
            row.Margin = new Padding(2, 0, 2, 2);
            brushStack.Controls.Add(row);
        }
        brushList.Controls.Add(brushStack);
        Controls.Add(brushList);
        Controls.Add(Header("笔刷", brushKeys));

        parameterStack = Column();
        parameterStack.Padding = new Padding(8, 0, 4, 5);
        editorPanel = Column();
        editorPanel.Padding = new Padding(5);
        editorPanel.Margin = new Padding(2, 1, 2, 3);
        editorPanel.BackColor = StudioStyle.Raised;
        editorLabel.Margin = new Padding(0, 0, 0, 4);
        editorPanel.Controls.Add(editorLabel);
        editorPanel.Controls.Add(editorHost);
        editorPanel.Visible = false;
        parameterStack.Controls.Add(editorPanel);

        AddParameterGrid(parameterStack);
        parameterList.Controls.Add(parameterStack);
        parameterHeader = Header("笔刷参数", parameterKeys);
        parameterSection.Controls.Add(parameterList);
        parameterSection.Controls.Add(parameterHeader);
        parameterSection.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = StudioStyle.Edge });
        Controls.Add(parameterSection);
        SizeParameterSection();
    }

    internal Button ButtonFor(SculptCommand command) => buttons[command];

    internal void SetCurrentBrush(SculptBrush brush)
    {
        if (currentBrush == brush)
            return;
        currentBrush = brush;
        RevealBrush(SculptShelfCatalog.Brushes.Single(entry => entry.Type == brush).Command);
    }

    internal Button RevealBrush(SculptCommand command)
    {
        var button = buttons[command];
        brushList.ScrollControlIntoView(button);
        return button;
    }

    internal void SetKeyHints(string brushes, string parameters, SculptShelfKeys mode)
    {
        brushKeys.Text = brushes;
        parameterKeys.Text = parameters;
        brushKeys.ForeColor = mode == SculptShelfKeys.Brushes ? StudioStyle.Accent : StudioStyle.Muted;
        parameterKeys.ForeColor = mode == SculptShelfKeys.Parameters ? StudioStyle.Accent : StudioStyle.Muted;
        brushKeys.BackColor = mode == SculptShelfKeys.Brushes ? StudioStyle.Selected : StudioStyle.Raised;
        parameterKeys.BackColor = mode == SculptShelfKeys.Parameters ? StudioStyle.Selected : StudioStyle.Raised;
    }

    internal void SetTool(SculptCommand command, bool enabled, bool selected, string shortcut, string value = "", Keys letter = Keys.None)
    {
        var button = buttons[command];
        string description = string.Join(" · ", new[] { button.AccessibleName, value, shortcut }
            .Where(part => !string.IsNullOrEmpty(part)));
        if (button.AccessibleDescription != description)
        {
            button.AccessibleDescription = description;
            tips.SetToolTip(button, description);
        }
        button.Enabled = enabled;
        string readout = command is SculptCommand.RadiusValue or SculptCommand.StrengthValue or SculptCommand.Hardness ? value : "";
        button.Display(selected, readout, letter == Keys.None ? "" : SculptKeymap.Label(letter));
    }

    internal void OpenEditor(SculptCommand command, Control field, string label)
    {
        CloseEditor();
        if (field.Parent is not { } parent)
            return;
        editor = new(command, field, parent, parent.Controls.GetChildIndex(field), field.Dock);
        editorHost.Height = LogicalToDeviceUnits(27);
        editorLabel.Text = label;
        editorHost.Controls.Add(field);
        field.Dock = DockStyle.Fill;
        editorPanel.Visible = true;
        SizeParameterSection();
        parameterList.ScrollControlIntoView(editorPanel);
        if (field is BodyParameterValue)
            field.SelectNextControl(null, forward: true, tabStopOnly: true, nested: true, wrap: false);
        else
            field.Focus();
    }

    internal bool CloseEditor()
    {
        if (editor is not { } original)
            return false;
        editor = null;
        original.Field.Dock = original.Dock;
        original.Parent.Controls.Add(original.Field);
        original.Parent.Controls.SetChildIndex(original.Field, original.Index);
        editorPanel.Visible = false;
        SizeParameterSection();
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            tips.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(StudioStyle.Edge);
        e.Graphics.DrawLine(border, ClientSize.Width - 1, 0, ClientSize.Width - 1, ClientSize.Height);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (parameterHeader is not null)
            SizeParameterSection();
    }

    private void SizeParameterSection()
    {
        var proposed = new Size(ClientSize.Width, 0);
        int height = parameterHeader.GetPreferredSize(proposed).Height + parameterStack.GetPreferredSize(proposed).Height + 1;
        parameterSection.Height = Math.Min(height, ClientSize.Height / 2);
    }

    private void AddParameterGrid(TableLayoutPanel stack)
    {
        foreach (var line in SculptShelfCatalog.Parameters.Chunk(4))
        {
            var row = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top, WrapContents = false, Margin = Padding.Empty
            };
            foreach (var entry in line)
                row.Controls.Add(AddButton(entry.Command, entry.Label));
            stack.Controls.Add(row);
        }
    }

    private ShelfButton AddButton(SculptCommand command, string label, bool showLabel = false)
    {
        var button = new ShelfButton(command, label, showLabel);
        button.Click += (_, _) => Invoked?.Invoke(command);
        buttons.Add(command, button);
        return button;
    }

    private static Panel ScrollPane(string name)
    {
        var panel = new Panel { Name = name, Dock = DockStyle.Fill, AutoScroll = true };
        panel.HandleCreated += (_, _) => StudioStyle.ApplyNativeTheme(panel);
        return panel;
    }

    private static Control Header(string text, Label keys)
    {
        var heading = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Margin = Padding.Empty, Padding = new Padding(10, 8, 8, 5)
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = StudioStyle.Heading(text, 9.25f);
        title.Anchor = AnchorStyles.Left;
        heading.Controls.Add(title);
        keys.Padding = new Padding(5, 1, 5, 1);
        keys.Anchor = AnchorStyles.Right;
        heading.Controls.Add(keys);
        return heading;
    }

    private static TableLayoutPanel Column()
    {
        var column = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Margin = Padding.Empty
        };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return column;
    }

    private sealed class ShelfButton : Button
    {
        private readonly SculptCommand command;
        private bool selected, hovered;
        private string value = "", letter = "";

        internal ShelfButton(SculptCommand command, string label, bool showLabel)
        {
            this.command = command;
            Name = $"sculptTool{command}";
            AccessibleName = label;
            Text = showLabel ? label : "";
            FlatStyle = FlatStyle.Flat;
            Size = new Size(34, 34);
            Margin = new Padding(2);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void Display(bool active, string readout, string key)
        {
            if (selected == active && value == readout && letter == key)
                return;
            selected = active;
            value = readout;
            letter = key;
            Invalidate();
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
            var g = e.Graphics;
            var bounds = ClientRectangle;
            Color background = selected ? StudioStyle.Selected : hovered && Enabled ? StudioStyle.Hover :
                value.Length > 0 ? StudioStyle.Raised : StudioStyle.Surface;
            Color ink = !Enabled ? StudioStyle.Quiet : selected ? StudioStyle.Accent : StudioStyle.Text;
            g.Clear(StudioStyle.Canvas);
            var border = Enabled && Focused ? StudioStyle.Accent : selected ? StudioStyle.SelectedBorder : StudioStyle.Edge;
            StudioStyle.PaintTile(g, bounds, background, border, LogicalToDeviceUnits(6));

            float scale = DeviceDpi / 96f;
            float iconSize = (value.Length == 0 ? 21 : 16) * scale;
            float iconX = Text.Length == 0 ? (bounds.Width - iconSize) / 2 : 7 * scale;
            float iconY = value.Length == 0 ? (bounds.Height - iconSize) / 2 : 1 * scale;
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(iconX, iconY);
            g.ScaleTransform(iconSize / 24, iconSize / 24);
            SculptShelfGlyph.Draw(g, command, ink);
            g.Restore(state);

            if (Text.Length != 0)
            {
                int left = LogicalToDeviceUnits(35), right = LogicalToDeviceUnits(letter.Length == 0 ? 8 : 22);
                var label = new Rectangle(left, 0, Math.Max(0, Width - left - right), Height);
                TextRenderer.DrawText(g, Text, Font, label, ink, TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            }
            if (value.Length == 0 && letter.Length == 0)
                return;

            using var small = new Font(Font.FontFamily, 6.5f, FontStyle.Regular);
            if (value.Length != 0)
                TextRenderer.DrawText(g, value, small, new Rectangle(0, (int)(17 * scale), Width, Height - (int)(17 * scale)),
                    ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            if (letter.Length != 0)
            {
                int size = LogicalToDeviceUnits(12);
                var badge = Text.Length == 0 ? new Rectangle(Width - size - 2, 2, size, size) :
                    new Rectangle(Width - size - LogicalToDeviceUnits(6), (Height - size) / 2, size, size);
                StudioStyle.PaintTile(g, badge, StudioStyle.Accent, Color.Empty, LogicalToDeviceUnits(3));
                TextRenderer.DrawText(g, letter, small, badge, StudioStyle.Surface,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }
}
