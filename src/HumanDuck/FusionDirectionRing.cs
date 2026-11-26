using System.Drawing.Drawing2D;

namespace HumanDuck;

internal readonly record struct FusionRingMotion(PointF Grip, FusionPercentages Weights, int Target, string Scope);

internal sealed class FusionDirectionRing : Panel
{
    private readonly RingButton center = new(center: true);
    private readonly RingButton[] nodes = new RingButton[FusionDataPanel.DirectionsPerPage];
    private readonly Button previous = StudioStyle.Button("‹"), next = StudioStyle.Button("›");
    private readonly ContextMenuStrip chooser = new() { Name = "fusionRingMenu", Renderer = StudioStyle.Renderer };
    private readonly ToolTip tips = new();
    private readonly Func<IDataObject?, LibraryCharacter?> libraryDrop;
    private readonly Func<LibraryCharacter, Bitmap?> portrait;
    private LibraryCharacter? incoming;
    private LibraryCharacter[] sources = [];
    private int[] order = [], visible = [];
    private FusionPercentages? idleWeights;
    private int page, dragRevision;
    private bool body, editable, needsBase, lockedBase;
    private string scope = "头部";
    private string? notice, noticeCenter;
    private Action? noticeAction;
    private Guid? selected;
    private FusionRingMotion? motion;
    private (int Slot, int Source)? swap;
    // Index in the stable full order, before inserting the preview marker.
    private int? insertion;
    private Guid? duplicate;

    internal Button AddButton => center;
    internal bool ForBody => body;
    internal int Radius => Math.Max(1, Math.Min(Width / 2 - LogicalToDeviceUnits(35),
        Height / 2 - LogicalToDeviceUnits(order.Length < 2 ? 42 : 53)));
    internal event Action<int, Guid, bool>? DirectionRequested;
    internal event Action<Guid>? InspectRequested, ReplaceRequested, RemoveRequested;
    internal event Action<Guid, int?, bool>? DroppedSource;
    internal event Action<int, bool>? PageRequested;
    internal event Action? AddRequested;
    internal event Func<bool>? BeginMix;
    internal event Action<Point>? MoveMix;
    internal event Action<bool>? FinishMix;

    internal FusionDirectionRing(Func<LibraryCharacter, Bitmap?> portrait, Func<IDataObject?, LibraryCharacter?> libraryDrop)
    {
        this.libraryDrop = libraryDrop;
        this.portrait = portrait;
        Name = "fusionDirectionRing";
        AccessibleName = "人物融合环";
        BackColor = StudioStyle.Surface;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
        center.Name = "fusionRingAdd";
        center.Click += (_, _) => (noticeAction ?? AddRequested)?.Invoke();
        center.StartMix = () => editable && BeginMix?.Invoke() == true;
        center.MoveMix = point => MoveMix?.Invoke(point);
        center.FinishMix = commit => FinishMix?.Invoke(commit);
        Controls.Add(center);
        BindDrop(this);
        BindDrop(center);
        for (int position = 0; position < nodes.Length; position++)
        {
            int slot = position;
            var node = nodes[slot] = new RingButton(center: false)
            {
                Name = $"fusionRingDirection{slot}", ImageFor = portrait, ContextMenuStrip = chooser, Visible = false,
                StartDrag = () => editable && slot < visible.Length && visible[slot] >= 0 ? sources[visible[slot]].Id : null
            };
            node.Click += (_, _) =>
            {
                if (editable && node.Source is { } entry)
                    InspectRequested?.Invoke(entry.Id);
            };
            BindDrop(node, slot);
            Controls.Add(node);
        }
        chooser.Opening += (_, e) =>
        {
            int slot = chooser.SourceControl is RingButton node ? Array.IndexOf(nodes, node) : -1;
            e.Cancel = slot < 0 || slot >= visible.Length || visible[slot] < 0;
            if (!e.Cancel) LoadChoices(slot);
            if (chooser.Items.Count == 0) e.Cancel = true;
        };
        SetPageButton(previous, -1);
        SetPageButton(next, 1);
    }

    private void SetPageButton(Button button, int delta)
    {
        button.Name = delta < 0 ? "fusionRingPrevious" : "fusionRingNext";
        button.AccessibleName = delta < 0 ? "上一组人物" : "下一组人物";
        button.AutoSize = false;
        button.Padding = Padding.Empty;
        button.Visible = false;
        button.Click += (_, _) => PageRequested?.Invoke(page + delta, body);
        Controls.Add(button);
    }

    internal void ShowDirections(LibraryCharacter[] entries, int[] ordered, int group, bool forBody,
        bool ready, bool chooseBase, bool freezeBase)
    {
        if (sources.SequenceEqual(entries) && order.SequenceEqual(ordered) && page == group && body == forBody &&
            editable == ready && needsBase == chooseBase && lockedBase == freezeBase)
            return;
        (sources, order, page, body, editable, needsBase, lockedBase) =
            (entries, ordered, group, forBody, ready, chooseBase, freezeBase);
        swap = null;
        insertion = null;
        duplicate = null;
        incoming = null;
        LayoutGroup();
    }

    internal void ShowReadout(FusionPercentages? weights, string label, Guid? inspected)
    {
        if (Equals(weights, idleWeights) && scope == label && selected == inspected) return;
        bool selectionChanged = selected != inspected;
        (idleWeights, scope, selected) = (weights, label, inspected);
        if (motion is null || selectionChanged) RefreshVisuals();
    }

    internal bool CancelMix() => center.CancelMix();

    internal void ShowMotion(FusionRingMotion? value)
    {
        if (motion == value) return;
        motion = value;
        RefreshVisuals();
    }

    private void BindDrop(Control control, int slot = -1)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) => HandleDrop(e, slot, false);
        control.DragOver += (_, e) => HandleDrop(e, slot, false);
        control.DragLeave += (_, _) =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            int leaving = ++dragRevision;
            // OLE sends leave before enter when the pointer crosses a child portrait.
            BeginInvoke((Action)(() =>
            {
                if (!IsDisposed && dragRevision == leaving) PreviewDrop(null, null, null);
            }));
        };
        control.DragDrop += (_, e) => HandleDrop(e, slot, true);
    }

    private void HandleDrop(DragEventArgs e, int slot, bool commit)
    {
        dragRevision++;
        e.Effect = DragDropEffects.None;
        if (!Enabled || motion is not null) return;
        if ((e.AllowedEffect & DragDropEffects.Move) != 0 && editable && slot >= 0 && slot < visible.Length &&
            PresetGallery.DraggedId(e.Data) is { } member)
        {
            int source = Array.FindIndex(sources, entry => entry.Id == member);
            bool allowed = order.Contains(source) && visible[slot] != source;
            e.Effect = allowed ? DragDropEffects.Move : DragDropEffects.None;
            PreviewDrop(null, null, allowed && !commit ? (slot, source) : null);
            if (commit && allowed) DirectionRequested?.Invoke(slot, member, body);
            return;
        }
        var point = PointToClient(new Point(e.X, e.Y));
        float dx = point.X - Origin.X, dy = point.Y - Origin.Y;
        float distance = MathF.Sqrt(dx * dx + dy * dy);
        if ((e.AllowedEffect & DragDropEffects.Copy) == 0 || libraryDrop(e.Data) is not { } entry ||
            distance > Radius + PortraitSize / 2)
        {
            PreviewDrop(null, null, null);
            return;
        }
        e.Effect = DragDropEffects.Copy;
        Guid id = entry.Id;
        bool exists = sources.Any(source => source.Id == id);
        int start = page * nodes.Length;
        int count = Math.Clamp(order.Length - start, 0, nodes.Length);
        int index = order.Length;
        if (distance > Radius * .5f && count > 0)
        {
            float turn = MathF.Atan2(-dx, -dy) / MathF.Tau;
            if (turn < 0) turn++;
            index = Math.Clamp(start + (int)MathF.Ceiling(turn * count), 0, order.Length);
        }
        PreviewDrop(!exists && !commit ? index : null, exists && !commit ? id : null, null, commit ? null : entry);
        if (!commit) return;
        if (exists)
        {
            if (editable) InspectRequested?.Invoke(id);
        }
        else DroppedSource?.Invoke(id, index, body);
    }

    private void PreviewDrop(int? at, Guid? existing, (int Slot, int Source)? target, LibraryCharacter? candidate = null)
    {
        if (insertion == at && duplicate == existing && swap == target && incoming == candidate) return;
        (insertion, duplicate, swap, incoming) = (at, existing, target, candidate);
        LayoutGroup();
    }

    private void LayoutGroup()
    {
        var layout = order.ToList();
        int shownPage = page;
        if (insertion is { } at)
        {
            layout.Insert(at, -1);
            shownPage = at / nodes.Length;
        }
        visible = layout.Skip(shownPage * nodes.Length).Take(nodes.Length).ToArray();
        previous.Visible = next.Visible = order.Length > nodes.Length;
        previous.Enabled = page > 0;
        next.Enabled = (page + 1) * nodes.Length < order.Length;
        for (int slot = 0; slot < nodes.Length; slot++)
        {
            var node = nodes[slot];
            node.Visible = slot < visible.Length && visible[slot] >= 0;
            if (slot >= visible.Length || visible[slot] < 0) continue;
            int index = visible[slot];
            node.Source = sources[index];
            node.Tint = FusionDataPanel.Tint(index);
            node.Text = node.Source.Name;
            string role = index == 0 && !needsBase ? "底模" : "来源";
            node.AccessibleName = $"{DirectionName(slot)} · {role} · {node.Text}";
            tips.SetToolTip(node, node.AccessibleName);
            node.Invalidate();
        }
        Arrange();
        RefreshVisuals();
    }

    private void RefreshVisuals()
    {
        center.Text = motion.HasValue ? "拖动中" : insertion.HasValue ? "松手加入" :
            noticeCenter ?? (needsBase ? "选底模" : editable ? scope : "加来源");
        var glyph = motion.HasValue ? StudioIcon.Transform : insertion.HasValue || !editable ? StudioIcon.Import : StudioIcon.Blend;
        if (center.Glyph != glyph) { center.Glyph = glyph; center.Invalidate(); }
        center.AccessibleName = noticeCenter is not null ? notice : editable ? "拖动圆心调整配比，点击添加来源" :
            needsBase ? "从人物库选择底模" : "添加融合来源";
        bool centerHighlight = insertion.HasValue || motion.HasValue;
        if (center.Highlight != centerHighlight)
        {
            center.Highlight = centerHighlight;
            center.Invalidate();
        }
        var weights = motion?.Weights ?? (editable ? idleWeights : null);
        for (int slot = 0; slot < visible.Length; slot++)
        {
            int index = visible[slot];
            if (index < 0) continue;
            var node = nodes[slot];
            bool highlight = motion?.Target == index || swap?.Slot == slot || node.Source?.Id == (duplicate ?? selected);
            int? share = weights is not null && index < weights.Count ? weights[index] : null;
            if (node.Highlight == highlight && node.Share == share) continue;
            node.Highlight = highlight;
            node.Share = share;
            node.AccessibleDescription = node.Share is { } percent ? $"当前配比 {percent}%" : node.AccessibleName;
            node.Invalidate();
        }
        AccessibleDescription = Caption;
        Invalidate();
    }

    private string Caption => motion is { } held ? $"{held.Scope} · Esc 撤回" :
        swap is { } target ? $"松手放到{DirectionName(target.Slot)} · {sources[target.Source].Name}" :
        insertion.HasValue ? $"松手加入 · {incoming?.Name}" : duplicate.HasValue ? $"{(editable ? "松手定位" : "已在环上")} · {incoming?.Name}" :
        notice is not null && (!editable || order.Length <= nodes.Length) ? notice :
        needsBase ? "从人物库拖入底模" : !editable ? "从人物库拖入第一个来源" :
        order.Length > nodes.Length ? $"{(body ? "身体" : "头部")} · 第 {page + 1} / {(order.Length + nodes.Length - 1) / nodes.Length} 组" :
        "拖入人物加入 · 拖动圆心调整配比";

    internal void RefreshPortrait(LibraryCharacter source)
    {
        foreach (var node in nodes)
            if (node.Visible && node.Source == source) node.Invalidate();
    }
    internal void SetNotice(string? caption, string? centerText = null, Action? onClick = null)
    {
        (notice, noticeCenter, noticeAction) = (caption, centerText, onClick);
        RefreshVisuals();
    }
    private string DirectionName(int slot) => FusionCircle.SlotName(slot, visible.Length);

    private void LoadChoices(int slot)
    {
        int index = visible[slot];
        var entry = sources[index];
        bool forBody = body;
        foreach (var item in chooser.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        if (editable) chooser.Items.Add("查看配比", null, (_, _) => InspectRequested?.Invoke(entry.Id));
        if (index != 0 || !lockedBase)
        {
            chooser.Items.Add("更换预设…", null, (_, _) => ReplaceRequested?.Invoke(entry.Id));
            chooser.Items.Add("移除人物", null, (_, _) => RemoveRequested?.Invoke(entry.Id));
        }
        if (!editable) return;
        chooser.Items.Add(new ToolStripSeparator());
        chooser.Items.Add(new ToolStripLabel($"{DirectionName(slot)}的来源") { ForeColor = StudioStyle.Muted });
        foreach (int choice in order)
        {
            var source = sources[choice];
            var option = new ToolStripMenuItem(source.Name) { Name = $"fusionRingPick_{source.Id:N}", Checked = choice == index };
            option.Click += (_, _) => DirectionRequested?.Invoke(slot, source.Id, forBody);
            chooser.Items.Add(option);
        }
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Arrange(); }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        if (!Enabled) PreviewDrop(null, null, null);
    }

    private Point Origin => new(Width / 2, Height / 2 - LogicalToDeviceUnits(13));
    private int PortraitSize => LogicalToDeviceUnits(visible.Length > 4 ? 36 : 44);
    private Point PositionOf(int slot) => FusionCircle.Slot(Origin, Radius, slot, visible.Length);

    private void Arrange()
    {
        if (nodes[0] is null) return;
        int middle = LogicalToDeviceUnits(editable ? 60 : 54), diameter = PortraitSize;
        center.SetBounds(Origin.X - middle / 2, Origin.Y - middle / 2, middle, middle);
        for (int index = 0; index < visible.Length; index++)
        {
            var at = PositionOf(index);
            nodes[index].SetBounds(at.X - diameter / 2, at.Y - diameter / 2, diameter, diameter);
        }
        int step = LogicalToDeviceUnits(26);
        previous.SetBounds(3, Height - step - 2, step, step);
        next.SetBounds(Width - step - 3, Height - step - 2, step, step);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.Clear(BackColor);
        StudioStyle.PaintTile(g, ClientRectangle, StudioStyle.InputFill, insertion.HasValue ? StudioStyle.SelectedBorder : StudioStyle.Edge, LogicalToDeviceUnits(9));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var c = Origin;
        int r = Radius;
        using var edge = new Pen(insertion.HasValue ? StudioStyle.Accent : StudioStyle.Border, LogicalToDeviceUnits(1));
        if (order.Length == 0 || insertion.HasValue) edge.DashStyle = DashStyle.Dash;
        g.DrawEllipse(edge, c.X - r, c.Y - r, r * 2, r * 2);
        if (editable && visible.Length > 1)
        {
            var weights = motion?.Weights ?? idleWeights;
            for (int i = 0; i < visible.Length; i++)
            {
                int index = visible[i];
                if (index < 0) continue;
                var at = PositionOf(i);
                float dx = (at.X - c.X) / (float)r, dy = (at.Y - c.Y) / (float)r;
                float start = center.Width / 2f + LogicalToDeviceUnits(3);
                float end = r - PortraitSize / 2f - LogicalToDeviceUnits(3);
                if (end <= start) continue;
                var tint = FusionDataPanel.Tint(index);
                using var line = new Pen(StudioStyle.Border, Math.Max(1, LogicalToDeviceUnits(1)));
                g.DrawLine(line, c.X + dx * start, c.Y + dy * start, c.X + dx * end, c.Y + dy * end);
                if (weights is not null && index < weights.Count && weights[index] > 0)
                {
                    float length = start + (end - start) * weights[index] / 100f;
                    using var share = new Pen(tint, Math.Max(1, LogicalToDeviceUnits(2))) { EndCap = LineCap.Round };
                    g.DrawLine(share, c.X + dx * start, c.Y + dy * start, c.X + dx * length, c.Y + dy * length);
                }
            }
        }
        if (motion is { } drag && drag.Grip != PointF.Empty)
        {
            var grip = new PointF(c.X + drag.Grip.X * r, c.Y + drag.Grip.Y * r);
            using var trail = new Pen(drag.Target >= 0 ? FusionDataPanel.Tint(drag.Target) : StudioStyle.Accent, LogicalToDeviceUnits(2)) { EndCap = LineCap.Round };
            g.DrawLine(trail, c, grip);
            g.FillEllipse(trail.Brush, grip.X - 3, grip.Y - 3, 6, 6);
        }
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        int labelWidth = Math.Min(Width / 3, LogicalToDeviceUnits(116)), labelHeight = LogicalToDeviceUnits(17);
        for (int slot = 0; slot < visible.Length; slot++)
        {
            var at = PositionOf(slot);
            int half = PortraitSize / 2;
            if (visible[slot] < 0 || swap?.Slot == slot)
            {
                using var pen = new Pen(StudioStyle.Accent, LogicalToDeviceUnits(2)) { DashStyle = DashStyle.Dash };
                g.DrawEllipse(pen, at.X - half - 2, at.Y - half - 2, PortraitSize + 4, PortraitSize + 4);
                if (visible[slot] < 0)
                {
                    var ghost = new Rectangle(at.X - half, at.Y - half, PortraitSize, PortraitSize);
                    if (incoming is { } candidate && portrait(candidate) is { } image)
                    {
                        var state = g.Save();
                        using var clip = new GraphicsPath();
                        clip.AddEllipse(ghost);
                        g.SetClip(clip, CombineMode.Intersect);
                        int side = Math.Min(image.Width, image.Height);
                        g.DrawImage(image, ghost, (image.Width - side) / 2, (image.Height - side) / 2, side, side, GraphicsUnit.Pixel);
                        g.Restore(state);
                    }
                    else TextRenderer.DrawText(g, "＋", Font, ghost, StudioStyle.Accent, flags);
                }
            }
            if (visible[slot] < 0) continue;
            var node = nodes[slot];
            int? share = node.Share;
            string role = visible[slot] == 0 && !needsBase ? "底模 · " : "";
            int shareWidth = LogicalToDeviceUnits(34);
            var nameBounds = new Rectangle(at.X - labelWidth / 2, at.Y + half, labelWidth, labelHeight);
            var shareBounds = new Rectangle(at.X + half, at.Y - labelHeight / 2, shareWidth, labelHeight);
            var align = flags;
            if (Math.Abs(at.X - c.X) > PortraitSize / 2 || (visible.Length == 1 && !editable))
            {
                bool left = at.X < c.X;
                int gap = LogicalToDeviceUnits(5);
                int x = left ? gap : at.X + half + gap;
                int right = left ? at.X - half - gap : Width - gap;
                int y = share.HasValue ? at.Y - labelHeight : at.Y - labelHeight / 2;
                nameBounds = new Rectangle(x, y, Math.Max(1, right - x), labelHeight);
                shareBounds = new Rectangle(x, y + labelHeight, nameBounds.Width, labelHeight);
                align = flags & ~TextFormatFlags.HorizontalCenter;
                if (left) align |= TextFormatFlags.Right;
            }
            TextRenderer.DrawText(g, role + node.Text, Font, nameBounds, node.Highlight ? node.Tint : StudioStyle.Text, align | TextFormatFlags.NoPadding);
            if (share is { } percent)
                TextRenderer.DrawText(g, $"{percent}%", Font, shareBounds, node.Tint, align | TextFormatFlags.NoPadding);
        }
        int margin = previous.Visible ? LogicalToDeviceUnits(31) : 4;
        TextRenderer.DrawText(g, Caption, Font, new Rectangle(margin, Height-labelHeight-3, Math.Max(1, Width-2*margin), labelHeight), StudioStyle.Muted, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { chooser.Dispose(); tips.Dispose(); }
        base.Dispose(disposing);
    }

    private sealed class RingButton : Button
    {
        private readonly bool center;
        private Rectangle dragThreshold;
        private bool hot, pressed, moving;
        internal LibraryCharacter? Source;
        internal Func<LibraryCharacter, Bitmap?>? ImageFor;
        internal Func<Guid?>? StartDrag;
        internal Func<bool>? StartMix;
        internal Action<Point>? MoveMix;
        internal Action<bool>? FinishMix;
        private Point down;
        private bool mixing, suppressClick;
        internal Color Tint = StudioStyle.Accent;
        internal int? Share;
        internal StudioIcon Glyph = StudioIcon.Import;
        internal bool Highlight;

        internal RingButton(bool center)
        {
            this.center = center;
            SetStyle(ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = StudioStyle.InputFill;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hot = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hot = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = true;
                suppressClick = false;
                down = e.Location;
                var size = SystemInformation.DragSize;
                dragThreshold = new Rectangle(e.X - size.Width / 2, e.Y - size.Height / 2, size.Width, size.Height);
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!pressed || moving || e.Button != MouseButtons.Left) return;
            if (!mixing && dragThreshold.Contains(e.Location)) return;
            if (center)
            {
                if (!mixing && StartMix?.Invoke() != true) return;
                mixing = suppressClick = true;
                MoveMix?.Invoke(new Point(e.X - down.X, e.Y - down.Y));
                return;
            }
            if (StartDrag?.Invoke() is not { } id)
                return;
            moving = true;
            pressed = false;
            Invalidate();
            try { DoDragDrop(PresetGallery.DraggedData(id), DragDropEffects.Move); }
            finally
            {
                // Release the original button press, including an Escape-cancelled OLE drag.
                Capture = false;
                moving = false;
                Invalidate();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;
            CancelMix();
            pressed = false;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (mixing && e.Button == MouseButtons.Left)
            {
                MoveMix?.Invoke(new Point(e.X - down.X, e.Y - down.Y));
                mixing = false;
                FinishMix?.Invoke(true);
            }
            base.OnMouseUp(e);
        }

        internal bool CancelMix()
        {
            if (!mixing) return false;
            mixing = pressed = false;
            FinishMix?.Invoke(false);
            Capture = false;
            return true;
        }

        protected override void OnClick(EventArgs e)
        {
            if (!moving && !suppressClick)
                base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(StudioStyle.InputFill);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int inset = LogicalToDeviceUnits(pressed ? 6 : 3);
            int side = Width - 2 * inset;
            if (side < 1)
                return;
            var circle = new Rectangle(inset, inset, side, side);
            bool emphasized = Enabled && (hot || Focused) || Highlight;
            using var fill = new SolidBrush(emphasized ? StudioStyle.Selected : StudioStyle.Raised);
            g.FillEllipse(fill, circle);
            var portrait = Source is { } entry ? ImageFor?.Invoke(entry) : null;
            if (portrait is not null)
            {
                var clipState = g.Save();
                using var mask = new GraphicsPath();
                mask.AddEllipse(circle);
                g.SetClip(mask, CombineMode.Intersect);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(portrait, circle);
                g.Restore(clipState);
            }
            using var outline = new Pen(Share.HasValue ? Color.FromArgb(100, Tint) : Tint,
                LogicalToDeviceUnits(emphasized ? 2 : 1));
            g.DrawEllipse(outline, circle);
            if (Share is > 0)
            {
                using var progress = new Pen(Tint, LogicalToDeviceUnits(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(progress, circle, -90, Share.Value * 3.6f);
            }
            if (portrait is null && !center && Text.Length > 0)
                TextRenderer.DrawText(g, Text[..1], Font, circle, Tint, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (center)
            {
                int icon = LogicalToDeviceUnits(15);
                int top = circle.Top + Math.Max(1, (circle.Height - icon - Font.Height) / 2);
                StudioIcons.Draw(g, Glyph, new Rectangle((Width - icon) / 2, top, icon, icon), StudioStyle.Accent);
                var label = new Rectangle(1, top + icon, Math.Max(1, Width - 2), Font.Height);
                TextRenderer.DrawText(g, Text, Font, label, StudioStyle.Accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }
        }
    }
}
