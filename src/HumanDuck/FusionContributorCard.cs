using System.Drawing.Drawing2D;
using System.Globalization;

namespace HumanDuck;

internal sealed class FusionContributorCard : Panel
{
    private readonly Func<LibraryCharacter, Bitmap?> portrait;
    private readonly Color tint;
    private readonly Label title;
    internal FusionPercentStepper Stepper { get; }
    internal LibraryCharacter Entry { get; }
    internal NumericUpDown Percent => Stepper.Number;
    internal FusionScrubber Slider { get; }
    internal CheckBox Locked { get; }
    internal Button Pin { get; }
    internal Button Replace { get; }

    internal FusionContributorCard(LibraryCharacter entry, int index, Func<LibraryCharacter, Bitmap?> portrait, ToolTip tips)
    {
        Entry = entry;
        this.portrait = portrait;
        tint = FusionDataPanel.Tint(index);
        Name = $"fusionContributor_{entry.Id:N}";
        AccessibleName = entry.Name;
        BackColor = StudioStyle.Raised;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Top;
        Margin = new Padding(0, 0, 0, 6);

        title = StudioStyle.Heading(entry.Name, 9.5f);
        title.AutoSize = false;
        title.AutoEllipsis = true;
        title.UseMnemonic = false;
        title.TextAlign = ContentAlignment.MiddleLeft;
        tips.SetToolTip(title, entry.Name);
        Pin = LinkButton($"fusionPin_{entry.Id:N}", $"设置 {entry.Name} 的融合方向");
        Pin.TextAlign = ContentAlignment.MiddleLeft;
        Replace = new FusionIconButton(FusionCardIcon.Replace) { Name = $"fusionReplace_{entry.Id:N}",
            Text = "更换", AccessibleName = $"更换来源人物 {entry.Name}", Visible = index > 0, TabIndex = 1 };
        tips.SetToolTip(Replace, Replace.AccessibleName);
        Stepper = new FusionPercentStepper(entry, tint, tips) { TabIndex = 4 };
        Slider = new FusionScrubber { Name = $"fusionShareSlider_{entry.Id:N}", AccessibleName = entry.Name + " 融合配比",
            FillColor = tint, TabIndex = 3 };
        Locked = new FusionLockButton { Name = $"fusionLock_{entry.Id:N}", TabIndex = 2 };
        void UpdateLockDescription()
        {
            Locked.AccessibleName = $"{(Locked.Checked ? "解锁" : "锁定")} {entry.Name} 在当前范围的配比";
            tips.SetToolTip(Locked, Locked.AccessibleName);
        }
        UpdateLockDescription();
        Locked.CheckedChanged += (_, _) => UpdateLockDescription();
        Pin.TabIndex = 0;
        tips.SetToolTip(Pin, Pin.AccessibleName);
        tips.SetToolTip(Slider, "拖动调节配比，Esc 撤回");
        Controls.AddRange([title, Pin, Replace, Locked, Slider, Stepper]);
        Height = LogicalToDeviceUnits(100);
    }

    private static Button LinkButton(string name, string description)
    {
        var button = new CardLink { Name = name, AccessibleName = description, FlatStyle = FlatStyle.Flat,
            ForeColor = StudioStyle.Muted, Cursor = Cursors.Hand, Padding = Padding.Empty, Margin = Padding.Empty,
            UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = StudioStyle.Hover;
        return button;
    }

    private sealed class CardLink : Button
    {
        internal CardLink() => SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);

        protected override void OnPaint(PaintEventArgs e)
        {
            bool hot = Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position));
            e.Graphics.Clear(hot ? StudioStyle.Hover : BackColor);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
                TextFormatFlags.NoPrefix | (TextAlign == ContentAlignment.MiddleLeft ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? ForeColor : StudioStyle.Quiet, flags);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -1, -1));
        }
    }

    private Rectangle Avatar => new(LogicalToDeviceUnits(9), LogicalToDeviceUnits(8),
        LogicalToDeviceUnits(38), LogicalToDeviceUnits(38));

    internal void RefreshPortrait() => Invalidate(Avatar);

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Locked is null) return;
        int D(int n) => LogicalToDeviceUnits(n);
        int right = ClientSize.Width - D(10);
        int textLeft = Avatar.Right + D(8);
        int action = D(26);
        Locked.SetBounds(right - action, D(29), action, action);
        int swapWidth = ClientSize.Width >= D(230) ? D(56) : action;
        Replace.SetBounds(Locked.Left - D(5) - swapWidth, Locked.Top, swapWidth, action);
        title.SetBounds(textLeft, D(5), Math.Max(1, right - textLeft), D(23));
        int metaWidth = Math.Max(1, (Replace.Visible ? Replace.Left : Locked.Left) - D(5) - textLeft);
        Pin.SetBounds(textLeft, D(29), Math.Min(D(120), metaWidth), D(24));
        Stepper.SetBounds(right - D(114), D(61), D(114), D(30));
        Slider.SetBounds(D(7), Stepper.Top, Math.Max(1, Stepper.Left - D(16)), Stepper.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        StudioStyle.PaintTile(g, ClientRectangle, BackColor,
            BackColor == StudioStyle.Selected ? StudioStyle.SelectedBorder : StudioStyle.Edge, LogicalToDeviceUnits(8));
        var avatar = Avatar;
        avatar.Inflate(-1, -1);
        using var clip = new GraphicsPath();
        clip.AddEllipse(avatar);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(StudioStyle.InputFill);
        g.FillPath(fill, clip);
        if (portrait(Entry) is { } image)
        {
            var state = g.Save();
            g.SetClip(clip, CombineMode.Intersect);
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            int side = Math.Min(image.Width, image.Height);
            g.DrawImage(image, avatar, (image.Width - side) / 2, (image.Height - side) / 2, side, side, GraphicsUnit.Pixel);
            g.Restore(state);
        }
        else if (Entry.Name.Length > 0)
            TextRenderer.DrawText(g, StringInfo.GetNextTextElement(Entry.Name), Font, avatar, tint,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        using var edge = new Pen(tint, Math.Max(1, LogicalToDeviceUnits(2)));
        g.DrawEllipse(edge, avatar);
    }

}
