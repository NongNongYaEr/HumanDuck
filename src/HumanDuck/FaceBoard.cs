using System.Drawing.Drawing2D;
using System.Text.Json;

namespace HumanDuck;

internal sealed class FaceBoard : Control
{
    private const float BoardWidth = 100;
    private const int FooterHeight = 44;
    private const float PaneGap = 7;
    private const float DetailScale = 0.77f;
    private const float DetailMargin = 10;
    private const float DetailHeadTop = -28;
    private const float DetailHeadBottom = 109;
    private static readonly Color Yellow = Color.FromArgb(248, 218, 73);
    private static readonly Color Selected = Color.FromArgb(124, 222, 238);
    private static readonly Color Ink = Color.FromArgb(225, 232, 237);
    private static readonly Color Muted = Color.FromArgb(157, 158, 159);
    private static readonly Color Contour = Color.FromArgb(169, 168, 159);
    private static readonly string[] SectionNames = ["双控制板", "主控制板", "细节控制板", "扩展通道"];
    private static readonly Lazy<SectionSpec[]> BoardLayout = new(LoadLayout);

    private sealed record AxisSpec(string Channel, float Dx, float Dy);
    private sealed record HandleSpec(string Name, float X, float Y, AxisSpec[] Axes);
    private sealed record BoardLabel(string Text, float X, float Y);
    private sealed record BoardRegion(float X, float Y, float Width, float Height, bool Ellipse);
    private sealed record SectionSpec(float Aspect, HandleSpec[] Handles, BoardLabel[] Labels, BoardRegion[] Regions);
    private sealed record Section(float Aspect, BoardHandle[] Handles, BoardLabel[] Labels, BoardRegion[] Regions);
    private readonly record struct Pane(Section Section, int Index, PointF Origin, float Scale)
    {
        internal PointF Place(PointF point) => new(Origin.X + point.X * Scale, Origin.Y + point.Y * Scale);
    }

    private sealed record Axis(int[] Indices, PointF Travel, float Minimum, float Maximum)
    {
        internal PointF At(float value) => new(Travel.X * value, Travel.Y * value);

        internal float Value(DnaControlsPanel panel)
        {
            float sum = 0;
            foreach (int index in Indices)
                sum += panel.ValueAt(index);
            return sum / Indices.Length;
        }
    }

    private sealed record BoardHandle(string Name, PointF Anchor, Axis[] Axes)
    {
        internal PointF Center(DnaControlsPanel panel)
        {
            var point = Anchor;
            foreach (var axis in Axes)
                point = Add(point, axis.At(axis.Value(panel)));
            return point;
        }
    }

    private sealed record Drag(BoardHandle Handle, PointF Mouse, float PaneScale, float[] Initial, (int, float)[] Values);

    private readonly DnaControlsPanel panel;
    private Section[] sections = [];
    private int sectionIndex = -1;
    private BoardHandle? hover, selected;
    private Drag? drag;
    private Point? panStart;
    private PointF pan;
    private float zoom = 1;

    internal FaceBoard(DnaControlsPanel panel)
    {
        this.panel = panel;
        Name = "faceBoard";
        AccessibleName = "面部控制板";
        AccessibleDescription = "左键拖动表情手柄，右键归零，Esc 撤回拖动。滚轮缩放，中键平移。";
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(26, 31, 38);
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
    }

    internal int HandleCount => sections.Sum(section => section.Handles.Length);
    internal int CoveredChannelCount { get; private set; }
    internal IEnumerable<string> Sections => SectionNames.Take(sections.Length + 1);

    private int CanvasHeight => Math.Max(1, ClientSize.Height - FooterHeight);

    private Pane DetailPane(float left, float scale) => new(sections[1], 1,
        new(left + DetailMargin * scale, -DetailHeadTop * sections[1].Aspect * scale), scale);

    private IEnumerable<Pane> VisibleSections()
    {
        if (sectionIndex == 1 && sections.Length >= 2)
        {
            yield return DetailPane(0, 1);
        }
        else if (sectionIndex >= 0 && sectionIndex < sections.Length)
        {
            yield return new(sections[sectionIndex], sectionIndex, PointF.Empty, 1);
        }
        else if (sections.Length >= 2)
        {
            yield return new(sections[0], 0, PointF.Empty, 1);
            yield return DetailPane(BoardWidth + PaneGap, DetailScale);
        }
    }

    private static SectionSpec[] LoadLayout()
    {
        using var stream = typeof(FaceBoard).Assembly.GetManifestResourceStream("HumanDuck.FaceBoardLayout.json")!;
        return JsonSerializer.Deserialize<SectionSpec[]>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        })!;
    }

    internal void Bind()
    {
        StopGesture(restore: false);
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < panel.Channels.Count; i++)
        {
            var channel = panel.Channels[i];
            if (channel.Maximum > channel.Minimum)
                byName.TryAdd(channel.Name, i);
        }
        var covered = new HashSet<int>();
        var bound = new List<Section>();
        foreach (var spec in BoardLayout.Value)
        {
            var handles = new List<BoardHandle>();
            foreach (var handle in spec.Handles)
            {
                var axes = new List<Axis>();
                foreach (var axis in handle.Axes)
                {
                    var indices = Resolve(axis.Channel, byName);
                    if (indices.Length == 0)
                        continue;
                    var travel = new PointF(axis.Dx, axis.Dy * spec.Aspect);
                    axes.Add(new(indices, travel, indices.Max(i => panel.Channels[i].Minimum),
                        indices.Min(i => panel.Channels[i].Maximum)));
                    covered.UnionWith(indices);
                }
                if (axes.Count > 0)
                    handles.Add(new(handle.Name, new(handle.X, handle.Y * spec.Aspect), axes.ToArray()));
            }
            bound.Add(new(spec.Aspect, handles.ToArray(), spec.Labels, spec.Regions));
        }

        var extras = byName.Values.Where(index => !covered.Contains(index)).ToArray();
        if (extras.Length > 0)
        {
            var handles = new BoardHandle[extras.Length];
            var labels = new BoardLabel[extras.Length];
            float aspect = Math.Max(1.2f, 0.12f * extras.Length);
            for (int i = 0; i < extras.Length; i++)
            {
                int index = extras[i];
                var channel = panel.Channels[index];
                float y = (i + 1) * aspect * 100 / (extras.Length + 1);
                handles[i] = new(channel.Name, new(76, y),
                    [new([index], new(14, 0), channel.Minimum, channel.Maximum)]);
                labels[i] = new(channel.Name, 4, y / aspect);
            }
            bound.Add(new(aspect, handles, labels, []));
        }
        sections = bound.ToArray();
        CoveredChannelCount = covered.Count + extras.Length;
        ShowSection(0);
    }

    private static int[] Resolve(string channel, Dictionary<string, int> byName)
    {
        if (byName.TryGetValue(channel, out int index))
            return [index];
        string? legacy = channel switch
        {
            "CTRL_C_tongue_move.tx" => "CTRL_C_tongue.tx",
            "CTRL_C_tongue_move.ty" => "CTRL_C_tongue.ty",
            "CTRL_C_tongue_tipMove.tx" => "CTRL_C_tongue_tip.tx",
            "CTRL_C_tongue_tipMove.ty" => "CTRL_C_tongue_tip.ty",
            "CTRL_C_tongue_wideNarrow.ty" => "CTRL_C_tongue_narrowWide.ty",
            "CTRL_C_tongue_bendTwist.tx" => "CTRL_C_tongue_roll.tx",
            "CTRL_C_neck_swallow.ty" => "CTRL_swallow.ty",
            _ => null
        };
        if (legacy is not null && byName.TryGetValue(legacy, out index))
            return [index];
        if (channel is "CTRL_C_eye.tx" or "CTRL_C_eye.ty")
        {
            string axis = channel[^2..];
            if (byName.TryGetValue("CTRL_L_eye." + axis, out int left) &&
                byName.TryGetValue("CTRL_R_eye." + axis, out int right))
                return [left, right];
        }
        return [];
    }

    internal void ShowSection(int index)
    {
        StopGesture(restore: false);
        sectionIndex = index - 1;
        selected = null;
        FitView();
    }

    internal void FitView()
    {
        hover = null;
        Cursor = Cursors.Default;
        zoom = 1;
        pan = PointF.Empty;
        Invalidate();
    }

    private (float Scale, PointF Origin) Projection()
    {
        bool paired = sectionIndex < 0 && sections.Length >= 2;
        bool detail = sectionIndex == 1 && sections.Length >= 2;
        float detailWidth = BoardWidth + DetailMargin * 2;
        float detailHeight = sections.Length >= 2 ? (DetailHeadBottom - DetailHeadTop) * sections[1].Aspect : 0;
        float width = paired ? BoardWidth + PaneGap + detailWidth * DetailScale : detail ? detailWidth : BoardWidth;
        float height = paired ? Math.Max(BoardWidth * sections[0].Aspect, detailHeight * DetailScale)
            : detail ? detailHeight : BoardWidth * ((uint)sectionIndex < (uint)sections.Length ? sections[sectionIndex].Aspect : 1);
        float scale = Math.Max(0.001f, Math.Min((ClientSize.Width - 12) / width, (CanvasHeight - 12) / height)) * zoom;
        return (scale, new((ClientSize.Width - width * scale) / 2 + pan.X,
            (CanvasHeight - height * scale) / 2 + pan.Y));
    }

    private PointF ToBoard(Point point)
    {
        var (scale, origin) = Projection();
        return new((point.X - origin.X) / scale, (point.Y - origin.Y) / scale);
    }

    private PointF ToScreen(PointF point)
    {
        var (scale, origin) = Projection();
        return new(origin.X + point.X * scale, origin.Y + point.Y * scale);
    }

    private (BoardHandle Handle, Pane Pane) FindHandle(string name) => VisibleSections()
        .SelectMany(view => view.Section.Handles.Select(handle => (Handle: handle, Pane: view)))
        .Single(item => item.Handle.Name == name);

    internal Point HandleCenter(string name)
    {
        var (handle, pane) = FindHandle(name);
        return Point.Round(ToScreen(pane.Place(handle.Center(panel))));
    }

    internal Point HandleTarget(string name, float primary, float secondary = 0)
    {
        var (handle, pane) = FindHandle(name);
        var point = Add(handle.Anchor, handle.Axes[0].At(primary));
        if (handle.Axes.Length == 2)
            point = Add(point, handle.Axes[1].At(secondary));
        return Point.Round(ToScreen(pane.Place(point)));
    }

    private BoardHandle? Hit(Point p)
    {
        if (p.Y >= CanvasHeight)
            return null;
        float best = 8 * 8;
        BoardHandle? hit = null;
        var (scale, origin) = Projection();
        foreach (var pane in VisibleSections())
        foreach (var handle in pane.Section.Handles)
        {
            var center = pane.Place(handle.Center(panel));
            center = new(origin.X + center.X * scale, origin.Y + center.Y * scale);
            float x = p.X - center.X, y = p.Y - center.Y, distance = x * x + y * y;
            if (distance < best)
            {
                best = distance;
                hit = handle;
            }
        }
        return hit;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || drag is not null || panStart is not null || e.Y >= CanvasHeight)
            return;
        Focus();
        if (e.Button == MouseButtons.Middle)
        {
            panStart = e.Location;
            Capture = true;
            Cursor = Cursors.SizeAll;
            return;
        }
        if (e.Button is not (MouseButtons.Left or MouseButtons.Right) || Hit(e.Location) is not { } handle)
            return;
        selected = handle;
        if (e.Button == MouseButtons.Right)
        {
            Apply(handle, 0, 0);
        }
        else
        {
            drag = new(handle, ToBoard(e.Location), FindHandle(handle.Name).Pane.Scale,
                handle.Axes.Select(axis => axis.Value(panel)).ToArray(),
                handle.Axes.SelectMany(axis => axis.Indices).Select(i => (i, panel.ValueAt(i))).ToArray());
            Capture = true;
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panStart is { } previous)
        {
            pan = Add(pan, new(e.X - previous.X, e.Y - previous.Y));
            panStart = e.Location;
            Invalidate();
            return;
        }
        if (drag is { } gesture)
        {
            var p = ToBoard(e.Location);
            var delta = new PointF((p.X - gesture.Mouse.X) / gesture.PaneScale, (p.Y - gesture.Mouse.Y) / gesture.PaneScale);
            var x = gesture.Handle.Axes[0].Travel;
            float primary, secondary = 0;
            if (gesture.Handle.Axes.Length == 1)
            {
                primary = (delta.X * x.X + delta.Y * x.Y) / (x.X * x.X + x.Y * x.Y);
            }
            else
            {
                var y = gesture.Handle.Axes[1].Travel;
                float determinant = Cross(x, y);
                primary = Cross(delta, y) / determinant;
                secondary = Cross(x, delta) / determinant + gesture.Initial[1];
            }
            Apply(gesture.Handle, primary + gesture.Initial[0], secondary);
            return;
        }
        var next = Hit(e.Location);
        if (hover == next)
            return;
        hover = next;
        Cursor = hover is null ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    private static float Cross(PointF a, PointF b) => a.X * b.Y - a.Y * b.X;
    private static PointF Add(PointF a, PointF b) => new(a.X + b.X, a.Y + b.Y);

    private void Apply(BoardHandle handle, float primary, float secondary)
    {
        Span<(int, float)> changes = stackalloc (int, float)[4];
        int count = 0;
        for (int i = 0; i < handle.Axes.Length; i++)
        {
            var axis = handle.Axes[i];
            float value = Math.Clamp(i == 0 ? primary : secondary, axis.Minimum, axis.Maximum);
            foreach (int index in axis.Indices)
                changes[count++] = (index, value);
        }
        panel.ApplyPose(changes[..count]);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if ((e.Button == MouseButtons.Left && drag is not null) ||
            (e.Button == MouseButtons.Middle && panStart is not null))
            StopGesture(restore: false);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (sections.Length == 0 || drag is not null || panStart is not null || e.Y >= CanvasHeight)
            return;
        var at = ToBoard(e.Location);
        zoom = Math.Clamp(zoom * MathF.Pow(1.25f, e.Delta / 120f), 1, 5);
        var projected = ToScreen(at);
        pan = zoom == 1 ? PointF.Empty : Add(pan, new(e.X - projected.X, e.Y - projected.Y));
        hover = Hit(e.Location);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
            StopGesture(restore: false);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = null;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        if (!Enabled)
            StopGesture(restore: false);
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && drag is not null)
        {
            StopGesture(restore: true);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void StopGesture(bool restore)
    {
        var gesture = drag;
        if (gesture is null && panStart is null)
            return;
        drag = null;
        panStart = null;
        if (Capture)
            Capture = false;
        if (restore && gesture is not null)
            panel.ApplyPose(gesture.Values);
        Cursor = hover is null ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var (scale, origin) = Projection();
        foreach (var pane in VisibleSections())
        {
            if (pane.Section.Handles.Length == 0)
                continue;
            var state = g.Save();
            g.SetClip(new Rectangle(0, 0, Width, CanvasHeight));
            g.TranslateTransform(origin.X + pane.Origin.X * scale, origin.Y + pane.Origin.Y * scale);
            float paneScale = scale * pane.Scale;
            g.ScaleTransform(paneScale, paneScale);
            DrawBoard(g, pane.Section, pane.Index, paneScale);
            g.Restore(state);
        }

        var current = drag?.Handle ?? hover ?? selected;
        string summary = panel.Channels.Count == 0 ? "导入 DNA 或拟合人头后启用" :
            $"{HandleCount} 个手柄  ·  {CoveredChannelCount} 个可调通道";
        string name = current is null ? summary : FormatSelection(current);
        TextRenderer.DrawText(g, name, Font, new Rectangle(9, CanvasHeight, Width - 18, 20), Ink,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, "左键调节 · 右键归零 · 滚轮缩放 · 中键平移", Font,
            new Rectangle(9, CanvasHeight + 20, Width - 18, 20), Muted,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    private string FormatSelection(BoardHandle current) =>
        current.Name + "  " + string.Join(" / ", current.Axes.Select(axis => axis.Value(panel).ToString("0.00")));

    private void DrawBoard(Graphics g, Section section, int index, float scale)
    {
        using var outline = new Pen(Contour, Math.Max(0.24f, 0.95f / scale))
            { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        foreach (var region in section.Regions)
        {
            var area = new RectangleF(region.X, region.Y * section.Aspect, region.Width, region.Height * section.Aspect);
            if (region.Ellipse)
                g.DrawEllipse(outline, area);
            else
                g.DrawRectangle(outline, area.X, area.Y, area.Width, area.Height);
        }
        if (index < 2)
            DrawOutline(g, outline, section.Aspect, index == 0);
        using var label = new Font(Font.FontFamily, 2.65f, GraphicsUnit.Pixel);
        using var title = new Font(Font.FontFamily, 4.6f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Color.FromArgb(204, 202, 187));
        using var alignment = new StringFormat { Alignment = index == 2 ? StringAlignment.Near : StringAlignment.Center,
            LineAlignment = StringAlignment.Center };
        foreach (var item in section.Labels)
        {
            bool caption = index == 1 && item.Text == "tweakers";
            g.DrawString(caption ? "TWEAKERS" : item.Text, caption ? title : label, ink,
                new PointF(item.X, (caption ? 97 : item.Y) * section.Aspect), alignment);
        }
        var active = drag?.Handle ?? hover ?? selected;
        foreach (var handle in section.Handles)
            if (handle != active)
                DrawHandle(g, handle, scale, false);
        if (active is not null && section.Handles.Contains(active))
            DrawHandle(g, active, scale, true);
    }

    private static void DrawOutline(Graphics g, Pen pen, float aspect, bool main)
    {
        float center = main ? 52.65f : 48.35f;
        float top = main ? 1.4f : DetailHeadTop * aspect + 1.4f;
        float height = (main ? 64 : DetailHeadBottom - DetailHeadTop - 2) * aspect;
        float spread = main ? 1 : 1.37f;
        if (main)
        {
            g.DrawRectangle(pen, 0.7f, 0.4f, 98.6f, 99 * aspect);
            g.DrawRectangle(pen, 6.5f, 66.4f * aspect, 34, 10.7f * aspect);
            g.DrawRectangle(pen, 71.2f, 66.5f * aspect, 24.3f, 16.4f * aspect);
        }

        foreach (float side in new[] { -spread, spread })
        {
            PointF P(float x, float y) => new(center + side * x, top + y * height);
            using var profile = new GraphicsPath();
            profile.AddBezier(P(0, 0), P(25, 0.006f), P(35, 0.15f), P(34, 0.38f));
            profile.AddBezier(P(34, 0.38f), P(34, 0.44f), P(38, 0.35f), P(39.5f, 0.41f));
            profile.AddBezier(P(39.5f, 0.41f), P(42.5f, 0.45f), P(39, 0.52f), P(39, 0.57f));
            profile.AddBezier(P(39, 0.57f), P(39, 0.64f), P(36.8f, 0.64f), P(33.5f, 0.65f));
            profile.AddBezier(P(33.5f, 0.65f), P(31, 0.78f), P(22, 0.91f), P(12.5f, 0.975f));
            profile.AddBezier(P(12.5f, 0.975f), P(8, 0.998f), P(4, 1), P(0, 1));
            g.DrawPath(pen, profile);
        }
    }

    private void DrawHandle(Graphics g, BoardHandle handle, float scale, bool active)
    {
        var color = !Enabled ? Muted : active ? Selected : Yellow;
        var p = handle.Center(panel);
        using var track = new Pen(Color.FromArgb(active ? 220 : 108, color), (active ? 1.2f : 0.8f) / scale);
        var x = handle.Axes[0];
        var a = Add(handle.Anchor, x.At(x.Minimum));
        var b = Add(handle.Anchor, x.At(x.Maximum));
        if (handle.Axes.Length == 2)
        {
            var y = handle.Axes[1];
            g.DrawPolygon(track, [Add(a, y.At(y.Minimum)), Add(b, y.At(y.Minimum)),
                Add(b, y.At(y.Maximum)), Add(a, y.At(y.Maximum))]);
        }
        else
        {
            g.DrawLine(track, a, b);
            float length = MathF.Sqrt(x.Travel.X * x.Travel.X + x.Travel.Y * x.Travel.Y);
            float cap = 1.8f / (scale * length);
            var tick = new PointF(-x.Travel.Y * cap, x.Travel.X * cap);
            g.DrawLine(track, new(a.X - tick.X, a.Y - tick.Y), Add(a, tick));
            g.DrawLine(track, new(b.X - tick.X, b.Y - tick.Y), Add(b, tick));
        }
        float radius = (active ? 4.4f : handle.Axes.Length == 2 ? 3.4f : 2.5f) / scale;
        using var fill = new SolidBrush(color);
        g.FillEllipse(fill, p.X - radius, p.Y - radius, radius * 2, radius * 2);
    }
}
