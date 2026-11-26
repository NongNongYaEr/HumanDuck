namespace HumanDuck;

internal readonly record struct FusionFeedbackMessage(string Title, string Detail, string Compact, Color Tint);

internal sealed class FusionFeedback : Control
{
    private readonly System.Windows.Forms.Timer expiry = new() { Interval = 3200 };
    private FusionFeedbackMessage context = new("拖动融合点调整配比", "", "拖动融合点", StudioStyle.Muted);
    private FusionFeedbackMessage? gesture, outcome;
    private FusionFeedbackMessage presented;
    private string? hovered, selected;

    internal FusionFeedback()
    {
        Name = "fusionFeedback";
        AccessibleRole = AccessibleRole.StaticText;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        expiry.Tick += (_, _) => ClearOutcome();
        Present();
    }

    internal void ShowContext(FusionFraming framing, bool points)
    {
        context = framing == FusionFraming.Neck ? new("检查头颈接缝", "", "接缝检查", StudioStyle.Muted) :
            points ? new("拖动融合点调整配比", "", "拖动融合点", StudioStyle.Muted) :
            new("融合点已隐藏", "", "融合点已隐藏", StudioStyle.Muted);
        if (framing == FusionFraming.Neck || !points)
            hovered = selected = null;
        Present();
    }

    internal void ShowHover(string? name, string? editing)
    {
        bool changedPoint = name is not null && hovered != name;
        hovered = name;
        selected = editing;
        if (changedPoint && !gesture.HasValue && outcome.HasValue)
            ClearOutcome();
        Present();
    }

    internal void ShowGesture(FusionFeedbackMessage? next)
    {
        gesture = next;
        if (next.HasValue && outcome.HasValue)
            ClearOutcome();
        Present();
    }

    internal void ShowOutcome(FusionFeedbackMessage next)
    {
        outcome = next;
        expiry.Stop();
        expiry.Start();
        Present();
    }

    internal void Reset()
    {
        gesture = null;
        hovered = selected = null;
        ClearOutcome();
    }

    private void ClearOutcome()
    {
        outcome = null;
        expiry.Stop();
        Present();
    }

    private void Present()
    {
        var next = gesture ?? outcome ?? (hovered is { } name
            ? new(name, "拖动调整 · Shift 拖动整组", name, StudioStyle.Accent)
            : selected is { } point ? new(point, "正在编辑", point, StudioStyle.Accent) : context);
        if (next == presented)
            return;
        presented = next;
        Text = next.Detail.Length > 0 ? $"{next.Title} · {next.Detail}" : next.Title;
        AccessibleName = Text;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(StudioStyle.Surface);
        int inset = LogicalToDeviceUnits(9);
        var text = new Rectangle(inset, 0, Math.Max(0, Width - 2 * inset), Height);
        const TextFormatFlags measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        const TextFormatFlags draw = measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        int titleWidth = Measure(presented.Title);
        bool compact = titleWidth + inset + LogicalToDeviceUnits(36) >= text.Width;
        string title = compact ? presented.Compact : presented.Title;
        string detail = compact ? "" : presented.Detail;
        if (compact)
            titleWidth = Measure(title);
        if (presented.Tint != StudioStyle.Muted)
        {
            int captionWidth = titleWidth + (detail.Length == 0 ? 0 : inset + Measure(detail)) + 2 * inset;
            StudioStyle.PaintTile(g, new Rectangle(0, 0, Math.Min(Width, captionWidth), Height),
                StudioStyle.InputFill, StudioStyle.Edge, LogicalToDeviceUnits(6));
        }
        TextRenderer.DrawText(g, title, Font, new Rectangle(text.X, 0, Math.Min(titleWidth, text.Width), Height),
            presented.Tint, draw);
        if (detail.Length == 0)
            return;
        int detailStart = text.X + titleWidth + inset;
        TextRenderer.DrawText(g, detail, Font, new Rectangle(detailStart, 0, text.Right - detailStart, Height),
            StudioStyle.Text, draw);

        int Measure(string value) => TextRenderer.MeasureText(g, value, Font, new Size(int.MaxValue, Height), measure).Width
            + LogicalToDeviceUnits(2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            expiry.Dispose();
        base.Dispose(disposing);
    }
}
