using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal static class StudioStyle
{
    internal static readonly Color Canvas = Color.FromArgb(16, 20, 25);
    internal static readonly Color Surface = Color.FromArgb(22, 28, 34);
    internal static readonly Color Raised = Color.FromArgb(32, 40, 49);
    internal static readonly Color InputFill = Color.FromArgb(18, 23, 29);
    internal static readonly Color Edge = Color.FromArgb(40, 49, 59);
    internal static readonly Color Border = Color.FromArgb(56, 68, 81);
    internal static readonly Color Text = Color.FromArgb(237, 243, 248);
    internal static readonly Color Muted = Color.FromArgb(164, 180, 195);
    internal static readonly Color Quiet = Color.FromArgb(122, 139, 156);
    internal static readonly Color Hover = Color.FromArgb(43, 54, 65);
    internal static readonly Color Selected = Color.FromArgb(29, 58, 55);
    internal static readonly Color SelectedBorder = Color.FromArgb(61, 113, 104);
    internal static readonly Color First = Color.FromArgb(106, 171, 255);
    internal static readonly Color Second = Color.FromArgb(231, 163, 105);
    internal static readonly Color Third = Color.FromArgb(190, 152, 243);
    internal static readonly Color Accent = Color.FromArgb(123, 231, 204);
    private static readonly Color accentHover = Color.FromArgb(157, 239, 219);
    private static readonly Color accentPressed = Color.FromArgb(87, 200, 175);
    internal static readonly ToolStripRenderer Renderer = new StudioRenderer();

    internal static Label Label(string text, Color color) =>
        new() { Text = text, ForeColor = color, AutoSize = true, Margin = Padding.Empty };

    internal static Label Heading(string text, float size = 14)
    {
        var label = Label(text, Text);
        var font = new Font("Microsoft YaHei UI", size, FontStyle.Bold);
        label.Font = font;
        label.Disposed += (_, _) => font.Dispose();
        return label;
    }

    internal static Button Button(string text, bool primary = false)
    {
        var button = new StudioButton { Text = text, AutoSize = true, Margin = new Padding(0, 0, 6, 4) };
        StyleButton(button, primary);
        return button;
    }

    internal static TableLayoutPanel CommitRow(Button apply, Button cancel)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = false, ColumnCount = 2,
            Margin = new Padding(0, 4, 0, 1), Height = Math.Max(apply.LogicalToDeviceUnits(35), apply.Font.Height + apply.LogicalToDeviceUnits(12)) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        apply.AutoSize = false;
        apply.Dock = DockStyle.Fill;
        apply.Margin = new Padding(0, 0, 6, 0);
        cancel.AutoSize = true;
        cancel.MinimumSize = cancel.LogicalToDeviceUnits(new Size(70, 0));
        cancel.Dock = DockStyle.Fill;
        cancel.Margin = Padding.Empty;
        row.Controls.Add(apply, 0, 0);
        row.Controls.Add(cancel, 1, 0);
        return row;
    }

    internal static void StyleButton(Button button, bool primary = false)
    {
        button.Cursor = Cursors.Hand;
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.BackColor = primary ? Accent : Raised;
        button.ForeColor = primary ? Surface : Text;
        button.Padding = new Padding(9, 3, 9, 3);
        button.FlatAppearance.BorderColor = primary ? Accent : Edge;
        button.FlatAppearance.MouseOverBackColor = primary ? accentHover : Hover;
        button.FlatAppearance.MouseDownBackColor = primary ? accentPressed : Selected;
        button.EnabledChanged += (_, _) =>
        {
            button.BackColor = button.Enabled && primary ? Accent : Raised;
            button.ForeColor = button.Enabled ? (primary ? Surface : Text) : Quiet;
            button.FlatAppearance.BorderColor = button.Enabled && primary ? Accent : Edge;
        };
    }

    internal static RadioButton Choice(string text, bool selected)
    {
        var button = new StudioChoice { Text = text, Checked = selected, Appearance = Appearance.Button,
            AutoSize = true, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(8, 3, 8, 3), Margin = new Padding(0, 0, 4, 0) };
        button.Cursor = Cursors.Hand;
        button.BackColor = Raised;
        button.FlatAppearance.BorderColor = Edge;
        button.FlatAppearance.CheckedBackColor = Selected;
        button.FlatAppearance.MouseOverBackColor = Hover;
        void UpdateColor() => button.ForeColor = button.Checked ? Accent : Text;
        button.CheckedChanged += (_, _) => UpdateColor();
        UpdateColor();
        return button;
    }

    internal static void Input(Control control)
    {
        control.BackColor = InputFill;
        control.ForeColor = Text;
        control.HandleCreated += (_, _) => ApplyNativeTheme(control);
        if (control.IsHandleCreated)
            ApplyNativeTheme(control);
        if (control is ComboBox combo)
        {
            combo.FlatStyle = FlatStyle.Flat;
            combo.DrawMode = DrawMode.OwnerDrawFixed;
            if (combo.DropDownStyle == ComboBoxStyle.DropDownList)
                _ = new StudioComboChrome(combo);
            combo.DrawItem += (_, e) =>
            {
                bool selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
                var background = selected ? Selected : InputFill;
                using var fill = new SolidBrush(background);
                e.Graphics.FillRectangle(fill, e.Bounds);
                string label = e.Index >= 0 && e.Index < combo.Items.Count
                    ? combo.GetItemText(combo.Items[e.Index]) ?? "" : combo.Text;
                DrawCell(e.Graphics, label, combo.Font, e.Bounds, combo.Enabled ? Text : Quiet);
                if ((e.State & DrawItemState.Focus) != 0)
                    ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, Text, background);
            };
        }
        if (control is NumericUpDown number)
            _ = new StudioSpinChrome(number);
        if (control is TextBoxBase edit)
            edit.BorderStyle = BorderStyle.FixedSingle;
        if (control is ListBox list)
            list.BorderStyle = BorderStyle.FixedSingle;
    }

    internal static void Dialog(Form form)
    {
        form.BackColor = Surface;
        form.ForeColor = Text;
        form.HandleCreated += (_, _) => DarkChrome(form.Handle);
    }

    internal static void DarkChrome(nint window)
    {
        if (SystemInformation.HighContrast)
            return;
        int dark = 1;
        _ = DwmSetWindowAttribute(window, 20, ref dark, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            SetChromeColor(34, Edge);
            SetChromeColor(35, Canvas);
            SetChromeColor(36, Text);
        }

        void SetChromeColor(int attribute, Color color)
        {
            int rgb = color.R | (color.G << 8) | (color.B << 16);
            _ = DwmSetWindowAttribute(window, attribute, ref rgb, sizeof(int));
        }
    }

    internal static void ApplyNativeTheme(Control control)
    {
        if (!SystemInformation.HighContrast)
            _ = SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
    }

    internal static Bitmap BrandMark(int size)
    {
        var image = new Bitmap(size, size);
        using var g = Graphics.FromImage(image);
        PaintTile(g, new Rectangle(0, 0, size, size), Selected, SelectedBorder, size / 4);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Accent, Math.Max(1.4f, size * .085f))
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float left = size * .33f, right = size * .67f;
        float top = size * .31f, bottom = size * .69f;
        g.DrawLine(pen, left, top, left, bottom);
        g.DrawLine(pen, right, top, right, bottom);
        g.DrawLine(pen, left, size / 2f, right, size / 2f);
        return image;
    }

    internal static void List(ListView view)
    {
        Input(view);
        view.BorderStyle = BorderStyle.None;
        view.HideSelection = false;
        view.OwnerDraw = true;
        view.DrawColumnHeader += (_, e) =>
        {
            using var fill = new SolidBrush(Surface);
            e.Graphics.FillRectangle(fill, e.Bounds);
            using var rule = new Pen(Border);
            e.Graphics.DrawLine(rule, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            DrawCell(e.Graphics, e.Header?.Text ?? "", view.Font, e.Bounds, Muted);
        };
        view.DrawItem += (_, e) => e.DrawDefault = view.View != View.Details;
        view.DrawSubItem += (_, e) =>
        {
            bool selected = e.Item?.Selected == true;
            var background = selected ? Selected : e.ItemIndex % 2 == 0 ? Raised : Surface;
            using var fill = new SolidBrush(background);
            e.Graphics.FillRectangle(fill, e.Bounds);
            if (selected && e.ColumnIndex == 0)
            {
                using var bar = new SolidBrush(Accent);
                e.Graphics.FillRectangle(bar, e.Bounds.Left, e.Bounds.Top + 2, view.LogicalToDeviceUnits(3), Math.Max(1, e.Bounds.Height - 4));
            }
            DrawCell(e.Graphics, e.SubItem?.Text ?? "", view.Font, e.Bounds,
                selected ? Accent : e.ColumnIndex == 0 ? Text : Muted);
            if (e.Item?.Focused == true && view.Focused && e.ColumnIndex == 0)
                ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, Text, background);
        };
    }

    internal static void FitFirstColumn(ListView view, int minimum)
    {
        view.SizeChanged += (_, _) => Fit();
        Fit();

        void Fit()
        {
            int remainder = view.Columns.Cast<ColumnHeader>().Skip(1).Sum(column => column.Width);
            view.Columns[0].Width = Math.Max(view.LogicalToDeviceUnits(minimum), view.ClientSize.Width - remainder);
        }
    }

    private static void DrawCell(Graphics graphics, string text, Font font, Rectangle bounds, Color color)
    {
        bounds.Inflate(-7, 0);
        if (bounds.Width > 0)
            TextRenderer.DrawText(graphics, text, font, bounds, color,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    internal static void PaintTile(Graphics graphics, Rectangle bounds, Color fill, Color outline, int radius)
    {
        if (bounds.Width < 2 || bounds.Height < 2)
            return;
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundPath(new RectangleF(bounds.X + .5f, bounds.Y + .5f, bounds.Width - 1, bounds.Height - 1), radius);
        if (!fill.IsEmpty)
        {
            using var brush = new SolidBrush(fill);
            graphics.FillPath(brush, path);
        }
        if (!outline.IsEmpty)
        {
            using var pen = new Pen(outline);
            graphics.DrawPath(pen, path);
        }
        graphics.Restore(state);
    }

    internal static GraphicsPath RoundPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter < 2)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void PaintButton(ButtonBase button, PaintEventArgs e, bool selected = false)
    {
        var bounds = button.ClientRectangle;
        bool enabled = button.Enabled;
        bool hover = enabled && bounds.Contains(button.PointToClient(Cursor.Position));
        bool pressed = hover && button.Capture && (Control.MouseButtons & MouseButtons.Left) != 0;
        bool focus = enabled && button.Focused;
        var appearance = button.FlatAppearance;
        Color background = !enabled ? Raised : pressed && !appearance.MouseDownBackColor.IsEmpty ? appearance.MouseDownBackColor
            : selected ? Selected : hover && !appearance.MouseOverBackColor.IsEmpty ? appearance.MouseOverBackColor : button.BackColor;
        Color border = focus ? Accent : selected ? SelectedBorder :
            appearance.BorderSize == 0 ? Color.Empty : appearance.BorderColor;
        e.Graphics.Clear(button.Parent?.BackColor is { A: 255 } parentColor ? parentColor : Canvas);
        if (enabled && hover && !focus && !selected && !border.IsEmpty && background != Accent)
            border = Border;
        PaintTile(e.Graphics, bounds, background, border, button.LogicalToDeviceUnits(6));
        if (selected && bounds.Height >= button.LogicalToDeviceUnits(26))
        {
            int width = button.LogicalToDeviceUnits(12);
            using var marker = new SolidBrush(enabled ? Accent : Quiet);
            e.Graphics.FillRectangle(marker, (bounds.Width - width) / 2, bounds.Bottom - button.LogicalToDeviceUnits(3),
                width, button.LogicalToDeviceUnits(2));
        }
        var caption = new Rectangle(bounds.X + button.Padding.Left, bounds.Y + button.Padding.Top,
            Math.Max(0, bounds.Width - button.Padding.Horizontal), Math.Max(0, bounds.Height - button.Padding.Vertical));
        var align = ButtonTextFlags(button.TextAlign);
        TextRenderer.DrawText(e.Graphics, button.Text, button.Font, caption,
            !enabled ? Quiet : selected ? Accent : button.ForeColor, align | TextFormatFlags.EndEllipsis |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    private static TextFormatFlags ButtonTextFlags(ContentAlignment align)
    {
        var horizontal = align switch
        {
            ContentAlignment.TopLeft or ContentAlignment.MiddleLeft or ContentAlignment.BottomLeft => TextFormatFlags.Left,
            ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight => TextFormatFlags.Right,
            _ => TextFormatFlags.HorizontalCenter
        };
        var vertical = align switch
        {
            ContentAlignment.TopLeft or ContentAlignment.TopCenter or ContentAlignment.TopRight => TextFormatFlags.Top,
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight => TextFormatFlags.Bottom,
            _ => TextFormatFlags.VerticalCenter
        };
        return horizontal | vertical;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint window, string? subAppName, string? subIdList);

    private sealed class StudioButton : Button
    {
        internal StudioButton() => SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Image is not null || SystemInformation.HighContrast)
                base.OnPaint(e);
            else
                PaintButton(this, e);
        }
    }

    private sealed class StudioChoice : RadioButton
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Image is not null || SystemInformation.HighContrast)
                base.OnPaint(e);
            else
                PaintButton(this, e, Checked);
        }
    }

    private sealed class StudioRenderer() : ToolStripProfessionalRenderer(new StudioColors())
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            var fill = e.ToolStrip is ToolStripDropDown ? Raised : e.ToolStrip.BackColor;
            if (fill.A != 255) { base.OnRenderToolStripBackground(e); return; }
            using var brush = new SolidBrush(fill);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Quiet : e.Item.Tag is "primary" && e.ToolStrip is not ToolStripDropDown
                ? Surface : e.ToolStrip is ToolStripDropDown && e.Item.ForeColor == SystemColors.ControlText ? Text : e.Item.ForeColor;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Tag is not "primary" || e.ToolStrip is ToolStripDropDown)
            {
                Plate(e, e.Item is ToolStripButton { Checked: true });
                return;
            }
            if (!e.Item.Enabled)
                return;
            var bounds = new Rectangle(Point.Empty, e.Item.Size);
            bounds.Inflate(-1, -2);
            PaintTile(e.Graphics, bounds, e.Item.Pressed ? accentPressed : e.Item.Selected ? accentHover : Accent,
                Color.Empty, e.ToolStrip?.LogicalToDeviceUnits(5) ?? 5);
        }

        protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e) => Plate(e);

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) => Plate(e);

        protected override void OnRenderSplitButtonBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item is not ToolStripSplitButton split) { base.OnRenderSplitButtonBackground(e); return; }
            Plate(e);
            var arrow = split.DropDownButtonBounds;
            if (split.Enabled && (split.Selected || split.Pressed))
            {
                using var rule = new Pen(Border);
                e.Graphics.DrawLine(rule, arrow.Left, arrow.Height / 4, arrow.Left, arrow.Height * 3 / 4);
            }
            DrawArrow(new ToolStripArrowRenderEventArgs(e.Graphics, split, arrow, Muted, ArrowDirection.Down));
        }

        private static void Plate(ToolStripItemRenderEventArgs e, bool isChecked = false)
        {
            var item = e.Item;
            if (!item.Enabled || !(item.Selected || item.Pressed || isChecked)) return;
            var box = new Rectangle(Point.Empty, item.Size);
            box.Inflate(-1, -2);
            bool active = item.Pressed || isChecked;
            PaintTile(e.Graphics, box, active ? Selected : Hover, active ? SelectedBorder : Border,
                e.ToolStrip?.LogicalToDeviceUnits(6) ?? 6);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown)
            {
                base.OnRenderToolStripBorder(e);
                return;
            }
            int y = e.ToolStrip is StatusStrip ? 0 : e.ToolStrip.Height - 1;
            using var edge = new Pen(Edge);
            e.Graphics.DrawLine(edge, 0, y, e.ToolStrip.Width, y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == true ? Muted : Quiet;
            base.OnRenderArrow(e);
        }
    }

    private sealed class StudioColors : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => Surface;
        public override Color ToolStripGradientMiddle => Surface;
        public override Color ToolStripGradientEnd => Surface;
        public override Color ToolStripDropDownBackground => Raised;
        public override Color OverflowButtonGradientBegin => Raised;
        public override Color OverflowButtonGradientMiddle => Raised;
        public override Color OverflowButtonGradientEnd => Raised;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Selected;
        public override Color MenuItemPressedGradientMiddle => Selected;
        public override Color MenuItemPressedGradientEnd => Selected;
        public override Color ImageMarginGradientBegin => Raised;
        public override Color ImageMarginGradientMiddle => Raised;
        public override Color ImageMarginGradientEnd => Raised;
        public override Color ButtonSelectedGradientBegin => Hover;
        public override Color ButtonSelectedGradientMiddle => Hover;
        public override Color ButtonSelectedGradientEnd => Hover;
        public override Color ButtonSelectedBorder => Border;
        public override Color ButtonPressedGradientBegin => Selected;
        public override Color ButtonPressedGradientMiddle => Selected;
        public override Color ButtonPressedGradientEnd => Selected;
        public override Color ButtonPressedBorder => Border;
        public override Color ButtonCheckedGradientBegin => Selected;
        public override Color ButtonCheckedGradientMiddle => Selected;
        public override Color ButtonCheckedGradientEnd => Selected;
        public override Color CheckBackground => Selected;
        public override Color CheckSelectedBackground => Hover;
        public override Color ToolStripBorder => Edge;
        public override Color SeparatorDark => Edge;
        public override Color SeparatorLight => Surface;
        public override Color StatusStripGradientBegin => Surface;
        public override Color StatusStripGradientEnd => Surface;
    }
}
