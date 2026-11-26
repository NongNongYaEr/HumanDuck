using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class FusionShareBar : Control
{
    private LibraryCharacter[] people = [];
    private FusionPercentages? values, bones;
    private int active = -1, selected = -1;
    private bool boneTrack, pointerHere;
    private readonly ToolTip tips = new();
    internal event Action<Guid>? InspectRequested;
    internal FusionPercentages? Values => values;

    internal FusionShareBar()
    {
        Name = "fusionShareBar";
        AccessibleName = "来源配比分布";
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleDescription = "左右键选择人物，回车查看配比";
        TabStop = true;
        Dock = DockStyle.Top;
        Height = LogicalToDeviceUnits(30);
        Margin = new Padding(0, 2, 0, 0);
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
    }

    internal void ShowPeople(LibraryCharacter[] next)
    {
        people = next;
        active = selected = -1;
        values = bones = null;
        boneTrack = false;
        tips.SetToolTip(this, null);
        Invalidate();
    }

    internal void ShowShares(FusionPercentages shape, FusionPercentages? skeleton, int inspected)
    {
        if (shape.Equals(values) && Equals(skeleton, bones) && selected == inspected) return;
        (values, bones, selected) = (shape, skeleton, inspected);
        if (bones is null) boneTrack = false;
        if (pointerHere) PointAt(PointToClient(Cursor.Position));
        else if (Focused) EnsureActive();
        Invalidate();
    }

    private Rectangle Track(bool second)
    {
        if (bones is null) return Rectangle.Inflate(ClientRectangle, 0, -LogicalToDeviceUnits(3));
        int half = Height / 2, left = LogicalToDeviceUnits(34);
        int thickness = Math.Max(2, half - LogicalToDeviceUnits(5));
        return new Rectangle(left, (second ? half : 0) + (half - thickness) / 2, Math.Max(0, Width - left), thickness);
    }

    private static Rectangle Segment(Rectangle track, int start, int percent)
    {
        int x = track.Left + start * track.Width / 100;
        return new Rectangle(x, track.Top, track.Left + (start + percent) * track.Width / 100 - x, track.Height);
    }

    private FusionPercentages? Current => boneTrack ? bones : values;

    private void PointAt(Point location)
    {
        bool lower = bones is not null && location.Y >= Height / 2;
        int found = -1;
        var track = Track(lower);
        var mix = lower ? bones : values;
        if (mix is not null && track.Contains(location))
        {
            int start = 0;
            for (int i = 0; i < mix.Count; i++)
            {
                if (Segment(track, start, mix[i]).Contains(location)) { found = i; break; }
                start += mix[i];
            }
        }
        bool changed = active != found || lower != boneTrack;
        (active, boneTrack) = (found, lower);
        Cursor = found >= 0 ? Cursors.Hand : Cursors.Default;
        UpdateDescription();
        if (changed) Invalidate();
    }

    private void UpdateDescription()
    {
        string? description = Current is { } mix && active >= 0 && active < people.Length && active < mix.Count ?
            $"{people[active].Name} · {(bones is null ? "" : boneTrack ? "骨架 " : "形状 ")}{mix[active]}%" : null;
        string text = description ?? "左右键选择人物，回车查看配比";
        if (AccessibleDescription != text) AccessibleDescription = text;
        if (tips.GetToolTip(this) != (description ?? "")) tips.SetToolTip(this, description);
    }

    private void EnsureActive()
    {
        if (Current is not { } mix) return;
        if (active < 0 || active >= mix.Count || mix[active] == 0)
            active = selected >= 0 && selected < mix.Count && mix[selected] > 0 ? selected :
                Enumerable.Range(0, mix.Count).FirstOrDefault(i => mix[i] > 0, -1);
        UpdateDescription();
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); pointerHere = true; PointAt(e.Location); }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        pointerHere = false;
        if (!Focused) { active = -1; UpdateDescription(); }
        Invalidate();
    }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        PointAt(e.Location);
        if (active >= 0 && active < people.Length) { Focus(); InspectRequested?.Invoke(people[active].Id); }
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); EnsureActive(); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool ProcessDialogKey(Keys key)
    {
        if (!Enabled || values is null) return base.ProcessDialogKey(key);
        if (key is Keys.Enter or Keys.Space)
        {
            pointerHere = false;
            EnsureActive();
            if (active >= 0 && active < people.Length) InspectRequested?.Invoke(people[active].Id);
            return true;
        }
        if (key is not (Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.Up or Keys.Down)) return base.ProcessDialogKey(key);
        pointerHere = false;
        if (key is Keys.Up or Keys.Down)
        {
            if (bones is null) return base.ProcessDialogKey(key);
            boneTrack = key == Keys.Down;
        }
        EnsureActive();
        var mix = Current!;
        int step = key is Keys.End or Keys.Left ? -1 : 1;
        int from = key switch { Keys.Home => 0, Keys.End => mix.Count - 1, Keys.Up or Keys.Down => active, _ => active + step };
        for (int i = from; i >= 0 && i < mix.Count; i += step)
            if (mix[i] > 0) { active = i; break; }
        UpdateDescription();
        Invalidate();
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (values is null) return;
        Draw(values, false);
        if (bones is not null) Draw(bones, true);
        void Draw(FusionPercentages mix, bool lower)
        {
            var track = Track(lower);
            if (track.Width < 1 || track.Height < 1) return;
            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            if (bones is not null)
                TextRenderer.DrawText(g, lower ? "骨架" : "形状", Font,
                    new Rectangle(0, lower ? Height / 2 : 0, track.Left, Height / 2), StudioStyle.Muted, flags);
            using var outline = StudioStyle.RoundPath(track, Math.Min(track.Height / 2, LogicalToDeviceUnits(5)));
            var state = g.Save();
            g.SetClip(outline, CombineMode.Intersect);
            int used = 0;
            for (int index = 0; index < mix.Count; index++)
            {
                var segment = Segment(track, used, mix[index]);
                used += mix[index];
                if (segment.Width <= 0) continue;
                using var fill = new SolidBrush(FusionDataPanel.Tint(index));
                g.FillRectangle(fill, segment);
                if (segment.Left != track.Left) g.DrawLine(SystemPens.ControlDarkDark, segment.Left, track.Top, segment.Left, track.Bottom);
                if (bones is null)
                {
                    string percent = $"{mix[index]}%";
                    string name = index < people.Length ? people[index].Name : "";
                    string label = name.Length != 0 ? $"{name}  {percent}" : percent;
                    int room = segment.Width - LogicalToDeviceUnits(3);
                    if (TextRenderer.MeasureText(g, label, Font, Size.Empty, flags).Width > room) label = percent;
                    if (TextRenderer.MeasureText(g, label, Font, Size.Empty, flags).Width <= room)
                        TextRenderer.DrawText(g, label, Font, segment, StudioStyle.Canvas, flags | TextFormatFlags.HorizontalCenter);
                }
                if (selected == index && segment.Width >= LogicalToDeviceUnits(6))
                {
                    using var mark = new SolidBrush(Color.FromArgb(150, StudioStyle.Canvas));
                    g.FillRectangle(mark, segment.Left + 2, segment.Bottom - LogicalToDeviceUnits(2),
                        segment.Width - 4, LogicalToDeviceUnits(2));
                }
                if (active == index && lower == boneTrack && (pointerHere || Focused && ShowFocusCues))
                {
                    using var border = new Pen(StudioStyle.Canvas, Math.Max(1, LogicalToDeviceUnits(2)));
                    g.DrawRectangle(border, segment.Left + 1, segment.Top + 1, Math.Max(0, segment.Width - 3), Math.Max(0, segment.Height - 3));
                }
            }
            g.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) tips.Dispose();
        base.Dispose(disposing);
    }
}
